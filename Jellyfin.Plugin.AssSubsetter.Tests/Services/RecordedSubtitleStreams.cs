using System;
using System.Collections.Concurrent;
using System.Linq;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.AssSubsetter.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Moq;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Services;

/// <summary>Stands in for the external subtitle streams Jellyfin records for each item when it probes it.</summary>
internal sealed class RecordedSubtitleStreams
{
    private readonly ConcurrentDictionary<Guid, string[]> _paths = new();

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
                        .. (_paths.TryGetValue(item.Id, out string[]? paths) ? paths : [])
                            .Select((path, index) => new MediaStream { Type = MediaStreamType.Subtitle, Index = index + 1, IsExternal = true, Path = path })
                    ]
                }
            ]);
        Resolver = new SubtitleStreamResolver(mediaSourceManager.Object);
    }

    public SubtitleStreamResolver Resolver { get; }

    public void Record(Guid itemId, params string[] paths) => _paths[itemId] = paths;
}
