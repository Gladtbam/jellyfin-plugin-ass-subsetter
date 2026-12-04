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
        string videoPath = Path.Join(_tempDataPath, "new_anime.mkv");
        string assPath = Path.Join(_tempDataPath, "new_anime.ass");

        await File.WriteAllTextAsync(videoPath, "video data", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(assPath, "ass data", TestContext.Current.CancellationToken);

        var video = new Video { Id = itemId, Path = videoPath };
        _subtitles.Record(itemId, assPath);

        await _tracker.StartAsync(TestContext.Current.CancellationToken);

        RaiseItemAddedSynchronously(new ItemChangeEventArgs { Item = video });

        await Task.Delay(100, TestContext.Current.CancellationToken);

        _mockCacheService.Verify(
            s => s.GetOrGenerateSubtitleAsync(itemId, assPath, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Once(),
            "The cache service should be triggered within the background task.");
    }

    [Fact]
    public async Task ProcessItem_ShouldProcessAllAssSubtitles_WhenVideoHasMultipleLanguages()
    {
        var itemId = Guid.NewGuid();
        string videoPath = Path.Join(_tempDataPath, "multi_language.mkv");
        string zhPath = Path.Join(_tempDataPath, "multi_language.zh.ass");
        string enPath = Path.Join(_tempDataPath, "multi_language.en.ass");
        await File.WriteAllTextAsync(videoPath, "video", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(zhPath, "zh", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(enPath, "en", TestContext.Current.CancellationToken);
        _subtitles.Record(itemId, zhPath, enPath);

        int callCount = 0;
        var allProcessed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockCacheService
            .Setup(service => service.GetOrGenerateSubtitleAsync(
                itemId, It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                if (Interlocked.Increment(ref callCount) == 2)
                {
                    allProcessed.TrySetResult(true);
                }
            })
            .ReturnsAsync((Guid _, string path, int _, int _, CancellationToken _) => new SubtitleResult(path, "text/x-ssa", true));

        await _tracker.StartAsync(TestContext.Current.CancellationToken);
        RaiseItemAddedSynchronously(new ItemChangeEventArgs { Item = new Video { Id = itemId, Path = videoPath } });

        await allProcessed.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        _mockCacheService.Verify(
            service => service.GetOrGenerateSubtitleAsync(itemId, zhPath, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Once);
        _mockCacheService.Verify(
            service => service.GetOrGenerateSubtitleAsync(itemId, enPath, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ProcessItem_ShouldContinueWithRemainingSubtitle_WhenOneSubtitleFails()
    {
        var itemId = Guid.NewGuid();
        string videoPath = Path.Join(_tempDataPath, "continue.mkv");
        string failingPath = Path.Join(_tempDataPath, "continue.ass");
        string remainingPath = Path.Join(_tempDataPath, "continue.en.ass");
        await File.WriteAllTextAsync(videoPath, "video", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(failingPath, "fail", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(remainingPath, "continue", TestContext.Current.CancellationToken);
        _subtitles.Record(itemId, failingPath, remainingPath);

        var remainingProcessed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockCacheService
            .Setup(service => service.GetOrGenerateSubtitleAsync(
                itemId, failingPath, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("test failure"));
        _mockCacheService
            .Setup(service => service.GetOrGenerateSubtitleAsync(
                itemId, remainingPath, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback(() => remainingProcessed.TrySetResult(true))
            .ReturnsAsync(new SubtitleResult(remainingPath, "text/x-ssa", true));

        await _tracker.StartAsync(TestContext.Current.CancellationToken);
        RaiseItemAddedSynchronously(new ItemChangeEventArgs { Item = new Video { Id = itemId, Path = videoPath } });

        await remainingProcessed.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        _mockCacheService.Verify(
            service => service.GetOrGenerateSubtitleAsync(itemId, failingPath, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Once);
        _mockCacheService.Verify(
            service => service.GetOrGenerateSubtitleAsync(itemId, remainingPath, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public void ProcessItem_ShouldDoNothing_WhenAutoScanIsDisabled()
    {
        _config.EnableAutoScanProcessing = false;

        var video = new Video { Id = Guid.NewGuid(), Path = "dummy.mkv" };

        RaiseItemAddedSynchronously(new ItemChangeEventArgs { Item = video });

        Thread.Sleep(50);
        _mockCacheService.Verify(
            s => s.GetOrGenerateSubtitleAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ProcessItem_ShouldProcessEveryItem_WhenABulkScanOutrunsTheConsumer()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        Video[] videos = await Task.WhenAll(Enumerable.Range(0, 300).Select(index => CreateVideoAsync($"bulk-{index:D3}")));
        var processed = new ConcurrentDictionary<Guid, byte>();
        var allProcessed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockCacheService
            .Setup(service => service.GetOrGenerateSubtitleAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, int, int, CancellationToken>((itemId, _, _, _, _) =>
            {
                if (processed.TryAdd(itemId, 0) && processed.Count == videos.Length + 1)
                {
                    allProcessed.TrySetResult();
                }
            })
            .ReturnsAsync((Guid _, string path, int _, int _, CancellationToken _) => new SubtitleResult(path, "text/x-ssa", true));
        Video blocker = await CreateVideoAsync("blocker");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<SubtitleResult> release = BlockOn(blocker, started, processed);

        await _tracker.StartAsync(token);
        RaiseItemAddedSynchronously(new ItemChangeEventArgs { Item = blocker });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        foreach (Video video in videos)
        {
            RaiseItemAddedSynchronously(new ItemChangeEventArgs { Item = video });
        }

        release.SetResult(new SubtitleResult(string.Empty, "text/x-ssa", true));
        await allProcessed.Task.WaitAsync(TimeSpan.FromSeconds(10), token);

        Assert.All(videos, video => Assert.True(processed.ContainsKey(video.Id)));
    }

    [Fact]
    public async Task ProcessItem_ShouldProcessAWaitingItemOnceWithItsLatestState()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        Video blocker = await CreateVideoAsync("blocker");
        Video waiting = await CreateVideoAsync("waiting");
        Video sentinel = await CreateVideoAsync("sentinel");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<SubtitleResult> release = BlockOn(blocker, started);
        Task sentinelProcessed = SignalOn(sentinel);

        await _tracker.StartAsync(token);
        RaiseItemAddedSynchronously(new ItemChangeEventArgs { Item = blocker });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        RaiseItemAddedSynchronously(new ItemChangeEventArgs { Item = waiting });
        foreach (int width in new[] { 1280, 1600, 1920 })
        {
            // Probing and metadata refreshes raise further updates while the item still waits.
            Video updated = new() { Id = waiting.Id, Path = waiting.Path, Width = width, Height = width * 9 / 16 };
            RaiseItemUpdatedSynchronously(new ItemChangeEventArgs { Item = updated });
        }

        RaiseItemAddedSynchronously(new ItemChangeEventArgs { Item = sentinel });
        release.SetResult(new SubtitleResult(string.Empty, "text/x-ssa", true));
        await sentinelProcessed.WaitAsync(TimeSpan.FromSeconds(5), token);

        _mockCacheService.Verify(
            service => service.GetOrGenerateSubtitleAsync(waiting.Id, It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Once);
        _mockCacheService.Verify(
            service => service.GetOrGenerateSubtitleAsync(waiting.Id, AssPath(waiting), 1920, 1080, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ProcessItem_ShouldProcessAgain_WhenUpdatedWhileBeingProcessed()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        Video blocker = await CreateVideoAsync("blocker");
        Video sentinel = await CreateVideoAsync("sentinel");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<SubtitleResult> release = BlockOn(blocker, started);
        Task sentinelProcessed = SignalOn(sentinel);

        await _tracker.StartAsync(token);
        RaiseItemAddedSynchronously(new ItemChangeEventArgs { Item = blocker });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        RaiseItemUpdatedSynchronously(new ItemChangeEventArgs { Item = blocker });
        RaiseItemAddedSynchronously(new ItemChangeEventArgs { Item = sentinel });
        release.SetResult(new SubtitleResult(string.Empty, "text/x-ssa", true));
        await sentinelProcessed.WaitAsync(TimeSpan.FromSeconds(5), token);

        _mockCacheService.Verify(
            service => service.GetOrGenerateSubtitleAsync(blocker.Id, AssPath(blocker), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    private static string AssPath(Video video) => Path.ChangeExtension(video.Path, ".ass");

    private async Task<Video> CreateVideoAsync(string name)
    {
        string videoPath = Path.Join(_tempDataPath, name + ".mkv");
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
            .Setup(service => service.GetOrGenerateSubtitleAsync(
                video.Id, It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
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
            .Setup(service => service.GetOrGenerateSubtitleAsync(
                video.Id, It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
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
