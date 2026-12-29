using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Configuration;
using Jellyfin.Plugin.AssSubsetter.Core;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Jellyfin.Plugin.AssSubsetter.Fonts.Runtime;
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

    // Clients and proxies give up on a response after about a minute, so playback gets its fallback well before that.
    private static readonly TimeSpan _playbackFontWait = TimeSpan.FromSeconds(30);

    private readonly RuntimeFontLibrary? _fontLibrary;
    private readonly FontCatalogReadiness? _fontReadiness;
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
    /// <param name="fontReadiness">Reports when startup has loaded the published fonts.</param>
    public SubtitleCacheService(
        Func<PluginConfiguration> configFactory,
        AssProcessor assProcessor,
        AssToSupConverter? assToSupConverter,
        MksMuxer? mksMuxer,
        string cacheFolderPath,
        ILogger<SubtitleCacheService> logger,
        RuntimeFontLibrary? fontLibrary = null,
        FontCatalogReadiness? fontReadiness = null)
    {
        _configFactory = configFactory;
        _fontLibrary = fontLibrary;
        _fontReadiness = fontReadiness;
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

    /// <summary>What a subtitle is generated for.</summary>
    private enum Purpose
    {
        /// <summary>Someone is watching the video.</summary>
        Playback,

        /// <summary>Someone is about to watch the video.</summary>
        NextEpisode,

        /// <summary>The video was added to the library or updated.</summary>
        LibraryUpdate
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
    /// <param name="video">The video's stored size and pixel shape, which a SUP is rendered for.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The result containing path and content type.</returns>
    public virtual Task<SubtitleResult> GetOrGenerateSubtitleAsync(Guid itemId, string originalAssPath, VideoGeometry video, CancellationToken cancellationToken = default)
        => GetOrGenerateAsync(itemId, originalAssPath, video, Purpose.Playback, cancellationToken);

    /// <summary>
    ///     Prepares the subset subtitle of the episode that plays next. A SUP conversion queues behind those requested by
    ///     playback and waits for queue space instead of being dropped.
    /// </summary>
    /// <param name="itemId">The media item identifier.</param>
    /// <param name="originalAssPath">The physical path of the original ASS file.</param>
    /// <param name="video">The video's stored size and pixel shape, which a SUP is rendered for.</param>
    /// <param name="cancellationToken">The cancellation token, which also ends a wait for queue space.</param>
    /// <returns>The result containing path and content type.</returns>
    public virtual Task<SubtitleResult> PrepareSubtitleAsync(Guid itemId, string originalAssPath, VideoGeometry video, CancellationToken cancellationToken = default)
        => GetOrGenerateAsync(itemId, originalAssPath, video, Purpose.NextEpisode, cancellationToken);

    /// <summary>
    ///     Prepares the subset subtitle of a video that was added to the library or updated, queued like
    ///     <see cref="PrepareSubtitleAsync" />. It may never be watched, so in a full cache it replaces only entries
    ///     that were not used for days; without any, it is left for playback to generate.
    /// </summary>
    /// <param name="itemId">The media item identifier.</param>
    /// <param name="originalAssPath">The physical path of the original ASS file.</param>
    /// <param name="video">The video's stored size and pixel shape, which a SUP is rendered for.</param>
    /// <param name="cancellationToken">The cancellation token, which also ends a wait for queue space.</param>
    /// <returns>The result containing path and content type.</returns>
    public virtual Task<SubtitleResult> PrepareLibrarySubtitleAsync(Guid itemId, string originalAssPath, VideoGeometry video, CancellationToken cancellationToken = default)
        => GetOrGenerateAsync(itemId, originalAssPath, video, Purpose.LibraryUpdate, cancellationToken);

    private async Task<SubtitleResult> GetOrGenerateAsync(Guid itemId, string originalAssPath, VideoGeometry video, Purpose purpose, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(video);
        try
        {
            return await WaitForPublishedFontsAsync(purpose == Purpose.Playback, cancellationToken).ConfigureAwait(false)
                ? await GetOrGenerateSubtitleCoreAsync(itemId, originalAssPath, video, purpose, cancellationToken).ConfigureAwait(false)
                : CreateFallback(originalAssPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Unable to read subtitle cache dependencies for item {ItemId}.", itemId);
            return CreateFallback(originalAssPath);
        }
    }

    /// <summary>Waits until startup has loaded the published fonts; before that every font looks missing and would be left out of the output.</summary>
    private async Task<bool> WaitForPublishedFontsAsync(bool forPlayback, CancellationToken cancellationToken)
    {
        if (_fontReadiness is null)
        {
            return true;
        }

        try
        {
            // A failed recovery also ends the wait: the library then stays empty until it is repaired.
            await _fontReadiness.WaitAsync(cancellationToken).WaitAsync(forPlayback ? _playbackFontWait : Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("[AssSubsetter] The font catalog is still being recovered; a playback request gets the configured fallback instead of waiting.");
            return false;
        }
    }

    private async Task<SubtitleResult> GetOrGenerateSubtitleCoreAsync(Guid itemId, string originalAssPath, VideoGeometry video, Purpose purpose, CancellationToken cancellationToken)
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
            new VideoGeometry(video.Width > 0 ? video.Width : 1920, video.Height > 0 ? video.Height : 1080, video.PixelAspectRatio),
            () => purpose != Purpose.LibraryUpdate);
        var cachePath = CaptureCacheIdentity(request).Path;
        if (TryUseCachedFile(request, cachePath))
        {
            return new SubtitleResult(cachePath, format.ContentType, true);
        }

        // Rendering SUP can take minutes, so it always runs on the bounded scheduler, and playback waits for it only when
        // configured to.
        if (format == _sup)
        {
            Func<CancellationToken, Task> convert = async token => { await GetOrGenerateSupAsync(itemId, originalAssPath, request.Video, () => _scheduler.IsWanted(cachePath), token).ConfigureAwait(false); };
            if (purpose != Purpose.Playback)
            {
                // Background work waits for queue space; only stopping refuses it, which needs no warning.
                await _scheduler.EnqueueAsync(cachePath, convert, request.IsWanted(), cancellationToken).ConfigureAwait(false);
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

        // The conversion names its output for the fonts and source it started with, which may have changed while it was
        // queued. Only a failed conversion falls back to the original, as configured.
        var convertedPath = CaptureCacheIdentity(request).Path;
        return TryUseCachedFile(request, convertedPath)
            ? new SubtitleResult(convertedPath, request.Format.ContentType, true)
            : CreateFallback(request.SourcePath);
    }

    /// <summary>Gets a cached SUP file or generates it from the source subtitle.</summary>
    /// <param name="itemId">The media item identifier.</param>
    /// <param name="originalAssPath">The source subtitle path.</param>
    /// <param name="video">The video's stored size and pixel shape, which the SUP is rendered for.</param>
    /// <param name="isWanted">Whether someone is watching or about to watch the video by now.</param>
    /// <param name="cancellationToken">Cancels the conversion or its wait for the cache file.</param>
    /// <returns>The cached SUP path, or an empty path when the conversion failed, had no room or no converter is available.</returns>
    protected internal virtual async Task<string> GetOrGenerateSupAsync(Guid itemId, string originalAssPath, VideoGeometry video, Func<bool> isWanted, CancellationToken cancellationToken = default)
    {
        var request = new CacheRequest(itemId, originalAssPath, _sup, video, isWanted);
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
            var hasRoom = true;
            var success = await AtomicCacheFile.WriteAsync(
                cachePath,
                async (temporaryPath, token) =>
                {
                    var generated = await request.Format.GenerateAsync(request.SourcePath, request.Video, temporaryPath, estimate => hasRoom = EnsureCapacity(estimate, request.IsWanted()), token).ConfigureAwait(false);
                    return generated && (validation?.IsComplete ?? true)
                        && request.Format.IsReady(temporaryPath)
                        && StringComparer.Ordinal.Equals(cachePath, CaptureCacheIdentity(request).Path);
                },
                _logger,
                cancellationToken,
                (temporaryPath, finalPath) => hasRoom = _quota.Publish(temporaryPath, finalPath, CacheCapacityBytes, request.IsWanted())).ConfigureAwait(false);

            if (success && request.Format.IsReady(cachePath))
            {
                TouchFile(cachePath);
                return cachePath;
            }

            if (!hasRoom)
            {
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    _logger.LogInformation("[AssSubsetter] The cache is full of recently used subtitles, so the subtitle in {Mode} for item {ItemId} is left for playback to generate.", request.Format.Mode, request.ItemId);
                }

                return null;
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

    private bool EnsureCapacity(Func<long> estimateBytes, bool wanted)
    {
        try
        {
            return _quota.EnsureCapacity(estimateBytes(), CacheCapacityBytes, wanted);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(exception, "[AssSubsetter] Could not check subtitle cache capacity.");
            return true;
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

        // A metadata refresh reaches every video; if it counted as use, no entry would ever be idle.
        if (request.IsWanted())
        {
            TouchFile(path);
        }

        return true;
    }

    // The access time orders LRU eviction and tells which entries are idle. Nothing in the plugin reads a cache file's
    // write time: fingerprints use the source's, so renewing it changes only Jellyfin's cleanup and the Last-Modified header.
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
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The file is still served; it only looks older than it is.
        }
    }

    private SubtitleResult CreateFallback(string originalAssPath) => new(GetFallbackPath(originalAssPath), "text/x-ssa", false);

    private string GetFallbackPath(string originalAssPath) => Config.FallbackToOriginalOnError ? originalAssPath : string.Empty;

    // IsWanted tells whether someone is watching or about to watch the video, which can change while a SUP is converted.
    private readonly record struct CacheRequest(Guid ItemId, string SourcePath, SubtitleCacheFormat Format, VideoGeometry Video, Func<bool> IsWanted);
}
