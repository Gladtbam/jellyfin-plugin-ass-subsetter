using Jellyfin.Plugin.AssSubsetter.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Services;

public sealed class BoundedBackgroundSchedulerTests
{
    [Fact]
    public async Task Admission_IsBoundedDeduplicatedAndRetryable()
    {
        await using var scheduler = new BoundedBackgroundScheduler(NullLogger.Instance, pendingCapacity: 1);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = 0;
        async Task Block(CancellationToken token)
        {
            if (Interlocked.Increment(ref running) == 2)
            {
                started.TrySetResult();
            }

            await release.Task.WaitAsync(token);
        }

        Assert.True(scheduler.TryEnqueue("one", Block));
        // Wait for the first dequeue before using the single pending slot.
        await WaitUntilAsync(() => Volatile.Read(ref running) == 1);
        Assert.True(scheduler.TryEnqueue("two", Block));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(scheduler.TryEnqueue("one", _ => throw new InvalidOperationException("duplicate executed")));
        Assert.True(scheduler.TryEnqueue("pending", async token =>
        {
            pendingStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        }));
        Assert.False(scheduler.TryEnqueue("retry", _ => Task.CompletedTask));
        Assert.Equal(3, scheduler.Count);
        Assert.Equal(2, Volatile.Read(ref running));
        release.TrySetResult();
        await pendingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(scheduler.TryEnqueue("retry", _ => Task.CompletedTask));
        await scheduler.StopAsync();
        Assert.Equal(0, scheduler.Count);
        Assert.False(scheduler.TryEnqueue("after-stop", _ => Task.CompletedTask));
    }

    [Fact]
    public async Task TryEnqueue_RefusesABackgroundJobThatCannotMoveAhead()
    {
        var token = TestContext.Current.CancellationToken;
        await using var scheduler = new BoundedBackgroundScheduler(NullLogger.Instance, concurrency: 1, pendingCapacity: 1);
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(scheduler.TryEnqueue("running", async jobToken =>
        {
            running.TrySetResult();
            await release.Task.WaitAsync(jobToken);
        }));
        await running.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.True(scheduler.TryEnqueue("playback", jobToken => release.Task.WaitAsync(jobToken)));
        Assert.True(await scheduler.EnqueueAsync("background", _ => Task.CompletedTask, token));

        // Background jobs run only once the playback queue is empty, so a request waiting for this one would wait
        // behind it: it is refused, like a new job, and stays queued in the background.
        Assert.False(scheduler.TryEnqueue("background", _ => Task.CompletedTask, out var completion));
        Assert.Null(completion);
        Assert.Equal(3, scheduler.Count);

        release.TrySetResult();
        await scheduler.StopAsync();
    }

    [Fact]
    public async Task Shutdown_CancelsAndWaitsForWorkerCleanup()
    {
        await using var scheduler = new BoundedBackgroundScheduler(NullLogger.Instance);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(scheduler.TryEnqueue("job", async token =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            finally
            {
                cancelled.TrySetResult();
                await cleanup.Task;
            }
        }));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var stop = scheduler.StopAsync();
        try
        {
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Same(stop, scheduler.StopAsync());
            Assert.False(stop.IsCompleted);
        }
        finally
        {
            cleanup.TrySetResult();
        }

        await stop.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(0, scheduler.Count);
    }

    [Fact]
    public async Task FailedJob_ReleasesKeyAndWorker()
    {
        await using var scheduler = new BoundedBackgroundScheduler(NullLogger.Instance, concurrency: 1);
        Assert.True(scheduler.TryEnqueue("job", _ => throw new InvalidOperationException("expected")));
        await WaitUntilAsync(() => scheduler.Count == 0);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(scheduler.TryEnqueue("job", _ =>
        {
            completed.TrySetResult();
            return Task.CompletedTask;
        }));
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task PlaybackJob_RunsBeforeQueuedBackgroundJobs()
    {
        var token = TestContext.Current.CancellationToken;
        await using var scheduler = new BoundedBackgroundScheduler(NullLogger.Instance, concurrency: 1);
        var (blocker, started, release) = Blocker();
        var order = new List<string>();
        Func<CancellationToken, Task> Record(string name) => _ =>
        {
            lock (order)
            {
                order.Add(name);
            }

            return Task.CompletedTask;
        };

        Assert.True(await scheduler.EnqueueAsync("blocker", blocker, token));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.True(await scheduler.EnqueueAsync("background-1", Record("background-1"), token));
        Assert.True(await scheduler.EnqueueAsync("background-2", Record("background-2"), token));
        Assert.True(scheduler.TryEnqueue("playback", Record("playback")));
        release.TrySetResult();

        await WaitUntilAsync(() => scheduler.Count == 0);
        Assert.Equal(["playback", "background-1", "background-2"], order);
    }

    [Fact]
    public async Task BackgroundJob_WaitsForSpaceInsteadOfBeingDropped()
    {
        var token = TestContext.Current.CancellationToken;
        await using var scheduler = new BoundedBackgroundScheduler(NullLogger.Instance, concurrency: 1, pendingCapacity: 1);
        var (blocker, started, release) = Blocker();
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(await scheduler.EnqueueAsync("blocker", blocker, token));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.True(await scheduler.EnqueueAsync("queued", _ => Task.CompletedTask, token));

        var waiting = scheduler.EnqueueAsync("waiting", _ =>
        {
            ran.TrySetResult();
            return Task.CompletedTask;
        }, token);

        // The background queue is full, so the third job waits for space while playback still has its own queue.
        Assert.False(waiting.IsCompleted);
        Assert.True(scheduler.TryEnqueue("playback", _ => Task.CompletedTask));
        release.TrySetResult();
        Assert.True(await waiting.WaitAsync(TimeSpan.FromSeconds(5), token));
        await ran.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
    }

    [Fact]
    public async Task PlaybackRequest_PromotesWaitingBackgroundJobAndRunsItOnce()
    {
        var token = TestContext.Current.CancellationToken;
        await using var scheduler = new BoundedBackgroundScheduler(NullLogger.Instance, concurrency: 1);
        var (blocker, started, release) = Blocker();
        var order = new List<string>();
        Func<CancellationToken, Task> Record(string name) => _ =>
        {
            lock (order)
            {
                order.Add(name);
            }

            return Task.CompletedTask;
        };

        Assert.True(await scheduler.EnqueueAsync("blocker", blocker, token));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.True(await scheduler.EnqueueAsync("other", Record("other"), token));
        Assert.True(await scheduler.EnqueueAsync("watched", Record("watched"), token));
        Assert.True(scheduler.TryEnqueue("watched", _ => throw new InvalidOperationException("duplicate executed")));
        release.TrySetResult();

        // The background queue is first in, first out, so the sentinel runs after the promoted job's second entry.
        Assert.True(await scheduler.EnqueueAsync("sentinel", Record("sentinel"), token));
        await WaitUntilAsync(() => scheduler.Count == 0);
        Assert.Equal(["watched", "other", "sentinel"], order);
    }

    [Fact]
    public async Task Stop_RefusesBackgroundJobWaitingForSpace()
    {
        var token = TestContext.Current.CancellationToken;
        await using var scheduler = new BoundedBackgroundScheduler(NullLogger.Instance, concurrency: 1, pendingCapacity: 1);
        var (blocker, started, _) = Blocker();
        Assert.True(await scheduler.EnqueueAsync("blocker", blocker, token));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.True(await scheduler.EnqueueAsync("queued", _ => throw new InvalidOperationException("queued job executed"), token));
        var waiting = scheduler.EnqueueAsync("waiting", _ => throw new InvalidOperationException("waiting job executed"), token);
        Assert.False(waiting.IsCompleted);

        await scheduler.StopAsync();

        Assert.False(await waiting.WaitAsync(TimeSpan.FromSeconds(5), token));
        Assert.Equal(0, scheduler.Count);
        Assert.False(await scheduler.EnqueueAsync("after-stop", _ => Task.CompletedTask, token));
    }

    [Fact]
    public async Task CancelledWaitForSpace_ReleasesItsKey()
    {
        var token = TestContext.Current.CancellationToken;
        await using var scheduler = new BoundedBackgroundScheduler(NullLogger.Instance, concurrency: 1, pendingCapacity: 1);
        var (blocker, started, release) = Blocker();
        Assert.True(await scheduler.EnqueueAsync("blocker", blocker, token));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.True(await scheduler.EnqueueAsync("queued", _ => Task.CompletedTask, token));
        using var cancel = new CancellationTokenSource();
        var waiting = scheduler.EnqueueAsync("waiting", _ => Task.CompletedTask, cancel.Token);

        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(5), token));
        Assert.Equal(2, scheduler.Count);
        release.TrySetResult();
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(await scheduler.EnqueueAsync("waiting", _ =>
        {
            ran.TrySetResult();
            return Task.CompletedTask;
        }, token));
        await ran.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
    }

    [Fact]
    public async Task Completion_IsSharedByDuplicatesAndSignalsOnlyAfterTheKeyIsFree()
    {
        var token = TestContext.Current.CancellationToken;
        await using var scheduler = new BoundedBackgroundScheduler(NullLogger.Instance, concurrency: 1);
        var (blocker, started, release) = Blocker();

        Assert.True(scheduler.TryEnqueue("job", blocker, out var first));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.True(scheduler.TryEnqueue("job", _ => throw new InvalidOperationException("duplicate executed"), out var second));

        Assert.Same(first, second);
        Assert.False(first.IsCompleted);
        release.TrySetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.Equal(0, scheduler.Count);
    }

    [Fact]
    public async Task Completion_IsSignalledForFailedJobsAndForQueuedJobsDroppedByStop()
    {
        var token = TestContext.Current.CancellationToken;
        await using var scheduler = new BoundedBackgroundScheduler(NullLogger.Instance, concurrency: 1);
        Assert.True(scheduler.TryEnqueue("failing", _ => throw new InvalidOperationException("expected"), out var failed));
        await failed.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.True(failed.IsCompletedSuccessfully);

        var (blocker, started, _) = Blocker();
        Assert.True(scheduler.TryEnqueue("blocker", blocker, out var running));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.True(scheduler.TryEnqueue("queued", _ => throw new InvalidOperationException("queued job executed"), out var queued));

        await scheduler.StopAsync();

        // A waiter must not hang on a job that will never run.
        Assert.True(queued.IsCompletedSuccessfully);
        Assert.True(running.IsCompletedSuccessfully);
    }

    // A job that holds its worker until released or the scheduler stops.
    private static (Func<CancellationToken, Task> Job, TaskCompletionSource Started, TaskCompletionSource Release) Blocker()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return (async token =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(token);
        }, started, release);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }
}
