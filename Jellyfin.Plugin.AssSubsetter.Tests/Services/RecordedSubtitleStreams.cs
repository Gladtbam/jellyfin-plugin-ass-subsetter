using System;
using System.Collections.Concurrent;
using System.Linq;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.AssSubsetter.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Moq;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Services;

/// <summary>Stands in for the external subtitle streams Jellyfin records for each item when it probes it.</summary>
internal sealed class RecordedSubtitleStreams
{
    private readonly ConcurrentDictionary<Guid, string[]> _paths = new();
    private readonly ConcurrentDictionary<Guid, MediaStream> _videos = new();

    public RecordedSubtitleStreams()
    {
        var mediaSourceManager = new Mock<IMediaSourceManager>();
        mediaSourceManager
            .Setup(manager => manager.GetStaticMediaSources(It.IsAny<BaseItem>(), It.IsAny<bool>(), It.IsAny<User>()))
            .Returns((BaseItem item, bool _, User? _) =>
            [
                new MediaSourceInfo
                {
                    MediaStreams =
                    [
                        .. (_paths.TryGetValue(item.Id, out var paths) ? paths : [])
                            .Select((path, index) => new MediaStream { Type = MediaStreamType.Subtitle, Index = index + 1, IsExternal = true, Path = path })
                    ]
                }
            ]);
        mediaSourceManager
            .Setup(manager => manager.GetMediaStreams(It.Is<MediaStreamQuery>(query => query.Type == MediaStreamType.Video)))
            .Returns((MediaStreamQuery query) => _videos.TryGetValue(query.ItemId, out var stream) ? [stream] : []);
        Resolver = new SubtitleStreamResolver(mediaSourceManager.Object);
    }

    public SubtitleStreamResolver Resolver { get; }

    public void Record(Guid itemId, params string[] paths) => _paths[itemId] = paths;

    /// <summary>Records a 1440x1080 video stream displayed at 16:9, whose pixels are four thirds as wide as tall.</summary>
    public void RecordAnamorphicVideo(Guid itemId)
        => _videos[itemId] = new MediaStream { Type = MediaStreamType.Video, Index = 0, Width = 1440, Height = 1080, AspectRatio = "16:9", IsAnamorphic = true };
}
