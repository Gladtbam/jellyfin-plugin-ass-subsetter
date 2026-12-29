using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Configuration;
using Jellyfin.Plugin.AssSubsetter.Core;
using Jellyfin.Plugin.AssSubsetter.Core.Script;
using Jellyfin.Plugin.AssSubsetter.Helpers;
using Jellyfin.Plugin.AssSubsetter.Models;
using Jellyfin.Plugin.AssSubsetter.Services;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Services;

[Collection("PluginInstance")]
public sealed class SubtitleCacheServiceSupTests : IDisposable
{
    // Far more requests than the SUP queue holds, so a test that never fills it fails instead of looping forever.
    private const int MaximumRequests = 10_000;

    private readonly string _tempDataPath;
    private readonly string _customCachePath;
    private readonly PluginConfiguration _config;
    private readonly RuntimeFontLibraryFixture _fontLibrary;
    private readonly SubtitleCacheService _cacheService;

    public SubtitleCacheServiceSupTests()
    {
        _tempDataPath = Path.Join(Path.GetTempPath(), "SubtitleCacheSupTests_" + Path.GetRandomFileName());
        _customCachePath = Path.Join(_tempDataPath, "Cache");
        Directory.CreateDirectory(_tempDataPath);
        Directory.CreateDirectory(_customCachePath);

        var mockPaths = new Mock<MediaBrowser.Common.Configuration.IApplicationPaths>();
        mockPaths.Setup(p => p.DataPath).Returns(_tempDataPath);
        mockPaths.Setup(p => p.PluginsPath).Returns(_tempDataPath);
        var mockConfigManager = new Mock<MediaBrowser.Controller.Configuration.IServerConfigurationManager>();
        mockConfigManager.Setup(c => c.Configuration).Returns(new MediaBrowser.Model.Configuration.ServerConfiguration());
        _ = new Plugin(mockPaths.Object, new Mock<MediaBrowser.Model.Serialization.IXmlSerializer>().Object, mockConfigManager.Object);

        _config = new PluginConfiguration
        {
            SubtitleMode = SubtitleProcessingMode.ConvertToSup,
            MaxCacheSizeMB = 100,
            FallbackToOriginalOnError = true,
        };

        _fontLibrary = new RuntimeFontLibraryFixture();
        var assParser = new AssDocumentParser();
        var assProcessor = new AssProcessor(_fontLibrary.Library, assParser, new NullLogger<AssProcessor>());

        // Use null converter — tests that need converter will use Mock<SubtitleCacheService>
        _cacheService = new SubtitleCacheService(
            () => _config,
            assProcessor,
            null,
            _customCachePath,
            new NullLogger<SubtitleCacheService>());
    }

    [Fact]
    public async Task GetOrGenerateSubtitleAsync_ShouldReturnSupPath_WhenCacheHit()
    {
        // Arrange
        var itemId = Guid.NewGuid();
        var originalAssPath = Path.Join(_tempDataPath, "test_subtitle.ass");
        await File.WriteAllTextAsync(originalAssPath, "mock source data", TestContext.Current.CancellationToken);

        // Pre-create the expected SUP cache file
        var fingerprint = SubtitleCacheFingerprint.Create(
            originalAssPath,
            SubtitleProcessingMode.ConvertToSup,
            width: 1920,
            height: 1080,
            frameRate: _config.AssToSupFrameRate);
        var expectedSupPath = Path.Join(_customCachePath, $"{itemId:N}_{fingerprint}.sup");
        await File.WriteAllTextAsync(expectedSupPath, "mock sup data", TestContext.Current.CancellationToken);

        // Act
        var result = await _cacheService.GetOrGenerateSubtitleAsync(
            itemId, originalAssPath, 1920, 1080, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(expectedSupPath, result.Path);
        Assert.True(result.IsReady, "Should indicate the returned path is ready.");
        Assert.Equal("application/octet-stream", result.ContentType);
    }

    [Fact]
    public async Task GetOrGenerateSubtitleAsync_ShouldNotReuseSupCache_WhenRenderingParametersChange()
    {
        var itemId = Guid.NewGuid();
        var originalAssPath = Path.Join(_tempDataPath, "rendering_parameters.ass");
        await File.WriteAllTextAsync(originalAssPath, "mock source data", TestContext.Current.CancellationToken);
        var fingerprint = SubtitleCacheFingerprint.Create(
            originalAssPath,
            SubtitleProcessingMode.ConvertToSup,
            width: 1920,
            height: 1080,
            frameRate: 24);
        var cachedSupPath = Path.Join(_customCachePath, $"{itemId:N}_{fingerprint}.sup");
        await File.WriteAllTextAsync(cachedSupPath, "mock sup data", TestContext.Current.CancellationToken);

        var widthChanged = await _cacheService.GetOrGenerateSubtitleAsync(
            itemId,
            originalAssPath,
            1280,
            1080,
            TestContext.Current.CancellationToken);

        _config.AssToSupFrameRate = 30;
        var frameRateChanged = await _cacheService.GetOrGenerateSubtitleAsync(
            itemId,
            originalAssPath,
            1920,
            1080,
            TestContext.Current.CancellationToken);

        Assert.Equal(originalAssPath, widthChanged.Path);
        Assert.False(widthChanged.IsReady);
        Assert.Equal(originalAssPath, frameRateChanged.Path);
        Assert.False(frameRateChanged.IsReady);
    }

    [Fact]
    public async Task GetOrGenerateSubtitleAsync_ShouldReturnAssPathAsFallback_WhenCacheMiss()
    {
        // Arrange — no SUP file exists
        var itemId = Guid.NewGuid();
        var originalAssPath = Path.Join(_tempDataPath, "no_cache.ass");

        // Act
        var result = await _cacheService.GetOrGenerateSubtitleAsync(
            itemId, originalAssPath, 1920, 1080, TestContext.Current.CancellationToken);

        // Assert — should fall back to original ASS
        Assert.Equal(originalAssPath, result.Path);
        Assert.False(result.IsReady, "Should indicate the returned path is NOT ready.");
        Assert.Equal("text/x-ssa", result.ContentType);
    }

    [Fact]
    public async Task GetOrGenerateSubtitleAsync_ShouldDedup_WhenCalledTwiceForSameItem()
    {
        var token = TestContext.Current.CancellationToken;
        var itemId = Guid.NewGuid();
        var sentinelId = Guid.NewGuid();
        var itemCalls = 0;
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sentinelRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = CreateService();
        using var lifetime = service.Object;
        SetupConversion(service)
            .Returns(async (Guid id, string path, VideoGeometry video, Func<bool> isWanted, CancellationToken cancellationToken) =>
            {
                if (id == sentinelId)
                {
                    sentinelRan.TrySetResult();
                }
                else if (Interlocked.Increment(ref itemCalls) == 1)
                {
                    // The first conversion holds one of the two workers until the service stops.
                    firstStarted.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }

                return string.Empty;
            });
        var source = Path.Join(_tempDataPath, "dedup_test.ass");
        var sentinelSource = Path.Join(_tempDataPath, "dedup_sentinel.ass");
        await File.WriteAllTextAsync(source, "source", token);
        await File.WriteAllTextAsync(sentinelSource, "sentinel", token);

        await lifetime.GetOrGenerateSubtitleAsync(itemId, source, 1920, 1080, token);
        await lifetime.GetOrGenerateSubtitleAsync(itemId, source, 1920, 1080, token);
        await lifetime.GetOrGenerateSubtitleAsync(sentinelId, sentinelSource, 1920, 1080, token);

        // Jobs leave the queue in order and only the other worker is free, so a duplicate queued ahead of the
        // sentinel would have run before it.
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        await sentinelRan.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.Equal(1, Volatile.Read(ref itemCalls));
    }

    [Fact]
    public async Task GetOrGenerateSubtitleAsync_ShouldAllowRetrigger_AfterCompletion()
    {
        var token = TestContext.Current.CancellationToken;
        using var calls = new SemaphoreSlim(0);
        var service = CreateService();
        using var lifetime = service.Object;
        SetupConversion(service)
            .Returns(async (Guid id, string path, VideoGeometry video, Func<bool> isWanted, CancellationToken cancellationToken) =>
            {
                calls.Release();
                await Task.Yield();
                return string.Empty;
            });
        var itemId = Guid.NewGuid();
        var source = Path.Join(_tempDataPath, "retrigger_test.ass");
        await File.WriteAllTextAsync(source, "source", token);

        await lifetime.GetOrGenerateSubtitleAsync(itemId, source, 1920, 1080, token);
        Assert.True(await calls.WaitAsync(TimeSpan.FromSeconds(5), token));
        await WaitUntilIdleAsync(lifetime);

        await lifetime.GetOrGenerateSubtitleAsync(itemId, source, 1920, 1080, token);
        Assert.True(await calls.WaitAsync(TimeSpan.FromSeconds(5), token));
        await WaitUntilIdleAsync(lifetime);
        Assert.Equal(0, calls.CurrentCount);
    }

    [Fact]
    public async Task StopAsync_ShouldCancelAndAwaitBackgroundSupConversion()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken observedToken = default;
        var mockCacheService = CreateService();
        SetupConversion(mockCacheService)
            .Returns(async (Guid id, string path, VideoGeometry video, Func<bool> isWanted, CancellationToken cancellationToken) =>
            {
                observedToken = cancellationToken;
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return string.Empty;
            });
        var source = Path.Join(_tempDataPath, "lifecycle.ass");
        await File.WriteAllTextAsync(source, "source", TestContext.Current.CancellationToken);

        await mockCacheService.Object.StartAsync(TestContext.Current.CancellationToken);
        await mockCacheService.Object.GetOrGenerateSubtitleAsync(
            Guid.NewGuid(),
            source,
            1920,
            1080,
            TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(TestContext.Current.CancellationToken);

        await mockCacheService.Object.StopAsync(TestContext.Current.CancellationToken);

        Assert.True(observedToken.IsCancellationRequested);
        Assert.Equal(0, mockCacheService.Object.ActiveBackgroundConversionCount);
    }

    [Fact]
    public async Task GetOrGenerateSubtitleAsync_ShouldConvertDifferentVersionsOfSameItemConcurrently()
    {
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedCount = 0;
        var mockCacheService = CreateService();
        SetupConversion(mockCacheService)
            .Returns(async (Guid id, string path, VideoGeometry video, Func<bool> isWanted, CancellationToken cancellationToken) =>
            {
                if (Interlocked.Increment(ref startedCount) == 2)
                {
                    bothStarted.TrySetResult();
                }

                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return string.Empty;
            });
        var itemId = Guid.NewGuid();
        var firstSource = Path.Join(_tempDataPath, "first-version.ass");
        var secondSource = Path.Join(_tempDataPath, "second-version.ass");
        await File.WriteAllTextAsync(firstSource, "first", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(secondSource, "second", TestContext.Current.CancellationToken);

        await mockCacheService.Object.StartAsync(TestContext.Current.CancellationToken);
        await mockCacheService.Object.GetOrGenerateSubtitleAsync(itemId, firstSource, 1920, 1080, TestContext.Current.CancellationToken);
        await mockCacheService.Object.GetOrGenerateSubtitleAsync(itemId, secondSource, 1920, 1080, TestContext.Current.CancellationToken);
        await bothStarted.Task.WaitAsync(TestContext.Current.CancellationToken);

        await mockCacheService.Object.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, startedCount);
        Assert.Equal(0, mockCacheService.Object.ActiveBackgroundConversionCount);
    }

    [Fact]
    public async Task BackgroundQueueLimitsRunningConversionsAndCancelsPendingWork()
    {
        var startedCount = 0;
        var twoStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = CreateService();
        using var lifetime = service.Object;
        SetupConversion(service)
            .Returns(async (Guid id, string path, VideoGeometry video, Func<bool> isWanted, CancellationToken token) =>
            {
                if (Interlocked.Increment(ref startedCount) == 2)
                {
                    twoStarted.TrySetResult();
                }

                await Task.Delay(Timeout.Infinite, token);
                return string.Empty;
            });
        var source = Path.Join(_tempDataPath, "bounded.ass");
        await File.WriteAllTextAsync(source, "plain", TestContext.Current.CancellationToken);
        for (var index = 0; index < 3; index++)
        {
            var result = await lifetime.GetOrGenerateSubtitleAsync(Guid.NewGuid(), source, cancellationToken: TestContext.Current.CancellationToken);
            Assert.False(result.IsReady);
        }

        await twoStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(3, lifetime.ActiveBackgroundConversionCount);
        Assert.Equal(2, Volatile.Read(ref startedCount));
        await lifetime.StopAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, lifetime.ActiveBackgroundConversionCount);
        Assert.Equal(2, startedCount);
    }

    [Fact]
    public async Task GetOrGenerateSubtitleAsync_ShouldWaitForSup_WhenWaitIsEnabled()
    {
        _config.WaitForSupConversion = true;
        var itemId = Guid.NewGuid();
        var source = Path.Join(_tempDataPath, "wait_for_sup.ass");
        await File.WriteAllTextAsync(source, "plain", TestContext.Current.CancellationToken);
        var supPath = ExpectedSupPath(itemId, source);
        var service = CreateService();
        using var lifetime = service.Object;
        SetupConversion(service)
            .Returns(async (Guid id, string path, VideoGeometry video, Func<bool> isWanted, CancellationToken token) =>
            {
                await File.WriteAllTextAsync(supPath, "sup", token);
                return supPath;
            });

        var result = await lifetime.GetOrGenerateSubtitleAsync(itemId, source, 1920, 1080, TestContext.Current.CancellationToken);

        Assert.Equal(supPath, result.Path);
        Assert.True(result.IsReady);
        Assert.Equal("application/octet-stream", result.ContentType);
        Assert.Equal(0, lifetime.ActiveBackgroundConversionCount);
    }

    [Fact]
    public async Task WaitedSupConversion_IsServedUnderTheIdentityItWasMadeFor()
    {
        // The source, or the published fonts, can change while the conversion waits in the queue.
        var token = TestContext.Current.CancellationToken;
        _config.WaitForSupConversion = true;
        var itemId = Guid.NewGuid();
        var source = Path.Join(_tempDataPath, "changed_while_queued.ass");
        await File.WriteAllTextAsync(source, "plain", token);
        var requestedPath = ExpectedSupPath(itemId, source);
        var service = CreateService();
        using var lifetime = service.Object;
        SetupConversion(service)
            .Returns(async (Guid id, string path, VideoGeometry video, Func<bool> isWanted, CancellationToken cancellationToken) =>
            {
                await File.WriteAllTextAsync(source, "edited while queued", cancellationToken);
                await File.WriteAllTextAsync(ExpectedSupPath(itemId, source), "sup", cancellationToken);
                return ExpectedSupPath(itemId, source);
            });

        var result = await lifetime.GetOrGenerateSubtitleAsync(itemId, source, 1920, 1080, token);

        Assert.True(result.IsReady);
        Assert.NotEqual(requestedPath, result.Path);
        Assert.Equal(ExpectedSupPath(itemId, source), result.Path);
    }

    [Fact]
    public async Task WaitedSupConversion_KeepsRunningAndIsCached_WhenTheClientGivesUp()
    {
        // nginx and mpv give up after 60 seconds, which is shorter than many conversions.
        var token = TestContext.Current.CancellationToken;
        _config.WaitForSupConversion = true;
        var itemId = Guid.NewGuid();
        var source = Path.Join(_tempDataPath, "abandoned_wait.ass");
        await File.WriteAllTextAsync(source, "plain", token);
        var supPath = ExpectedSupPath(itemId, source);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var conversionToken = CancellationToken.None;
        var calls = 0;
        var service = CreateService();
        using var lifetime = service.Object;
        SetupConversion(service)
            .Returns(async (Guid id, string path, VideoGeometry video, Func<bool> isWanted, CancellationToken cancellationToken) =>
            {
                Interlocked.Increment(ref calls);
                conversionToken = cancellationToken;
                started.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
                await File.WriteAllTextAsync(supPath, "sup", cancellationToken);
                return supPath;
            });

        using var client = CancellationTokenSource.CreateLinkedTokenSource(token);
        var request = lifetime.GetOrGenerateSubtitleAsync(itemId, source, 1920, 1080, client.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        await client.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(TimeSpan.FromSeconds(5), token));
        Assert.False(conversionToken.IsCancellationRequested);
        release.TrySetResult();
        await WaitUntilIdleAsync(lifetime);
        var retry = await lifetime.GetOrGenerateSubtitleAsync(itemId, source, 1920, 1080, token);
        Assert.True(retry.IsReady);
        Assert.Equal(supPath, retry.Path);
        Assert.Equal(1, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task WaitedSupRequests_ShareOneConversion()
    {
        var token = TestContext.Current.CancellationToken;
        _config.WaitForSupConversion = true;
        var itemId = Guid.NewGuid();
        var source = Path.Join(_tempDataPath, "shared_wait.ass");
        await File.WriteAllTextAsync(source, "plain", token);
        var supPath = ExpectedSupPath(itemId, source);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var service = CreateService();
        using var lifetime = service.Object;
        SetupConversion(service)
            .Returns(async (Guid id, string path, VideoGeometry video, Func<bool> isWanted, CancellationToken cancellationToken) =>
            {
                Interlocked.Increment(ref calls);
                started.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
                await File.WriteAllTextAsync(supPath, "sup", cancellationToken);
                return supPath;
            });

        var first = lifetime.GetOrGenerateSubtitleAsync(itemId, source, 1920, 1080, token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        var second = lifetime.GetOrGenerateSubtitleAsync(itemId, source, 1920, 1080, token);
        Assert.False(second.IsCompleted);
        release.TrySetResult();

        var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.All(results, result =>
        {
            Assert.True(result.IsReady);
            Assert.Equal(supPath, result.Path);
        });
        Assert.Equal(1, Volatile.Read(ref calls));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WaitedSupRequest_GetsConfiguredFallbackAtOnce_WhenQueueIsFull(bool fallbackEnabled)
    {
        var token = TestContext.Current.CancellationToken;
        var service = CreateService();
        using var lifetime = service.Object;
        var started = 0;
        var workersBusy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SetupConversion(service)
            .Returns(async (Guid id, string path, VideoGeometry video, Func<bool> isWanted, CancellationToken cancellationToken) =>
            {
                if (Interlocked.Increment(ref started) == 2)
                {
                    workersBusy.TrySetResult();
                }

                await Task.Delay(Timeout.Infinite, cancellationToken);
                return string.Empty;
            });
        var source = Path.Join(_tempDataPath, "waited_queue_full.ass");
        await File.WriteAllTextAsync(source, "plain", token);

        // Conversions that never finish fill the queue until one is refused.
        async Task FillQueueAsync()
        {
            var refused = false;
            for (var request = 0; request < MaximumRequests && !refused; request++)
            {
                var tracked = lifetime.ActiveBackgroundConversionCount;
                await lifetime.GetOrGenerateSubtitleAsync(Guid.NewGuid(), source, cancellationToken: token);
                refused = lifetime.ActiveBackgroundConversionCount == tracked;
            }

            Assert.True(refused, "The SUP queue never filled.");
        }

        // Both workers take a conversion off the queue, which may happen only after it first filled on a loaded machine;
        // once both are busy for good, refilling leaves the queue full for the waited request.
        await FillQueueAsync();
        await workersBusy.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        await FillQueueAsync();
        _config.WaitForSupConversion = true;
        _config.FallbackToOriginalOnError = fallbackEnabled;
        var waited = await lifetime.GetOrGenerateSubtitleAsync(Guid.NewGuid(), source, 1920, 1080, token)
            .WaitAsync(TimeSpan.FromSeconds(5), token);

        Assert.Equal(fallbackEnabled ? source : string.Empty, waited.Path);
        Assert.False(waited.IsReady);
        await lifetime.StopAsync(token);
    }

    [Fact]
    public async Task PrepareSubtitleAsync_QueuesSupWithoutWaiting_WhenWaitIsEnabled()
    {
        // Waiting is for a viewer; background preparation only needs the conversion queued.
        var token = TestContext.Current.CancellationToken;
        _config.WaitForSupConversion = true;
        var service = CreateService();
        using var lifetime = service.Object;
        SetupConversion(service)
            .Returns(async (Guid id, string path, VideoGeometry video, Func<bool> isWanted, CancellationToken cancellationToken) =>
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return string.Empty;
            });
        var source = Path.Join(_tempDataPath, "prepare_with_wait.ass");
        await File.WriteAllTextAsync(source, "plain", token);

        var prepared = await lifetime.PrepareSubtitleAsync(Guid.NewGuid(), source, 1920, 1080, token).WaitAsync(TimeSpan.FromSeconds(5), token);

        Assert.False(prepared.IsReady);
        Assert.Equal(1, lifetime.ActiveBackgroundConversionCount);
        await lifetime.StopAsync(token);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALibraryConversion_ShouldBecomeWantedWhenSomeoneWatchesTheVideoMeanwhile(bool forPlayback)
    {
        var token = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource<Func<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = CreateService();
        using var lifetime = service.Object;
        SetupConversion(service)
            .Returns(async (Guid id, string path, VideoGeometry video, Func<bool> isWanted, CancellationToken cancellationToken) =>
            {
                started.TrySetResult(isWanted);
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return string.Empty;
            });
        var itemId = Guid.NewGuid();
        var source = Path.Join(_tempDataPath, "joined.ass");
        await File.WriteAllTextAsync(source, "plain", token);
        await lifetime.PrepareLibrarySubtitleAsync(itemId, source, 1920, 1080, token);
        var isWanted = await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.False(isWanted());

        // Another update of the video changes nothing.
        await lifetime.PrepareLibrarySubtitleAsync(itemId, source, 1920, 1080, token);
        Assert.False(isWanted());

        await (forPlayback ? lifetime.GetOrGenerateSubtitleAsync(itemId, source, 1920, 1080, token) : lifetime.PrepareSubtitleAsync(itemId, source, 1920, 1080, token));

        Assert.True(isWanted());
        Assert.Equal(1, lifetime.ActiveBackgroundConversionCount);
        await lifetime.StopAsync(token);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AConversionForPlaybackOrTheNextEpisode_ShouldBeWantedFromTheStart(bool forPlayback)
    {
        var token = TestContext.Current.CancellationToken;
        var wanted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = CreateService();
        using var lifetime = service.Object;
        SetupConversion(service)
            .Returns((Guid id, string path, VideoGeometry video, Func<bool> isWanted, CancellationToken cancellationToken) =>
            {
                wanted.TrySetResult(isWanted());
                return Task.FromResult(string.Empty);
            });
        var source = Path.Join(_tempDataPath, "wanted.ass");
        await File.WriteAllTextAsync(source, "plain", token);

        await (forPlayback ? lifetime.GetOrGenerateSubtitleAsync(Guid.NewGuid(), source, 1920, 1080, token) : lifetime.PrepareSubtitleAsync(Guid.NewGuid(), source, 1920, 1080, token));

        Assert.True(await wanted.Task.WaitAsync(TimeSpan.FromSeconds(5), token));
    }

    [Fact]
    public async Task GetOrGenerateSubtitleAsync_ShouldNotServeEmptySup()
    {
        // A power loss after a rename that was not flushed can leave an empty file under the final name.
        var itemId = Guid.NewGuid();
        var source = Path.Join(_tempDataPath, "empty_sup.ass");
        await File.WriteAllTextAsync(source, "plain", TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(ExpectedSupPath(itemId, source), [], TestContext.Current.CancellationToken);

        var result = await _cacheService.GetOrGenerateSubtitleAsync(itemId, source, 1920, 1080, TestContext.Current.CancellationToken);

        Assert.False(result.IsReady);
        Assert.Equal(source, result.Path);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetOrGenerateSubtitleAsync_ShouldApplyConfiguredFallback_WhenWaitedSupConversionFails(bool fallbackEnabled)
    {
        _config.WaitForSupConversion = true;
        _config.FallbackToOriginalOnError = fallbackEnabled;
        var source = Path.Join(_tempDataPath, "waited_failure.ass");
        await File.WriteAllTextAsync(source, "plain", TestContext.Current.CancellationToken);

        // The fixture service has no converter, so the waited conversion fails.
        var result = await _cacheService.GetOrGenerateSubtitleAsync(Guid.NewGuid(), source, 1920, 1080, TestContext.Current.CancellationToken);

        Assert.Equal(fallbackEnabled ? source : string.Empty, result.Path);
        Assert.False(result.IsReady);
        Assert.Equal(0, _cacheService.ActiveBackgroundConversionCount);
    }

    [Fact]
    public async Task GetOrGenerateSubtitleAsync_ShouldServeFallbackAsAss_WhenWaitedSupConversionRunsAndFails()
    {
        // Unlike the fixture's missing converter, a converter without an ASS processor runs and then fails to render.
        _config.WaitForSupConversion = true;
        var source = Path.Join(_tempDataPath, "waited_render_failure.ass");
        await File.WriteAllTextAsync(source, "plain", TestContext.Current.CancellationToken);
        var converter = new AssToSupConverter(() => _config, NullLogger<AssToSupConverter>.Instance);
        using var service = new SubtitleCacheService(() => _config, null!, converter, _customCachePath, NullLogger<SubtitleCacheService>.Instance);

        var result = await service.GetOrGenerateSubtitleAsync(Guid.NewGuid(), source, 1920, 1080, TestContext.Current.CancellationToken);

        Assert.Equal(source, result.Path);
        Assert.Equal("text/x-ssa", result.ContentType);
        Assert.False(result.IsReady);
    }

    [Fact]
    public async Task GetOrGenerateSubtitleAsync_ShouldReturnOriginalOnCacheMiss_EvenWhenFallbackIsDisabled()
    {
        // A cache miss is not an error, so only the wait setting decides what the caller receives.
        _config.FallbackToOriginalOnError = false;
        var service = CreateService();
        using var lifetime = service.Object;
        SetupConversion(service)
            .Returns(async (Guid id, string path, VideoGeometry video, Func<bool> isWanted, CancellationToken token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return string.Empty;
            });
        var source = Path.Join(_tempDataPath, "miss_without_fallback.ass");
        await File.WriteAllTextAsync(source, "plain", TestContext.Current.CancellationToken);

        var result = await lifetime.GetOrGenerateSubtitleAsync(Guid.NewGuid(), source, 1920, 1080, TestContext.Current.CancellationToken);

        Assert.Equal(source, result.Path);
        Assert.False(result.IsReady);
        Assert.Equal(1, lifetime.ActiveBackgroundConversionCount);
        await lifetime.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task GetOrGenerateSubtitleAsync_ShouldReturnOriginalWithoutWaiting_WhenSupQueueIsFull()
    {
        var token = TestContext.Current.CancellationToken;
        var service = CreateService();
        using var lifetime = service.Object;
        SetupConversion(service)
            .Returns(async (Guid id, string path, VideoGeometry video, Func<bool> isWanted, CancellationToken cancellationToken) =>
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return string.Empty;
            });
        var source = Path.Join(_tempDataPath, "queue_full.ass");
        await File.WriteAllTextAsync(source, "plain", token);

        // Conversions never finish, so requests fill the queue until one is refused; playback must not wait for space.
        var refused = false;
        for (var request = 0; request < MaximumRequests && !refused; request++)
        {
            var tracked = lifetime.ActiveBackgroundConversionCount;
            var result = await lifetime.GetOrGenerateSubtitleAsync(Guid.NewGuid(), source, cancellationToken: token)
                .WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Equal(source, result.Path);
            Assert.False(result.IsReady);
            refused = lifetime.ActiveBackgroundConversionCount == tracked;
        }

        Assert.True(refused, "The SUP queue never filled.");
        await lifetime.StopAsync(token);
    }

    [Fact]
    public async Task PrepareSubtitleAsync_ShouldWaitForQueueSpaceInsteadOfDroppingSup()
    {
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var service = CreateService();
        using var lifetime = service.Object;
        SetupConversion(service)
            .Returns(async (Guid id, string path, VideoGeometry video, Func<bool> isWanted, CancellationToken cancellationToken) =>
            {
                Interlocked.Increment(ref calls);
                await release.Task.WaitAsync(cancellationToken);
                return string.Empty;
            });

        // The held conversions keep every accepted one tracked, so prepare new subtitles until one has to wait for space.
        var prepared = 0;
        Task<SubtitleResult>? waiting = null;
        while (waiting is null)
        {
            Assert.True(prepared < MaximumRequests, "The SUP queue never filled.");
            var source = Path.Join(_tempDataPath, $"burst_{prepared}.ass");
            await File.WriteAllTextAsync(source, "source " + prepared, token);
            var call = lifetime.PrepareSubtitleAsync(Guid.NewGuid(), source, 1920, 1080, token);
            prepared++;
            if (call.IsCompleted)
            {
                await call;
            }
            else
            {
                waiting = call;
            }

            // A dropped conversion would not be tracked.
            Assert.Equal(prepared, lifetime.ActiveBackgroundConversionCount);
        }

        release.TrySetResult();
        await waiting.WaitAsync(TimeSpan.FromSeconds(5), token);
        await WaitUntilIdleAsync(lifetime);
        Assert.Equal(prepared, Volatile.Read(ref calls));
    }

    // The path the cache service gives a SUP of the default size when it has no font library.
    private string ExpectedSupPath(Guid itemId, string source)
    {
        var fingerprint = SubtitleCacheFingerprint.Create(source, SubtitleProcessingMode.ConvertToSup, 1920, 1080, Math.Clamp(_config.AssToSupFrameRate, 10, 60));
        return Path.Join(_customCachePath, $"{itemId:N}_{fingerprint}.sup");
    }

    private Mock<SubtitleCacheService> CreateService() => new(
        (Func<PluginConfiguration>)(() => _config), null!, null!, _customCachePath, NullLogger<SubtitleCacheService>.Instance)
    {
        CallBase = true
    };

    private static Moq.Language.Flow.ISetup<SubtitleCacheService, Task<string>> SetupConversion(Mock<SubtitleCacheService> service)
        => service.Setup(value => value.GetOrGenerateSupAsync(
            It.IsAny<Guid>(),
            It.IsAny<string>(),
            It.IsAny<VideoGeometry>(),
            It.IsAny<Func<bool>>(),
            It.IsAny<CancellationToken>()));

    // A finished conversion releases its key just after it returns; wait for that before triggering it again.
    private static async Task WaitUntilIdleAsync(SubtitleCacheService service)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (service.ActiveBackgroundConversionCount > 0)
        {
            await Task.Delay(1, timeout.Token);
        }
    }

    public void Dispose()
    {
        _cacheService.Dispose();
        _fontLibrary.Dispose();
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
