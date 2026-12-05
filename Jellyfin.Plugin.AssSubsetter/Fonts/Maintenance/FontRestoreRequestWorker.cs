using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.ScheduledTasks;
using Jellyfin.Plugin.AssSubsetter.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

/// <summary>Executes durable restore requests without exposing a Jellyfin scheduled task.</summary>
public sealed class FontRestoreRequestWorker : BackgroundService, IFontRestoreRequestDispatcher
{
    private static readonly TimeSpan _retryDelay = TimeSpan.FromSeconds(5);
    private readonly IFontMaintenanceTaskExecutor _executor;
    private readonly ILogger<FontRestoreRequestWorker> _logger;
    private readonly FontCatalogReadiness? _readiness;
    private readonly SemaphoreSlim _signal = new(0, 1);

    /// <summary>Initializes a new instance of the <see cref="FontRestoreRequestWorker"/> class.</summary>
    /// <param name="executor">Executes durable restore requests.</param>
    /// <param name="logger">Records background failures.</param>
    /// <param name="readiness">The shared startup recovery result.</param>
    public FontRestoreRequestWorker(IFontMaintenanceTaskExecutor executor, ILogger<FontRestoreRequestWorker> logger, FontCatalogReadiness? readiness = null)
    {
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _readiness = readiness;
    }

    /// <summary>Wakes the restore worker to check for persisted requests. One pending signal covers any number of requests.</summary>
    /// <exception cref="ObjectDisposedException">The worker has been disposed.</exception>
    public void Signal()
    {
        try
        {
            _signal.Release();
        }
        catch (SemaphoreFullException)
        {
            // One pending wake-up already covers every durable request in the queue.
        }
    }

    /// <summary>Waits for catalog recovery, drains persisted restore requests, and listens for new requests.</summary>
    /// <param name="stoppingToken">Cancels waits for recovery or new requests and is passed to restore operations.</param>
    /// <returns>The restore worker task, which exits on shutdown or when catalog recovery fails.</returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A restore failure is logged and the hosted worker continues monitoring its durable queue.")]
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_readiness is not null && !await _readiness.WaitAsync(stoppingToken).ConfigureAwait(false))
        {
            return;
        }

        // Also drain requests persisted before startup or between persistence and the previous shutdown.
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                FontTaskExecutionResult result = await _executor.RestoreQuarantinedFontsAsync(stoppingToken).ConfigureAwait(false);
                if (result.Outcome == FontTaskOutcome.RequestMissing)
                {
                    await _signal.WaitAsync(stoppingToken).ConfigureAwait(false);
                }
                else if (result.Outcome == FontTaskOutcome.TaskActive)
                {
                    await _signal.WaitAsync(_retryDelay, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Failed to process a quarantined-font restore request.");
                await _signal.WaitAsync(_retryDelay, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Disposes the restore background service and its wake signal.</summary>
    public override void Dispose()
    {
        base.Dispose();
        _signal.Dispose();
    }
}
