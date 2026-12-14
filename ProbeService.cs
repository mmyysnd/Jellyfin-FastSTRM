using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using FastSTRM.Configuration;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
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
    private static readonly PropertyInfo? IncludeOwnedItemsProperty = typeof(InternalItemsQuery).GetProperty("IncludeOwnedItems");
    private static readonly PropertyInfo PrimaryVersionIdProperty = typeof(Video).GetProperty(nameof(Video.PrimaryVersionId))!;

    private readonly ILibraryManager _libraryManager;
    private readonly IFileSystem? _fileSystem;
    private readonly IDirectoryService? _fallbackDirectoryService;
    private readonly IProviderManager? _providerManager;
    private readonly ISessionManager? _sessionManager;
    private readonly StrmTargetChangeProvider? _targetChangeProvider;
    private readonly ILogger<ProbeService> _logger;
    private readonly Func<PluginConfiguration?> _configProvider;
    private readonly Func<BaseItem, CancellationToken, Task>? _probeExecutor;
    private readonly TimeSpan _probeTimeout;
    private readonly TimeSpan _autoProbeDebounceDelay;
    private readonly TimeSpan _playbackWaitInterval;

    private readonly object _lock = new();
    private readonly object _probeProviderLock = new();
    private readonly SemaphoreSlim _probeGate = new(1, 1);
    private readonly Channel<(Guid ItemId, HashSet<Guid>? DiscoveredIds)> _autoProbeQueue =
        Channel.CreateUnbounded<(Guid, HashSet<Guid>?)>(new UnboundedChannelOptions { SingleReader = true });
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
        StrmTargetChangeProvider targetChangeProvider,
        ILogger<ProbeService> logger)
        : this(libraryManager, null, logger, () => Plugin.Instance?.Configuration, null, fileSystem, providerManager, sessionManager, targetChangeProvider)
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
        StrmTargetChangeProvider? targetChangeProvider = null,
        TimeSpan? probeTimeout = null,
        TimeSpan? autoProbeDebounceDelay = null,
        TimeSpan? playbackWaitInterval = null)
    {
        _libraryManager = libraryManager;
        _fallbackDirectoryService = directoryService;
        _fileSystem = fileSystem;
        _providerManager = providerManager;
        _sessionManager = sessionManager;
        _targetChangeProvider = targetChangeProvider;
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

        Task? probeTask;
        Task? autoProbeTask;
        lock (_lock)
        {
            _autoProbeQueue.Writer.TryComplete();
            _shutdownCts?.Cancel();
            probeTask = _probeTask;
            autoProbeTask = _autoProbeTask;
        }

        StopProbe();
        try
        {
            await Task.WhenAll(probeTask ?? Task.CompletedTask, autoProbeTask ?? Task.CompletedTask)
                .WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Host shutdown timed out or was cancelled.
        }
    }

    // ── Auto-probe on item added ──

    internal void OnItemAdded(object? sender, ItemChangeEventArgs e)
    {
        if (!IsAutoProbeEnabled() || !IsAutoProbeCandidate(e.Item))
        {
            return;
        }

        TryEnqueueAutoProbe(e.Item!.Id);
    }

    // ── Public API ──

    /// <summary>
    /// Returns a summary of probeable .strm items in the library using in-memory fields
    /// to avoid N+1 database queries and full-library disk I/O on large libraries.
    /// Excludes .strm items targeting .iso disc images that ffprobe cannot probe.
    /// </summary>
    public (int Total, int Probed, int Unprobed) GetSummary()
    {
        var items = GetStrmItems();
        int total = 0;
        int probed = 0;
        foreach (var item in items)
        {
            if (MediaSourceInterceptor.IsIsoTarget(item.ShortcutPath))
            {
                continue;
            }

            total++;
            if (HasFastStreamInfo(item))
            {
                probed++;
            }
        }

        return (total, probed, total - probed);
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
            if (State != "Idle" || _disposed || _shutdownCts is not { IsCancellationRequested: false })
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
            await foreach (var (itemId, discoveredIds) in _autoProbeQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    if (!IsAutoProbeEnabled())
                    {
                        continue;
                    }

                    await WaitForAutoProbeDebounceAsync(ct).ConfigureAwait(false);

                    if (!IsAutoProbeEnabled())
                    {
                        continue;
                    }

                    EnqueueSiblingStrmVersions(itemId, discoveredIds);

                    await ExecuteSerializedProbeAsync(
                        () =>
                        {
                            if (!IsAutoProbeEnabled())
                            {
                                return null;
                            }

                            var item = _libraryManager.GetItemById(itemId);
                            return IsAutoProbeCandidate(item) ? item : null;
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
            items = items.Where(i => isIncremental ? !HasStreamInfo(i) : !IsUnchangedIsoStrm(i)).ToList();

            var itemEntries = items.Select(i => (i.Id, Name: GetItemName(i))).ToList();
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
                            if (item is null || item.IsVirtualItem || !MediaSourceInterceptor.IsStrmItem(item))
                            {
                                return null;
                            }

                            if (isIncremental ? HasStreamInfo(item) : IsUnchangedIsoStrm(item))
                            {
                                return null;
                            }

                            return item;
                        },
                        item =>
                        {
                            var name = GetItemName(item, fallbackName);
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
        catch (Exception ex)
        {
            _logger.LogError(ex, "FastSTRM: Probe task failed unexpectedly");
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

            var wait = _nextAllowedProbeUtc - DateTime.UtcNow;
            if (wait > TimeSpan.Zero)
            {
                _logger.LogDebug(
                    "FastSTRM: Waiting {DelayMs} ms before next probe for {Name}",
                    (int)Math.Ceiling(wait.TotalMilliseconds),
                    GetItemName(item));
                await Task.Delay(wait, ct).ConfigureAwait(false);
            }

            if (await WaitForIdlePlaybackAsync(ct).ConfigureAwait(false) || wait > TimeSpan.Zero)
            {
                // Re-resolve after waiting in case config, playback, or item state changed.
                item = resolveItem();
                if (item is null)
                {
                    return;
                }
            }

            onStartProbe(item);

            var skippedRemoteProbe = false;
            try
            {
                skippedRemoteProbe = !await ProbeItemAsync(item, ct).ConfigureAwait(false);
            }
            finally
            {
                // Apply cooldown even if a remote probe threw a non-cancellation error, since a request was sent.
                if (!skippedRemoteProbe && !ct.IsCancellationRequested)
                {
                    _completedProbeCount++;
                    var delay = CalculatePostProbeDelay(_configProvider(), _completedProbeCount);
                    _nextAllowedProbeUtc = delay > TimeSpan.Zero ? DateTime.UtcNow + delay : DateTime.MinValue;
                    if (delay >= TimeSpan.FromSeconds(1))
                    {
                        _logger.LogInformation(
                            "FastSTRM: Rate-limit cooldown {DelaySeconds:0.##}s after {Count} probe(s)",
                            delay.TotalSeconds,
                            _completedProbeCount);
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
    /// Probes a single item with timeout protection and cleanup of its ffprobe process.
    /// Prefers invoking Jellyfin's built-in ProbeProvider directly to bypass remote metadata
    /// fetchers (TMDb/TVDb/OMDb), falling back to RefreshMetadata if unavailable.
    /// Returns true if a remote probe was attempted, or false if handled locally (e.g. ISO .strm sync).
    /// </summary>
    private Task<bool> ProbeItemAsync(BaseItem item, CancellationToken ct)
        => ProbeItemAsync(item, _probeTimeout, ct);

    internal Task<bool> ProbeItemAsync(BaseItem item, TimeSpan timeout, CancellationToken ct)
        => RunWithTimeoutAsync(
            probeCt => RunProbeCoreAsync(item, probeCt),
            GetItemName(item),
            timeout,
            _logger,
            ct);

    internal static async Task<bool> RunWithTimeoutAsync(
        Func<CancellationToken, Task<bool>> probeAction,
        string itemName,
        TimeSpan timeout,
        ILogger logger,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var probeCts = new CancellationTokenSource();
        var disposeProbeCts = true;
        try
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            // Flows through the native provider so ProbeMediaEncoder kills only this probe's ffprobe on timeout/cancel.
            var previousToken = ProbeMediaEncoder.BackgroundProbeToken.Value;
            ProbeMediaEncoder.BackgroundProbeToken.Value = probeCts.Token;
            Task<bool> probeTask;
            try
            {
                probeTask = probeAction(probeCts.Token);
            }
            finally
            {
                ProbeMediaEncoder.BackgroundProbeToken.Value = previousToken;
            }

            var waitDelay = timeout > TimeSpan.Zero ? timeout : Timeout.InfiniteTimeSpan;
            var completed = await Task.WhenAny(probeTask, Task.Delay(waitDelay, waitCts.Token)).ConfigureAwait(false);

            if (completed == probeTask)
            {
                waitCts.Cancel();
                return await probeTask.ConfigureAwait(false);
            }

            probeCts.Cancel();

            try
            {
                await probeTask.WaitAsync(ProbeUnwindGracePeriod).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                disposeProbeCts = false;
                _ = probeTask.ContinueWith(
                    static (t, state) =>
                    {
                        _ = t.Exception;
                        ((CancellationTokenSource)state!).Dispose();
                    },
                    probeCts,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                logger.LogWarning(
                    "FastSTRM: Probe task for {Name} did not unwind within {GraceSeconds:0.#}s after cancellation",
                    itemName,
                    ProbeUnwindGracePeriod.TotalSeconds);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
            {
                logger.LogDebug(ex, "FastSTRM: Probe for {Name} exited after cancellation", itemName);
            }
            catch (Exception)
            {
                // Expected cancellation or post-kill ffprobe failure.
            }

            if (ct.IsCancellationRequested)
            {
                logger.LogInformation("FastSTRM: Cancelled probe for {Name}", itemName);
                throw new OperationCanceledException(ct);
            }

            logger.LogWarning(
                "FastSTRM: Probe timed out for {Name} after {TimeoutSeconds:0.#}s, skipping",
                itemName,
                timeout.TotalSeconds);
            return true;
        }
        finally
        {
            if (disposeProbeCts)
            {
                probeCts.Dispose();
            }
        }
    }

    private async Task<bool> RunProbeCoreAsync(BaseItem item, CancellationToken ct)
    {
        if (_probeExecutor is not null)
        {
            await _probeExecutor(item, ct).ConfigureAwait(false);
            return true;
        }

        var directoryService = _fileSystem is not null
            ? new DirectoryService(_fileSystem)
            : _fallbackDirectoryService!;

        if (await MediaSourceInterceptor.TrySyncIsoStrmAsync(item, directoryService, _targetChangeProvider, _logger, ct)
            .ConfigureAwait(false))
        {
            return false;
        }

        var refreshOptions = MediaSourceInterceptor.CreateProbeRefreshOptions(directoryService);

        if (await TryDirectProbeAsync(item, refreshOptions, directoryService, ct).ConfigureAwait(false))
        {
            return true;
        }

        await item.RefreshMetadata(refreshOptions, ct).ConfigureAwait(false);
        return true;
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

        if (_targetChangeProvider?.Invalidate(video, ct) > ItemUpdateType.None)
        {
            await video.UpdateToRepositoryAsync(ItemUpdateType.MetadataImport, ct).ConfigureAwait(false);
        }

        var updateType = await provider.FetchAsync(video, options, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        // Guard against the .strm target changing mid-probe so stale stream info never overwrites the new target.
        if (StrmTargetChangeProvider.HasChanged(video))
        {
            _logger.LogInformation(
                "FastSTRM: .strm target changed during probe for {Name}, discarding stale probe result",
                video.Name);

            if (_targetChangeProvider?.Invalidate(video, ct) > ItemUpdateType.None)
            {
                await video.UpdateToRepositoryAsync(ItemUpdateType.MetadataImport, ct).ConfigureAwait(false);
            }

            return true;
        }

        if (updateType > ItemUpdateType.None)
        {
            MediaSourceInterceptor.UpdateDateModified(video, directoryService);
            await video.UpdateToRepositoryAsync(updateType, ct).ConfigureAwait(false);
        }

        return true;
    }

    private ICustomMetadataProvider<Video>? ResolveProbeProvider(Video video)
    {
        if (Volatile.Read(ref _probeProviderResolved))
        {
            return _probeProvider;
        }

        lock (_probeProviderLock)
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

                Volatile.Write(ref _probeProviderResolved, true);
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
        var query = new InternalItemsQuery
        {
            MediaTypes = new[] { MediaType.Video },
            Recursive = true
        };

        // In Jellyfin 12.4, IncludeAlternateVersions still hides local versions with an OwnerId.
        IncludeOwnedItemsProperty?.SetValue(query, true);

        return _libraryManager.GetItemList(query)
            .Where(i => !i.IsVirtualItem && MediaSourceInterceptor.IsStrmItem(i))
            .Where(i => IncludeOwnedItemsProperty is null || i.OwnerId == Guid.Empty || i.ExtraType.HasValue
                || (i is Video && PrimaryVersionIdProperty.GetValue(i) is Guid primaryId && primaryId != Guid.Empty))
            .DistinctBy(i => i.Id)
            .ToList();
    }

    private void EnqueueSiblingStrmVersions(Guid itemId, HashSet<Guid>? discoveredIds)
    {
        if (BaseItem.MediaSourceManager is null)
        {
            return;
        }

        var item = _libraryManager.GetItemById(itemId);
        if (item is not Video)
        {
            return;
        }

        var sources = BaseItem.MediaSourceManager.GetStaticMediaSources(item, false);
        if (sources is null || sources.Count <= 1)
        {
            return;
        }

        // Native alternate lists can span several items. Share the discovered IDs across this ItemAdded event.
        discoveredIds ??= new HashSet<Guid> { itemId };
        foreach (var source in sources)
        {
            if (source.Type == MediaSourceType.Placeholder
                || !Guid.TryParse(source.Id, out var altId)
                || discoveredIds.Contains(altId))
            {
                continue;
            }

            var alt = _libraryManager.GetItemById(altId);
            if (IsAutoProbeCandidate(alt))
            {
                discoveredIds.Add(altId);
                TryEnqueueAutoProbe(altId, discoveredIds);
            }
        }
    }

    private bool IsAutoProbeEnabled() => _configProvider() is { EnableAutoProbe: true };

    private static bool IsAutoProbeCandidate(BaseItem? item)
        => item is not null
           && item.Id != Guid.Empty
           && item.MediaType == MediaType.Video
           && !item.IsVirtualItem
           && MediaSourceInterceptor.IsStrmItem(item)
           && !HasStreamInfo(item);

    private void TryEnqueueAutoProbe(Guid itemId, HashSet<Guid>? discoveredIds = null)
    {
        if (!_queuedAutoProbeIds.TryAdd(itemId, 0))
        {
            return;
        }

        if (discoveredIds is null)
        {
            Interlocked.Exchange(ref _lastItemAddedUtcTicks, DateTime.UtcNow.Ticks);
        }

        if (!_autoProbeQueue.Writer.TryWrite((itemId, discoveredIds)))
        {
            _queuedAutoProbeIds.TryRemove(itemId, out _);
        }
    }

    private static string GetItemName(BaseItem item, string fallback = "")
        => item.Name ?? item.Path ?? fallback;

    private static bool IsUnchangedIsoStrm(BaseItem item)
        => MediaSourceInterceptor.IsIsoTarget(item.ShortcutPath)
           && !MediaSourceInterceptor.HasChangedStrmTarget(item, skipIfUnmodified: true);

    private static bool HasFastStreamInfo(BaseItem item)
        => item.RunTimeTicks is > 0
           && (!item.IsShortcut || !string.IsNullOrEmpty(item.ShortcutPath))
           && item.Width > 0;

    private static bool HasStreamInfo(BaseItem item)
        => IsUnchangedIsoStrm(item)
           || (BaseItem.MediaSourceManager is { } mediaSourceManager
               && MediaSourceInterceptor.HasUsableStreamInfo(item, mediaSourceManager)
               && !MediaSourceInterceptor.HasChangedStrmTarget(item, skipIfUnmodified: true));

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
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;

            _shutdownCts?.Cancel();
            _shutdownCts?.Dispose();
            _shutdownCts = null;
        }

        _probeGate.Dispose();
    }
}
