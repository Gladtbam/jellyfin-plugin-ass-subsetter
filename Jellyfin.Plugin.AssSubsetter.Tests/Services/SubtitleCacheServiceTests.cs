using System;
using System.IO;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Configuration;
using Jellyfin.Plugin.AssSubsetter.Core;
using Jellyfin.Plugin.AssSubsetter.Core.Script;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Jellyfin.Plugin.AssSubsetter.Helpers;
using Jellyfin.Plugin.AssSubsetter.Models;
using Jellyfin.Plugin.AssSubsetter.Services;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Services;

[Collection("PluginInstance")]
public sealed class SubtitleCacheServiceTests : IDisposable
{
    private readonly string _tempDataPath;
    private readonly string _customCachePath;
    private readonly PluginConfiguration _config;
    private readonly RuntimeFontLibraryFixture _fontLibrary;
    private readonly AssProcessor _assProcessor;
    private readonly SubtitleCacheService _cacheService;

    public SubtitleCacheServiceTests()
    {
        _tempDataPath = Path.Join(Path.GetTempPath(), "SubtitleCacheTests_" + Path.GetRandomFileName());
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
            MaxCacheSizeMB = 1
        };

        _fontLibrary = new RuntimeFontLibraryFixture();
        var assParser = new AssDocumentParser();
        _assProcessor = new AssProcessor(_fontLibrary.Library, assParser, new NullLogger<AssProcessor>());

        _cacheService = new SubtitleCacheService(() => _config, _assProcessor, null, _customCachePath, new NullLogger<SubtitleCacheService>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SubtitlesWaitForThePublishedFontsAfterStartup(bool forPlayback)
    {
        // Before the snapshot is loaded every font looks missing; a subtitle generated then would be cached without its fonts.
        var token = TestContext.Current.CancellationToken;
        var source = Path.Join(_tempDataPath, $"startup-{forPlayback}.ass");
        await File.WriteAllTextAsync(source, "Dialogue: 0,0:00:00.00,0:00:05.00,Default,,0,0,0,,Text", token);
        var readiness = new FontCatalogReadiness();
        using var service = new SubtitleCacheService(() => _config, _assProcessor, null, null, _customCachePath, NullLogger<SubtitleCacheService>.Instance, _fontLibrary.Library, readiness);

        var request = forPlayback
            ? service.GetOrGenerateSubtitleAsync(Guid.NewGuid(), source, 1920, 1080, token)
            : service.PrepareSubtitleAsync(Guid.NewGuid(), source, 1920, 1080, token);
        await Task.Delay(50, token);

        Assert.False(request.IsCompleted);
        Assert.Empty(Directory.EnumerateFiles(_customCachePath));
        readiness.Complete(recovered: true);
        var result = await request.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.True(result.IsReady);
        Assert.True(File.Exists(result.Path));
    }

    [Fact]
    public async Task GetOrGenerateSubtitleAsync_ShouldReturnCachedFile_WhenCacheHit()
    {
        // Arrange
        var itemId = Guid.NewGuid();
        var originalAssPath = Path.Join(_tempDataPath, "original.ass");
        await File.WriteAllTextAsync(originalAssPath, "mock source data", TestContext.Current.CancellationToken);

        var fingerprint = SubtitleCacheFingerprint.Create(originalAssPath, SubtitleProcessingMode.Subsetting);
        var expectedCachePath = Path.Join(_customCachePath, $"{itemId:N}_{fingerprint}.ass");

        await File.WriteAllTextAsync(expectedCachePath, "mock cache data", TestContext.Current.CancellationToken);

        // Act
        var result = await _cacheService.GetOrGenerateSubtitleAsync(itemId, originalAssPath, 0, 0, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(expectedCachePath, result.Path);
        Assert.Equal("text/x-ssa", result.ContentType);
        Assert.True(result.IsReady);
    }

    [Fact]
    public async Task GetOrGenerateSubtitleAsync_ShouldNotReuseCache_WhenSourceChanges()
    {
        var itemId = Guid.NewGuid();
        var originalAssPath = Path.Join(_tempDataPath, "changing.ass");
        await File.WriteAllTextAsync(originalAssPath, "first source version", TestContext.Current.CancellationToken);
        var oldFingerprint = SubtitleCacheFingerprint.Create(originalAssPath, SubtitleProcessingMode.Subsetting);
        var oldCachePath = Path.Join(_customCachePath, $"{itemId:N}_{oldFingerprint}.ass");
        await File.WriteAllTextAsync(oldCachePath, "old cache data", TestContext.Current.CancellationToken);

        await File.AppendAllTextAsync(originalAssPath, " with changed metadata", TestContext.Current.CancellationToken);
        var result = await _cacheService.GetOrGenerateSubtitleAsync(
            itemId,
            originalAssPath,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotEqual(oldCachePath, result.Path);
    }

    [Fact]
    public async Task GetOrGenerateSubtitleAsync_ShouldGenerateAndCacheMks()
    {
        _config.SubtitleMode = SubtitleProcessingMode.GenerateMks;
        var originalAssPath = Path.Join(_tempDataPath, "mks-source.ass");
        await File.WriteAllTextAsync(originalAssPath, "Dialogue: 0,0:00:00.00,0:00:01.00,Default,,0,0,0,,Text", TestContext.Current.CancellationToken);
        var invocationCount = 0;
        var muxer = new MksMuxer(
            NullLogger<MksMuxer>.Instance,
            () => "ffmpeg",
            async (startInfo, token) =>
            {
                invocationCount++;
                await File.WriteAllTextAsync(startInfo.ArgumentList[^1], "mks-data", token);
                return 0;
            });
        using var service = new SubtitleCacheService(() => _config, _assProcessor, null, muxer, _customCachePath, NullLogger<SubtitleCacheService>.Instance);
        var itemId = Guid.NewGuid();

        var first = await service.GetOrGenerateSubtitleAsync(itemId, originalAssPath, cancellationToken: TestContext.Current.CancellationToken);
        var second = await service.GetOrGenerateSubtitleAsync(itemId, originalAssPath, cancellationToken: TestContext.Current.CancellationToken);

        Assert.EndsWith(".mks", first.Path, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("video/x-matroska", first.ContentType);
        Assert.True(first.IsReady);
        Assert.Equal(first.Path, second.Path);
        Assert.Equal(1, invocationCount);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task GetOrGenerateSubtitleAsync_ShouldApplyConfiguredFallback_WhenMksFails(bool fallbackEnabled, bool expectsOriginal)
    {
        _config.SubtitleMode = SubtitleProcessingMode.GenerateMks;
        _config.FallbackToOriginalOnError = fallbackEnabled;
        var originalAssPath = Path.Join(_tempDataPath, "failed-mks.ass");
        await File.WriteAllTextAsync(originalAssPath, "Dialogue: 0,0:00:00.00,0:00:01.00,Default,,0,0,0,,Text", TestContext.Current.CancellationToken);
        var muxer = new MksMuxer(NullLogger<MksMuxer>.Instance, () => "ffmpeg", (_, _) => Task.FromResult(1));
        using var service = new SubtitleCacheService(() => _config, _assProcessor, null, muxer, _customCachePath, NullLogger<SubtitleCacheService>.Instance);

        var result = await service.GetOrGenerateSubtitleAsync(Guid.NewGuid(), originalAssPath, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(expectsOriginal ? originalAssPath : string.Empty, result.Path);
        Assert.Equal("text/x-ssa", result.ContentType);
        Assert.False(result.IsReady);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task GetOrGenerateSubtitleAsync_ShouldApplyConfiguredFallback_WhenMksIsCancelled(bool fallbackEnabled, bool expectsOriginal)
    {
        _config.SubtitleMode = SubtitleProcessingMode.GenerateMks;
        _config.FallbackToOriginalOnError = fallbackEnabled;
        var originalAssPath = Path.Join(_tempDataPath, "cancelled-mks.ass");
        await File.WriteAllTextAsync(originalAssPath, "plain", TestContext.Current.CancellationToken);
        using var service = new SubtitleCacheService(() => _config, _assProcessor, null, null, _customCachePath, NullLogger<SubtitleCacheService>.Instance);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var result = await service.GetOrGenerateSubtitleAsync(Guid.NewGuid(), originalAssPath, cancellationToken: cts.Token);

        Assert.Equal(expectsOriginal ? originalAssPath : string.Empty, result.Path);
        Assert.False(result.IsReady);
    }

    [Fact]
    public async Task GetOrGenerateSubtitleAsync_ShouldReplaceEmptyMks()
    {
        var token = TestContext.Current.CancellationToken;
        _config.SubtitleMode = SubtitleProcessingMode.GenerateMks;
        var source = Path.Join(_tempDataPath, "empty-cache-source.ass");
        await File.WriteAllTextAsync(source, "plain", token);
        var itemId = Guid.NewGuid();
        var fingerprint = SubtitleCacheFingerprint.Create(source, _config.SubtitleMode);
        var output = Path.Join(_customCachePath, $"{itemId:N}_{fingerprint}.mks");
        await File.WriteAllBytesAsync(output, [], token);
        var muxer = new MksMuxer(NullLogger<MksMuxer>.Instance, () => "ffmpeg", async (startInfo, ct) =>
        {
            await File.WriteAllTextAsync(startInfo.ArgumentList[^1], "mks-data", ct);
            return 0;
        });
        using var service = new SubtitleCacheService(() => _config, _assProcessor, null, muxer, _customCachePath, NullLogger<SubtitleCacheService>.Instance);

        var result = await service.GetOrGenerateSubtitleAsync(itemId, source, cancellationToken: token);

        Assert.True(result.IsReady);
        Assert.Equal(output, result.Path);
        Assert.Equal("mks-data", await File.ReadAllTextAsync(output, token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentMksRequestsShareGenerationAndRecheckBeforePreparing(bool editSource)
    {
        var token = TestContext.Current.CancellationToken;
        _config.SubtitleMode = SubtitleProcessingMode.GenerateMks;
        var source = Path.Join(_tempDataPath, "shared-mks.ass");
        await File.WriteAllTextAsync(source, "plain", token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<PluginConfiguration> config = () => _config;
        var processor = new Mock<AssProcessor>(_fontLibrary.Library, new AssDocumentParser(), NullLogger<AssProcessor>.Instance);
        processor.Setup(value => value.GenerateSubsetArtifactAsync(source, It.IsAny<CancellationToken>()))
            .Returns(async (string _, CancellationToken ct) =>
            {
                started.TrySetResult();
                await proceed.Task.WaitAsync(ct);
                return new SubsetArtifact("plain", []);
            });
        var muxer = new MksMuxer(NullLogger<MksMuxer>.Instance, () => "ffmpeg", async (startInfo, ct) =>
        {
            await File.WriteAllTextAsync(startInfo.ArgumentList[^1], "mks-data", ct);
            return 0;
        });
        using var service = new SubtitleCacheService(config, processor.Object, null, muxer, _customCachePath, NullLogger<SubtitleCacheService>.Instance);
        var itemId = Guid.NewGuid();
        var first = service.GetOrGenerateSubtitleAsync(itemId, source, cancellationToken: token);
        Task<SubtitleResult> second;
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            second = service.GetOrGenerateSubtitleAsync(itemId, source, cancellationToken: token);
            Assert.False(second.IsCompleted);
            if (editSource)
            {
                await File.AppendAllTextAsync(source, " changed", token);
            }
        }
        finally
        {
            proceed.TrySetResult();
        }

        var results = await Task.WhenAll(first, second);

        processor.Verify(value => value.GenerateSubsetArtifactAsync(source, It.IsAny<CancellationToken>()), Times.Once);
        Assert.All(results, result => Assert.Equal(!editSource, result.IsReady));
        Assert.Equal(results[0].Path, results[1].Path);
        Assert.Equal(editSource ? 0 : 1, Directory.GetFiles(_customCachePath, "*.mks").Length);
    }

    [Theory]
    [InlineData(".ass")]
    [InlineData(".sup")]
    [InlineData(".MKS")]
    public async Task QuotaEvictionPreservesUnmanagedFilesAndNewerEntries(string extension)
    {
        var oldest = Path.Join(_customCachePath, "oldest" + extension);
        var newest = Path.Join(_customCachePath, "newest.ass");
        var unmanaged = Path.Join(_customCachePath, "keep.tmp");
        await File.WriteAllBytesAsync(oldest, new byte[600 * 1024], TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(newest, new byte[600 * 1024], TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(unmanaged, new byte[2 * 1024 * 1024], TestContext.Current.CancellationToken);
        File.SetLastAccessTimeUtc(oldest, DateTime.UtcNow.AddHours(-2));
        File.SetLastAccessTimeUtc(newest, DateTime.UtcNow.AddHours(-1));
        File.SetLastAccessTimeUtc(unmanaged, DateTime.UtcNow.AddDays(-1));

        var source = Path.Join(_tempDataPath, "eviction.ass");
        await File.WriteAllTextAsync(source, "plain", TestContext.Current.CancellationToken);
        await _cacheService.GetOrGenerateSubtitleAsync(Guid.NewGuid(), source, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(File.Exists(oldest));
        Assert.True(File.Exists(newest));
        Assert.True(File.Exists(unmanaged));
    }

    [Fact]
    public async Task RestartedCacheServiceScansOnFirstMissAndSharesItAcrossConcurrentMisses()
    {
        var token = TestContext.Current.CancellationToken;
        var source = Path.Join(_tempDataPath, "cache-restart.ass");
        await File.WriteAllTextAsync(source, "plain", token);
        var originalId = Guid.NewGuid();
        var existing = await _cacheService.GetOrGenerateSubtitleAsync(originalId, source, cancellationToken: token);
        _cacheService.Dispose();
        using var restarted = new SubtitleCacheService(() => _config, _assProcessor, null, _customCachePath, NullLogger<SubtitleCacheService>.Instance);

        // A file larger than the whole quota is evicted as soon as a directory scan sees it.
        var beforeFirstMiss = await AddOversizedExternalCacheFileAsync("before-first-miss.sup", token);
        var hit = await restarted.GetOrGenerateSubtitleAsync(originalId, source, cancellationToken: token);
        Assert.True(hit.IsReady);
        Assert.Equal(existing.Path, hit.Path);
        Assert.True(File.Exists(beforeFirstMiss), "A cache hit must not scan the cache directory.");

        var firstMiss = await restarted.GetOrGenerateSubtitleAsync(Guid.NewGuid(), source, cancellationToken: token);
        Assert.True(firstMiss.IsReady);
        Assert.False(File.Exists(beforeFirstMiss), "The first miss after a restart must count the files already on disk.");

        var afterFirstMiss = await AddOversizedExternalCacheFileAsync("after-first-miss.sup", token);
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ =>
            restarted.GetOrGenerateSubtitleAsync(Guid.NewGuid(), source, cancellationToken: token)));
        Assert.All(results, result => Assert.True(result.IsReady));
        Assert.True(File.Exists(afterFirstMiss), "Concurrent misses must reuse the recent scan instead of scanning again.");
    }

    [Fact]
    public async Task QuotaEvictionUsesPublishedSizeAndKeepsUnfinishedOutputs()
    {
        var token = TestContext.Current.CancellationToken;
        var oldest = Path.Join(_customCachePath, "older.ass");
        var newer = Path.Join(_customCachePath, "newer.sup");
        var unfinished = Path.Join(_customCachePath, $"cache.{Guid.NewGuid():N}.partial.mks");
        await File.WriteAllBytesAsync(oldest, new byte[250 * 1024], token);
        await File.WriteAllBytesAsync(newer, new byte[300 * 1024], token);
        await File.WriteAllBytesAsync(unfinished, new byte[800 * 1024], token);
        File.SetLastAccessTimeUtc(unfinished, DateTime.UtcNow.AddHours(-3));
        File.SetLastAccessTimeUtc(oldest, DateTime.UtcNow.AddHours(-2));
        File.SetLastAccessTimeUtc(newer, DateTime.UtcNow.AddHours(-1));
        var source = Path.Join(_tempDataPath, "large-cache-output.ass");
        await File.WriteAllTextAsync(source, "plain", token);
        Func<PluginConfiguration> config = () => _config;
        var processor = new Mock<AssProcessor>(_fontLibrary.Library, new AssDocumentParser(), NullLogger<AssProcessor>.Instance);
        processor.Setup(value => value.GenerateSubsetArtifactAsync(source, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubsetArtifact(new string('a', 600 * 1024), []));
        using var service = new SubtitleCacheService(config, processor.Object, null, _customCachePath, NullLogger<SubtitleCacheService>.Instance);

        var generated = await service.GetOrGenerateSubtitleAsync(Guid.NewGuid(), source, cancellationToken: token);

        Assert.True(generated.IsReady);
        Assert.Equal(600 * 1024, new FileInfo(generated.Path).Length);
        Assert.False(File.Exists(oldest));
        Assert.True(File.Exists(newer));
        Assert.True(File.Exists(unfinished));
    }

    [Fact]
    public async Task QuotaSerializesConcurrentPublicationUsingCompletedFileSizes()
    {
        var token = TestContext.Current.CancellationToken;
        _config.SubtitleMode = SubtitleProcessingMode.GenerateMks;
        var source = Path.Join(_tempDataPath, "concurrent-mux.ass");
        await File.WriteAllTextAsync(source, "plain", token);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stagedOutputs = 0;
        var muxer = new MksMuxer(NullLogger<MksMuxer>.Instance, () => "ffmpeg", async (startInfo, ct) =>
        {
            await File.WriteAllBytesAsync(startInfo.ArgumentList[^1], new byte[600 * 1024], ct);
            if (Interlocked.Increment(ref stagedOutputs) == 2)
            {
                ready.TrySetResult();
            }

            await finish.Task.WaitAsync(ct);
            return 0;
        });
        using var service = new SubtitleCacheService(() => _config, _assProcessor, null, muxer, _customCachePath, NullLogger<SubtitleCacheService>.Instance);
        var first = service.GetOrGenerateSubtitleAsync(Guid.NewGuid(), source, cancellationToken: token);
        var second = service.GetOrGenerateSubtitleAsync(Guid.NewGuid(), source, cancellationToken: token);
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        }
        finally
        {
            finish.TrySetResult();
        }

        await Task.WhenAll(first, second);
        var published = Assert.Single(new DirectoryInfo(_customCachePath).GetFiles("*.mks"));
        Assert.DoesNotContain(".partial.", published.Name, StringComparison.Ordinal);
        Assert.Equal(600 * 1024, published.Length);
    }

    [Fact]
    public async Task QuotaRefreshCountsExternalWritesAndUsesLatestAccessTimes()
    {
        var token = TestContext.Current.CancellationToken;
        var touched = Path.Join(_customCachePath, "touched.ass");
        await File.WriteAllBytesAsync(touched, new byte[400 * 1024], token);
        var now = DateTime.UtcNow;
        File.SetLastAccessTimeUtc(touched, now.AddHours(-3));
        var clock = new QuotaTimeProvider();
        var quota = new SubtitleCacheQuota(_customCachePath, NullLogger.Instance, clock);
        const long Limit = 1024 * 1024;
        quota.EnsureCapacity(0, Limit, wanted: true);

        var external = Path.Join(_customCachePath, "added-externally.sup");
        await File.WriteAllBytesAsync(external, new byte[700 * 1024], token);
        File.SetLastAccessTimeUtc(external, now.AddHours(-2));
        File.SetLastAccessTimeUtc(touched, now);
        clock.Timestamp = TimeSpan.FromMinutes(1).Ticks;

        quota.EnsureCapacity(0, Limit, wanted: true);

        Assert.True(File.Exists(touched));
        Assert.False(File.Exists(external));
    }

    [Fact]
    public async Task GetOrGenerateSubtitleAsync_ShouldRegenerateEmptyAss()
    {
        // A power loss after a rename that was not flushed can leave an empty file under the final name.
        var token = TestContext.Current.CancellationToken;
        const string Content = "Dialogue: 0,0:00:00.00,0:00:05.00,Default,,0,0,0,,Plain Text";
        var source = Path.Join(_tempDataPath, "empty-ass-source.ass");
        await File.WriteAllTextAsync(source, Content, token);
        var itemId = Guid.NewGuid();
        var output = Path.Join(_customCachePath, $"{itemId:N}_{SubtitleCacheFingerprint.Create(source, SubtitleProcessingMode.Subsetting)}.ass");
        await File.WriteAllBytesAsync(output, [], token);

        var result = await _cacheService.GetOrGenerateSubtitleAsync(itemId, source, cancellationToken: token);

        Assert.True(result.IsReady);
        Assert.Equal(output, result.Path);
        Assert.Equal(Content, await File.ReadAllTextAsync(output, token));
    }

    [Fact]
    public async Task CacheHit_RenewsWriteTimeOnceAWeekSoJellyfinCacheCleanupKeepsEntriesInUse()
    {
        // Jellyfin's "Clean Cache Directory" task deletes files whose last write is more than 30 days old.
        var token = TestContext.Current.CancellationToken;
        var now = DateTime.UtcNow;
        var monthOld = await AddCachedSubtitleAsync("month-old", now.AddDays(-29), token);
        var dayOld = await AddCachedSubtitleAsync("day-old", now.AddDays(-1), token);

        Assert.True((await _cacheService.GetOrGenerateSubtitleAsync(monthOld.ItemId, monthOld.Source, cancellationToken: token)).IsReady);
        Assert.True((await _cacheService.GetOrGenerateSubtitleAsync(dayOld.ItemId, dayOld.Source, cancellationToken: token)).IsReady);

        Assert.True(File.GetLastWriteTimeUtc(monthOld.CachePath) >= now.AddMinutes(-1));
        // A recent write time is left alone, so Last-Modified, and with it a client's cached copy, stays valid.
        Assert.Equal(now.AddDays(-1), File.GetLastWriteTimeUtc(dayOld.CachePath), TimeSpan.FromSeconds(2));
        Assert.True(File.GetLastAccessTimeUtc(dayOld.CachePath) >= now.AddMinutes(-1));
    }

    [Fact]
    public async Task LibraryUpdate_ShouldNotCountAsUseOfACachedSubtitle()
    {
        // A metadata refresh reaches every video of the library, watched or not.
        var token = TestContext.Current.CancellationToken;
        var used = DateTime.UtcNow.AddDays(-10);
        var (itemId, source, cachePath) = await AddCachedSubtitleAsync("refreshed", used, token);

        Assert.True((await _cacheService.PrepareLibrarySubtitleAsync(itemId, source, cancellationToken: token)).IsReady);
        Assert.Equal(used, File.GetLastAccessTimeUtc(cachePath), TimeSpan.FromSeconds(2));
        Assert.Equal(used, File.GetLastWriteTimeUtc(cachePath), TimeSpan.FromSeconds(2));

        Assert.True((await _cacheService.PrepareSubtitleAsync(itemId, source, cancellationToken: token)).IsReady);
        Assert.True(File.GetLastAccessTimeUtc(cachePath) >= DateTime.UtcNow.AddMinutes(-1));
    }

    [Theory]
    [InlineData(6, false)]
    [InlineData(8, true)]
    public async Task LibraryUpdate_ShouldReplaceOnlySubtitlesUnusedForAWeek(int daysUnused, bool replaced)
    {
        var token = TestContext.Current.CancellationToken;
        var cached = Path.Join(_customCachePath, "cached.ass");
        await File.WriteAllBytesAsync(cached, new byte[1024 * 1024], token);
        File.SetLastAccessTimeUtc(cached, DateTime.UtcNow.AddDays(-daysUnused));
        var source = Path.Join(_tempDataPath, "added.ass");
        await File.WriteAllTextAsync(source, "plain", token);

        var prepared = await _cacheService.PrepareLibrarySubtitleAsync(Guid.NewGuid(), source, cancellationToken: token);

        Assert.Equal(replaced, prepared.IsReady);
        Assert.Equal(!replaced, File.Exists(cached));
        Assert.Single(Directory.GetFiles(_customCachePath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASubtitleLeftOutByALibraryUpdate_ShouldBeGeneratedForPlaybackAndTheNextEpisode(bool forPlayback)
    {
        var token = TestContext.Current.CancellationToken;
        var recent = Path.Join(_customCachePath, "recent.ass");
        await File.WriteAllBytesAsync(recent, new byte[1024 * 1024], token);
        var itemId = Guid.NewGuid();
        var source = Path.Join(_tempDataPath, "added.ass");
        await File.WriteAllTextAsync(source, "plain", token);
        Assert.False((await _cacheService.PrepareLibrarySubtitleAsync(itemId, source, cancellationToken: token)).IsReady);

        var result = forPlayback
            ? await _cacheService.GetOrGenerateSubtitleAsync(itemId, source, cancellationToken: token)
            : await _cacheService.PrepareSubtitleAsync(itemId, source, cancellationToken: token);

        Assert.True(result.IsReady);
        Assert.False(File.Exists(recent));
    }

    [Fact]
    public async Task LibraryUpdate_ShouldDropAnOutputThatOutgrewItsEstimateAndNotMakeMoreOfThem()
    {
        var token = TestContext.Current.CancellationToken;
        _config.SubtitleMode = SubtitleProcessingMode.GenerateMks;
        var recent = Path.Join(_customCachePath, "recent.mks");
        await File.WriteAllBytesAsync(recent, new byte[600 * 1024], token);
        var source = Path.Join(_tempDataPath, "outgrown.ass");
        await File.WriteAllTextAsync(source, "plain", token);
        var generated = 0;
        var muxer = new MksMuxer(NullLogger<MksMuxer>.Instance, () => "ffmpeg", async (startInfo, ct) =>
        {
            generated++;
            await File.WriteAllBytesAsync(startInfo.ArgumentList[^1], new byte[600 * 1024], ct);
            return 0;
        });
        using var service = new SubtitleCacheService(() => _config, _assProcessor, null, muxer, _customCachePath, NullLogger<SubtitleCacheService>.Instance);

        Assert.False((await service.PrepareLibrarySubtitleAsync(Guid.NewGuid(), source, cancellationToken: token)).IsReady);
        Assert.False((await service.PrepareLibrarySubtitleAsync(Guid.NewGuid(), source, cancellationToken: token)).IsReady);

        Assert.Equal(1, generated);
        Assert.Equal([recent], Directory.GetFileSystemEntries(_customCachePath));
        Assert.True((await service.GetOrGenerateSubtitleAsync(Guid.NewGuid(), source, cancellationToken: token)).IsReady);
        Assert.False(File.Exists(recent));
    }

    [Fact]
    public async Task StartAsync_RemovesOnlyAbandonedTemporaryFiles()
    {
        var token = TestContext.Current.CancellationToken;
        var abandoned = DateTime.UtcNow.AddHours(-2);
        async Task<string> AddFileAsync(string name, DateTime? lastWrite)
        {
            var path = Path.Join(_customCachePath, name);
            await File.WriteAllTextAsync(path, "data", token);
            if (lastWrite is { } time)
            {
                File.SetLastWriteTimeUtc(path, time);
            }

            return path;
        }

        string AddWorkspace(string name, DateTime? lastWrite)
        {
            var path = Path.Join(_customCachePath, name);
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Join(path, "subtitle.ass"), "data");
            if (lastWrite is { } time)
            {
                Directory.SetLastWriteTimeUtc(path, time);
            }

            return path;
        }

        var stalePartials = new[]
        {
            await AddFileAsync($"cache.{Guid.NewGuid():N}.partial.sup", abandoned),
            await AddFileAsync($"cache.{Guid.NewGuid():N}.partial.{Guid.NewGuid():N}.partial.ASS", abandoned),
            await AddFileAsync($"cache.mks.{Guid.NewGuid():N}.partial.mks", abandoned)
        };
        var staleWorkspace = AddWorkspace($".mks-{Guid.NewGuid():N}", abandoned);
        var inFlightPartial = await AddFileAsync($"cache.{Guid.NewGuid():N}.partial.sup", null);
        var inFlightWorkspace = AddWorkspace($".mks-{Guid.NewGuid():N}", null);
        var entry = await AddFileAsync("entry.sup", abandoned);
        var unrelated = await AddFileAsync("notes.partial.txt", abandoned);

        await _cacheService.StartAsync(token);

        Assert.All(stalePartials, path => Assert.False(File.Exists(path), path));
        Assert.False(Directory.Exists(staleWorkspace));
        Assert.True(File.Exists(inFlightPartial));
        Assert.True(Directory.Exists(inFlightWorkspace));
        Assert.True(File.Exists(entry));
        Assert.True(File.Exists(unrelated));
    }

    [Fact]
    public async Task GeneratedOutput_IsPublished_WhenTheClientGivesUpAfterGeneration()
    {
        var token = TestContext.Current.CancellationToken;
        _config.SubtitleMode = SubtitleProcessingMode.GenerateMks;
        var source = Path.Join(_tempDataPath, "abandoned-after-mux.ass");
        await File.WriteAllTextAsync(source, "plain", token);
        var itemId = Guid.NewGuid();
        var output = Path.Join(_customCachePath, $"{itemId:N}_{SubtitleCacheFingerprint.Create(source, _config.SubtitleMode)}.mks");
        using var client = CancellationTokenSource.CreateLinkedTokenSource(token);
        var muxer = new MksMuxer(NullLogger<MksMuxer>.Instance, () => "ffmpeg", async (startInfo, ct) =>
        {
            await File.WriteAllTextAsync(startInfo.ArgumentList[^1], "mks-data", ct);
            await client.CancelAsync();
            return 0;
        });
        using var service = new SubtitleCacheService(() => _config, _assProcessor, null, muxer, _customCachePath, NullLogger<SubtitleCacheService>.Instance);

        var result = await service.GetOrGenerateSubtitleAsync(itemId, source, cancellationToken: client.Token);

        Assert.True(result.IsReady);
        Assert.Equal(output, result.Path);
        Assert.Equal("mks-data", await File.ReadAllTextAsync(output, token));
        Assert.Empty(Directory.GetFiles(_customCachePath, "*.partial.*"));
    }

    private async Task<(Guid ItemId, string Source, string CachePath)> AddCachedSubtitleAsync(string name, DateTime lastWriteUtc, CancellationToken cancellationToken)
    {
        var source = Path.Join(_tempDataPath, name + ".ass");
        await File.WriteAllTextAsync(source, name, cancellationToken);
        var itemId = Guid.NewGuid();
        var cachePath = Path.Join(_customCachePath, $"{itemId:N}_{SubtitleCacheFingerprint.Create(source, SubtitleProcessingMode.Subsetting)}.ass");
        await File.WriteAllTextAsync(cachePath, "cached " + name, cancellationToken);
        File.SetLastWriteTimeUtc(cachePath, lastWriteUtc);
        File.SetLastAccessTimeUtc(cachePath, lastWriteUtc);
        return (itemId, source, cachePath);
    }

    private sealed class QuotaTimeProvider : TimeProvider
    {
        internal long Timestamp { get; set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Timestamp;
    }

    private async Task<string> AddOversizedExternalCacheFileAsync(string name, CancellationToken cancellationToken)
    {
        var path = Path.Join(_customCachePath, name);
        await File.WriteAllBytesAsync(path, new byte[((long)_config.MaxCacheSizeMB * 1024 * 1024) + 1], cancellationToken);
        File.SetLastAccessTimeUtc(path, DateTime.UtcNow.AddHours(-1));
        return path;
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
