using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Jellyfin.Plugin.AssSubsetter.ScheduledTasks;
using Jellyfin.Plugin.AssSubsetter.Services;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

/// <summary>Schedules persisted font requests once Jellyfin tasks are registered and maintenance gates are idle.</summary>
public sealed class FontOperationRequestScheduler : BackgroundService, IFontOperationRequestDispatcher
{
    private static readonly TimeSpan _defaultRetryDelay = TimeSpan.FromSeconds(5);
    private readonly TimeSpan _retryDelay;
    private readonly IFontOperationRepository _repository;
    private readonly ITaskManager _taskManager;
    private readonly Func<bool> _isBusy;
    private readonly Func<FontOperationKind, CancellationToken, Task<FontTaskExecutionResult>> _executePending;
    private readonly ILogger<FontOperationRequestScheduler> _logger;
    private readonly FontCatalogReadiness? _readiness;
    private readonly SemaphoreSlim _signal = new(1, 1);

    /// <summary>Initializes a new instance of the <see cref="FontOperationRequestScheduler"/> class.</summary>
    /// <param name="repository">The durable pending authorization queue.</param>
    /// <param name="taskManager">The registered Jellyfin task queue.</param>
    /// <param name="isBusy">The shared task gate state.</param>
    /// <param name="executePending">Consumes existing authorization without scheduled-task fallback.</param>
    /// <param name="logger">Records scheduling failures.</param>
    /// <param name="readiness">The shared startup recovery result.</param>
    public FontOperationRequestScheduler(IFontOperationRepository repository, ITaskManager taskManager, Func<bool> isBusy, Func<FontOperationKind, CancellationToken, Task<FontTaskExecutionResult>> executePending, ILogger<FontOperationRequestScheduler> logger, FontCatalogReadiness? readiness = null)
        : this(repository, taskManager, isBusy, executePending, logger, readiness, _defaultRetryDelay)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="FontOperationRequestScheduler"/> class with a custom wait before a blocked queue is checked again.</summary>
    /// <param name="repository">The durable pending authorization queue.</param>
    /// <param name="taskManager">The registered Jellyfin task queue.</param>
    /// <param name="isBusy">The shared task gate state.</param>
    /// <param name="executePending">Consumes existing authorization without scheduled-task fallback.</param>
    /// <param name="logger">Records scheduling failures.</param>
    /// <param name="readiness">The shared startup recovery result.</param>
    /// <param name="retryDelay">How long to wait for a signal before checking a blocked queue again.</param>
    internal FontOperationRequestScheduler(IFontOperationRepository repository, ITaskManager taskManager, Func<bool> isBusy, Func<FontOperationKind, CancellationToken, Task<FontTaskExecutionResult>> executePending, ILogger<FontOperationRequestScheduler> logger, FontCatalogReadiness? readiness, TimeSpan retryDelay)
    {
        _retryDelay = retryDelay;
        _repository = repository;
        _taskManager = taskManager;
        _isBusy = isBusy;
        _executePending = executePending;
        _logger = logger;
        _readiness = readiness;
    }

    /// <summary>Signals that an existing task or maintenance gate has released.</summary>
    public void Signal()
    {
        try
        {
            _signal.Release();
        }
        catch (Exception exception) when (exception is SemaphoreFullException or ObjectDisposedException)
        {
            // A pending signal already covers the durable queue, or the host is shutting down.
        }
    }

    /// <summary>Subscribes to Jellyfin task completion and starts the durable operation dispatcher.</summary>
    /// <param name="cancellationToken">A token that cancels startup.</param>
    /// <returns>A task representing startup of the dispatcher.</returns>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _taskManager.TaskCompleted += OnTaskCompleted;
        return base.StartAsync(cancellationToken);
    }

    /// <summary>Unsubscribes from Jellyfin task completion and stops dispatching pending operations.</summary>
    /// <param name="cancellationToken">A token that limits the wait for the dispatcher to stop.</param>
    /// <returns>A task representing shutdown of the dispatcher.</returns>
    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _taskManager.TaskCompleted -= OnTaskCompleted;
        return base.StopAsync(cancellationToken);
    }

    /// <summary>Waits for catalog recovery, then dispatches pending operations as their Jellyfin tasks become available and maintenance is idle.</summary>
    /// <param name="stoppingToken">Cancels waits for recovery or queue signals and is passed to pending operations.</param>
    /// <returns>The scheduling task, which exits on shutdown or when catalog recovery fails.</returns>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_readiness is not null && !await _readiness.WaitAsync(stoppingToken).ConfigureAwait(false))
        {
            return;
        }

        var retry = false;
        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (failures > 0)
                {
                    // A failed run still releases the execution slot, which signals this loop. Waiting out the delay and
                    // dropping that signal keeps a persistent failure from retrying in a tight loop.
                    await Task.Delay(FailureDelay(_retryDelay, failures), stoppingToken).ConfigureAwait(false);
                    _signal.Wait(0, CancellationToken.None);
                }
                else if (retry)
                {
                    await _signal.WaitAsync(_retryDelay, stoppingToken).ConfigureAwait(false);
                }
                else
                {
                    await _signal.WaitAsync(stoppingToken).ConfigureAwait(false);
                }

                retry = await SchedulePendingAsync(stoppingToken).ConfigureAwait(false);
                failures = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                retry = true;
                failures++;
                _logger.LogError(exception, "Failed to schedule pending font requests.");
            }
        }
    }

    /// <summary>Doubles the retry delay for each consecutive failure, up to five minutes.</summary>
    /// <param name="retryDelay">The delay after the first failure.</param>
    /// <param name="failures">The number of consecutive failures, at least one.</param>
    /// <returns>The delay before the next attempt.</returns>
    internal static TimeSpan FailureDelay(TimeSpan retryDelay, int failures)
    {
        var maximum = TimeSpan.FromMinutes(5);
        var exponent = Math.Min(failures - 1, 16);
        var delay = retryDelay * (1L << exponent);
        return delay > maximum ? maximum : delay;
    }

    /// <summary>Unsubscribes from Jellyfin task completion and disposes the dispatcher and its wake signal.</summary>
    public override void Dispose()
    {
        _taskManager.TaskCompleted -= OnTaskCompleted;
        base.Dispose();
        _signal.Dispose();
    }

    private async Task<bool> SchedulePendingAsync(CancellationToken cancellationToken)
    {
        var kinds = await _repository.LoadPendingOperationKindsAsync(cancellationToken).ConfigureAwait(false);
        var pending = false;
        foreach (var kind in kinds)
        {
            if (kind is not (FontOperationKind.Analyze or FontOperationKind.RebuildDerivedData
                or FontOperationKind.RefreshRenameCandidates or FontOperationKind.Quarantine or FontOperationKind.Purge
                or FontOperationKind.NormalizeNames or FontOperationKind.RollbackNames))
            {
                // Restore has its own worker.
                continue;
            }

            pending = true;
            if (_isBusy())
            {
                break;
            }

            // Explicit requests run independently of the stage switches after Jellyfin registers the font task.
            if (!_taskManager.ScheduledTasks.Any(worker => worker.ScheduledTask is FontCacheUpdateTask))
            {
                break;
            }

            var result = await _executePending(kind, cancellationToken).ConfigureAwait(false);
            if (result.OperationRequestId.HasValue)
            {
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    _logger.LogInformation("Completed pending font request {RequestId} with outcome {Outcome} and batch {BatchId}.", result.OperationRequestId, result.Outcome, result.BatchId);
                }

                Signal();
            }

            // A stale queue snapshot is safe: this entry point never synthesizes new work.
            break;
        }

        return pending;
    }

    private void OnTaskCompleted(object? sender, TaskCompletionEventArgs args) => Signal();
}
