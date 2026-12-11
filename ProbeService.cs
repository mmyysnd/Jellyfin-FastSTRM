using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using FastSTRM.Configuration;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FastSTRM;

/// <summary>
/// Background service that provides library-wide .strm pre-probing
/// and serialized automatic probing of newly added items.
/// </summary>
public sealed class ProbeService : IHostedService, IDisposable
{
    private static readonly TimeSpan DefaultProbeTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DefaultAutoProbeDebounce = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultPlaybackWaitInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ProbeUnwindGracePeriod = TimeSpan.FromSeconds(5);

    private readonly ILibraryManager _libraryManager;
    private readonly IFileSystem? _fileSystem;
    private readonly IDirectoryService? _fallbackDirectoryService;
    private readonly IProviderManager? _providerManager;
    private readonly ISessionManager? _sessionManager;
    private readonly IMediaEncoder? _mediaEncoder;
    private readonly ILogger<ProbeService> _logger;
    private readonly Func<PluginConfiguration?> _configProvider;
    private readonly Func<BaseItem, CancellationToken, Task>? _probeExecutor;
    private readonly TimeSpan _probeTimeout;
    private readonly TimeSpan _autoProbeDebounceDelay;
    private readonly TimeSpan _playbackWaitInterval;

    private readonly object _lock = new();
    private readonly SemaphoreSlim _probeGate = new(1, 1);
    private readonly Channel<Guid> _autoProbeQueue = Channel.CreateUnbounded<Guid>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<Guid, byte> _queuedAutoProbeIds = new();

    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _shutdownCts;
    private Task? _probeTask;
    private Task? _autoProbeTask;
    private ICustomMetadataProvider<Video>? _probeProvider;
    private bool _probeProviderResolved;
    private DateTime _nextAllowedProbeUtc = DateTime.MinValue;
    private long _lastItemAddedUtcTicks;
    private int _completedProbeCount;
    private volatile bool _disposed;

    /// <summary>Gets the current task state: Idle, Running, or Stopping.</summary>
    public string State { get; private set; } = "Idle";

    /// <summary>Gets the total number of items in the current probe batch.</summary>
    public int TotalItems { get; private set; }

    /// <summary>Gets the number of items already processed.</summary>
    public int ProcessedItems { get; private set; }

    /// <summary>Gets the name of the item currently being probed.</summary>
    public string CurrentItemName { get; private set; } = string.Empty;

    public ProbeService(
        ILibraryManager libraryManager,
        IFileSystem fileSystem,
        IProviderManager providerManager,
        ISessionManager sessionManager,
        IMediaEncoder mediaEncoder,
        ILogger<ProbeService> logger)
        : this(libraryManager, null, logger, () => Plugin.Instance?.Configuration, null, fileSystem, providerManager, sessionManager, mediaEncoder)
    {
    }

    internal ProbeService(
        ILibraryManager libraryManager,
        IDirectoryService? directoryService,
        ILogger<ProbeService> logger,
        Func<PluginConfiguration?> configProvider,
        Func<BaseItem, CancellationToken, Task>? probeExecutor = null,
        IFileSystem? fileSystem = null,
        IProviderManager? providerManager = null,
        ISessionManager? sessionManager = null,
        IMediaEncoder? mediaEncoder = null,
        TimeSpan? probeTimeout = null,
        TimeSpan? autoProbeDebounceDelay = null,
        TimeSpan? playbackWaitInterval = null)
    {
        _libraryManager = libraryManager;
        _fallbackDirectoryService = directoryService;
        _fileSystem = fileSystem;
        _providerManager = providerManager;
        _sessionManager = sessionManager;
        _mediaEncoder = mediaEncoder;
        _logger = logger;
        _configProvider = configProvider;
        _probeExecutor = probeExecutor;
        _probeTimeout = probeTimeout ?? DefaultProbeTimeout;
        _autoProbeDebounceDelay = autoProbeDebounceDelay ?? DefaultAutoProbeDebounce;
        _playbackWaitInterval = playbackWaitInterval ?? DefaultPlaybackWaitInterval;
    }

    // ── IHostedService lifecycle ──

    public Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _shutdownCts?.Dispose();
            _shutdownCts = new CancellationTokenSource();
            var shutdownToken = _shutdownCts.Token;
            _autoProbeTask = Task.Run(() => RunAutoProbeWorkerAsync(shutdownToken), CancellationToken.None);
        }

        _libraryManager.ItemAdded += OnItemAdded;
        _logger.LogInformation("FastSTRM: ProbeService started.");
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded -= OnItemAdded;
        StopProbe();

        Task? probeTask;
        Task? autoProbeTask;
        lock (_lock)
        {
            _autoProbeQueue.Writer.TryComplete();
            _shutdownCts?.Cancel();
            probeTask = _probeTask;
            autoProbeTask = _autoProbeTask;
        }

        var tasks = new[] { probeTask, autoProbeTask }.Where(t => t is not null).Cast<Task>().ToArray();
        if (tasks.Length > 0)
        {
            try
            {
                await Task.WhenAll(tasks).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Host shutdown timed out or was cancelled.
            }
        }
    }

    // ── Auto-probe on item added ──

    internal void OnItemAdded(object? sender, ItemChangeEventArgs e)
    {
        var config = _configProvider();
        if (config is not { EnableAutoProbe: true })
        {
            return;
        }

        var item = e.Item;
        if (item is null
            || item.Id == Guid.Empty
            || item.MediaType != MediaType.Video
            || item.IsVirtualItem
            || !IsStrmItem(item)
            || HasStreamInfo(item))
        {
            return;
        }

        if (!_queuedAutoProbeIds.TryAdd(item.Id, 0))
        {
            return;
        }

        if (!_autoProbeQueue.Writer.TryWrite(item.Id))
        {
            _queuedAutoProbeIds.TryRemove(item.Id, out _);
            return;
        }

        Interlocked.Exchange(ref _lastItemAddedUtcTicks, DateTime.UtcNow.Ticks);
    }

    // ── Public API ──

    /// <summary>
    /// Returns a summary of .strm items in the library.
    /// </summary>
    public (int Total, int Probed, int Unprobed) GetSummary()
    {
        var items = GetStrmItems();
        int probed = items.Count(HasStreamInfo);
        return (items.Count, probed, items.Count - probed);
    }

    /// <summary>
    /// Returns an atomic snapshot of the current batch probe task status.
    /// </summary>
    public (string State, int Processed, int Total, string CurrentItem) GetStatus()
    {
        lock (_lock)
        {
            return (State, ProcessedItems, TotalItems, CurrentItemName);
        }
    }

    /// <summary>
    /// Starts a probe task. Returns false if one is already running or stopping.
    /// </summary>
    /// <param name="mode">"Incremental" or "Full".</param>
    public bool StartProbe(string mode)
    {
        lock (_lock)
        {
            if (State != "Idle")
            {
                return false;
            }

            TotalItems = 0;
            ProcessedItems = 0;
            CurrentItemName = string.Empty;
            State = "Running";

            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            var isIncremental = string.Equals(mode, "Incremental", StringComparison.OrdinalIgnoreCase);
            _probeTask = Task.Run(() => RunProbeAsync(isIncremental, ct), CancellationToken.None);
            return true;
        }
    }

    /// <summary>
    /// Requests cancellation of the running probe task.
    /// </summary>
    public void StopProbe()
    {
        lock (_lock)
        {
            if (_cts is { IsCancellationRequested: false })
            {
                State = "Stopping";
                _cts.Cancel();
            }
        }
    }

    /// <summary>
    /// Calculates the post-probe cooldown delay for the given configuration and completed count.
    /// </summary>
    internal static TimeSpan CalculatePostProbeDelay(PluginConfiguration? config, int completedCount)
    {
        if (config is null)
        {
            return TimeSpan.Zero;
        }

        var interval = config.ProbeIntervalMs > 0
            ? TimeSpan.FromMilliseconds(config.ProbeIntervalMs)
            : TimeSpan.Zero;

        var batchPause = config.ProbeBatchSize > 0
            && config.ProbeBatchPauseSeconds > 0
            && completedCount > 0
            && completedCount % config.ProbeBatchSize == 0
                ? TimeSpan.FromSeconds(config.ProbeBatchPauseSeconds)
                : TimeSpan.Zero;

        return batchPause > interval ? batchPause : interval;
    }

    // ── Internal ──

    private async Task RunAutoProbeWorkerAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var itemId in _autoProbeQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    if (_configProvider() is not { EnableAutoProbe: true })
                    {
                        continue;
                    }

                    await WaitForAutoProbeDebounceAsync(ct).ConfigureAwait(false);

                    if (_configProvider() is not { EnableAutoProbe: true })
                    {
                        continue;
                    }

                    await ExecuteSerializedProbeAsync(
                        () =>
                        {
                            if (_configProvider() is not { EnableAutoProbe: true })
                            {
                                return null;
                            }

                            var item = _libraryManager.GetItemById(itemId);
                            if (item is null || item.IsVirtualItem || !IsStrmItem(item) || HasStreamInfo(item))
                            {
                                return null;
                            }

                            return item;
                        },
                        item => _logger.LogInformation("FastSTRM: Auto-probing new item {Name}", item.Name),
                        ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "FastSTRM: Auto-probe failed for item {ItemId}", itemId);
                }
                finally
                {
                    _queuedAutoProbeIds.TryRemove(itemId, out _);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal host shutdown.
        }
    }

    private async Task RunProbeAsync(bool isIncremental, CancellationToken ct)
    {
        try
        {
            var items = GetStrmItems();
            if (isIncremental)
            {
                items = items.Where(i => !HasStreamInfo(i)).ToList();
            }

            var itemEntries = items.Select(i => (i.Id, Name: i.Name ?? i.Path ?? string.Empty)).ToList();
            lock (_lock)
            {
                TotalItems = itemEntries.Count;
            }

            foreach (var (itemId, fallbackName) in itemEntries)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                int index;
                int total;
                lock (_lock)
                {
                    CurrentItemName = fallbackName;
                    index = ProcessedItems + 1;
                    total = TotalItems;
                }

                try
                {
                    await ExecuteSerializedProbeAsync(
                        () =>
                        {
                            var item = _libraryManager.GetItemById(itemId);
                            if (item is null || item.IsVirtualItem || !IsStrmItem(item))
                            {
                                return null;
                            }

                            if (isIncremental && HasStreamInfo(item))
                            {
                                return null;
                            }

                            return item;
                        },
                        item =>
                        {
                            var name = item.Name ?? item.Path ?? fallbackName;
                            lock (_lock)
                            {
                                CurrentItemName = name;
                            }

                            _logger.LogInformation(
                                "FastSTRM: Probing [{Index}/{Total}] {Name}",
                                index,
                                total,
                                name);
                        },
                        ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "FastSTRM: Probe failed for {Name}, skipping", fallbackName);
                }

                lock (_lock)
                {
                    ProcessedItems++;
                }
            }
        }
        finally
        {
            lock (_lock)
            {
                State = "Idle";
                CurrentItemName = string.Empty;
                _cts?.Dispose();
                _cts = null;
            }
        }
    }

    private async Task ExecuteSerializedProbeAsync(
        Func<BaseItem?> resolveItem,
        Action<BaseItem> onStartProbe,
        CancellationToken ct)
    {
        await _probeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Skip cooldown wait if the item no longer needs probing.
            var item = resolveItem();
            if (item is null)
            {
                return;
            }

            var waited = false;

            var wait = _nextAllowedProbeUtc - DateTime.UtcNow;
            if (wait > TimeSpan.Zero)
            {
                _logger.LogDebug(
                    "FastSTRM: Waiting {DelayMs} ms before next probe for {Name}",
                    (int)Math.Ceiling(wait.TotalMilliseconds),
                    item.Name ?? item.Path ?? string.Empty);
                await Task.Delay(wait, ct).ConfigureAwait(false);
                waited = true;
            }

            if (await WaitForIdlePlaybackAsync(ct).ConfigureAwait(false))
            {
                waited = true;
            }

            if (waited)
            {
                // Re-resolve after waiting in case config, playback, or item state changed.
                item = resolveItem();
                if (item is null)
                {
                    return;
                }
            }

            onStartProbe(item);

            try
            {
                await ProbeItemAsync(item, ct).ConfigureAwait(false);
            }
            finally
            {
                // Apply cooldown even if the probe threw a non-cancellation error, since a request was sent.
                if (!ct.IsCancellationRequested)
                {
                    _completedProbeCount++;
                    var delay = CalculatePostProbeDelay(_configProvider(), _completedProbeCount);
                    if (delay > TimeSpan.Zero)
                    {
                        _nextAllowedProbeUtc = DateTime.UtcNow + delay;
                        if (delay >= TimeSpan.FromSeconds(1))
                        {
                            _logger.LogInformation(
                                "FastSTRM: Rate-limit cooldown {DelaySeconds:0.##}s after {Count} probe(s)",
                                delay.TotalSeconds,
                                _completedProbeCount);
                        }
                    }
                    else
                    {
                        _nextAllowedProbeUtc = DateTime.MinValue;
                    }
                }
            }
        }
        finally
        {
            if (!_disposed)
            {
                try
                {
                    _probeGate.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Host disposed during shutdown timeout.
                }
            }
        }
    }

    /// <summary>
    /// Probes a single item with timeout protection and guaranteed ffprobe process cleanup.
    /// Prefers invoking Jellyfin's built-in ProbeProvider directly to bypass remote metadata
    /// fetchers (TMDb/TVDb/OMDb), falling back to RefreshMetadata if unavailable.
    /// </summary>
    private async Task ProbeItemAsync(BaseItem item, CancellationToken ct)
    {
        using var probeCts = new CancellationTokenSource();
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var probeTask = RunProbeCoreAsync(item, probeCts.Token);

        var waitDelay = _probeTimeout > TimeSpan.Zero ? _probeTimeout : Timeout.InfiniteTimeSpan;
        var completed = await Task.WhenAny(probeTask, Task.Delay(waitDelay, waitCts.Token)).ConfigureAwait(false);

        if (completed == probeTask)
        {
            waitCts.Cancel();
            await probeTask.ConfigureAwait(false);
            return;
        }

        // Jellyfin 10.11 / 12.0-12.4 MediaEncoder.GetMediaInfoInternal runs CopyToAsync outside
        // try/catch and ProcessWrapper.Dispose() does not kill ffprobe. Kill the matching process
        // BEFORE cancelling probeCts so its HTTP socket closes immediately.
        var killed = _probeExecutor is null ? TryKillProbeProcesses(item) : 0;
        probeCts.Cancel();

        var itemName = item.Name ?? item.Path ?? string.Empty;
        try
        {
            await probeTask.WaitAsync(ProbeUnwindGracePeriod).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning(
                "FastSTRM: Probe task for {Name} did not unwind within {GraceSeconds:0.#}s after cancellation",
                itemName,
                ProbeUnwindGracePeriod.TotalSeconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "FastSTRM: Probe for {Name} exited after timeout kill", itemName);
        }
        catch (Exception)
        {
            // Expected cancellation or post-kill ffprobe failure.
        }

        if (ct.IsCancellationRequested)
        {
            _logger.LogInformation("FastSTRM: Cancelled probe for {Name} (killed {KilledCount} ffprobe process(es))", itemName, killed);
            throw new OperationCanceledException(ct);
        }

        _logger.LogWarning(
            "FastSTRM: Probe timed out for {Name} after {TimeoutSeconds:0.#}s (killed {KilledCount} ffprobe process(es)), skipping",
            itemName,
            _probeTimeout.TotalSeconds,
            killed);
    }

    private async Task RunProbeCoreAsync(BaseItem item, CancellationToken ct)
    {
        if (_probeExecutor is not null)
        {
            await _probeExecutor(item, ct).ConfigureAwait(false);
            return;
        }

        var directoryService = _fileSystem is not null
            ? new DirectoryService(_fileSystem)
            : _fallbackDirectoryService!;

        var refreshOptions = new MetadataRefreshOptions(directoryService)
        {
            EnableRemoteContentProbe = true,
            MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
            ImageRefreshMode = MetadataRefreshMode.ValidationOnly,
            ReplaceAllMetadata = false,
            ReplaceAllImages = false
        };

        if (await TryDirectProbeAsync(item, refreshOptions, directoryService, ct).ConfigureAwait(false))
        {
            return;
        }

        await item.RefreshMetadata(refreshOptions, ct).ConfigureAwait(false);
    }

    private int TryKillProbeProcesses(BaseItem item)
    {
        if (_mediaEncoder is null)
        {
            return 0;
        }

        var encoderType = _mediaEncoder.GetType();
        if (FindPrivateField(encoderType, "_runningProcesses")?.GetValue(_mediaEncoder) is not IList runningList)
        {
            return 0;
        }

        var lockObj = FindPrivateField(encoderType, "_runningProcessesLock")?.GetValue(_mediaEncoder);
        object?[] wrappers;
        if (lockObj is Lock typedLock)
        {
            using (typedLock.EnterScope())
            {
                wrappers = CopyList(runningList);
            }
        }
        else if (lockObj is not null)
        {
            lock (lockObj)
            {
                wrappers = CopyList(runningList);
            }
        }
        else
        {
            wrappers = CopyList(runningList);
        }

        var targetPath = !string.IsNullOrEmpty(item.ShortcutPath) ? item.ShortcutPath : item.Path;
        if (string.IsNullOrEmpty(targetPath))
        {
            return 0;
        }

        var probePath = _mediaEncoder.ProbePath;
        var killed = 0;

        foreach (var wrapper in wrappers)
        {
            if (wrapper is null)
            {
                continue;
            }

            try
            {
                if (wrapper.GetType().GetProperty("Process", BindingFlags.Instance | BindingFlags.Public)?.GetValue(wrapper)
                    is not Process process || process.HasExited)
                {
                    continue;
                }

                var fileName = process.StartInfo.FileName ?? string.Empty;
                var isFfprobe = string.Equals(fileName, probePath, StringComparison.OrdinalIgnoreCase)
                    || fileName.Contains("ffprobe", StringComparison.OrdinalIgnoreCase);

                if (isFfprobe && (process.StartInfo.Arguments?.Contains(targetPath, StringComparison.Ordinal) ?? false))
                {
                    process.Kill(entireProcessTree: true);
                    killed++;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or Win32Exception)
            {
                // Process already exited or handle was closed.
            }
        }

        return killed;

        static object?[] CopyList(IList source)
        {
            var copy = new object?[source.Count];
            source.CopyTo(copy, 0);
            return copy;
        }

        static FieldInfo? FindPrivateField(Type? type, string name)
        {
            for (var current = type; current is not null; current = current.BaseType)
            {
                if (current.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly) is { } field)
                {
                    return field;
                }
            }

            return null;
        }
    }

    private async Task<bool> TryDirectProbeAsync(
        BaseItem item,
        MetadataRefreshOptions options,
        IDirectoryService directoryService,
        CancellationToken ct)
    {
        if (item is not Video video)
        {
            return false;
        }

        var provider = ResolveProbeProvider(video);
        if (provider is null)
        {
            return false;
        }

        var updateType = await provider.FetchAsync(video, options, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (updateType > ItemUpdateType.None)
        {
            if (video.IsFileProtocol && !string.IsNullOrEmpty(video.Path))
            {
                var file = directoryService.GetFile(video.Path);
                if (file is not null)
                {
                    video.DateModified = file.LastWriteTimeUtc;
                }
            }

            await video.UpdateToRepositoryAsync(updateType, ct).ConfigureAwait(false);
        }

        return true;
    }

    private ICustomMetadataProvider<Video>? ResolveProbeProvider(Video video)
    {
        if (!_probeProviderResolved)
        {
            if (_providerManager is not null)
            {
                var libraryOptions = _libraryManager.GetLibraryOptions(video);
                _probeProvider = _providerManager
                    .GetMetadataProviders<Video>(video, libraryOptions)
                    .OfType<ICustomMetadataProvider<Video>>()
                    .FirstOrDefault(p => string.Equals(p.GetType().Name, "ProbeProvider", StringComparison.Ordinal));
            }

            _probeProviderResolved = true;
            if (_probeProvider is not null)
            {
                _logger.LogInformation("FastSTRM: Resolved direct probe provider {Provider}", _probeProvider.GetType().FullName);
            }
            else
            {
                _logger.LogWarning("FastSTRM: ProbeProvider not found, falling back to RefreshMetadata");
            }
        }

        return _probeProvider;
    }

    private async Task WaitForAutoProbeDebounceAsync(CancellationToken ct)
    {
        if (_autoProbeDebounceDelay <= TimeSpan.Zero)
        {
            return;
        }

        while (true)
        {
            var lastAddedTicks = Interlocked.Read(ref _lastItemAddedUtcTicks);
            if (lastAddedTicks <= 0)
            {
                return;
            }

            var remaining = new DateTime(lastAddedTicks, DateTimeKind.Utc) + _autoProbeDebounceDelay - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                return;
            }

            await Task.Delay(remaining, ct).ConfigureAwait(false);
        }
    }

    private bool HasActivePlayback()
        => _sessionManager?.Sessions.Any(s => s.NowPlayingItem is not null && s.PlayState?.IsPaused != true) == true;

    private async Task<bool> WaitForIdlePlaybackAsync(CancellationToken ct)
    {
        if (!HasActivePlayback())
        {
            return false;
        }

        _logger.LogInformation("FastSTRM: Active playback detected, pausing background probe until playback stops");
        while (HasActivePlayback())
        {
            await Task.Delay(_playbackWaitInterval, ct).ConfigureAwait(false);
        }

        _logger.LogInformation("FastSTRM: Playback ended, resuming background probe");
        return true;
    }

    private List<BaseItem> GetStrmItems()
    {
        return _libraryManager
            .GetItemList(new InternalItemsQuery
            {
                MediaTypes = new[] { MediaType.Video },
                Recursive = true
            })
            .Where(i => !i.IsVirtualItem && IsStrmItem(i))
            .ToList();
    }

    private static bool IsStrmItem(BaseItem item)
        => item.Path is not null
           && item.Path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase);

    private static bool HasStreamInfo(BaseItem item)
    {
        if (!item.RunTimeTicks.HasValue || item.RunTimeTicks.Value <= 0)
        {
            return false;
        }

        if (item.IsShortcut && string.IsNullOrEmpty(item.ShortcutPath))
        {
            return false;
        }

        if (item.Width > 0)
        {
            return true;
        }

        return BaseItem.MediaSourceManager is null
            || item.GetMediaStreams().Any(s => s.Type == MediaStreamType.Video);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _libraryManager.ItemAdded -= OnItemAdded;

        lock (_lock)
        {
            _autoProbeQueue.Writer.TryComplete();
            try
            {
                _cts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            _cts?.Dispose();
            _cts = null;

            try
            {
                _shutdownCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            _shutdownCts?.Dispose();
            _shutdownCts = null;
        }

        _probeGate.Dispose();
    }
}
