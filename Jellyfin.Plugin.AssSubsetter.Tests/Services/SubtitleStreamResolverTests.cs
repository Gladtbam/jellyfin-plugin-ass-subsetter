using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.AssSubsetter.Models;
using Jellyfin.Plugin.AssSubsetter.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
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
    public async Task ResolveExternalAssAsync_ShouldReturnRequestedExternalAssPath()
    {
        var mediaSourceManager = new Mock<IMediaSourceManager>();
        var resolver = new SubtitleStreamResolver(mediaSourceManager.Object);
        var video = new Video { Id = Guid.NewGuid() };
        const string MediaSourceId = "requested-source";
        const int RequestedIndex = 3;
        var otherPath = await CreateFileAsync("other.ass");
        var requestedPath = await CreateFileAsync("requested.ass");
        mediaSourceManager
            .Setup(manager => manager.GetMediaSource(video, MediaSourceId, null, false, TestContext.Current.CancellationToken))
            .ReturnsAsync(CreateMediaSource(
                new MediaStream { Type = MediaStreamType.Subtitle, Index = 1, IsExternal = true, Path = otherPath },
                new MediaStream { Type = MediaStreamType.Subtitle, Index = RequestedIndex, IsExternal = true, Path = requestedPath }));

        var result = await resolver.ResolveExternalAssAsync(
            video, MediaSourceId, RequestedIndex, TestContext.Current.CancellationToken);

        Assert.Equal(requestedPath, result?.Path);
        mediaSourceManager.Verify(
            manager => manager.GetMediaSource(video, MediaSourceId, null, false, TestContext.Current.CancellationToken),
            Times.Once);
    }

    [Theory]
    [InlineData("N")]
    [InlineData("D")]
    public async Task ResolveExternalAssAsync_ShouldReadOnlyTheRequestedStream_ForTheVideosOwnSource(string format)
    {
        var mediaSourceManager = new Mock<IMediaSourceManager>(MockBehavior.Strict);
        var resolver = new SubtitleStreamResolver(mediaSourceManager.Object);
        var video = new Video { Id = Guid.NewGuid() };
        var requestedPath = await CreateFileAsync("requested.ass");
        MediaStreamQuery? query = null;
        mediaSourceManager
            .Setup(manager => manager.GetMediaStreams(It.Is<MediaStreamQuery>(value => value.Type == MediaStreamType.Video)))
            .Returns([]);
        mediaSourceManager
            .Setup(manager => manager.GetMediaStreams(It.Is<MediaStreamQuery>(value => value.Type == MediaStreamType.Subtitle)))
            .Callback((MediaStreamQuery value) => query = value)
            .Returns([new MediaStream { Type = MediaStreamType.Subtitle, Index = 3, IsExternal = true, Path = requestedPath }]);
        mediaSourceManager
            .Setup(manager => manager.GetMediaSource(video, It.IsAny<string>(), null, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateMediaSource(new MediaStream { Type = MediaStreamType.Subtitle, Index = 3, IsExternal = true, Path = requestedPath }));

        // Jellyfin names a local video's own media source by the item id in "N" form; any other spelling is not
        // that id as Jellyfin compares it, so it takes the full lookup.
        var result = await resolver.ResolveExternalAssAsync(
            video, video.Id.ToString(format), 3, TestContext.Current.CancellationToken);

        Assert.Equal(requestedPath, result?.Path);
        if (format == "N")
        {
            Assert.NotNull(query);
            Assert.Equal((video.Id, MediaStreamType.Subtitle, 3), (query.ItemId, query.Type, query.Index));
            mediaSourceManager.Verify(manager => manager.GetMediaSource(It.IsAny<BaseItem>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        else
        {
            Assert.Null(query);
        }
    }

    [Fact]
    public async Task ResolveExternalAssAsync_ShouldLookUpAnotherVersionThroughTheVideosSources()
    {
        var mediaSourceManager = new Mock<IMediaSourceManager>(MockBehavior.Strict);
        var resolver = new SubtitleStreamResolver(mediaSourceManager.Object);
        var video = new Video { Id = Guid.NewGuid() };
        var otherVersion = Guid.NewGuid().ToString("N");
        var requestedPath = await CreateFileAsync("version.ass");
        var source = CreateMediaSource(
            new MediaStream { Type = MediaStreamType.Video, Index = 0, Width = 720, Height = 480, AspectRatio = "16:9", IsAnamorphic = true },
            new MediaStream { Type = MediaStreamType.Subtitle, Index = 3, IsExternal = true, Path = requestedPath });
        source.Id = otherVersion;
        mediaSourceManager
            .Setup(manager => manager.GetMediaSource(video, otherVersion, null, false, TestContext.Current.CancellationToken))
            .ReturnsAsync(source);

        // Another item's id is answered only by the full lookup, which finds only sources that belong to the video;
        // reading that item's streams directly would serve a subtitle of an unrelated item.
        var result = await resolver.ResolveExternalAssAsync(video, otherVersion, 3, TestContext.Current.CancellationToken);

        Assert.Equal(requestedPath, result?.Path);
        // A SUP is drawn for the version it is shown over, not for the item in the route.
        Assert.Equal(VideoGeometry.FromDisplayAspectRatio(720, 480, "16:9", true), result?.Geometry);
    }

    [Fact]
    public async Task ResolveExternalAssAsync_ShouldReturnNull_WhenTheSourceIsNotTheVideos()
    {
        var mediaSourceManager = new Mock<IMediaSourceManager>();
        var resolver = new SubtitleStreamResolver(mediaSourceManager.Object);
        var video = new Video { Id = Guid.NewGuid() };
        mediaSourceManager
            .Setup(manager => manager.GetMediaSource(video, "foreign", null, false, TestContext.Current.CancellationToken))
            .ReturnsAsync(default(MediaSourceInfo)!);

        var result = await resolver.ResolveExternalAssAsync(video, "foreign", 3, TestContext.Current.CancellationToken);

        Assert.Null(result);
    }

    [Theory]
    [InlineData("16:9", true, 1440, 1080, 1.3333)]
    [InlineData("16:9", false, 1440, 1080, 1)]
    [InlineData("16:9", true, 1920, 1080, 1)]
    [InlineData(null, true, 1440, 1080, 1)]
    public void GetVideoGeometry_ShouldTakeThePixelShapeOfTheDefaultVideoStream(string? aspectRatio, bool isAnamorphic, int width, int height, double expected)
    {
        var mediaSourceManager = new Mock<IMediaSourceManager>();
        var resolver = new SubtitleStreamResolver(mediaSourceManager.Object);
        var video = new Video { Id = Guid.NewGuid(), Width = width, Height = height, DefaultVideoStreamIndex = 1 };
        mediaSourceManager
            .Setup(manager => manager.GetMediaStreams(It.Is<MediaStreamQuery>(query => query.ItemId == video.Id && query.Type == MediaStreamType.Video)))
            .Returns(
            [
                new MediaStream { Type = MediaStreamType.Video, Index = 0, Width = 640, Height = 480, AspectRatio = "4:3", IsAnamorphic = false },
                new MediaStream { Type = MediaStreamType.Video, Index = 1, Width = width, Height = height, AspectRatio = aspectRatio, IsAnamorphic = isAnamorphic }
            ]);

        var geometry = resolver.GetVideoGeometry(video);

        Assert.Equal(new VideoGeometry(width, height, expected), geometry);
    }

    [Fact]
    public void GetVideoGeometry_ShouldKeepTheItemsSizeAndSquarePixels_WithoutAVideoStream()
    {
        var resolver = new SubtitleStreamResolver(new Mock<IMediaSourceManager>().Object);
        var video = new Video { Id = Guid.NewGuid(), Width = 1280, Height = 720 };

        Assert.Equal(new VideoGeometry(1280, 720), resolver.GetVideoGeometry(video));
    }

    [Theory]
    [InlineData(MediaStreamType.Audio, true, ".ass", 3, true)]
    [InlineData(MediaStreamType.Subtitle, false, ".ass", 3, true)]
    [InlineData(MediaStreamType.Subtitle, true, ".srt", 3, true)]
    [InlineData(MediaStreamType.Subtitle, true, ".ass", 2, true)]
    [InlineData(MediaStreamType.Subtitle, true, ".ass", 3, false)]
    public async Task ResolveExternalAssAsync_ShouldReturnNull_WhenRequestedStreamIsNotUsable(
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
        var path = Path.Join(_tempPath, "subtitle" + extension);
        if (createFile)
        {
            await File.WriteAllTextAsync(path, "subtitle", TestContext.Current.CancellationToken);
        }

        mediaSourceManager
            .Setup(manager => manager.GetMediaSource(video, MediaSourceId, null, false, TestContext.Current.CancellationToken))
            .ReturnsAsync(CreateMediaSource(
                new MediaStream { Type = streamType, Index = streamIndex, IsExternal = isExternal, Path = path }));

        var result = await resolver.ResolveExternalAssAsync(
            video, MediaSourceId, 3, TestContext.Current.CancellationToken);

        Assert.Null(result);
    }

    [Fact]
    public async Task GetExternalAssSubtitles_ShouldListTheExternalAssFilesJellyfinRecordedInEverySource()
    {
        var mediaSourceManager = new Mock<IMediaSourceManager>();
        var resolver = new SubtitleStreamResolver(mediaSourceManager.Object);
        var video = new Video { Id = Guid.NewGuid(), Path = Path.Join(_tempPath, "Ep1.mkv"), Width = 1920, Height = 1080 };
        // Jellyfin finds these regardless of extension case or folder; none matches the "Ep1*.ass" file name pattern.
        var upperCase = await CreateFileAsync("Ep1.zh.ASS");
        var inFolder = await CreateFileAsync(Path.Join("Subs", "Episode One.en.ass"));
        var otherVersion = await CreateFileAsync("Ep1 - 4K.ass");
        // A file of another episode that a "Ep1*.ass" pattern would match, which Jellyfin did not record for this video.
        await CreateFileAsync("Ep10.ass");
        var legacyOutput = await CreateFileAsync("Ep1.subsetted.ass");
        var srt = await CreateFileAsync("Ep1.srt");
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
                CreateMediaSource(new MediaStream { Type = MediaStreamType.Subtitle, Index = 1, IsExternal = true, Path = upperCase }),
                CreateMediaSource(
                    new MediaStream { Type = MediaStreamType.Video, Index = 0, Width = 3840, Height = 1600 },
                    new MediaStream { Type = MediaStreamType.Subtitle, Index = 2, IsExternal = true, Path = otherVersion })
            ]);

        var result = resolver.GetExternalAssSubtitles(video);

        var own = new VideoGeometry(1920, 1080);
        Assert.Equal([(upperCase, own), (inFolder, own), (otherVersion, new VideoGeometry(3840, 1600))], result);
    }

    public void Dispose()
    {
        Directory.Delete(_tempPath, true);
    }

    private async Task<string> CreateFileAsync(string fileName)
    {
        var path = Path.Join(_tempPath, fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "subtitle", TestContext.Current.CancellationToken);
        return path;
    }

    private static MediaSourceInfo CreateMediaSource(params MediaStream[] streams)
    {
        return new MediaSourceInfo { MediaStreams = [.. streams] };
    }
}
