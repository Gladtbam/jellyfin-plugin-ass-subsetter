using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Configuration;
using Jellyfin.Plugin.AssSubsetter.Core;
using Jellyfin.Plugin.AssSubsetter.Helpers;
using Jellyfin.Plugin.AssSubsetter.Models;
using Jellyfin.Plugin.AssSubsetter.Services;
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
        _assProcessor = new AssProcessor(() => _config, _fontLibrary.Library, assParser, new NullLogger<AssProcessor>());

        _cacheService = new SubtitleCacheService(() => _config, _assProcessor, null, _customCachePath, new NullLogger<SubtitleCacheService>());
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
        var processor = new Mock<AssProcessor>(config, _fontLibrary.Library, new AssDocumentParser(), NullLogger<AssProcessor>.Instance);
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
        var processor = new Mock<AssProcessor>(config, _fontLibrary.Library, new AssDocumentParser(), NullLogger<AssProcessor>.Instance);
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
        quota.EnsureCapacity(0, Limit);

        var external = Path.Join(_customCachePath, "added-externally.sup");
        await File.WriteAllBytesAsync(external, new byte[700 * 1024], token);
        File.SetLastAccessTimeUtc(external, now.AddHours(-2));
        File.SetLastAccessTimeUtc(touched, now);
        clock.Timestamp = TimeSpan.FromMinutes(1).Ticks;

        quota.EnsureCapacity(0, Limit);

        Assert.True(File.Exists(touched));
        Assert.False(File.Exists(external));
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
