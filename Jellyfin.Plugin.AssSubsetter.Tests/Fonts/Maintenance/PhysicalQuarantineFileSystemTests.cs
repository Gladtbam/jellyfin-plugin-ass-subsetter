using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Maintenance;

public sealed class PhysicalQuarantineFileSystemTests
{
    [Fact]
    public async Task MoveForRestoreAsync_ShouldPreserveBytesWithoutRenameNoReplaceSupport()
    {
        var root = TemporaryRoot();
        Directory.CreateDirectory(root);
        var source = Path.Join(root, "restore.stage");
        var destination = Path.Join(root, "恢复字体.ttf");
        await File.WriteAllBytesAsync(source, [1, 2, 3, 4], TestContext.Current.CancellationToken);
        try
        {
            await new PhysicalQuarantineFileSystem().MoveForRestoreAsync(source, destination, TestContext.Current.CancellationToken);

            Assert.False(File.Exists(source));
            Assert.Equal([1, 2, 3, 4], await File.ReadAllBytesAsync(destination, TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
    [Fact]
    public async Task CopyAsync_ShouldCreateVerifiedCopyWithoutOverwriting()
    {
        var root = TemporaryRoot();
        Directory.CreateDirectory(root);
        var source = Path.Join(root, "source.ttf");
        var destination = Path.Join(root, "copy.ttf");
        await File.WriteAllBytesAsync(source, [1, 2, 3, 4], TestContext.Current.CancellationToken);
        var modified = new DateTime(2020, 1, 2, 3, 4, 6, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(source, modified);
        var fileSystem = new PhysicalQuarantineFileSystem();
        try
        {
            await fileSystem.CopyAsync(source, destination, TestContext.Current.CancellationToken);

            var evidence = await fileSystem.ReadEvidenceAsync(
                destination,
                TestContext.Current.CancellationToken);
            Assert.NotNull(evidence);
            Assert.Equal(4, evidence.Size);
            Assert.Equal(modified, evidence.ModifiedUtc.UtcDateTime);
            await Assert.ThrowsAsync<IOException>(() => fileSystem.CopyAsync(
                source,
                destination,
                TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MoveAsync_ShouldRefuseOccupiedDestination(bool restore)
    {
        var root = TemporaryRoot();
        Directory.CreateDirectory(root);
        var source = Path.Join(root, "source.ttf");
        var destination = Path.Join(root, "occupied.ttf");
        await File.WriteAllBytesAsync(source, [1], TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(destination, [2], TestContext.Current.CancellationToken);
        var fileSystem = new PhysicalQuarantineFileSystem();
        try
        {
            await Assert.ThrowsAsync<IOException>(() => restore ? fileSystem.MoveForRestoreAsync(
                source,
                destination,
                TestContext.Current.CancellationToken) : fileSystem.MoveAsync(source, destination, TestContext.Current.CancellationToken));

            Assert.True(File.Exists(source));
            Assert.Equal([2], await File.ReadAllBytesAsync(destination, TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MoveAsyncAcrossLinuxMountsCannotCopyAndDelete(bool restore)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Requires Linux, where /dev/shm is a separate mount from the temporary directory.");
        var source = Path.Join(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".ttf");
        var target = Path.Join("/dev/shm", Guid.NewGuid().ToString("N") + ".ttf");
        await File.WriteAllBytesAsync(source, [1, 2, 3], TestContext.Current.CancellationToken);
        try
        {
            var fileSystem = new PhysicalQuarantineFileSystem();
            await Assert.ThrowsAsync<IOException>(() => restore ? fileSystem.MoveForRestoreAsync(source, target, CancellationToken.None) : fileSystem.MoveAsync(source, target, CancellationToken.None));
            Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(source, TestContext.Current.CancellationToken));
            Assert.False(File.Exists(target));
        }
        finally
        {
            File.Delete(source);
            File.Delete(target);
        }
    }
    [Fact]
    public async Task DeleteOwnedCopyAsync_ShouldDeleteAReadOnlyCopyButDeleteAsyncShouldNotClearTheAttribute()
    {
        var root = TemporaryRoot();
        Directory.CreateDirectory(root);
        var copy = Path.Join(root, "copy.font");
        var library = Path.Join(root, "library.ttf");
        await File.WriteAllBytesAsync(copy, [1], TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(library, [1], TestContext.Current.CancellationToken);
        File.SetAttributes(copy, File.GetAttributes(copy) | FileAttributes.ReadOnly);
        File.SetAttributes(library, File.GetAttributes(library) | FileAttributes.ReadOnly);
        var fileSystem = new PhysicalQuarantineFileSystem();
        try
        {
            await fileSystem.DeleteOwnedCopyAsync(copy, TestContext.Current.CancellationToken);

            Assert.False(File.Exists(copy));
            if (OperatingSystem.IsWindows())
            {
                // A read-only library file stays a refusal; only the plugin's own copies have the attribute cleared.
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fileSystem.DeleteAsync(library, TestContext.Current.CancellationToken));
                Assert.True(File.GetAttributes(library).HasFlag(FileAttributes.ReadOnly));
            }
        }
        finally
        {
            if (File.Exists(library))
            {
                File.SetAttributes(library, FileAttributes.Normal);
            }

            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task VolumeQueries_ShouldAcceptAGeneratedDirectoryThatDoesNotExistYet()
    {
        var root = TemporaryRoot();
        Directory.CreateDirectory(root);
        try
        {
            var fileSystem = new PhysicalQuarantineFileSystem();
            var missing = Path.Join(root, "not", "created", "yet", "copy.font");

            Assert.True(fileSystem.IsSameVolume(Path.Join(root, "source.ttf"), missing));
            Assert.True(await fileSystem.GetAvailableSpaceAsync(missing, TestContext.Current.CancellationToken) > 0);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string TemporaryRoot()
        => Path.Join(Environment.GetEnvironmentVariable("ASS_SUBSETTER_TEST_DIRECTORY") ?? Path.GetTempPath(), nameof(PhysicalQuarantineFileSystemTests), Guid.NewGuid().ToString("N"));
}
