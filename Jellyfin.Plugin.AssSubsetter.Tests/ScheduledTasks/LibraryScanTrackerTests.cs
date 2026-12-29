using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Configuration;
using Jellyfin.Plugin.AssSubsetter.Models;
using Jellyfin.Plugin.AssSubsetter.ScheduledTasks;
using Jellyfin.Plugin.AssSubsetter.Services;
using Jellyfin.Plugin.AssSubsetter.Tests.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AssSubsetter.Tests.ScheduledTasks;

public sealed class LibraryScanTrackerTests : IDisposable
{
    private readonly string _tempDataPath;
    private readonly Mock<ILibraryManager> _mockLibraryManager;
    private readonly Mock<SubtitleCacheService> _mockCacheService;
    private readonly PluginConfiguration _config;
    private readonly RecordedSubtitleStreams _subtitles = new();
    private readonly LibraryScanTracker _tracker;

    public LibraryScanTrackerTests()
    {
        _tempDataPath = Path.Join(Path.GetTempPath(), "TrackerTests_" + Path.GetRandomFileName());
        Directory.CreateDirectory(_tempDataPath);

        _config = new PluginConfiguration { EnableAutoScanProcessing = true };

        _mockLibraryManager = new Mock<ILibraryManager>();
        _mockCacheService = new Mock<SubtitleCacheService>(
            (Func<PluginConfiguration>)(() => _config), null!, null!, _tempDataPath, new NullLogger<SubtitleCacheService>());

        _tracker = new LibraryScanTracker(
            _mockLibraryManager.Object, _mockCacheService.Object, _subtitles.Resolver, () => _config, new NullLogger<LibraryScanTracker>());
    }

    [Fact]
    public async Task ProcessItem_ShouldTriggerCacheService_WhenVideoAddedAndSubtitleExists()
    {
        var itemId = Guid.NewGuid();
        var videoPath = Path.Join(_tempDataPath, "new_anime.mkv");
        var assPath = Path.Join(_tempDataPath, "new_anime.ass");

        await File.WriteAllTextAsync(videoPath, "video data", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(assPath, "ass data", TestContext.Current.CancellationToken);

        var video = new Video { Id = itemId, Path = videoPath };
        _subtitles.Record(itemId, assPath);
        var processed = SignalOn(video);

        await _tracker.StartAsync(TestContext.Current.CancellationToken);

        RaiseItemAddedSynchronously(new ItemChangeEventArgs { Item = video });

        await processed.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        _mockCacheService.Verify(
            s => s.PrepareLibrarySubtitleAsync(itemId, assPath, It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()),
            Times.Once(),
            "The cache service should be triggered within the background task.");
    }

    [Fact]
    public async Task ProcessItem_ShouldProcessAllAssSubtitles_WhenVideoHasMultipleLanguages()
    {
        var itemId = Guid.NewGuid();
        var videoPath = Path.Join(_tempDataPath, "multi_language.mkv");
        var zhPath = Path.Join(_tempDataPath, "multi_language.zh.ass");
        var enPath = Path.Join(_tempDataPath, "multi_language.en.ass");
        await File.WriteAllTextAsync(videoPath, "video", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(zhPath, "zh", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(enPath, "en", TestContext.Current.CancellationToken);
        _subtitles.Record(itemId, zhPath, enPath);

        var callCount = 0;
        var allProcessed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockCacheService
            .Setup(service => service.PrepareLibrarySubtitleAsync(
                itemId, It.IsAny<string>(), It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                if (Interlocked.Increment(ref callCount) == 2)
                {
                    allProcessed.TrySetResult(true);
                }
            })
            .ReturnsAsync((Guid _, string path, VideoGeometry _, CancellationToken _) => new SubtitleResult(path, "text/x-ssa", true));

        await _tracker.StartAsync(TestContext.Current.CancellationToken);
        RaiseItemAddedSynchronously(new ItemChangeEventArgs { Item = new Video { Id = itemId, Path = videoPath } });

        await allProcessed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        _mockCacheService.Verify(
            service => service.PrepareLibrarySubtitleAsync(itemId, zhPath, It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()),
            Times.Once);
        _mockCacheService.Verify(
            service => service.PrepareLibrarySubtitleAsync(itemId, enPath, It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ProcessItem_ShouldContinueWithRemainingSubtitle_WhenOneSubtitleFails()
    {
        var itemId = Guid.NewGuid();
        var videoPath = Path.Join(_tempDataPath, "continue.mkv");
        var failingPath = Path.Join(_tempDataPath, "continue.ass");
        var remainingPath = Path.Join(_tempDataPath, "continue.en.ass");
        await File.WriteAllTextAsync(videoPath, "video", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(failingPath, "fail", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(remainingPath, "continue", TestContext.Current.CancellationToken);
        _subtitles.Record(itemId, failingPath, remainingPath);

        var remainingProcessed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockCacheService
            .Setup(service => service.PrepareLibrarySubtitleAsync(
                itemId, failingPath, It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("test failure"));
        _mockCacheService
            .Setup(service => service.PrepareLibrarySubtitleAsync(
                itemId, remainingPath, It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()))
            .Callback(() => remainingProcessed.TrySetResult(true))
            .ReturnsAsync(new SubtitleResult(remainingPath, "text/x-ssa", true));

        await _tracker.StartAsync(TestContext.Current.CancellationToken);
        RaiseItemAddedSynchronously(new ItemChangeEventArgs { Item = new Video { Id = itemId, Path = videoPath } });

        await remainingProcessed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        _mockCacheService.Verify(
            service => service.PrepareLibrarySubtitleAsync(itemId, failingPath, It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()),
            Times.Once);
        _mockCacheService.Verify(
            service => service.PrepareLibrarySubtitleAsync(itemId, remainingPath, It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ProcessItem_ShouldDoNothing_WhenAutoScanIsDisabled()
    {
        var token = TestContext.Current.CancellationToken;
        var ignored = await CreateVideoAsync("ignored");
        var sentinel = await CreateVideoAsync("sentinel");
        var sentinelProcessed = SignalOn(sentinel);

        await _tracker.StartAsync(token);
        _config.EnableAutoScanProcessing = false;
        RaiseItemAddedSynchronously(new ItemChangeEventArgs { Item = ignored });

        // Enabled again only for the sentinel, which would be processed after the ignored item had it been queued.
        _config.EnableAutoScanProcessing = true;
        RaiseItemAddedSynchronously(new ItemChangeEventArgs { Item = sentinel });
        await sentinelProcessed.WaitAsync(TimeSpan.FromSeconds(5), token);

        _mockCacheService.Verify(
            s => s.PrepareLibrarySubtitleAsync(ignored.Id, It.IsAny<string>(), It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ProcessItem_ShouldProcessEveryItem_WhenABulkScanOutrunsTheConsumer()
    {
        var token = TestContext.Current.CancellationToken;
        var videos = await Task.WhenAll(Enumerable.Range(0, 300).Select(index => CreateVideoAsync($"bulk-{index:D3}")));
        var processed = new ConcurrentDictionary<Guid, byte>();
        var allProcessed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockCacheService
            .Setup(service => service.PrepareLibrarySubtitleAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, VideoGeometry, CancellationToken>((itemId, _, _, _) =>
            {
                if (processed.TryAdd(itemId, 0) && processed.Count == videos.Length + 1)
                {
                    allProcessed.TrySetResult();
                }
            })
            .ReturnsAsync((Guid _, string path, VideoGeometry _, CancellationToken _) => new SubtitleResult(path, "text/x-ssa", true));
        var blocker = await CreateVideoAsync("blocker");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = BlockOn(blocker, started, processed);

        await _tracker.StartAsync(token);
        RaiseItemAddedSynchronously(new ItemChangeEventArgs { Item = blocker });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        foreach (var video in videos)
        {
            RaiseItemAddedSynchronously(new ItemChangeEventArgs { Item = video });
        }

        release.SetResult(new SubtitleResult(string.Empty, "text/x-ssa", true));
        await allProcessed.Task.WaitAsync(TimeSpan.FromSeconds(10), token);

        Assert.All(videos, video => Assert.True(processed.ContainsKey(video.Id)));
    }

    [Fact]
    public async Task ProcessItem_ShouldPrepareTheSupForTheVideosPixelShape()
    {
        var video = await CreateVideoAsync("anamorphic");
        video.Width = 1440;
        video.Height = 1080;
        _subtitles.RecordAnamorphicVideo(video.Id);
        var processed = SignalOn(video);

        await _tracker.StartAsync(TestContext.Current.CancellationToken);
        RaiseItemAddedSynchronously(new ItemChangeEventArgs { Item = video });
        await processed.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // The same geometry playback asks for, so the scan prepares the entry playback will hit.
        _mockCacheService.Verify(
            service => service.PrepareLibrarySubtitleAsync(video.Id, AssPath(video), new VideoGeometry(1440, 1080, 4.0 / 3), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ProcessItem_ShouldProcessAWaitingItemOnceWithItsLatestState()
    {
        var token = TestContext.Current.CancellationToken;
        var blocker = await CreateVideoAsync("blocker");
        var waiting = await CreateVideoAsync("waiting");
        var sentinel = await CreateVideoAsync("sentinel");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = BlockOn(blocker, started);
        var sentinelProcessed = SignalOn(sentinel);

        await _tracker.StartAsync(token);
        RaiseItemAddedSynchronously(new ItemChangeEventArgs { Item = blocker });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        RaiseItemAddedSynchronously(new ItemChangeEventArgs { Item = waiting });
        foreach (var width in new[] { 1280, 1600, 1920 })
        {
            // Probing and metadata refreshes raise further updates while the item still waits.
            Video updated = new() { Id = waiting.Id, Path = waiting.Path, Width = width, Height = width * 9 / 16 };
            RaiseItemUpdatedSynchronously(new ItemChangeEventArgs { Item = updated });
        }

        RaiseItemAddedSynchronously(new ItemChangeEventArgs { Item = sentinel });
        release.SetResult(new SubtitleResult(string.Empty, "text/x-ssa", true));
        await sentinelProcessed.WaitAsync(TimeSpan.FromSeconds(5), token);

        _mockCacheService.Verify(
            service => service.PrepareLibrarySubtitleAsync(waiting.Id, It.IsAny<string>(), It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()),
            Times.Once);
        _mockCacheService.Verify(
            service => service.PrepareLibrarySubtitleAsync(waiting.Id, AssPath(waiting), new VideoGeometry(1920, 1080), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ProcessItem_ShouldProcessAgain_WhenUpdatedWhileBeingProcessed()
    {
        var token = TestContext.Current.CancellationToken;
        var blocker = await CreateVideoAsync("blocker");
        var sentinel = await CreateVideoAsync("sentinel");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = BlockOn(blocker, started);
        var sentinelProcessed = SignalOn(sentinel);

        await _tracker.StartAsync(token);
        RaiseItemAddedSynchronously(new ItemChangeEventArgs { Item = blocker });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        RaiseItemUpdatedSynchronously(new ItemChangeEventArgs { Item = blocker });
        RaiseItemAddedSynchronously(new ItemChangeEventArgs { Item = sentinel });
        release.SetResult(new SubtitleResult(string.Empty, "text/x-ssa", true));
        await sentinelProcessed.WaitAsync(TimeSpan.FromSeconds(5), token);

        _mockCacheService.Verify(
            service => service.PrepareLibrarySubtitleAsync(blocker.Id, AssPath(blocker), It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    private static string AssPath(Video video) => Path.ChangeExtension(video.Path, ".ass");

    private async Task<Video> CreateVideoAsync(string name)
    {
        var videoPath = Path.Join(_tempDataPath, name + ".mkv");
        await File.WriteAllTextAsync(videoPath, "video", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.ChangeExtension(videoPath, ".ass"), "ass", TestContext.Current.CancellationToken);
        var video = new Video { Id = Guid.NewGuid(), Path = videoPath };
        _subtitles.Record(video.Id, Path.ChangeExtension(videoPath, ".ass"));
        return video;
    }

    // Holds the consumer inside this item until the returned source completes.
    private TaskCompletionSource<SubtitleResult> BlockOn(Video video, TaskCompletionSource started, ConcurrentDictionary<Guid, byte>? processed = null)
    {
        var release = new TaskCompletionSource<SubtitleResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockCacheService
            .Setup(service => service.PrepareLibrarySubtitleAsync(
                video.Id, It.IsAny<string>(), It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                processed?.TryAdd(video.Id, 0);
                started.TrySetResult();
                return release.Task;
            });
        return release;
    }

    // The consumer is sequential, so once this item is processed every item queued before it has been too.
    private Task SignalOn(Video video)
    {
        var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockCacheService
            .Setup(service => service.PrepareLibrarySubtitleAsync(
                video.Id, It.IsAny<string>(), It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()))
            .Callback(() => processed.TrySetResult())
            .ReturnsAsync(new SubtitleResult(AssPath(video), "text/x-ssa", true));
        return processed.Task;
    }

    // ItemAdded uses void handlers; Moq RaiseAsync only supports handlers returning Task or ValueTask.
    private void RaiseItemAddedSynchronously(ItemChangeEventArgs args)
        => _mockLibraryManager.Raise(manager => manager.ItemAdded += null, this, args);

    private void RaiseItemUpdatedSynchronously(ItemChangeEventArgs args)
        => _mockLibraryManager.Raise(manager => manager.ItemUpdated += null, this, args);

    public void Dispose()
    {
        _tracker.Dispose();
        if (Directory.Exists(_tempDataPath))
        {
            Directory.Delete(_tempDataPath, true);
        }
    }
}
