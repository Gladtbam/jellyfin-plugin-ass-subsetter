using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.ScheduledTasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Maintenance;

public sealed class FontRestoreRequestWorkerTests
{
    [Fact]
    public async Task Signal_ShouldProcessDurableRestoreRequestWithoutScheduledTask()
    {
        var signalled = false;
        var processedAfterSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var executor = new Mock<IFontMaintenanceTaskExecutor>();
        executor.Setup(item => item.RestoreQuarantinedFontsAsync(It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (Interlocked.Increment(ref calls) == 2)
                {
                    processedAfterSignal.TrySetResult(Volatile.Read(ref signalled));
                    return Task.FromResult(new FontTaskExecutionResult(4, FontTaskOutcome.Complete, 9));
                }

                return Task.FromResult(new FontTaskExecutionResult(null, FontTaskOutcome.RequestMissing));
            });

        using var worker = new FontRestoreRequestWorker(executor.Object, NullLogger<FontRestoreRequestWorker>.Instance);
        await worker.StartAsync(CancellationToken.None);
        await SpinUntilAsync(() => Volatile.Read(ref calls) >= 1);
        Volatile.Write(ref signalled, true);
        worker.Signal();
        var afterSignal = await processedAfterSignal.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await worker.StopAsync(CancellationToken.None);

        // An empty queue leaves the worker idle until a new request is signalled.
        Assert.True(afterSignal);
    }

    [Fact]
    public async Task StartAsync_ShouldDrainRequestsPersistedBeforeWorkerStarts()
    {
        var persisted = 2;
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new Mock<IFontMaintenanceTaskExecutor>();
        executor.Setup(item => item.RestoreQuarantinedFontsAsync(It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (Interlocked.Decrement(ref persisted) >= 0)
                {
                    return Task.FromResult(new FontTaskExecutionResult(4, FontTaskOutcome.Complete, 9));
                }

                drained.TrySetResult();
                return Task.FromResult(new FontTaskExecutionResult(null, FontTaskOutcome.RequestMissing));
            });

        using var worker = new FontRestoreRequestWorker(executor.Object, NullLogger<FontRestoreRequestWorker>.Instance);
        await worker.StartAsync(CancellationToken.None);
        var finished = await Task.WhenAny(drained.Task, Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        await worker.StopAsync(CancellationToken.None);

        // Nothing signals the worker, so it must keep taking requests until the queue is empty.
        Assert.Same(drained.Task, finished);
    }

    private static async Task SpinUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }
}
