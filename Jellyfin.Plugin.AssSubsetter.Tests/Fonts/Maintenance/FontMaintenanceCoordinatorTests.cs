using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Maintenance;

public sealed class FontMaintenanceCoordinatorTests
{
    [Fact]
    public async Task DirectoryUseIncludesDescendantReadAndWriteLeases()
    {
        var coordinator = new FontMaintenanceCoordinator();
        var directory = Path.Combine(Path.GetTempPath(), "lease-dir");
        var path = Path.Combine(directory, "child", "font.ttf");
        await using var lease = await coordinator.AcquireExclusiveAsync([path], CancellationToken.None);
        Assert.True(coordinator.IsDirectoryInUse(directory));
        Assert.False(coordinator.IsDirectoryInUse(directory + "-other"));
        await lease.DisposeAsync();
        Assert.False(coordinator.IsDirectoryInUse(directory));
        RuntimeFontFace face = new(1, path, 0, "A", "Regular", [], 400, 5, 0, false, false, "TrueType", 0, false);
        await using var read = await coordinator.AcquireReadAsync(face, CancellationToken.None);
        Assert.True(coordinator.IsDirectoryInUse(directory));
    }
    [Fact]
    public async Task AcquireExclusiveAsync_ShouldWaitForActiveReadLease()
    {
        var coordinator = new FontMaintenanceCoordinator();
        RuntimeFontFace face = new(1, "/fonts/example.ttf", 0, "Example", "Regular", ["Example"], 400, 5, 0, false, false, "TrueType", 0, false);
        await using var readLease = await coordinator.AcquireReadAsync(face, TestContext.Current.CancellationToken);

        // Acquisition waits on a signal only the last reader's release completes; no timer can end the wait.
        var exclusiveTask = coordinator.AcquireExclusiveAsync([face.Path], TestContext.Current.CancellationToken);
        Assert.False(exclusiveTask.IsCompleted);

        await readLease.DisposeAsync();
        await using var exclusiveLease = await exclusiveTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(exclusiveTask.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task SharedMaintenanceLease_ShouldLetReadersInButKeepWritersOut()
    {
        var token = TestContext.Current.CancellationToken;
        var coordinator = new FontMaintenanceCoordinator();
        RuntimeFontFace face = new(1, "/fonts/retained.ttf", 0, "Example", "Regular", ["Example"], 400, 5, 0, false, false, "TrueType", 0, false);
        var verifying = await coordinator.AcquireAsync(["/fonts/quarantined.ttf"], [face.Path], token);

        // A subtitle read and another verification of the same replacement go ahead while it is verified.
        await using (await coordinator.AcquireReadAsync(face, token).WaitAsync(TimeSpan.FromSeconds(5), token))
        {
            await using var second = await coordinator.AcquireAsync([], [face.Path], token).WaitAsync(TimeSpan.FromSeconds(5), token);
        }

        // A maintenance operation that would change the replacement still waits.
        var writer = coordinator.AcquireExclusiveAsync([face.Path], token);
        Assert.False(writer.IsCompleted);
        await verifying.DisposeAsync();
        await using var written = await writer.WaitAsync(TimeSpan.FromSeconds(5), token);
    }

    [Fact]
    public async Task Coordinator_ShouldForgetPathsOnceTheirLeasesEnd()
    {
        var token = TestContext.Current.CancellationToken;
        var coordinator = new FontMaintenanceCoordinator();
        for (var index = 0; index < 100; index++)
        {
            RuntimeFontFace face = new(index, "/fonts/font-" + index + ".ttf", 0, "Example", "Regular", ["Example"], 400, 5, 0, false, false, "TrueType", 0, false);
            await using (await coordinator.AcquireReadAsync(face, token))
            {
            }

            await using (await coordinator.AcquireAsync(["/fonts/moved-" + index + ".ttf"], [face.Path], token))
            {
            }

            Assert.False(coordinator.IsInUse(face.Path));
        }

        using var cancelled = new CancellationTokenSource();
        await using (await coordinator.AcquireExclusiveAsync(["/fonts/held.ttf"], token))
        {
            var waiting = coordinator.AcquireExclusiveAsync(["/fonts/held.ttf"], cancelled.Token);
            await cancelled.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }

        Assert.Equal(0, coordinator.TrackedPathCount);
    }
}
