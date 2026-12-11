using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;

namespace FastSTRM;

// Jellyfin discovers this provider for the same media types as its native ProbeProvider.
public sealed class StrmTargetChangeProvider(
    IMediaStreamRepository streams,
    IMediaAttachmentRepository attachments) :
    ICustomMetadataProvider<Video>, ICustomMetadataProvider<Movie>, ICustomMetadataProvider<Episode>,
    ICustomMetadataProvider<MusicVideo>, ICustomMetadataProvider<Trailer>,
    ICustomMetadataProvider<Audio>, ICustomMetadataProvider<AudioBook>,
    IPreRefreshProvider, IForcedProvider, IHasItemChangeMonitor, IHasOrder
{
    public string Name => "FastSTRM target change";

    // The native ProbeProvider (Order 100) may update ShortcutPath without probing.
    public int Order => 99;

    public bool HasChanged(BaseItem item, IDirectoryService directoryService) => HasChanged(item);

    internal static bool HasChanged(BaseItem item)
        => (!string.IsNullOrEmpty(item.ShortcutPath) || item.RunTimeTicks is > 0)
           && MediaSourceInterceptor.HasChangedStrmTarget(item);

    internal ItemUpdateType Invalidate(BaseItem item, CancellationToken cancellationToken)
    {
        if (!HasChanged(item))
        {
            return ItemUpdateType.None;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var externalStreams = item.GetMediaStreams().Where(s => s.IsExternal).ToArray();
        streams.SaveMediaStreams(item.Id, externalStreams, cancellationToken);
        attachments.SaveMediaAttachments(item.Id, [], cancellationToken);

        item.RunTimeTicks = null;
        item.TotalBitrate = null;
        item.Container = null;
        // An empty or rejected STRM may leave ShortcutPath untouched on newer Jellyfin hosts.
        item.ShortcutPath = null;

        if (item is Video video)
        {
            video.Width = 0;
            video.Height = 0;
            video.DefaultVideoStreamIndex = null;
            video.Timestamp = null;
            video.HasSubtitles = externalStreams.Any(s => s.Type == MediaStreamType.Subtitle);
        }

        return ItemUpdateType.MetadataImport;
    }

    public Task<ItemUpdateType> FetchAsync(Video item, MetadataRefreshOptions options, CancellationToken cancellationToken)
        => Task.FromResult(Invalidate(item, cancellationToken));

    public Task<ItemUpdateType> FetchAsync(Movie item, MetadataRefreshOptions options, CancellationToken cancellationToken)
        => FetchAsync((Video)item, options, cancellationToken);

    public Task<ItemUpdateType> FetchAsync(Episode item, MetadataRefreshOptions options, CancellationToken cancellationToken)
        => FetchAsync((Video)item, options, cancellationToken);

    public Task<ItemUpdateType> FetchAsync(MusicVideo item, MetadataRefreshOptions options, CancellationToken cancellationToken)
        => FetchAsync((Video)item, options, cancellationToken);

    public Task<ItemUpdateType> FetchAsync(Trailer item, MetadataRefreshOptions options, CancellationToken cancellationToken)
        => FetchAsync((Video)item, options, cancellationToken);

    public Task<ItemUpdateType> FetchAsync(Audio item, MetadataRefreshOptions options, CancellationToken cancellationToken)
        => Task.FromResult(Invalidate(item, cancellationToken));

    public Task<ItemUpdateType> FetchAsync(AudioBook item, MetadataRefreshOptions options, CancellationToken cancellationToken)
        => FetchAsync((Audio)item, options, cancellationToken);
}
