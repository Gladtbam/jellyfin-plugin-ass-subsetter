using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Configuration;
using Jellyfin.Plugin.AssSubsetter.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AssSubsetter.ScheduledTasks;

/// <summary>
///     Background service that tracks library scans and preemptively generates subset fonts.
///     Each item waits in the queue at most once and is processed one at a time, so a bulk scan neither drops
///     items nor processes the same item for every update it receives.
/// </summary>
public class LibraryScanTracker : IHostedService, IDisposable
{
    private readonly SubtitleCacheService _cacheService;
    private readonly Func<PluginConfiguration> _configFactory;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<LibraryScanTracker> _logger;
    private readonly SubtitleStreamResolver _subtitleStreamResolver;

    // The queue holds item ids; the latest state of each waiting item is kept here until it is taken.
    private readonly ConcurrentDictionary<Guid, Video> _pending = new();

    private readonly Channel<Guid> _processQueue = Channel.CreateUnbounded<Guid>(
        new UnboundedChannelOptions { SingleReader = true });

    private Task? _consumerTask;

    private CancellationTokenSource? _cts;
    private bool _disposed;

    /// <summary>
    ///     Initializes a new instance of the <see cref="LibraryScanTracker" /> class.
    /// </summary>
    /// <param name="libraryManager">The library manager instance.</param>
    /// <param name="cacheService">The subtitle cache service.</param>
    /// <param name="subtitleStreamResolver">Lists the external ASS subtitles Jellyfin records for an item.</param>
    /// <param name="configFactory">The plugin configuration factory.</param>
    /// <param name="logger">The logger instance.</param>
    public LibraryScanTracker(
        ILibraryManager libraryManager,
        SubtitleCacheService cacheService,
        SubtitleStreamResolver subtitleStreamResolver,
        Func<PluginConfiguration> configFactory,
        ILogger<LibraryScanTracker> logger)
    {
        _libraryManager = libraryManager;
        _cacheService = cacheService;
        _subtitleStreamResolver = subtitleStreamResolver;
        _configFactory = configFactory;
        _logger = logger;
    }

    private PluginConfiguration Config => _configFactory();

    /// <summary>Unsubscribes from library events and disposes the linked cancellation source.</summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Subscribes to library item events and starts consuming the subtitle-processing queue.</summary>
    /// <param name="cancellationToken">A host startup token linked to the lifetime of the queue consumer.</param>
    /// <returns>A task that completes after the subscriptions and consumer are set up.</returns>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded += OnItemAdded;
        _libraryManager.ItemUpdated += OnItemUpdated;

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _consumerTask = Task.Run(() => ConsumeQueueAsync(_cts.Token), _cts.Token);

        _logger.LogInformation("[AssSubsetter] LibraryScanTracker started.");
        return Task.CompletedTask;
    }

    /// <summary>Unsubscribes from library events, closes the queue, and cancels its consumer.</summary>
    /// <param name="cancellationToken">The host shutdown token supplied by the hosted-service contract.</param>
    /// <returns>A task that completes after the queue consumer exits.</returns>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            _libraryManager.ItemAdded -= OnItemAdded;
            _libraryManager.ItemUpdated -= OnItemUpdated;
        }
        catch (ObjectDisposedException)
        {
            // Ignore exceptions if the manager is already disposed during shutdown
        }

        _processQueue.Writer.TryComplete();

        if (_cts != null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }

        if (_consumerTask != null)
        {
            try
            {
                await _consumerTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected during shutdown
            }
        }
    }

    private void OnItemAdded(object? sender, ItemChangeEventArgs e) => EnqueueItem(e.Item);

    private void OnItemUpdated(object? sender, ItemChangeEventArgs e) => EnqueueItem(e.Item);

    private void EnqueueItem(BaseItem item)
    {
        if (!Config.EnableAutoScanProcessing || item is not Video video)
        {
            return;
        }

        while (true)
        {
            if (_pending.TryAdd(video.Id, video))
            {
                _processQueue.Writer.TryWrite(video.Id);
                return;
            }

            // Already waiting: keep its place but process the latest state, e.g. the resolution found by probing.
            // TryUpdate fails once the consumer has taken the item, and the next pass queues it again.
            if (_pending.TryGetValue(video.Id, out Video? waiting) && _pending.TryUpdate(video.Id, video, waiting))
            {
                return;
            }
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A failure processing one subtitle or library item must leave the background queue available for subsequent items.")]
    private async Task ConsumeQueueAsync(CancellationToken cancellationToken)
    {
        await foreach (Guid itemId in _processQueue.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!_pending.TryRemove(itemId, out Video? video))
            {
                continue;
            }

            try
            {
                // Jellyfin records external subtitles when it probes a new item, and the update it then raises queues the item again.
                foreach (string originalAssPath in _subtitleStreamResolver.GetExternalAssPaths(video))
                {
                    if (_logger.IsEnabled(LogLevel.Debug))
                    {
                        _logger.LogDebug("[AssSubsetter] Auto-scan processing item: {ItemId}", video.Id);
                    }

                    try
                    {
                        await _cacheService.GetOrGenerateSubtitleAsync(video.Id, originalAssPath, video.Width, video.Height, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }

                    // codeql[cs/catch-of-all-exceptions] Justification: A failed subtitle must not prevent other subtitles for the same item from being processed.
                    catch (Exception ex)
                    {
                        _logger.LogError(
                            ex,
                            "[AssSubsetter] Unexpected error auto-generating subtitle {SubtitlePath} for item {ItemId}",
                            originalAssPath,
                            video.Id);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            // codeql[cs/catch-of-all-exceptions] Justification: Prevent background task loop termination.
            catch (Exception ex)
            {
                _logger.LogError(ex, "[AssSubsetter] Unexpected error auto-generating subtitle for item {ItemId}", video.Id);
            }
        }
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
                _libraryManager.ItemAdded -= OnItemAdded;
                _libraryManager.ItemUpdated -= OnItemUpdated;
            }
            catch (ObjectDisposedException)
            {
                // Ignore exceptions if the manager is already disposed during shutdown
            }

            _cts?.Dispose();
        }

        _disposed = true;
    }
}
