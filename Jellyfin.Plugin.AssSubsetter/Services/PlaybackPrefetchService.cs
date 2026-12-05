using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AssSubsetter.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AssSubsetter.Services;

/// <summary>
///     Background service that monitors playback progress and prefetches (subsets)
///     the next episode's ASS subtitles when the user is nearing the end of the current episode.
/// </summary>
public class PlaybackPrefetchService : IHostedService, IDisposable
{
    private readonly SubtitleCacheService _cacheService;
    private readonly Func<PluginConfiguration> _configFactory;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<PlaybackPrefetchService> _logger;
    private readonly ISessionManager _sessionManager;
    private readonly SubtitleStreamResolver _subtitleStreamResolver;

    /// <summary>
    ///     Tracks which session+item combinations have already triggered a prefetch
    ///     to avoid redundant work. Key format: "{SessionId}_{ItemId}".
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _triggeredPrefetches = new();
    private readonly ConcurrentDictionary<string, Lazy<Task>> _prefetchTasks = new(StringComparer.Ordinal);
    private readonly Lock _taskGate = new();
    private readonly CancellationTokenSource _stoppingCts = new();

    private bool _disposed;
    private bool _started;
    private bool _stopping;

    /// <summary>
    ///     Initializes a new instance of the <see cref="PlaybackPrefetchService" /> class.
    /// </summary>
    /// <param name="sessionManager">The session manager instance.</param>
    /// <param name="libraryManager">The library manager instance.</param>
    /// <param name="cacheService">The subtitle cache service.</param>
    /// <param name="subtitleStreamResolver">Lists the external ASS subtitles Jellyfin records for the next episode.</param>
    /// <param name="configFactory">The plugin configuration factory.</param>
    /// <param name="logger">The logger instance.</param>
    public PlaybackPrefetchService(
        ISessionManager sessionManager,
        ILibraryManager libraryManager,
        SubtitleCacheService cacheService,
        SubtitleStreamResolver subtitleStreamResolver,
        Func<PluginConfiguration> configFactory,
        ILogger<PlaybackPrefetchService> logger)
    {
        _sessionManager = sessionManager;
        _libraryManager = libraryManager;
        _cacheService = cacheService;
        _subtitleStreamResolver = subtitleStreamResolver;
        _configFactory = configFactory;
        _logger = logger;
    }

    private PluginConfiguration Config => _configFactory();

    /// <summary>
    ///     Gets the number of currently tracked prefetch tasks.
    /// </summary>
    internal int ActivePrefetchTaskCount => _prefetchTasks.Count;

    /// <summary>Unsubscribes from playback events, cancels prefetch work, and disposes its cancellation source.</summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Registers the playback progress and stop handlers used to schedule subtitle prefetch.</summary>
    /// <param name="cancellationToken">The host startup token supplied by the hosted-service contract.</param>
    /// <returns>A completed task after the handlers are registered.</returns>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_started)
        {
            return Task.CompletedTask;
        }

        _sessionManager.PlaybackProgress += OnPlaybackProgress;
        _sessionManager.PlaybackStopped += OnPlaybackStopped;
        _started = true;
        _logger.LogInformation("[AssSubsetter] PlaybackPrefetchService started.");
        return Task.CompletedTask;
    }

    /// <summary>Removes playback handlers, cancels active prefetch work, and waits for the running tasks.</summary>
    /// <param name="cancellationToken">A token that limits the wait for running prefetch tasks.</param>
    /// <returns>A task representing shutdown of in-flight prefetch work.</returns>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            _sessionManager.PlaybackProgress -= OnPlaybackProgress;
            _sessionManager.PlaybackStopped -= OnPlaybackStopped;
        }
        catch (ObjectDisposedException)
        {
            // Ignore exceptions if the manager is already disposed during shutdown
        }

        lock (_taskGate)
        {
            _stopping = true;
        }

        // No prefetch can start once stopping is set, so this is every prefetch still running.
        var tasks = RunningPrefetches();
        await _stoppingCts.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(tasks).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Waits for the prefetches already started to finish, without cancelling them.</summary>
    /// <returns>A task that completes when those prefetches have finished.</returns>
    internal Task WaitForRunningPrefetchesAsync() => Task.WhenAll(RunningPrefetches());

    // A prefetch is tracked before the event that starts it returns, and stays tracked until it finishes.
    private Task[] RunningPrefetches()
    {
        lock (_taskGate)
        {
            return
            [
                .. _prefetchTasks.Values
                    .Where(static lazy => lazy.IsValueCreated)
                    .Select(static lazy => lazy.Value)
            ];
        }
    }

    private void OnPlaybackProgress(object? sender, PlaybackProgressEventArgs e)
    {
        if (!Config.EnablePrefetchSubsetting)
        {
            return;
        }

        if (e.Item is not Episode episode)
        {
            return;
        }

        var positionTicks = e.PlaybackPositionTicks;
        var runtimeTicks = episode.RunTimeTicks;

        if (positionTicks is null or <= 0 || runtimeTicks is null or <= 0)
        {
            return;
        }

        var progressPercent = (double)positionTicks.Value / runtimeTicks.Value * 100.0;

        if (progressPercent < Config.PrefetchTriggerPercent)
        {
            return;
        }

        var sessionId = e.Session?.Id ?? string.Empty;
        var prefetchKey = $"{sessionId}_{episode.Id}";

        Lazy<Task>? candidate = null;
        candidate = new Lazy<Task>(
            () => Task.Run(
                () => RunTrackedPrefetchAsync(prefetchKey, candidate!, episode),
                CancellationToken.None),
            LazyThreadSafetyMode.ExecutionAndPublication);
        lock (_taskGate)
        {
            if (_stopping || !_triggeredPrefetches.TryAdd(prefetchKey, 0))
            {
                return;
            }

            var tracked = _prefetchTasks.GetOrAdd(prefetchKey, candidate);
            if (!ReferenceEquals(tracked, candidate))
            {
                return;
            }

            _ = candidate.Value;
        }

        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "[AssSubsetter] Playback progress for episode {EpisodeName} (S{Season}E{Episode}) reached {Percent:F1}%, triggering prefetch for next episode.",
                episode.Name,
                episode.ParentIndexNumber,
                episode.IndexNumber,
                progressPercent);
        }
    }

    private async Task RunTrackedPrefetchAsync(string prefetchKey, Lazy<Task> trackedTask, Episode episode)
    {
        try
        {
            await PrefetchNextEpisodeAsync(episode, _stoppingCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stoppingCts.IsCancellationRequested)
        {
            _logger.LogInformation("[AssSubsetter] Prefetch cancelled because the application is stopping.");
        }

        // codeql[cs/catch-of-all-exceptions] Justification: Prevent an unobserved background task exception.
        catch (Exception ex)
        {
            _logger.LogError(ex, "[AssSubsetter] Error occurred while prefetching next episode subtitles.");
        }
        finally
        {
            ((ICollection<KeyValuePair<string, Lazy<Task>>>)_prefetchTasks)
                .Remove(new KeyValuePair<string, Lazy<Task>>(prefetchKey, trackedTask));
        }
    }

    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        if (e.Item is not Episode episode)
        {
            return;
        }

        var sessionId = e.Session?.Id ?? string.Empty;
        var prefetchKey = $"{sessionId}_{episode.Id}";

        _triggeredPrefetches.TryRemove(prefetchKey, out _);
    }

    private async Task PrefetchNextEpisodeAsync(Episode currentEpisode, CancellationToken cancellationToken)
    {
        if (currentEpisode.IndexNumber is null)
        {
            _logger.LogDebug("[AssSubsetter] Current episode has no index number, skipping prefetch.");
            return;
        }

        var nextEpisode = FindNextEpisode(currentEpisode);

        if (nextEpisode is null)
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("[AssSubsetter] No next episode found for {EpisodeName}, skipping prefetch.", currentEpisode.Name);
            }

            return;
        }

        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("[AssSubsetter] Found next episode: {NextEpisodeName} (S{Season}E{Episode}). Prefetching all ASS subtitles...", nextEpisode.Name, nextEpisode.ParentIndexNumber, nextEpisode.IndexNumber);
        }

        // The same subtitle streams playback resolves, so the prefetched cache entries are the ones playback requests.
        var assPaths = _subtitleStreamResolver.GetExternalAssPaths(nextEpisode);

        if (assPaths.Count == 0)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("[AssSubsetter] No external ASS subtitle files found for next episode {ItemId}.", nextEpisode.Id);
            }

            return;
        }

        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("[AssSubsetter] Found {Count} ASS subtitle file(s) for next episode. Starting prefetch...", assPaths.Count);
        }

        var geometry = _subtitleStreamResolver.GetVideoGeometry(nextEpisode);
        foreach (var assPath in assPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    _logger.LogInformation("[AssSubsetter] Prefetch processing: {AssPath}", assPath);
                }

                await _cacheService.PrepareSubtitleAsync(nextEpisode.Id, assPath, geometry, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                _logger.LogError(ex, "[AssSubsetter] Failed to prefetch subtitle (IO Error): {AssPath}", assPath);
            }
            catch (UnauthorizedAccessException ex)
            {
                _logger.LogError(ex, "[AssSubsetter] Failed to prefetch subtitle (Permission Error): {AssPath}", assPath);
            }
        }

        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("[AssSubsetter] Prefetch completed for next episode: {NextEpisodeName}.", nextEpisode.Name);
        }
    }

    private Episode? FindNextEpisode(Episode currentEpisode)
    {
        // Jellyfin groups a series' episodes by this key across season folders, virtual seasons and libraries.
        var seriesKey = currentEpisode.SeriesPresentationUniqueKey;
        if (string.IsNullOrEmpty(seriesKey))
        {
            return null;
        }

        var episodes = _libraryManager.GetItemList(new InternalItemsQuery
        {
            SeriesPresentationUniqueKey = seriesKey,
            IncludeItemTypes = [BaseItemKind.Episode],
            IsVirtualItem = false
        });

        return SelectNextEpisode(currentEpisode, episodes.OfType<Episode>());
    }

    /// <summary>
    ///     Picks the episode with a file that follows the current one in season and episode order.
    /// </summary>
    /// <param name="currentEpisode">The episode being played.</param>
    /// <param name="seriesEpisodes">The episodes of the same series.</param>
    /// <returns>The next episode, or <see langword="null" /> when none follows.</returns>
    internal static Episode? SelectNextEpisode(Episode currentEpisode, IEnumerable<Episode> seriesEpisodes)
    {
        if (currentEpisode.IndexNumber is not int currentNumber)
        {
            return null;
        }

        // A file holding several episodes (E01-E02) is followed by the episode after its last one.
        var lastNumber = Math.Max(currentNumber, currentEpisode.IndexNumberEnd ?? currentNumber);
        var season = currentEpisode.ParentIndexNumber;
        return seriesEpisodes
            .Where(episode => episode.Id != currentEpisode.Id
                && !episode.IsVirtualItem
                && !string.IsNullOrEmpty(episode.Path)
                && episode.IndexNumber.HasValue
                // Episodes without a season number only follow one another.
                && episode.ParentIndexNumber.HasValue == season.HasValue
                && (episode.ParentIndexNumber == season
                    ? episode.IndexNumber > lastNumber
                    : episode.ParentIndexNumber > season))
            .OrderBy(episode => episode.ParentIndexNumber)
            .ThenBy(episode => episode.IndexNumber)
            // The same episode can exist in several libraries; prefer the one of the series being played.
            .ThenBy(episode => episode.SeriesId == currentEpisode.SeriesId ? 0 : 1)
            .ThenBy(episode => episode.Path, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    /// <summary>
    ///     Releases unmanaged and - optionally - managed resources.
    /// </summary>
    /// <param name="disposing"><c>true</c> to release both managed and unmanaged resources.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        if (disposing)
        {
            try
            {
                _sessionManager.PlaybackProgress -= OnPlaybackProgress;
                _sessionManager.PlaybackStopped -= OnPlaybackStopped;
            }
            catch (ObjectDisposedException)
            {
                // Ignore exceptions if the manager is already disposed during shutdown
            }

            lock (_taskGate)
            {
                _stopping = true;
            }

            _stoppingCts.Cancel();
            _stoppingCts.Dispose();
        }

        _disposed = true;
    }
}
