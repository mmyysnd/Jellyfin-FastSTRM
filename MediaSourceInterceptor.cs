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
    private readonly IMediaSourceManager _inner;
    private readonly ILogger<MediaSourceInterceptor> _logger;
    private readonly bool _ownsInner;
    private readonly ILibraryManager _libraryManager;
    private readonly IFileSystem _fileSystem;
    private bool _disposed;

    public MediaSourceInterceptor(
        IMediaSourceManager inner,
        ILogger<MediaSourceInterceptor> logger,
        bool ownsInner = true,
        ILibraryManager libraryManager = null,
        IFileSystem fileSystem = null)
    {
        _inner = inner;
        _logger = logger;
        _ownsInner = ownsInner;
        _libraryManager = libraryManager;
        _fileSystem = fileSystem;
        _logger.LogInformation(
            "FastSTRM: MediaSourceInterceptor initialized (wrapping {InnerType}).",
            inner.GetType().Name);
    }

    /// <summary>
    /// Core interception point — three-way routing for .strm playback:
    /// 1. Non-.strm or allowMediaProbe == false → passthrough (still refreshes changed alternate .strm versions)
    /// 2. .strm with valid stream info and unchanged target URL → allowMediaProbe = false (skip ffprobe)
    /// 3. .strm missing stream info/ShortcutPath or changed on disk → allowMediaProbe = true (let official probe run)
    /// </summary>
    public async Task<IReadOnlyList<MediaSourceInfo>> GetPlaybackMediaSources(
        BaseItem item,
        User user,
        bool allowMediaProbe,
        bool enablePathSubstitution,
        CancellationToken cancellationToken)
    {
        if (!allowMediaProbe || item is null)
        {
            return await _inner.GetPlaybackMediaSources(
                item, user, allowMediaProbe, enablePathSubstitution, cancellationToken)
                .ConfigureAwait(false);
        }

        if (item is Video)
        {
            await RefreshChangedAlternateStrmVersionsAsync(item, user, enablePathSubstitution, cancellationToken)
                .ConfigureAwait(false);
        }

        if (!IsStrmItem(item))
        {
            return await _inner.GetPlaybackMediaSources(
                item, user, allowMediaProbe, enablePathSubstitution, cancellationToken)
                .ConfigureAwait(false);
        }

        if (CanSkipProbe(item))
        {
            _logger.LogInformation(
                "FastSTRM: Skipping ffprobe for {Name} (RunTimeTicks={Ticks})",
                item.Name,
                item.RunTimeTicks);

            return await _inner.GetPlaybackMediaSources(
                item, user, allowMediaProbe: false, enablePathSubstitution, cancellationToken)
                .ConfigureAwait(false);
        }

        _logger.LogInformation("FastSTRM: Allowing ffprobe for {Name}", item.Name);

        return await _inner.GetPlaybackMediaSources(
            item, user, allowMediaProbe, enablePathSubstitution, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task RefreshChangedAlternateStrmVersionsAsync(
        BaseItem primaryItem,
        User user,
        bool enablePathSubstitution,
        CancellationToken cancellationToken)
    {
        if (_libraryManager is null || _fileSystem is null)
        {
            return;
        }

        var sources = _inner.GetStaticMediaSources(primaryItem, enablePathSubstitution, user);
        if (sources is null || sources.Count <= 1)
        {
            return;
        }

        foreach (var source in sources)
        {
            if (source.Type == MediaSourceType.Placeholder
                || !Guid.TryParse(source.Id, out var altId)
                || altId == primaryItem.Id)
            {
                continue;
            }

            var alt = _libraryManager.GetItemById(altId);
            if (alt is null || !IsStrmItem(alt) || !HasChangedStrmTarget(alt))
            {
                continue;
            }

            _logger.LogInformation(
                "FastSTRM: Detected .strm content change for alternate version {Name}, refreshing before playback",
                alt.Name);

            await alt.RefreshMetadata(
                new MetadataRefreshOptions(new DirectoryService(_fileSystem))
                {
                    EnableRemoteContentProbe = true,
                    MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
                    ImageRefreshMode = MetadataRefreshMode.ValidationOnly,
                    ReplaceAllMetadata = false,
                    ReplaceAllImages = false
                },
                cancellationToken).ConfigureAwait(false);
        }
    }

    private bool CanSkipProbe(BaseItem item)
    {
        if (!HasUsableStreamInfo(item, _inner))
        {
            return false;
        }

        if (HasChangedStrmTarget(item))
        {
            _logger.LogInformation(
                "FastSTRM: Detected .strm content change for {Name}, allowing ffprobe to refresh",
                item.Name);
            return false;
        }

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

    internal static bool IsStrmItem(BaseItem item)
        => item.Path?.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) == true;

    internal static bool HasChangedStrmTarget(BaseItem item, bool skipIfUnmodified = false)
    {
        if (!item.IsShortcut || !IsStrmItem(item))
        {
            return false;
        }

        if (skipIfUnmodified && item.DateModified != DateTime.MinValue)
        {
            try
            {
                var lastWriteUtc = File.GetLastWriteTimeUtc(item.Path);
                if (lastWriteUtc != DateTime.MinValue
                    && Math.Abs((lastWriteUtc - item.DateModified).TotalSeconds) < 1)
                {
                    return false;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        return TryReadStrmTarget(item.Path, out var diskTarget)
               && !string.Equals(diskTarget, item.ShortcutPath, StringComparison.Ordinal);
    }

    internal static bool TryReadStrmTarget(string path, out string target)
    {
        target = null;
        try
        {
            foreach (var rawLine in File.ReadLines(path))
            {
                var line = rawLine
                    .Replace("\t", string.Empty, StringComparison.Ordinal)
                    .Replace("\r", string.Empty, StringComparison.Ordinal)
                    .Replace("\n", string.Empty, StringComparison.Ordinal)
                    .Trim();

                if (!string.IsNullOrEmpty(line) && !line.StartsWith('#'))
                {
                    target = line;
                    return true;
                }
            }

            // A readable file with no target is different from a temporarily unreadable file.
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore local read errors and fall back to cached state.
        }

        return false;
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
        => _inner.GetPathProtocol(path);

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
