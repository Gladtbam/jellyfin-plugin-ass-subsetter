using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Configuration;
using Jellyfin.Plugin.AssSubsetter.Core;
using Jellyfin.Plugin.AssSubsetter.Helpers;
using Jellyfin.Plugin.AssSubsetter.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AssSubsetter.Services;

/// <summary>
///     Service responsible for managing subtitle cache and enforcing LRU capacity limits.
/// </summary>
public class SubtitleCacheService : IHostedService, IDisposable
{
    // Jellyfin's "Clean Cache Directory" task deletes every file under its cache folder last written more than 30 days
    // ago. A hit renews the write time once it is this old, so an entry still in use never reaches that age, while the
    // Last-Modified header, and with it a client's cached copy, changes at most this often.
    private static readonly TimeSpan _writeTimeRenewalAge = TimeSpan.FromDays(7);

    // A generation writes its temporary files as it goes, and none runs this long, so older ones were abandoned.
    private static readonly TimeSpan _abandonedTemporaryAge = TimeSpan.FromHours(1);

    private readonly RuntimeFontLibrary? _fontLibrary;
    private readonly Func<PluginConfiguration> _configFactory;
    private readonly SubtitleCacheFormat _subsetting;
    private readonly SubtitleCacheFormat _sup;
    private readonly SubtitleCacheFormat _mks;

    private readonly AsyncKeyedLocker<string> _fileLocks = new(StringComparer.Ordinal);
    private readonly ILogger<SubtitleCacheService> _logger;
    private readonly SubtitleCacheQuota _quota;
    private readonly BoundedBackgroundScheduler _scheduler;
    private bool _disposed;

    /// <summary>
    ///     Initializes a new instance of the <see cref="SubtitleCacheService" /> class.
    /// </summary>
    /// <param name="configFactory">The plugin configuration factory.</param>
    /// <param name="assProcessor">The ASS processor instance.</param>
    /// <param name="assToSupConverter">The ASS to SUP converter instance.</param>
    /// <param name="cacheFolderPath">Optional custom cache path.</param>
    /// <param name="logger">The logger instance.</param>
    public SubtitleCacheService(Func<PluginConfiguration> configFactory, AssProcessor assProcessor, AssToSupConverter? assToSupConverter, string cacheFolderPath, ILogger<SubtitleCacheService> logger)
        : this(configFactory, assProcessor, assToSupConverter, null, cacheFolderPath, logger)
    {
    }

    /// <summary>
    ///     Initializes a new instance of the <see cref="SubtitleCacheService" /> class.
    /// </summary>
    /// <param name="configFactory">The configuration factory.</param>
    /// <param name="assProcessor">The ASS processor instance.</param>
    /// <param name="assToSupConverter">The ASS to SUP converter instance.</param>
    /// <param name="mksMuxer">The MKS muxer instance.</param>
    /// <param name="cacheFolderPath">Optional custom cache path.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="fontLibrary">The shared font selection and dependency validator.</param>
    public SubtitleCacheService(
        Func<PluginConfiguration> configFactory,
        AssProcessor assProcessor,
        AssToSupConverter? assToSupConverter,
        MksMuxer? mksMuxer,
        string cacheFolderPath,
        ILogger<SubtitleCacheService> logger,
        RuntimeFontLibrary? fontLibrary = null)
    {
        _configFactory = configFactory;
        _fontLibrary = fontLibrary;
        _subsetting = SubtitleCacheFormat.Subsetting(assProcessor);
        _sup = SubtitleCacheFormat.Sup(assToSupConverter);
        _mks = SubtitleCacheFormat.Mks(assProcessor, mksMuxer);
        _logger = logger;
        _scheduler = new BoundedBackgroundScheduler(logger);
        CacheFolderPath = !string.IsNullOrWhiteSpace(cacheFolderPath)
            ? cacheFolderPath
            : Plugin.Instance?.PluginCachePath ?? Path.Join(AppContext.BaseDirectory, "Cache");

        if (!Directory.Exists(CacheFolderPath))
        {
            Directory.CreateDirectory(CacheFolderPath);
        }

        _quota = new SubtitleCacheQuota(CacheFolderPath, logger, TimeProvider.System);
    }

    private PluginConfiguration Config => _configFactory();

    private long CacheCapacityBytes => (long)Config.MaxCacheSizeMB * 1024 * 1024;

    /// <summary>
    ///     Gets the cache folder path.
    /// </summary>
    public string CacheFolderPath { get; }

    /// <summary>
    ///     Gets the number of SUP conversions currently tracked by the service.
    /// </summary>
    internal int ActiveBackgroundConversionCount => _scheduler.Count;

    /// <summary>Removes temporary files that an earlier run left in the cache directory.</summary>
    /// <param name="cancellationToken">The host startup token supplied by the hosted-service contract.</param>
    /// <returns>A completed startup task.</returns>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        SubtitleCacheQuota.RemoveStaleTemporaryFiles(CacheFolderPath, DateTime.UtcNow - _abandonedTemporaryAge, _logger);
        return Task.CompletedTask;
    }

    /// <summary>Stops the background subtitle conversion scheduler.</summary>
    /// <param name="cancellationToken">A token that limits the wait for the scheduler to stop.</param>
    /// <returns>A task representing shutdown of the background workers.</returns>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _scheduler.StopAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stops and disposes the background conversion scheduler.</summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    ///     Releases managed lifecycle resources.
    /// </summary>
    /// <param name="disposing"><c>true</c> to release managed resources.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        if (disposing)
        {
            _scheduler.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        _disposed = true;
    }

    /// <summary>
    ///     Gets an existing subset subtitle file or generates one on-demand (JIT) for a playback request.
    /// </summary>
    /// <param name="itemId">The media item identifier.</param>
    /// <param name="originalAssPath">The physical path of the original ASS file.</param>
    /// <param name="videoWidth">The video frame width.</param>
    /// <param name="videoHeight">The video frame height.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The result containing path and content type.</returns>
    public Task<SubtitleResult> GetOrGenerateSubtitleAsync(Guid itemId, string originalAssPath, int videoWidth = 0, int videoHeight = 0, CancellationToken cancellationToken = default)
        => GetOrGenerateSubtitleAsync(itemId, originalAssPath, new VideoGeometry(videoWidth, videoHeight), cancellationToken);

    /// <summary>
    ///     Gets an existing subset subtitle file or generates one on-demand (JIT) for a playback request.
    /// </summary>
    /// <param name="itemId">The media item identifier.</param>
    /// <param name="originalAssPath">The physical path of the original ASS file.</param>
    /// <param name="video">The video's stored size and pixel shape, which a SUP is rendered for.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The result containing path and content type.</returns>
    public virtual Task<SubtitleResult> GetOrGenerateSubtitleAsync(Guid itemId, string originalAssPath, VideoGeometry video, CancellationToken cancellationToken = default)
        => GetOrGenerateAsync(itemId, originalAssPath, video, forPlayback: true, cancellationToken);

    /// <summary>
    ///     Prepares the subset subtitle ahead of playback, for automatic scanning and next-episode prefetch. A SUP conversion
    ///     queues behind those requested by playback and waits for queue space instead of being dropped.
    /// </summary>
    /// <param name="itemId">The media item identifier.</param>
    /// <param name="originalAssPath">The physical path of the original ASS file.</param>
    /// <param name="videoWidth">The video frame width.</param>
    /// <param name="videoHeight">The video frame height.</param>
    /// <param name="cancellationToken">The cancellation token, which also ends a wait for queue space.</param>
    /// <returns>The result containing path and content type.</returns>
    public Task<SubtitleResult> PrepareSubtitleAsync(Guid itemId, string originalAssPath, int videoWidth = 0, int videoHeight = 0, CancellationToken cancellationToken = default)
        => PrepareSubtitleAsync(itemId, originalAssPath, new VideoGeometry(videoWidth, videoHeight), cancellationToken);

    /// <summary>
    ///     Prepares the subset subtitle ahead of playback, for automatic scanning and next-episode prefetch. A SUP conversion
    ///     queues behind those requested by playback and waits for queue space instead of being dropped.
    /// </summary>
    /// <param name="itemId">The media item identifier.</param>
    /// <param name="originalAssPath">The physical path of the original ASS file.</param>
    /// <param name="video">The video's stored size and pixel shape, which a SUP is rendered for.</param>
    /// <param name="cancellationToken">The cancellation token, which also ends a wait for queue space.</param>
    /// <returns>The result containing path and content type.</returns>
    public virtual Task<SubtitleResult> PrepareSubtitleAsync(Guid itemId, string originalAssPath, VideoGeometry video, CancellationToken cancellationToken = default)
        => GetOrGenerateAsync(itemId, originalAssPath, video, forPlayback: false, cancellationToken);

    private async Task<SubtitleResult> GetOrGenerateAsync(Guid itemId, string originalAssPath, VideoGeometry video, bool forPlayback, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(video);
        try
        {
            return await GetOrGenerateSubtitleCoreAsync(itemId, originalAssPath, video, forPlayback, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Unable to read subtitle cache dependencies for item {ItemId}.", itemId);
            return CreateFallback(originalAssPath);
        }
    }

    private async Task<SubtitleResult> GetOrGenerateSubtitleCoreAsync(Guid itemId, string originalAssPath, VideoGeometry video, bool forPlayback, CancellationToken cancellationToken)
    {
        var format = Config.SubtitleMode switch
        {
            SubtitleProcessingMode.ConvertToSup => _sup,
            SubtitleProcessingMode.GenerateMks => _mks,
            _ => _subsetting
        };
        var request = new CacheRequest(
            itemId,
            originalAssPath,
            format,
            new VideoGeometry(video.Width > 0 ? video.Width : 1920, video.Height > 0 ? video.Height : 1080, video.PixelAspectRatio));
        var cachePath = CaptureCacheIdentity(request).Path;
        if (TryUseCachedFile(request, cachePath))
        {
            return new SubtitleResult(cachePath, format.ContentType, true);
        }

        // Rendering SUP can take minutes, so it always runs on the bounded scheduler, and playback waits for it only when
        // configured to.
        if (format == _sup)
        {
            Func<CancellationToken, Task> convert = async token => { await GetOrGenerateSupAsync(itemId, originalAssPath, request.Video, token).ConfigureAwait(false); };
            if (!forPlayback)
            {
                // Background work waits for queue space; only stopping refuses it, which needs no warning.
                await _scheduler.EnqueueAsync(cachePath, convert, cancellationToken).ConfigureAwait(false);
            }
            else if (Config.WaitForSupConversion)
            {
                return await WaitForSupConversionAsync(request, cachePath, convert, cancellationToken).ConfigureAwait(false);
            }
            else if (!_scheduler.TryEnqueue(cachePath, convert))
            {
                _logger.LogWarning("[AssSubsetter] SUP playback queue is full or stopping; conversion for item {ItemId} was not queued for playback.", itemId);
            }

            return new SubtitleResult(originalAssPath, "text/x-ssa", false);
        }

        var generatedPath = await GenerateMissingCacheFileAsync(request, cachePath, cancellationToken).ConfigureAwait(false);
        return generatedPath is null ? CreateFallback(originalAssPath) : new SubtitleResult(generatedPath, format.ContentType, true);
    }

    private async Task<SubtitleResult> WaitForSupConversionAsync(CacheRequest request, string cachePath, Func<CancellationToken, Task> convert, CancellationToken cancellationToken)
    {
        // A full queue means minutes of conversions ahead of this one, longer than a client or proxy waits for a response
        // (60 seconds for nginx and mpv), so the request gets the configured fallback now instead of waiting for space.
        // With the fallback disabled that is a 503, which tells the client to retry.
        if (!_scheduler.TryEnqueue(cachePath, convert, out var conversion))
        {
            _logger.LogWarning("[AssSubsetter] SUP conversion queue is full or stopping; item {ItemId} gets the configured fallback instead of waiting.", request.ItemId);
            return CreateFallback(request.SourcePath);
        }

        // The conversion belongs to the scheduler and runs under its shutdown token. A client that gives up only stops
        // waiting, so the finished SUP is still cached for its retry, and concurrent requests share one conversion.
        await conversion.WaitAsync(cancellationToken).ConfigureAwait(false);

        // Only a failed conversion falls back to the original, as configured.
        return TryUseCachedFile(request, cachePath)
            ? new SubtitleResult(cachePath, request.Format.ContentType, true)
            : CreateFallback(request.SourcePath);
    }

    /// <summary>Gets a cached SUP file or generates it from the source subtitle.</summary>
    /// <param name="itemId">The media item identifier.</param>
    /// <param name="originalAssPath">The source subtitle path.</param>
    /// <param name="video">The video's stored size and pixel shape, which the SUP is rendered for.</param>
    /// <param name="cancellationToken">Cancels the conversion or its wait for the cache file.</param>
    /// <returns>The cached SUP path, or an empty path when the conversion failed or no converter is available.</returns>
    protected internal virtual async Task<string> GetOrGenerateSupAsync(Guid itemId, string originalAssPath, VideoGeometry video, CancellationToken cancellationToken = default)
    {
        var request = new CacheRequest(itemId, originalAssPath, _sup, video);
        var cachePath = CaptureCacheIdentity(request).Path;
        if (TryUseCachedFile(request, cachePath))
        {
            return cachePath;
        }

        // The caller applies the configured fallback, which is the original ASS and must not be served as SUP.
        return await GenerateMissingCacheFileAsync(request, cachePath, cancellationToken).ConfigureAwait(false) ?? string.Empty;
    }

    private (string Path, SubtitleFontDependencies? Dependencies) CaptureCacheIdentity(CacheRequest request)
    {
        var dependencies = _fontLibrary?.GetSubtitleDependencies(request.SourcePath, request.Format.DrawsFallbackFonts);
        var fingerprint = SubtitleCacheFingerprint.Create(
            request.SourcePath,
            request.Format.Mode,
            request.Video.Width,
            request.Video.Height,
            request.Format.GetFrameRate(Config),
            dependencies?.Fingerprint ?? string.Empty,
            request.Video.SupCanvas.PixelAspect);
        return (Path.Join(CacheFolderPath, $"{request.ItemId:N}_{fingerprint}{request.Format.Extension}"), dependencies);
    }

    private async Task<string?> GenerateMissingCacheFileAsync(CacheRequest request, string cachePath, CancellationToken cancellationToken)
    {
        IDisposable fileLock;
        try
        {
            fileLock = await _fileLocks.LockAsync(cachePath, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Format.FallsBackWhenCancelled)
        {
            return null;
        }

        using (fileLock)
        {
            if (TryUseCachedFile(request, cachePath))
            {
                return cachePath;
            }

            if (request.Format.MissingGenerator is { } missingGenerator)
            {
                _logger.LogWarning("[AssSubsetter] {Generator} is not available, so {Mode} cannot be generated for item {ItemId}.", missingGenerator, request.Format.Mode, request.ItemId);
                return null;
            }

            var (currentPath, dependencies) = CaptureCacheIdentity(request);
            if (!StringComparer.Ordinal.Equals(cachePath, currentPath))
            {
                return null;
            }

            using var validation = dependencies is null ? null : _fontLibrary?.BeginDependencyValidation(dependencies);
            var success = await AtomicCacheFile.WriteAsync(
                cachePath,
                async (temporaryPath, token) =>
                {
                    var generated = await request.Format.GenerateAsync(request.SourcePath, request.Video, temporaryPath, EnsureCapacity, token).ConfigureAwait(false);
                    return generated && (validation?.IsComplete ?? true)
                        && request.Format.IsReady(temporaryPath)
                        && StringComparer.Ordinal.Equals(cachePath, CaptureCacheIdentity(request).Path);
                },
                _logger,
                cancellationToken,
                (temporaryPath, finalPath) => _quota.Publish(temporaryPath, finalPath, CacheCapacityBytes)).ConfigureAwait(false);

            if (success && request.Format.IsReady(cachePath))
            {
                TouchFile(cachePath);
                return cachePath;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                // A client that gave up, or shutdown, stopped the generation; nothing failed.
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug("[AssSubsetter] Subtitle cache generation in {Mode} for item {ItemId} was cancelled.", request.Format.Mode, request.ItemId);
                }

                return null;
            }

            _logger.LogWarning("[AssSubsetter] Subtitle cache generation failed in {Mode} for item {ItemId}.", request.Format.Mode, request.ItemId);
            return null;
        }
    }

    private void EnsureCapacity(Func<long> estimateBytes)
    {
        try
        {
            _quota.EnsureCapacity(estimateBytes(), CacheCapacityBytes);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(exception, "[AssSubsetter] Could not check subtitle cache capacity.");
        }
    }

    private bool TryUseCachedFile(CacheRequest request, string path)
    {
        if (!request.Format.IsReady(path))
        {
            return false;
        }

        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("[AssSubsetter] Subtitle cache hit in {Mode} for item {ItemId}.", request.Format.Mode, request.ItemId);
        }

        TouchFile(path);
        return true;
    }

    // The access time orders LRU eviction. Nothing in the plugin reads a cache file's write time: fingerprints use the
    // source's, so renewing it changes only Jellyfin's cleanup and the Last-Modified header.
    private static void TouchFile(string path)
    {
        try
        {
            var now = DateTime.UtcNow;
            File.SetLastAccessTimeUtc(path, now);
            if (now - File.GetLastWriteTimeUtc(path) >= _writeTimeRenewalAge)
            {
                File.SetLastWriteTimeUtc(path, now);
            }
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

    private SubtitleResult CreateFallback(string originalAssPath) => new(GetFallbackPath(originalAssPath), "text/x-ssa", false);

    private string GetFallbackPath(string originalAssPath) => Config.FallbackToOriginalOnError ? originalAssPath : string.Empty;

    private readonly record struct CacheRequest(Guid ItemId, string SourcePath, SubtitleCacheFormat Format, VideoGeometry Video);
}
