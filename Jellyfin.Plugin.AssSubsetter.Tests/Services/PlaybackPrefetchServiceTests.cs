using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Configuration;
using Jellyfin.Plugin.AssSubsetter.Models;
using Jellyfin.Plugin.AssSubsetter.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Services;

[Collection("PluginInstance")]
public sealed class PlaybackPrefetchServiceTests : IDisposable
{
    private readonly string _tempDataPath;
    private readonly Mock<ISessionManager> _mockSessionManager;
    private readonly Mock<ILibraryManager> _mockLibraryManager;
    private readonly Mock<SubtitleCacheService> _mockCacheService;
    private readonly PluginConfiguration _config;
    private readonly RecordedSubtitleStreams _subtitles = new();
    private readonly string _seriesKey = "series-" + Guid.NewGuid().ToString("N");
    private readonly Guid _seriesId = Guid.NewGuid();
    private readonly PlaybackPrefetchService _service;

    public PlaybackPrefetchServiceTests()
    {
        _tempDataPath = Path.Join(Path.GetTempPath(), "PrefetchTests_" + Path.GetRandomFileName());
        Directory.CreateDirectory(_tempDataPath);

        var mockPaths = new Mock<MediaBrowser.Common.Configuration.IApplicationPaths>();
        mockPaths.Setup(p => p.DataPath).Returns(_tempDataPath);
        mockPaths.Setup(p => p.PluginsPath).Returns(_tempDataPath);
        var mockConfigManager = new Mock<MediaBrowser.Controller.Configuration.IServerConfigurationManager>();
        mockConfigManager.Setup(c => c.Configuration).Returns(new MediaBrowser.Model.Configuration.ServerConfiguration());
        _ = new Plugin(mockPaths.Object, new Mock<MediaBrowser.Model.Serialization.IXmlSerializer>().Object, mockConfigManager.Object);

        _config = new PluginConfiguration
        {
            EnablePrefetchSubsetting = true,
            PrefetchTriggerPercent = 90
        };

        _mockSessionManager = new Mock<ISessionManager>();
        _mockLibraryManager = new Mock<ILibraryManager>();
        _mockCacheService = new Mock<SubtitleCacheService>(
            (Func<PluginConfiguration>)(() => _config), null!, null!, _tempDataPath, new NullLogger<SubtitleCacheService>());

        _service = new PlaybackPrefetchService(
            _mockSessionManager.Object,
            _mockLibraryManager.Object,
            _mockCacheService.Object,
            _subtitles.Resolver,
            () => _config,
            new NullLogger<PlaybackPrefetchService>());
    }

    [Fact]
    public async Task StartAsync_ShouldSubscribeToPlaybackEvents()
    {
        await using var session = new SessionInfo(null!, null!);
        session.Id = "session-1";
        var currentEpisode = CreateEpisode(indexNumber: 1, runtimeTicks: 1000);
        var nextEpisode = CreateEpisodeWithSubtitle(indexNumber: 2);
        SetupNextEpisodeQuery(currentEpisode, nextEpisode);
        var progress = CreateProgressEventArgs(currentEpisode, playbackPositionTicks: 950, session: session);

        // Before the service starts, playback events do not reach it.
        RaisePlaybackProgressSynchronously(progress);
        await WaitForPrefetchesAsync();
        VerifyPrefetches(nextEpisode, Times.Never());

        await _service.StartAsync(TestContext.Current.CancellationToken);
        RaisePlaybackProgressSynchronously(progress);
        await WaitForPrefetchesAsync();
        VerifyPrefetches(nextEpisode, Times.Once());

        // Only the stop handler lets the same session and episode prefetch again.
        RaisePlaybackStoppedSynchronously(CreateStopEventArgs(currentEpisode, session: session));
        RaisePlaybackProgressSynchronously(progress);
        await WaitForPrefetchesAsync();
        VerifyPrefetches(nextEpisode, Times.Exactly(2));
    }

    [Fact]
    public async Task StopAsync_ShouldUnsubscribeFromPlaybackEvents()
    {
        await _service.StartAsync(TestContext.Current.CancellationToken);

        await _service.StopAsync(TestContext.Current.CancellationToken);

        // Each handler the service added is the one it removes, so the session manager no longer calls it.
        string[] playbackEvents = [nameof(ISessionManager.PlaybackProgress), nameof(ISessionManager.PlaybackStopped)];
        foreach (var accessors in playbackEvents.Select(playbackEvent => typeof(ISessionManager).GetEvent(playbackEvent)!))
        {
            var added = Assert.Single(EventHandlers(accessors.AddMethod!));
            Assert.Equal(added, Assert.Single(EventHandlers(accessors.RemoveMethod!)));
        }
    }

    [Fact]
    public async Task OnPlaybackProgress_ShouldDoNothing_WhenPrefetchIsDisabled()
    {
        // Arrange
        _config.EnablePrefetchSubsetting = false;
        await _service.StartAsync(TestContext.Current.CancellationToken);

        var episode = CreateEpisode(1, 1000);
        // The next episode has a subtitle, so only the check under test can prevent the prefetch.
        SetupNextEpisodeQuery(episode, CreateEpisodeWithSubtitle(indexNumber: 2));
        var args = CreateProgressEventArgs(episode, playbackPositionTicks: 950);

        // Act
        RaisePlaybackProgressSynchronously(args);
        await WaitForPrefetchesAsync();

        // Assert
        _mockCacheService.Verify(
            s => s.PrepareSubtitleAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task OnPlaybackProgress_ShouldDoNothing_WhenItemIsNotEpisode()
    {
        // Arrange
        await _service.StartAsync(TestContext.Current.CancellationToken);

        // Every series lookup finds an episode with a subtitle, so only the check under test can prevent the prefetch.
        var nextEpisode = CreateEpisodeWithSubtitle(indexNumber: 2);
        _mockLibraryManager.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([nextEpisode]);
        var video = new Video { Id = Guid.NewGuid(), RunTimeTicks = 1000 };
        var args = CreateProgressEventArgs(video, playbackPositionTicks: 950);

        // Act
        RaisePlaybackProgressSynchronously(args);
        await WaitForPrefetchesAsync();

        // Assert
        _mockLibraryManager.Verify(m => m.GetItemList(It.IsAny<InternalItemsQuery>()), Times.Never);
        _mockCacheService.Verify(
            s => s.PrepareSubtitleAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task OnPlaybackProgress_ShouldDoNothing_WhenProgressBelowThreshold()
    {
        // Arrange
        _config.PrefetchTriggerPercent = 90;
        await _service.StartAsync(TestContext.Current.CancellationToken);

        var episode = CreateEpisode(1, 1000);
        // The next episode has a subtitle, so only the check under test can prevent the prefetch.
        SetupNextEpisodeQuery(episode, CreateEpisodeWithSubtitle(indexNumber: 2));
        // 50% progress - below 90% threshold
        var args = CreateProgressEventArgs(episode, playbackPositionTicks: 500);

        // Act
        RaisePlaybackProgressSynchronously(args);
        await WaitForPrefetchesAsync();

        // Assert
        _mockCacheService.Verify(
            s => s.PrepareSubtitleAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task OnPlaybackProgress_ShouldDoNothing_WhenPositionTicksIsNull()
    {
        // Arrange
        await _service.StartAsync(TestContext.Current.CancellationToken);

        var episode = CreateEpisode(1, 1000);
        // The next episode has a subtitle, so only the check under test can prevent the prefetch.
        SetupNextEpisodeQuery(episode, CreateEpisodeWithSubtitle(indexNumber: 2));
        var args = CreateProgressEventArgs(episode, playbackPositionTicks: null);

        // Act
        RaisePlaybackProgressSynchronously(args);
        await WaitForPrefetchesAsync();

        // Assert
        _mockCacheService.Verify(
            s => s.PrepareSubtitleAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task OnPlaybackProgress_ShouldDoNothing_WhenRuntimeTicksIsNull()
    {
        // Arrange
        await _service.StartAsync(TestContext.Current.CancellationToken);

        var episode = CreateEpisode(1, runtimeTicks: null);
        // The next episode has a subtitle, so only the check under test can prevent the prefetch.
        SetupNextEpisodeQuery(episode, CreateEpisodeWithSubtitle(indexNumber: 2));
        var args = CreateProgressEventArgs(episode, playbackPositionTicks: 950);

        // Act
        RaisePlaybackProgressSynchronously(args);
        await WaitForPrefetchesAsync();

        // Assert
        _mockCacheService.Verify(
            s => s.PrepareSubtitleAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task OnPlaybackProgress_ShouldPrefetchForTheNextEpisodesPixelShape()
    {
        _config.PrefetchTriggerPercent = 90;
        await _service.StartAsync(TestContext.Current.CancellationToken);
        var currentEpisode = CreateEpisode(indexNumber: 1, runtimeTicks: 1000);
        var nextEpisode = CreateEpisodeWithSubtitle(indexNumber: 2);
        nextEpisode.Width = 1440;
        nextEpisode.Height = 1080;
        _subtitles.RecordAnamorphicVideo(nextEpisode.Id);
        SetupNextEpisodeQuery(currentEpisode, nextEpisode);

        RaisePlaybackProgressSynchronously(CreateProgressEventArgs(currentEpisode, playbackPositionTicks: 950));
        await WaitForPrefetchesAsync();

        // The same geometry playback asks for, so the prefetch prepares the entry playback will hit.
        _mockCacheService.Verify(
            s => s.PrepareSubtitleAsync(nextEpisode.Id, It.IsAny<string>(), new VideoGeometry(1440, 1080, 4.0 / 3), It.IsAny<CancellationToken>()),
            Times.Once());
    }

    [Fact]
    public async Task OnPlaybackProgress_ShouldTriggerPrefetch_WhenProgressExceedsThreshold()
    {
        // Arrange
        _config.PrefetchTriggerPercent = 90;
        await _service.StartAsync(TestContext.Current.CancellationToken);

        var currentEpisode = CreateEpisode(indexNumber: 1, runtimeTicks: 1000);
        var nextEpisode = CreateEpisodeWithSubtitle(indexNumber: 2);

        SetupNextEpisodeQuery(currentEpisode, nextEpisode);

        // 95% progress - above 90% threshold
        var args = CreateProgressEventArgs(currentEpisode, playbackPositionTicks: 950);

        // Act
        RaisePlaybackProgressSynchronously(args);
        await WaitForPrefetchesAsync();

        // Assert
        _mockCacheService.Verify(
            s => s.PrepareSubtitleAsync(nextEpisode.Id, It.IsAny<string>(), It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()),
            Times.Once());
    }

    [Fact]
    public async Task OnPlaybackProgress_ShouldPrefetchAllAssFiles_WhenMultipleExist()
    {
        // Arrange
        _config.PrefetchTriggerPercent = 90;
        await _service.StartAsync(TestContext.Current.CancellationToken);

        var currentEpisode = CreateEpisode(indexNumber: 1, runtimeTicks: 1000);
        var nextEpisode = CreateEpisodeWithMultipleSubtitles(indexNumber: 2, subtitleCount: 3);

        SetupNextEpisodeQuery(currentEpisode, nextEpisode);

        var args = CreateProgressEventArgs(currentEpisode, playbackPositionTicks: 950);

        // Act
        RaisePlaybackProgressSynchronously(args);
        await WaitForPrefetchesAsync();

        // Assert: should be called 3 times (once for each ASS subtitle)
        _mockCacheService.Verify(
            s => s.PrepareSubtitleAsync(nextEpisode.Id, It.IsAny<string>(), It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()),
            Times.Exactly(3));
    }

    [Fact]
    public async Task OnPlaybackProgress_ShouldNotTriggerTwice_ForSameSessionAndItem()
    {
        // Arrange
        _config.PrefetchTriggerPercent = 90;
        await _service.StartAsync(TestContext.Current.CancellationToken);

        var currentEpisode = CreateEpisode(indexNumber: 1, runtimeTicks: 1000);
        var nextEpisode = CreateEpisodeWithSubtitle(indexNumber: 2);

        SetupNextEpisodeQuery(currentEpisode, nextEpisode);

        await using var session = new SessionInfo(null!, null!);
        session.Id = "session-1";
        var args1 = CreateProgressEventArgs(currentEpisode, playbackPositionTicks: 920, session: session);
        var args2 = CreateProgressEventArgs(currentEpisode, playbackPositionTicks: 950, session: session);

        // Act: fire progress twice for the same session+episode
        RaisePlaybackProgressSynchronously(args1);
        await WaitForPrefetchesAsync();
        RaisePlaybackProgressSynchronously(args2);
        await WaitForPrefetchesAsync();

        // Assert: should only be called once despite two progress events
        _mockCacheService.Verify(
            s => s.PrepareSubtitleAsync(nextEpisode.Id, It.IsAny<string>(), It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()),
            Times.Once());
    }

    [Fact]
    public async Task OnPlaybackStopped_ShouldClearTriggeredState_AllowingRetrigger()
    {
        // Arrange
        _config.PrefetchTriggerPercent = 90;
        await _service.StartAsync(TestContext.Current.CancellationToken);

        var currentEpisode = CreateEpisode(indexNumber: 1, runtimeTicks: 1000);
        var nextEpisode = CreateEpisodeWithSubtitle(indexNumber: 2);

        SetupNextEpisodeQuery(currentEpisode, nextEpisode);

        await using var session = new SessionInfo(null!, null!);
        session.Id = "session-1";

        // Act: first trigger
        var progressArgs = CreateProgressEventArgs(currentEpisode, playbackPositionTicks: 950, session: session);
        RaisePlaybackProgressSynchronously(progressArgs);
        await WaitForPrefetchesAsync();

        // Stop playback (clears triggered state)
        var stopArgs = CreateStopEventArgs(currentEpisode, session: session);
        RaisePlaybackStoppedSynchronously(stopArgs);

        // Re-trigger
        RaisePlaybackProgressSynchronously(progressArgs);
        await WaitForPrefetchesAsync();

        // Assert: should be called twice total
        _mockCacheService.Verify(
            s => s.PrepareSubtitleAsync(nextEpisode.Id, It.IsAny<string>(), It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task OnPlaybackProgress_ShouldDoNothing_WhenNoNextEpisodeFound()
    {
        // Arrange
        _config.PrefetchTriggerPercent = 90;
        await _service.StartAsync(TestContext.Current.CancellationToken);

        var currentEpisode = CreateEpisode(indexNumber: 1, runtimeTicks: 1000);

        // Setup: no children returned
        _mockLibraryManager.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns([]);

        var args = CreateProgressEventArgs(currentEpisode, playbackPositionTicks: 950);

        // Act
        RaisePlaybackProgressSynchronously(args);
        await WaitForPrefetchesAsync();

        // Assert
        _mockCacheService.Verify(
            s => s.PrepareSubtitleAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task OnPlaybackProgress_ShouldSkipSubsettedFiles()
    {
        // Arrange
        _config.PrefetchTriggerPercent = 90;
        await _service.StartAsync(TestContext.Current.CancellationToken);

        var currentEpisode = CreateEpisode(indexNumber: 1, runtimeTicks: 1000);

        // Create next episode with both normal and subsetted ASS files
        var nextVideoName = "EP02";
        var nextVideoPath = Path.Join(_tempDataPath, nextVideoName + ".mkv");
        await File.WriteAllTextAsync(nextVideoPath, "video", TestContext.Current.CancellationToken);
        var normalPath = Path.Join(_tempDataPath, nextVideoName + ".ass");
        var subsettedPath = Path.Join(_tempDataPath, nextVideoName + ".subsetted.ass");
        await File.WriteAllTextAsync(normalPath, "normal sub", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(subsettedPath, "subsetted sub", TestContext.Current.CancellationToken);

        var nextEpisode = new Episode
        {
            Id = Guid.NewGuid(),
            IndexNumber = 2,
            ParentIndexNumber = 1,
            SeriesId = _seriesId,
            SeriesPresentationUniqueKey = _seriesKey,
            Path = nextVideoPath,
            RunTimeTicks = 1000
        };
        _subtitles.Record(nextEpisode.Id, normalPath, subsettedPath);

        SetupNextEpisodeQuery(currentEpisode, nextEpisode);

        var args = CreateProgressEventArgs(currentEpisode, playbackPositionTicks: 950);

        // Act
        RaisePlaybackProgressSynchronously(args);
        await WaitForPrefetchesAsync();

        // Assert: should only be called once (normal sub only, not subsetted)
        _mockCacheService.Verify(
            s => s.PrepareSubtitleAsync(nextEpisode.Id, It.IsAny<string>(), It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()),
            Times.Once());
    }

    [Fact]
    public async Task StopAsync_ShouldCancelAndAwaitActivePrefetch()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken observedToken = default;
        var currentEpisode = CreateEpisode(indexNumber: 1, runtimeTicks: 1000);
        var nextEpisode = CreateEpisodeWithSubtitle(indexNumber: 2);
        SetupNextEpisodeQuery(currentEpisode, nextEpisode);
        _mockCacheService
            .Setup(service => service.PrepareSubtitleAsync(
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<VideoGeometry>(),
                It.IsAny<CancellationToken>()))
            .Returns(async (Guid id, string path, VideoGeometry video, CancellationToken cancellationToken) =>
            {
                observedToken = cancellationToken;
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return null!;
            });

        await _service.StartAsync(TestContext.Current.CancellationToken);
        RaisePlaybackProgressSynchronously(
            CreateProgressEventArgs(currentEpisode, playbackPositionTicks: 950));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        await _service.StopAsync(TestContext.Current.CancellationToken);

        Assert.True(observedToken.IsCancellationRequested);
        Assert.Equal(0, _service.ActivePrefetchTaskCount);
    }

    [Fact]
    public async Task OnPlaybackProgress_ShouldPrefetchTheNextSeasonWithTheSubtitlesJellyfinRecorded()
    {
        var token = TestContext.Current.CancellationToken;
        var finale = CreateEpisode(indexNumber: 12, runtimeTicks: 1000);
        var seasonTwoFolder = Path.Join(_tempDataPath, "Season 2");
        Directory.CreateDirectory(Path.Join(seasonTwoFolder, "Subs"));
        var videoPath = Path.Join(seasonTwoFolder, "Show S02E01.mkv");
        var subtitlePath = Path.Join(seasonTwoFolder, "Subs", "Show S02E01.zh.ASS");
        await File.WriteAllTextAsync(videoPath, "video", token);
        await File.WriteAllTextAsync(subtitlePath, "ass", token);
        var premiere = new Episode
        {
            Id = Guid.NewGuid(),
            IndexNumber = 1,
            ParentIndexNumber = 2,
            SeriesId = _seriesId,
            SeriesPresentationUniqueKey = _seriesKey,
            Path = videoPath,
            RunTimeTicks = 1000
        };
        _subtitles.Record(premiere.Id, subtitlePath);
        _mockLibraryManager
            .Setup(manager => manager.GetItemList(It.Is<InternalItemsQuery>(query =>
                query.SeriesPresentationUniqueKey == _seriesKey && query.IsVirtualItem == false)))
            .Returns([premiere, finale]);
        var prefetched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockCacheService
            .Setup(service => service.PrepareSubtitleAsync(premiere.Id, subtitlePath, It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()))
            .Callback(() => prefetched.TrySetResult())
            .ReturnsAsync(new SubtitleResult(subtitlePath, "text/x-ssa", true));

        await _service.StartAsync(token);
        RaisePlaybackProgressSynchronously(CreateProgressEventArgs(finale, playbackPositionTicks: 950));
        await prefetched.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

        _mockCacheService.Verify(
            service => service.PrepareSubtitleAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public void SelectNextEpisode_ShouldContinueIntoTheNextSeason()
    {
        var current = SeriesEpisode(1, 12);
        var premiere = SeriesEpisode(2, 1);

        var next = PlaybackPrefetchService.SelectNextEpisode(current, [SeriesEpisode(1, 11), current, SeriesEpisode(2, 2), premiere]);

        Assert.Same(premiere, next);
    }

    [Fact]
    public void SelectNextEpisode_ShouldStayInTheSeason_WhenSeasonsShareEpisodeNumbers()
    {
        // Without season folders every season's episodes share one folder, so S02E04 used to be a candidate for S01E03.
        var current = SeriesEpisode(1, 3);
        var sameSeason = SeriesEpisode(1, 4);

        var next = PlaybackPrefetchService.SelectNextEpisode(current, [SeriesEpisode(2, 4), current, sameSeason]);

        Assert.Same(sameSeason, next);
    }

    [Fact]
    public void SelectNextEpisode_ShouldSkipMissingEpisodes()
    {
        var current = SeriesEpisode(1, 1);
        var missing = SeriesEpisode(1, 2);
        missing.IsVirtualItem = true;
        missing.Path = null;
        var available = SeriesEpisode(1, 3);

        var next = PlaybackPrefetchService.SelectNextEpisode(current, [current, missing, available]);

        Assert.Same(available, next);
    }

    [Fact]
    public void SelectNextEpisode_ShouldFollowTheLastEpisodeOfAMultiEpisodeFile()
    {
        var current = SeriesEpisode(1, 1);
        current.IndexNumberEnd = 2;
        var third = SeriesEpisode(1, 3);

        var next = PlaybackPrefetchService.SelectNextEpisode(current, [current, SeriesEpisode(1, 2), third]);

        Assert.Same(third, next);
    }

    [Fact]
    public void SelectNextEpisode_ShouldPreferTheSeriesBeingPlayed()
    {
        var current = SeriesEpisode(1, 1);
        var otherLibrary = SeriesEpisode(1, 2);
        otherLibrary.SeriesId = Guid.NewGuid();
        otherLibrary.Path = Path.Join(_tempDataPath, "A other library", "EP02.mkv");
        var sameSeries = SeriesEpisode(1, 2);

        var next = PlaybackPrefetchService.SelectNextEpisode(current, [otherLibrary, sameSeries]);

        Assert.Same(sameSeries, next);
    }

    [Fact]
    public void SelectNextEpisode_ShouldOrderEpisodesWithoutASeasonAmongThemselves()
    {
        var current = SeriesEpisode(null, 5);
        var following = SeriesEpisode(null, 6);
        var seasoned = SeriesEpisode(1, 13);

        Assert.Same(following, PlaybackPrefetchService.SelectNextEpisode(current, [SeriesEpisode(1, 1), following, seasoned]));
        Assert.Null(PlaybackPrefetchService.SelectNextEpisode(SeriesEpisode(1, 12), [following]));
    }

    // --- Helper Methods ---

    private Episode SeriesEpisode(int? season, int number) => new()
    {
        Id = Guid.NewGuid(),
        ParentIndexNumber = season,
        IndexNumber = number,
        SeriesId = _seriesId,
        SeriesPresentationUniqueKey = _seriesKey,
        Path = Path.Join(_tempDataPath, $"S{season:D2}E{number:D2}.mkv")
    };

    private void VerifyPrefetches(Episode nextEpisode, Times times)
        => _mockCacheService.Verify(
            s => s.PrepareSubtitleAsync(nextEpisode.Id, It.IsAny<string>(), It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()),
            times);

    private Delegate[] EventHandlers(MethodInfo accessor)
        => [.. _mockSessionManager.Invocations.Where(invocation => invocation.Method.Equals(accessor)).Select(invocation => Assert.IsAssignableFrom<Delegate>(invocation.Arguments[0]))];

    // These void events must finish synchronous delivery before the test continues.
    // Moq's RaiseAsync expects Task/ValueTask handlers and returns null for void handlers.
    private void RaisePlaybackProgressSynchronously(PlaybackProgressEventArgs args)
    {
        _mockSessionManager.Raise(manager => manager.PlaybackProgress += null, this, args);
    }

    private void RaisePlaybackStoppedSynchronously(PlaybackStopEventArgs args)
    {
        _mockSessionManager.Raise(manager => manager.PlaybackStopped += null, this, args);
    }

    // A prefetch is tracked before the event that starts it returns, so afterwards the cache has received every call the events so far cause.
    private Task WaitForPrefetchesAsync()
        => _service.WaitForRunningPrefetchesAsync().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

    private Episode CreateEpisode(int? indexNumber, long? runtimeTicks = 1000)
    {
        var episode = new Episode
        {
            Id = Guid.NewGuid(),
            IndexNumber = indexNumber,
            RunTimeTicks = runtimeTicks,
            ParentIndexNumber = 1,
            SeriesId = _seriesId,
            SeriesPresentationUniqueKey = _seriesKey,
            Path = Path.Join(_tempDataPath, $"EP{indexNumber:D2}.mkv")
        };
        return episode;
    }

    private Episode CreateEpisodeWithSubtitle(int indexNumber)
    {
        var videoName = $"EP{indexNumber:D2}";
        var videoPath = Path.Join(_tempDataPath, videoName + ".mkv");
        var assPath = Path.Join(_tempDataPath, videoName + ".ass");
        File.WriteAllText(videoPath, "video data");
        File.WriteAllText(assPath, "ass data");

        var episode = new Episode
        {
            Id = Guid.NewGuid(),
            IndexNumber = indexNumber,
            ParentIndexNumber = 1,
            SeriesId = _seriesId,
            SeriesPresentationUniqueKey = _seriesKey,
            Path = videoPath,
            RunTimeTicks = 1000
        };
        _subtitles.Record(episode.Id, assPath);
        return episode;
    }

    private Episode CreateEpisodeWithMultipleSubtitles(int indexNumber, int subtitleCount)
    {
        var videoName = $"EP{indexNumber:D2}";
        var videoPath = Path.Join(_tempDataPath, videoName + ".mkv");
        File.WriteAllText(videoPath, "video data");

        string[] langs = ["chs", "cht", "jpn", "eng", "kor"];
        string[] assPaths = [.. langs.Take(subtitleCount).Select(lang => Path.Join(_tempDataPath, $"{videoName}.{lang}.ass"))];
        foreach (var assPath in assPaths)
        {
            File.WriteAllText(assPath, "ass data");
        }

        var episode = new Episode
        {
            Id = Guid.NewGuid(),
            IndexNumber = indexNumber,
            ParentIndexNumber = 1,
            SeriesId = _seriesId,
            SeriesPresentationUniqueKey = _seriesKey,
            Path = videoPath,
            RunTimeTicks = 1000
        };
        _subtitles.Record(episode.Id, assPaths);
        return episode;
    }

    private void SetupNextEpisodeQuery(Episode currentEpisode, Episode nextEpisode)
    {
        _mockLibraryManager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.SeriesPresentationUniqueKey == currentEpisode.SeriesPresentationUniqueKey)))
            .Returns([currentEpisode, nextEpisode]);
    }

    private static PlaybackProgressEventArgs CreateProgressEventArgs(
        BaseItem item,
        long? playbackPositionTicks = null,
        SessionInfo? session = null)
    {
        return new PlaybackProgressEventArgs
        {
            Item = item,
            PlaybackPositionTicks = playbackPositionTicks,
            Session = session
        };
    }

    private static PlaybackStopEventArgs CreateStopEventArgs(
        BaseItem item,
        SessionInfo? session = null)
    {
        return new PlaybackStopEventArgs
        {
            Item = item,
            Session = session
        };
    }

    public void Dispose()
    {
        _service.Dispose();
        if (Directory.Exists(_tempDataPath))
        {
            try
            {
                Directory.Delete(_tempDataPath, true);
            }
            catch (IOException)
            {
                /* Ignore */
            }
            catch (UnauthorizedAccessException)
            {
                /* Ignore */
            }
        }
    }
}
