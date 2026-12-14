#nullable disable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace FastSTRM;

/// <summary>
/// Decorator that wraps the original <see cref="IMediaSourceManager"/>.
/// Only <see cref="GetPlaybackMediaSources"/> contains interception logic;
/// all other members delegate 100% to the inner instance.
/// </summary>
public sealed class MediaSourceInterceptor : IMediaSourceManager, IDisposable
{
    internal static readonly TimeSpan DefaultAlternateRefreshTimeout = TimeSpan.FromSeconds(15);

    private readonly IMediaSourceManager _inner;
    private readonly ILogger<MediaSourceInterceptor> _logger;
    private readonly bool _ownsInner;
    private readonly ILibraryManager _libraryManager;
    private readonly IFileSystem _fileSystem;
    private readonly StrmTargetChangeProvider _targetChangeProvider;
    private readonly Func<BaseItem, TimeSpan, CancellationToken, Task> _alternateProbeExecutor;
    private readonly TimeSpan _alternateRefreshTimeout;
    private bool _disposed;

    public MediaSourceInterceptor(
        IMediaSourceManager inner,
        ILogger<MediaSourceInterceptor> logger,
        bool ownsInner = true,
        ILibraryManager libraryManager = null,
        IFileSystem fileSystem = null,
        Func<BaseItem, TimeSpan, CancellationToken, Task> alternateProbeExecutor = null,
        TimeSpan? alternateRefreshTimeout = null,
        StrmTargetChangeProvider targetChangeProvider = null)
    {
        _inner = inner;
        _logger = logger;
        _ownsInner = ownsInner;
        _libraryManager = libraryManager;
        _fileSystem = fileSystem;
        _targetChangeProvider = targetChangeProvider;
        _alternateProbeExecutor = alternateProbeExecutor;
        _alternateRefreshTimeout = alternateRefreshTimeout ?? DefaultAlternateRefreshTimeout;
        _logger.LogInformation(
            "FastSTRM: MediaSourceInterceptor initialized (wrapping {InnerType}).",
            inner.GetType().Name);
    }

    /// <summary>
    /// When probing is allowed, refreshes changed alternate .strm versions and skips
    /// the native probe for a primary .strm with usable streams and no detected target change.
    /// </summary>
    public async Task<IReadOnlyList<MediaSourceInfo>> GetPlaybackMediaSources(
        BaseItem item,
        User user,
        bool allowMediaProbe,
        bool enablePathSubstitution,
        CancellationToken cancellationToken)
    {
        if (allowMediaProbe && item is Video video)
        {
            await RefreshChangedAlternateStrmVersionsAsync(video, user, enablePathSubstitution, cancellationToken)
                .ConfigureAwait(false);
        }

        if (allowMediaProbe && item is not null && IsStrmItem(item))
        {
            if (await CanSkipProbeAsync(item, cancellationToken).ConfigureAwait(false))
            {
                allowMediaProbe = false;
            }
            else
            {
                _logger.LogInformation("FastSTRM: Allowing ffprobe for {Name}", item.Name);
            }
        }

        return await _inner.GetPlaybackMediaSources(
            item, user, allowMediaProbe, enablePathSubstitution, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task RefreshChangedAlternateStrmVersionsAsync(
        Video primaryItem,
        User user,
        bool enablePathSubstitution,
        CancellationToken cancellationToken)
    {
        if (_libraryManager is null || (_alternateProbeExecutor is null && _fileSystem is null))
        {
            return;
        }

        var sources = _inner.GetStaticMediaSources(primaryItem, enablePathSubstitution, user);
        if (sources is null || sources.Count <= 1)
        {
            return;
        }

        List<BaseItem> changedAlternates = null;
        HashSet<Guid> seenIds = null;

        foreach (var source in sources)
        {
            if (source.Type == MediaSourceType.Placeholder
                || !Guid.TryParse(source.Id, out var altId)
                || altId == primaryItem.Id)
            {
                continue;
            }

            seenIds ??= new HashSet<Guid>();
            if (!seenIds.Add(altId))
            {
                continue;
            }

            var alt = _libraryManager.GetItemById(altId);
            if (alt is null || alt.IsVirtualItem || !HasChangedStrmTarget(alt, skipIfUnmodified: true))
            {
                continue;
            }

            changedAlternates ??= new List<BaseItem>();
            changedAlternates.Add(alt);
        }

        if (changedAlternates is null)
        {
            return;
        }

        if (changedAlternates.Count == 1)
        {
            await RefreshAlternateStrmVersionAsync(changedAlternates[0], cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        await Task.WhenAll(changedAlternates.Select(alt => RefreshAlternateStrmVersionAsync(alt, cancellationToken)))
            .ConfigureAwait(false);
    }

    private async Task RefreshAlternateStrmVersionAsync(BaseItem alt, CancellationToken cancellationToken)
    {
        var itemName = alt.Name ?? alt.Path ?? alt.Id.ToString("N");
        _logger.LogInformation(
            "FastSTRM: Detected .strm content change for alternate version {Name}, refreshing before playback",
            itemName);

        try
        {
            if (_alternateProbeExecutor is not null)
            {
                await _alternateProbeExecutor(alt, _alternateRefreshTimeout, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            await ProbeService.RunWithTimeoutAsync(
                async probeCt =>
                {
                    var directoryService = new DirectoryService(_fileSystem);
                    if (await TrySyncIsoStrmAsync(alt, directoryService, _targetChangeProvider, _logger, probeCt)
                        .ConfigureAwait(false))
                    {
                        return false;
                    }

                    await alt.RefreshMetadata(CreateProbeRefreshOptions(directoryService), probeCt)
                        .ConfigureAwait(false);
                    return true;
                },
                itemName,
                _alternateRefreshTimeout,
                _logger,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "FastSTRM: Failed to refresh alternate version {Name}, continuing playback",
                itemName);
        }
    }

    private async Task<bool> CanSkipProbeAsync(BaseItem item, CancellationToken cancellationToken)
    {
        string diskTarget = null;
        var hasDiskTarget = item.IsShortcut && TryReadStrmTarget(item.Path, out diskTarget);
        var effectiveTarget = hasDiskTarget ? diskTarget : item.ShortcutPath;

        if (IsIsoTarget(effectiveTarget))
        {
            if (hasDiskTarget && !string.Equals(diskTarget, item.ShortcutPath, StringComparison.Ordinal))
            {
                try
                {
                    var directoryService = _fileSystem is not null ? new DirectoryService(_fileSystem) : null;
                    await SyncIsoStrmTargetAsync(item, diskTarget, directoryService, _targetChangeProvider, _logger, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    item.ShortcutPath = diskTarget;
                    _logger.LogWarning(
                        ex,
                        "FastSTRM: Failed to persist ISO .strm target for {Name}, continuing playback without ffprobe",
                        item.Name ?? item.Path ?? item.Id.ToString("N"));
                }
            }
            else
            {
                _logger.LogInformation("FastSTRM: Skipping ffprobe for ISO .strm {Name}", item.Name);
            }

            return true;
        }

        if (!HasUsableStreamInfo(item, _inner))
        {
            return false;
        }

        if (hasDiskTarget && !string.Equals(diskTarget, item.ShortcutPath, StringComparison.Ordinal))
        {
            _logger.LogInformation(
                "FastSTRM: Detected .strm content change for {Name}, allowing ffprobe to refresh",
                item.Name);
            return false;
        }

        _logger.LogInformation(
            "FastSTRM: Skipping ffprobe for {Name} (RunTimeTicks={Ticks})",
            item.Name,
            item.RunTimeTicks);
        return true;
    }

    internal static bool HasUsableStreamInfo(BaseItem item, IMediaSourceManager mediaSourceManager)
    {
        if (item.RunTimeTicks is not > 0 || (item.IsShortcut && string.IsNullOrEmpty(item.ShortcutPath)))
        {
            return false;
        }

        var expectedStreamType = item.MediaType == MediaType.Audio
            ? MediaStreamType.Audio
            : MediaStreamType.Video;

        return mediaSourceManager.GetMediaStreams(item.Id)?.Any(s => s.Type == expectedStreamType) == true;
    }

    internal static MetadataRefreshOptions CreateProbeRefreshOptions(IDirectoryService directoryService)
        => new(directoryService)
        {
            EnableRemoteContentProbe = true,
            MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
            ImageRefreshMode = MetadataRefreshMode.ValidationOnly,
            ReplaceAllMetadata = false,
            ReplaceAllImages = false
        };

    internal static bool IsStrmItem(BaseItem item)
        => item.Path?.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) == true;

    internal static bool IsIsoTarget(string target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return false;
        }

        var trimmed = target.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return EndsWithIso(trimmed);
        }

        if (EndsWithIso(Uri.UnescapeDataString(uri.AbsolutePath)))
        {
            return true;
        }

        if (string.IsNullOrEmpty(uri.Query))
        {
            return false;
        }

        foreach (var segment in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = segment.IndexOf('=');
            var value = eq >= 0 ? segment[(eq + 1)..] : segment;
            if (value.Length > 0 && EndsWithIso(Uri.UnescapeDataString(value.Replace('+', ' '))))
            {
                return true;
            }
        }

        return false;

        static bool EndsWithIso(string value)
        {
            var queryOrFragment = value.IndexOfAny(['?', '#']);
            var path = (queryOrFragment >= 0 ? value.AsSpan(0, queryOrFragment) : value.AsSpan()).TrimEnd();
            return path.EndsWith(".iso", StringComparison.OrdinalIgnoreCase);
        }
    }

    internal static async Task<bool> TrySyncIsoStrmAsync(
        BaseItem item,
        IDirectoryService directoryService,
        StrmTargetChangeProvider targetChangeProvider,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (!item.IsShortcut || !IsStrmItem(item))
        {
            return false;
        }

        if (!TryReadStrmTarget(item.Path, out var diskTarget))
        {
            return IsIsoTarget(item.ShortcutPath);
        }

        if (!IsIsoTarget(diskTarget))
        {
            return false;
        }

        if (!string.Equals(diskTarget, item.ShortcutPath, StringComparison.Ordinal))
        {
            await SyncIsoStrmTargetAsync(item, diskTarget, directoryService, targetChangeProvider, logger, cancellationToken)
                .ConfigureAwait(false);
        }

        return true;
    }

    private static async Task SyncIsoStrmTargetAsync(
        BaseItem item,
        string diskTarget,
        IDirectoryService directoryService,
        StrmTargetChangeProvider targetChangeProvider,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        targetChangeProvider?.Invalidate(item, cancellationToken);
        item.ShortcutPath = diskTarget;
        UpdateDateModified(item, directoryService);
        await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataImport, cancellationToken).ConfigureAwait(false);
        logger.LogInformation(
            "FastSTRM: Synced ISO .strm target for {Name} without ffprobe",
            item.Name ?? item.Path ?? item.Id.ToString("N"));
    }

    internal static void UpdateDateModified(BaseItem item, IDirectoryService directoryService)
    {
        if (!item.IsFileProtocol || string.IsNullOrEmpty(item.Path))
        {
            return;
        }

        var lastWriteUtc = directoryService?.GetFile(item.Path)?.LastWriteTimeUtc
            ?? (File.Exists(item.Path) ? File.GetLastWriteTimeUtc(item.Path) : DateTime.MinValue);
        if (lastWriteUtc != DateTime.MinValue)
        {
            item.DateModified = lastWriteUtc;
        }
    }

    internal static bool TryReadStrmTarget(string path, out string target)
    {
        target = null;
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        try
        {
            foreach (var rawLine in File.ReadLines(path))
            {
                var candidate = rawLine.Replace("\t", string.Empty, StringComparison.Ordinal).Trim();
                if (candidate.Length > 0 && !candidate.StartsWith('#'))
                {
                    target = candidate;
                    return true;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore local read errors and fall back to cached state.
            return false;
        }
    }

    internal static bool HasChangedStrmTarget(BaseItem item, bool skipIfUnmodified = false)
    {
        if (!item.IsShortcut || !IsStrmItem(item))
        {
            return false;
        }

        if (skipIfUnmodified && item.DateModified != DateTime.MinValue)
        {
            var lastWriteUtc = File.GetLastWriteTimeUtc(item.Path);
            var modifiedUtc = item.DateModified.Kind == DateTimeKind.Local
                ? item.DateModified.ToUniversalTime()
                : item.DateModified;
            if (lastWriteUtc != DateTime.MinValue
                && Math.Abs((lastWriteUtc - modifiedUtc).TotalSeconds) < 1)
            {
                return false;
            }
        }

        if (!TryReadStrmTarget(item.Path, out var target))
        {
            return false;
        }

        // A readable file with no target is different from a temporarily unreadable file.
        return !string.Equals(target, item.ShortcutPath, StringComparison.Ordinal);
    }

    // ── All remaining members: 100% delegation to _inner ──

    public void AddParts(IEnumerable<IMediaSourceProvider> providers)
        => _inner.AddParts(providers);

    public IReadOnlyList<MediaStream> GetMediaStreams(Guid itemId)
        => _inner.GetMediaStreams(itemId);

    public IReadOnlyList<MediaStream> GetMediaStreams(MediaStreamQuery query)
        => _inner.GetMediaStreams(query);

    public IReadOnlyList<MediaAttachment> GetMediaAttachments(Guid itemId)
        => _inner.GetMediaAttachments(itemId);

    public IReadOnlyList<MediaAttachment> GetMediaAttachments(MediaAttachmentQuery query)
        => _inner.GetMediaAttachments(query);

    public IReadOnlyList<MediaSourceInfo> GetStaticMediaSources(BaseItem item, bool enablePathSubstitution, User user = null)
        => _inner.GetStaticMediaSources(item, enablePathSubstitution, user);

    public Task<MediaSourceInfo> GetMediaSource(BaseItem item, string mediaSourceId, string liveStreamId, bool enablePathSubstitution, CancellationToken cancellationToken)
        => _inner.GetMediaSource(item, mediaSourceId, liveStreamId, enablePathSubstitution, cancellationToken);

    public Task<LiveStreamResponse> OpenLiveStream(LiveStreamRequest request, CancellationToken cancellationToken)
        => _inner.OpenLiveStream(request, cancellationToken);

    public Task<Tuple<LiveStreamResponse, IDirectStreamProvider>> OpenLiveStreamInternal(LiveStreamRequest request, CancellationToken cancellationToken)
        => _inner.OpenLiveStreamInternal(request, cancellationToken);

    public Task<MediaSourceInfo> GetLiveStream(string id, CancellationToken cancellationToken)
        => _inner.GetLiveStream(id, cancellationToken);

    public Task<Tuple<MediaSourceInfo, IDirectStreamProvider>> GetLiveStreamWithDirectStreamProvider(string id, CancellationToken cancellationToken)
        => _inner.GetLiveStreamWithDirectStreamProvider(id, cancellationToken);

    public ILiveStream GetLiveStreamInfo(string id)
        => _inner.GetLiveStreamInfo(id);

    public ILiveStream GetLiveStreamInfoByUniqueId(string uniqueId)
        => _inner.GetLiveStreamInfoByUniqueId(uniqueId);

    public Task<IReadOnlyList<MediaSourceInfo>> GetRecordingStreamMediaSources(ActiveRecordingInfo info, CancellationToken cancellationToken)
        => _inner.GetRecordingStreamMediaSources(info, cancellationToken);

    public Task CloseLiveStream(string id)
        => _inner.CloseLiveStream(id);

    public Task<MediaSourceInfo> GetLiveStreamMediaInfo(string id, CancellationToken cancellationToken)
        => _inner.GetLiveStreamMediaInfo(id, cancellationToken);

    public bool SupportsDirectStream(string path, MediaProtocol protocol)
        => _inner.SupportsDirectStream(path, protocol);

    public MediaProtocol GetPathProtocol(string path)
        => string.IsNullOrEmpty(path) ? MediaProtocol.File : _inner.GetPathProtocol(path);

    public void SetDefaultAudioAndSubtitleStreamIndices(BaseItem item, MediaSourceInfo source, User user)
        => _inner.SetDefaultAudioAndSubtitleStreamIndices(item, source, user);

    public Task AddMediaInfoWithProbe(MediaSourceInfo mediaSource, bool isAudio, string cacheKey, bool addProbeDelay, bool isLiveStream, CancellationToken cancellationToken)
        => _inner.AddMediaInfoWithProbe(mediaSource, isAudio, cacheKey, addProbeDelay, isLiveStream, cancellationToken);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsInner && _inner is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}
