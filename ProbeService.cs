using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using FastSTRM.Configuration;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FastSTRM;

/// <summary>
/// Background service that provides library-wide .strm pre-probing
/// and serialized automatic probing of newly added items.
/// </summary>
public sealed class ProbeService : IHostedService, IDisposable
{
    private readonly ILibraryManager _libraryManager;
    private readonly IDirectoryService _directoryService;
    private readonly ILogger<ProbeService> _logger;
    private readonly Func<PluginConfiguration?> _configProvider;
    private readonly Func<BaseItem, CancellationToken, Task>? _probeExecutor;

    private readonly object _lock = new();
    private readonly SemaphoreSlim _probeGate = new(1, 1);
    private readonly Channel<BaseItem> _autoProbeQueue = Channel.CreateUnbounded<BaseItem>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<Guid, byte> _queuedAutoProbeIds = new();

    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _shutdownCts;
    private Task? _probeTask;
    private Task? _autoProbeTask;
    private DateTime _nextAllowedProbeUtc = DateTime.MinValue;
    private int _completedProbeCount;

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
        IDirectoryService directoryService,
        ILogger<ProbeService> logger)
        : this(libraryManager, directoryService, logger, () => Plugin.Instance?.Configuration, null)
    {
    }

    internal ProbeService(
        ILibraryManager libraryManager,
        IDirectoryService directoryService,
        ILogger<ProbeService> logger,
        Func<PluginConfiguration?> configProvider,
        Func<BaseItem, CancellationToken, Task>? probeExecutor = null)
    {
        _libraryManager = libraryManager;
        _directoryService = directoryService;
        _logger = logger;
        _configProvider = configProvider;
        _probeExecutor = probeExecutor;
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
        if (item is null || !IsStrmItem(item) || HasStreamInfo(item))
        {
            return;
        }

        if (item.Id != Guid.Empty && !_queuedAutoProbeIds.TryAdd(item.Id, 0))
        {
            return;
        }

        if (!_autoProbeQueue.Writer.TryWrite(item))
        {
            if (item.Id != Guid.Empty)
            {
                _queuedAutoProbeIds.TryRemove(item.Id, out _);
            }
        }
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

            var items = GetStrmItems();
            if (string.Equals(mode, "Incremental", StringComparison.OrdinalIgnoreCase))
            {
                items = items.Where(i => !HasStreamInfo(i)).ToList();
            }

            TotalItems = items.Count;
            ProcessedItems = 0;
            CurrentItemName = string.Empty;
            State = "Running";

            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _probeTask = Task.Run(() => RunProbeAsync(items, ct), CancellationToken.None);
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
            await foreach (var item in _autoProbeQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    if (_configProvider() is not { EnableAutoProbe: true } || HasStreamInfo(item))
                    {
                        continue;
                    }

                    await ExecuteSerializedProbeAsync(
                        item,
                        () =>
                        {
                            if (_configProvider() is not { EnableAutoProbe: true } || HasStreamInfo(item))
                            {
                                return false;
                            }

                            _logger.LogInformation("FastSTRM: Auto-probing new item {Name}", item.Name);
                            return true;
                        },
                        ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "FastSTRM: Auto-probe failed for {Name}", item.Name);
                }
                finally
                {
                    if (item.Id != Guid.Empty)
                    {
                        _queuedAutoProbeIds.TryRemove(item.Id, out _);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal host shutdown.
        }
    }

    private async Task RunProbeAsync(List<BaseItem> items, CancellationToken ct)
    {
        try
        {
            foreach (var item in items)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                var itemName = item.Name ?? item.Path ?? string.Empty;
                int index;
                int total;
                lock (_lock)
                {
                    CurrentItemName = itemName;
                    index = ProcessedItems + 1;
                    total = TotalItems;
                }

                try
                {
                    await ExecuteSerializedProbeAsync(
                        item,
                        () =>
                        {
                            _logger.LogInformation(
                                "FastSTRM: Probing [{Index}/{Total}] {Name}",
                                index,
                                total,
                                itemName);
                            return true;
                        },
                        ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "FastSTRM: Probe failed for {Name}, skipping", itemName);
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
        BaseItem item,
        Func<bool> beforeProbe,
        CancellationToken ct)
    {
        await _probeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var wait = _nextAllowedProbeUtc - DateTime.UtcNow;
            if (wait > TimeSpan.Zero)
            {
                _logger.LogDebug(
                    "FastSTRM: Waiting {DelayMs} ms before next probe for {Name}",
                    (int)Math.Ceiling(wait.TotalMilliseconds),
                    item.Name ?? item.Path ?? string.Empty);
                await Task.Delay(wait, ct).ConfigureAwait(false);
            }

            if (!beforeProbe())
            {
                return;
            }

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
            _probeGate.Release();
        }
    }

    /// <summary>
    /// Triggers the official Jellyfin metadata refresh with remote content probing
    /// for a single item. This writes real probe data into the database.
    /// </summary>
    private async Task ProbeItemAsync(BaseItem item, CancellationToken ct)
    {
        if (_probeExecutor is not null)
        {
            await _probeExecutor(item, ct).ConfigureAwait(false);
            return;
        }

        await item.RefreshMetadata(
            new MetadataRefreshOptions(_directoryService)
            {
                EnableRemoteContentProbe = true,
                MetadataRefreshMode = MetadataRefreshMode.FullRefresh
            },
            ct).ConfigureAwait(false);
    }

    private List<BaseItem> GetStrmItems()
    {
        return _libraryManager
            .GetItemList(new InternalItemsQuery
            {
                MediaTypes = new[] { MediaType.Video },
                Recursive = true
            })
            .Where(IsStrmItem)
            .ToList();
    }

    private static bool IsStrmItem(BaseItem item)
        => item.Path is not null
           && item.Path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase);

    private static bool HasStreamInfo(BaseItem item)
        => item.RunTimeTicks.HasValue && item.RunTimeTicks.Value > 0;

    public void Dispose()
    {
        lock (_lock)
        {
            _cts?.Dispose();
            _cts = null;
            _shutdownCts?.Dispose();
            _shutdownCts = null;
        }

        _probeGate.Dispose();
    }
}
