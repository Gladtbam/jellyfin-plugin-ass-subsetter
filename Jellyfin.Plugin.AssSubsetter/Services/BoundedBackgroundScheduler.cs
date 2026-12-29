using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AssSubsetter.Services;

/// <summary>Owns bounded queues and fixed workers for deduplicated background jobs, running playback jobs before background preparation.</summary>
internal sealed class BoundedBackgroundScheduler : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Job> _jobs = new(StringComparer.Ordinal);
    private readonly Channel<Job> _playback;
    private readonly Channel<Job> _background;
    private readonly SemaphoreSlim _queued = new(0);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task[] _workers;
    private readonly ILogger _logger;
    private Task? _stopTask;

    internal BoundedBackgroundScheduler(ILogger logger, int concurrency = 2, int pendingCapacity = 32)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentOutOfRangeException.ThrowIfLessThan(concurrency, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(pendingCapacity, 1);
        _logger = logger;
        _playback = CreateQueue(pendingCapacity);
        _background = CreateQueue(pendingCapacity);
        _workers = new Task[concurrency];
        for (var index = 0; index < concurrency; index++)
        {
            _workers[index] = Task.Run(WorkAsync);
        }
    }

    /// <summary>Gets the number of accepted jobs, including queued jobs and jobs waiting for queue space.</summary>
    internal int Count
    {
        get
        {
            lock (_gate)
            {
                return _jobs.Count;
            }
        }
    }

    /// <summary>
    ///     Queues a playback job ahead of background jobs. A background job for the same key that has not started yet is
    ///     moved ahead too.
    /// </summary>
    /// <param name="key">Identity deduplicated across queued and running jobs.</param>
    /// <param name="execute">Work receiving the scheduler shutdown token.</param>
    /// <returns>
    ///     True if accepted, or already running or queued for playback; false if the playback queue is full or the
    ///     scheduler is stopping. A background job for the key that cannot move ahead stays queued in the background.
    /// </returns>
    internal bool TryEnqueue(string key, Func<CancellationToken, Task> execute) => TryEnqueue(key, execute, out _);

    /// <summary>
    ///     Queues a playback job ahead of background jobs, like <see cref="TryEnqueue(string, Func{CancellationToken, Task})" />,
    ///     and returns a task that completes when the job for <paramref name="key" /> has ended.
    /// </summary>
    /// <param name="key">Identity deduplicated across queued and running jobs.</param>
    /// <param name="execute">Work receiving the scheduler shutdown token.</param>
    /// <param name="completion">
    ///     Completes, never faulted or cancelled, once the tracked job has run, failed, or been dropped by shutdown, and is
    ///     no longer tracked. A caller that stops waiting for it leaves the job running.
    /// </param>
    /// <returns>
    ///     True if accepted, or already running or queued for playback; false if the playback queue is full or the
    ///     scheduler is stopping. A background job for the key that cannot move ahead stays queued in the background.
    /// </returns>
    internal bool TryEnqueue(string key, Func<CancellationToken, Task> execute, [NotNullWhen(true)] out Task? completion)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(execute);
        completion = null;
        lock (_gate)
        {
            if (_stopTask is not null)
            {
                return false;
            }

            if (_jobs.TryGetValue(key, out var tracked))
            {
                tracked.Wanted = true;
                if (!tracked.InPlaybackQueue && !tracked.Started)
                {
                    // A background job runs only once the playback queue is empty, so one that cannot move ahead is
                    // refused like a new job would be: a caller waiting for it would wait behind every playback job.
                    if (!_playback.Writer.TryWrite(tracked))
                    {
                        return false;
                    }

                    tracked.InPlaybackQueue = true;
                    _queued.Release();
                }

                completion = tracked.Completion;
                return true;
            }

            var job = new Job(key, execute) { InPlaybackQueue = true, Wanted = true };
            if (!_playback.Writer.TryWrite(job))
            {
                return false;
            }

            _jobs.Add(key, job);
            _queued.Release();
            completion = job.Completion;
            return true;
        }
    }

    /// <summary>Queues a background job, waiting for space instead of dropping it while the background queue is full.</summary>
    /// <param name="key">Identity deduplicated across queued and running jobs.</param>
    /// <param name="execute">Work receiving the scheduler shutdown token.</param>
    /// <param name="wanted">What <see cref="IsWanted" /> returns for the job, unless an earlier or later request wants it.</param>
    /// <param name="cancellationToken">Cancels the wait for queue space.</param>
    /// <returns>True if accepted or already tracked; false if the scheduler is stopping.</returns>
    internal async Task<bool> EnqueueAsync(string key, Func<CancellationToken, Task> execute, bool wanted, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(execute);
        Job job;
        lock (_gate)
        {
            if (_stopTask is not null)
            {
                return false;
            }

            if (_jobs.TryGetValue(key, out var tracked))
            {
                tracked.Wanted |= wanted;
                return true;
            }

            job = new Job(key, execute) { Wanted = wanted };
            _jobs.Add(key, job);
        }

        try
        {
            await _background.Writer.WriteAsync(job, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or ChannelClosedException)
        {
            lock (_gate)
            {
                // A playback request may have queued the job while it waited here; it then still runs and stays tracked.
                if (!job.InPlaybackQueue && _jobs.TryGetValue(key, out var current) && ReferenceEquals(current, job))
                {
                    _jobs.Remove(key);
                    job.Complete();
                }
            }

            if (exception is OperationCanceledException)
            {
                throw;
            }

            return false;
        }

        lock (_gate)
        {
            if (_stopTask is not null)
            {
                return false;
            }

            _queued.Release();
            return true;
        }
    }

    /// <summary>
    ///     Gets whether someone is waiting for a job's result or about to need it. A request can join a job at any time
    ///     until it ends, so a job asks when it matters.
    /// </summary>
    /// <param name="key">The job's identity.</param>
    /// <returns>Whether playback queued or joined the job, or background work that wants it did; false if it is not tracked.</returns>
    internal bool IsWanted(string key)
    {
        lock (_gate)
        {
            return _jobs.TryGetValue(key, out var job) && job.Wanted;
        }
    }

    /// <summary>Cancels work and joins every worker. Repeated calls share the same completion.</summary>
    /// <returns>A task completing after all workers and cleanup finish.</returns>
    internal Task StopAsync()
    {
        lock (_gate)
        {
            return _stopTask ??= StopCoreAsync();
        }
    }

    /// <summary>Closes the job queues, signals cancellation, and waits for the workers to exit.</summary>
    /// <returns>A value task representing shutdown of the scheduler.</returns>
    public ValueTask DisposeAsync() => new(StopAsync());

    private static Channel<Job> CreateQueue(int capacity) => Channel.CreateBounded<Job>(new BoundedChannelOptions(capacity)
    {
        FullMode = BoundedChannelFullMode.Wait,
        AllowSynchronousContinuations = false
    });

    private async Task StopCoreAsync()
    {
        // Publish _stopTask before cancellation callbacks or worker completion can re-enter.
        await Task.Yield();
        _playback.Writer.TryComplete();
        _background.Writer.TryComplete();
        try
        {
            await _shutdown.CancelAsync().ConfigureAwait(false);
        }
        finally
        {
            await Task.WhenAll(_workers).ConfigureAwait(false);
            while (_playback.Reader.TryRead(out _) || _background.Reader.TryRead(out _))
            {
                // Drains what is still queued; those jobs are completed below without running.
            }

            lock (_gate)
            {
                // Jobs still queued never run; release anyone waiting for them.
                foreach (var job in _jobs.Values)
                {
                    job.Complete();
                }

                _jobs.Clear();
            }

            // Nothing releases the signal once stopping is published, and every worker has exited.
            _queued.Dispose();
            _shutdown.Dispose();
        }
    }

    private async Task WorkAsync()
    {
        try
        {
            while (true)
            {
                // Each signal follows one queued entry, so one of the queues holds a job; playback jobs go first.
                await _queued.WaitAsync(_shutdown.Token).ConfigureAwait(false);
                if (!_playback.Reader.TryRead(out var job) && !_background.Reader.TryRead(out job))
                {
                    continue;
                }

                lock (_gate)
                {
                    // A promoted job is queued twice; only its first entry runs.
                    if (job.Started)
                    {
                        continue;
                    }

                    job.Started = true;
                }

                await RunAsync(job).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            // The scheduler is stopping; DisposeAsync completes the jobs left behind.
        }
    }

    private async Task RunAsync(Job job)
    {
        try
        {
            _shutdown.Token.ThrowIfCancellationRequested();
            await job.Execute(_shutdown.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            // Stopped by shutdown, which is not a failure of the job.
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Background job {Key} failed.", job.Key);
        }
        finally
        {
            lock (_gate)
            {
                if (_jobs.TryGetValue(job.Key, out var tracked) && ReferenceEquals(tracked, job))
                {
                    _jobs.Remove(job.Key);
                }

                // Completed only once the key is free, so a waiter that resumes can schedule the key again at once.
                job.Complete();
            }
        }
    }

    private sealed class Job(string key, Func<CancellationToken, Task> execute)
    {
        // Continuations run asynchronously because the job completes under the scheduler gate.
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Key { get; } = key;

        public Func<CancellationToken, Task> Execute { get; } = execute;

        /// <summary>Gets a task that completes once the job has ended or been dropped.</summary>
        public Task Completion => _completion.Task;

        /// <summary>Gets or sets a value indicating whether the job has an entry in the playback queue. Guarded by the scheduler gate.</summary>
        public bool InPlaybackQueue { get; set; }

        /// <summary>Gets or sets a value indicating whether a request wants the result. Guarded by the scheduler gate.</summary>
        public bool Wanted { get; set; }

        /// <summary>Gets or sets a value indicating whether a worker has taken the job. Guarded by the scheduler gate.</summary>
        public bool Started { get; set; }

        /// <summary>Signals that the job has ended. Later calls have no effect.</summary>
        public void Complete() => _completion.TrySetResult();
    }
}
