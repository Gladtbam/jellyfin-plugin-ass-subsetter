using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AssSubsetter.ScheduledTasks;

/// <summary>Schedules missing candidates on startup and naming configuration notifications.</summary>
public sealed class FontRenameCandidateRefreshService : BackgroundService
{
    private readonly FontRenameCandidateRefreshQueue _queue;
    private readonly IFontOperationRequestDispatcher _dispatcher;
    private readonly Func<Action, IDisposable> _subscribe;
    private readonly ILogger<FontRenameCandidateRefreshService> _logger;
    private readonly FontCatalogReadiness? _readiness;
    private readonly SemaphoreSlim _signal = new(1, 1);
    private IDisposable? _subscription;

    /// <summary>Initializes a new instance of the <see cref="FontRenameCandidateRefreshService"/> class.</summary>
    /// <param name="queue">Durable candidate work queue.</param>
    /// <param name="dispatcher">Existing shared font task dispatcher.</param>
    /// <param name="subscribe">Configuration signal subscription.</param>
    /// <param name="logger">Observable scheduling failures.</param>
    /// <param name="readiness">The shared startup recovery result.</param>
    public FontRenameCandidateRefreshService(FontRenameCandidateRefreshQueue queue, IFontOperationRequestDispatcher dispatcher, Func<Action, IDisposable> subscribe, ILogger<FontRenameCandidateRefreshService> logger, FontCatalogReadiness? readiness = null)
    {
        _queue = queue;
        _dispatcher = dispatcher;
        _subscribe = subscribe;
        _logger = logger;
        _readiness = readiness;
    }

    /// <summary>Signals a configuration or publication change without computing on the caller.</summary>
    public void Signal()
    {
        try
        {
            _signal.Release();
        }
        catch (Exception exception) when (exception is SemaphoreFullException or ObjectDisposedException)
        {
            // A signal is already pending, or the service has exited.
        }
    }

    /// <summary>Subscribes to naming configuration changes and starts the candidate refresh worker.</summary>
    /// <param name="cancellationToken">A token that cancels startup.</param>
    /// <returns>A task representing startup of the refresh worker.</returns>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _subscription = _subscribe(Signal);
        return base.StartAsync(cancellationToken);
    }

    /// <summary>Removes the configuration subscription and stops the candidate refresh worker.</summary>
    /// <param name="cancellationToken">A token that limits the wait for the worker to stop.</param>
    /// <returns>A task representing shutdown of the refresh worker.</returns>
    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _subscription?.Dispose();
        _subscription = null;
        return base.StopAsync(cancellationToken);
    }

    /// <summary>Disposes the configuration subscription, candidate refresh worker, and wake signal.</summary>
    public override void Dispose()
    {
        _subscription?.Dispose();
        _subscription = null;
        base.Dispose();
        _signal.Dispose();
    }

    /// <summary>Waits for catalog recovery, recovers interrupted candidate work, and queues refreshes for the current naming rules as needed.</summary>
    /// <param name="stoppingToken">Cancels startup waits, configuration signal waits, or queue operations.</param>
    /// <returns>The refresh worker task, which exits on shutdown or when catalog recovery fails.</returns>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_readiness is not null && !await _readiness.WaitAsync(stoppingToken).ConfigureAwait(false))
        {
            return;
        }

        var failures = 0;
        var recovered = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (failures > 0)
                {
                    await _signal.WaitAsync(FontOperationRequestScheduler.FailureDelay(TimeSpan.FromSeconds(5), failures), stoppingToken).ConfigureAwait(false);
                }
                else
                {
                    await _signal.WaitAsync(stoppingToken).ConfigureAwait(false);
                }

                if (!recovered)
                {
                    await _queue.RecoverInterruptedAsync(stoppingToken).ConfigureAwait(false);
                    recovered = true;
                }

                var request = await _queue.EnsureCurrentAsync(stoppingToken).ConfigureAwait(false);
                if (request is not null)
                {
                    if (_logger.IsEnabled(LogLevel.Debug))
                    {
                        _logger.LogDebug("[AssSubsetter] Accepted rename candidate refresh {RequestId}.", request.Id);
                    }

                    _dispatcher.Signal();
                }

                failures = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                failures++;
                _logger.LogError(exception, "[AssSubsetter] Failed to schedule rename candidate refresh.");
            }
        }
    }
}
