using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.AssSubsetter.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Services;

public sealed class SubtitleStreamResolverTests : IDisposable
{
    private readonly string _tempPath = Path.Join(Path.GetTempPath(), "SubtitleStreamResolverTests_" + Path.GetRandomFileName());

    public SubtitleStreamResolverTests()
    {
        Directory.CreateDirectory(_tempPath);
    }

    [Fact]
    public async Task ResolveExternalAssPathAsync_ShouldReturnRequestedExternalAssPath()
    {
        var mediaSourceManager = new Mock<IMediaSourceManager>();
        var resolver = new SubtitleStreamResolver(mediaSourceManager.Object);
        var video = new Video { Id = Guid.NewGuid() };
        const string MediaSourceId = "requested-source";
        const int RequestedIndex = 3;
        string otherPath = await CreateFileAsync("other.ass");
        string requestedPath = await CreateFileAsync("requested.ass");
        mediaSourceManager
            .Setup(manager => manager.GetMediaSource(video, MediaSourceId, null, false, TestContext.Current.CancellationToken))
            .ReturnsAsync(CreateMediaSource(
                new MediaStream { Type = MediaStreamType.Subtitle, Index = 1, IsExternal = true, Path = otherPath },
                new MediaStream { Type = MediaStreamType.Subtitle, Index = RequestedIndex, IsExternal = true, Path = requestedPath }));

        string? result = await resolver.ResolveExternalAssPathAsync(
            video, MediaSourceId, RequestedIndex, TestContext.Current.CancellationToken);

        Assert.Equal(requestedPath, result);
        mediaSourceManager.Verify(
            manager => manager.GetMediaSource(video, MediaSourceId, null, false, TestContext.Current.CancellationToken),
            Times.Once);
    }

    [Theory]
    [InlineData(MediaStreamType.Audio, true, ".ass", 3, true)]
    [InlineData(MediaStreamType.Subtitle, false, ".ass", 3, true)]
    [InlineData(MediaStreamType.Subtitle, true, ".srt", 3, true)]
    [InlineData(MediaStreamType.Subtitle, true, ".ass", 2, true)]
    [InlineData(MediaStreamType.Subtitle, true, ".ass", 3, false)]
    public async Task ResolveExternalAssPathAsync_ShouldReturnNull_WhenRequestedStreamIsNotUsable(
        MediaStreamType streamType,
        bool isExternal,
        string extension,
        int streamIndex,
        bool createFile)
    {
        var mediaSourceManager = new Mock<IMediaSourceManager>();
        var resolver = new SubtitleStreamResolver(mediaSourceManager.Object);
        var video = new Video { Id = Guid.NewGuid() };
        const string MediaSourceId = "source";
        string path = Path.Join(_tempPath, "subtitle" + extension);
        if (createFile)
        {
            await File.WriteAllTextAsync(path, "subtitle", TestContext.Current.CancellationToken);
        }

        mediaSourceManager
            .Setup(manager => manager.GetMediaSource(video, MediaSourceId, null, false, TestContext.Current.CancellationToken))
            .ReturnsAsync(CreateMediaSource(
                new MediaStream { Type = streamType, Index = streamIndex, IsExternal = isExternal, Path = path }));

        string? result = await resolver.ResolveExternalAssPathAsync(
            video, MediaSourceId, 3, TestContext.Current.CancellationToken);

        Assert.Null(result);
    }

    [Fact]
    public async Task GetExternalAssPaths_ShouldListTheExternalAssFilesJellyfinRecordedInEverySource()
    {
        var mediaSourceManager = new Mock<IMediaSourceManager>();
        var resolver = new SubtitleStreamResolver(mediaSourceManager.Object);
        var video = new Video { Id = Guid.NewGuid(), Path = Path.Join(_tempPath, "Ep1.mkv") };
        // Jellyfin finds these regardless of extension case or folder; none matches the "Ep1*.ass" file name pattern.
        string upperCase = await CreateFileAsync("Ep1.zh.ASS");
        string inFolder = await CreateFileAsync(Path.Join("Subs", "Episode One.en.ass"));
        string otherVersion = await CreateFileAsync("Ep1 - 4K.ass");
        // A file of another episode that a "Ep1*.ass" pattern would match, which Jellyfin did not record for this video.
        await CreateFileAsync("Ep10.ass");
        string legacyOutput = await CreateFileAsync("Ep1.subsetted.ass");
        string srt = await CreateFileAsync("Ep1.srt");
        mediaSourceManager
            .Setup(manager => manager.GetStaticMediaSources(video, false, It.IsAny<User>()))
            .Returns(
            [
                CreateMediaSource(
                    new MediaStream { Type = MediaStreamType.Subtitle, Index = 0, IsExternal = false, Path = video.Path },
                    new MediaStream { Type = MediaStreamType.Subtitle, Index = 1, IsExternal = true, Path = upperCase },
                    new MediaStream { Type = MediaStreamType.Subtitle, Index = 2, IsExternal = true, Path = inFolder },
                    new MediaStream { Type = MediaStreamType.Subtitle, Index = 3, IsExternal = true, Path = legacyOutput },
                    new MediaStream { Type = MediaStreamType.Subtitle, Index = 4, IsExternal = true, Path = srt },
                    new MediaStream { Type = MediaStreamType.Subtitle, Index = 5, IsExternal = true, Path = Path.Join(_tempPath, "missing.ass") }),
                CreateMediaSource(
                    new MediaStream { Type = MediaStreamType.Subtitle, Index = 1, IsExternal = true, Path = upperCase },
                    new MediaStream { Type = MediaStreamType.Subtitle, Index = 2, IsExternal = true, Path = otherVersion })
            ]);

        IReadOnlyList<string> result = resolver.GetExternalAssPaths(video);

        Assert.Equal([upperCase, inFolder, otherVersion], result);
    }

    public void Dispose()
    {
        Directory.Delete(_tempPath, true);
    }

    private async Task<string> CreateFileAsync(string fileName)
    {
        string path = Path.Join(_tempPath, fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "subtitle", TestContext.Current.CancellationToken);
        return path;
    }

    private static MediaSourceInfo CreateMediaSource(params MediaStream[] streams)
    {
        return new MediaSourceInfo { MediaStreams = [.. streams] };
    }
}
