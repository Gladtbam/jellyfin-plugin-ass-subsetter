using System.ComponentModel;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;

public sealed class NativeFontFileSystemTests : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "NativeFontFileSystemTests_" + Guid.NewGuid().ToString("N"));

    public NativeFontFileSystemTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void GetFileSystemIdentity_ShouldMatchFilesAndDirectoriesOnOneVolume()
    {
        var directory = Path.Join(_root, "child");
        Directory.CreateDirectory(directory);
        var file = Path.Join(directory, "font.ttf");
        File.WriteAllBytes(file, [1]);

        var identity = NativeFontFileSystem.GetFileSystemIdentity(file);

        Assert.NotNull(identity);
        Assert.Equal(identity, NativeFontFileSystem.GetFileSystemIdentity(directory));
        Assert.Equal(identity, NativeFontFileSystem.GetFileSystemIdentity(_root));
        Assert.Null(NativeFontFileSystem.GetFileSystemIdentity(Path.Join(_root, "missing")));
    }

    [Fact]
    public void CreateSingleDirectory_ShouldReportCreatedExistingAndFailed()
    {
        var path = Path.Join(_root, "新目录");

        Assert.True(NativeFontFileSystem.CreateSingleDirectory(path));
        Assert.True(Directory.Exists(path));
        Assert.False(NativeFontFileSystem.CreateSingleDirectory(path));
        Assert.Null(NativeFontFileSystem.CreateSingleDirectory(Path.Join(_root, "missing-parent", "child")));
        Assert.False(Directory.Exists(Path.Join(_root, "missing-parent")));
    }

    [Fact]
    public void CreateSingleDirectory_ShouldNotTreatAnOccupyingFileAsExistingDirectory()
    {
        var path = Path.Join(_root, "occupied");
        File.WriteAllBytes(path, [1]);

        Assert.Null(NativeFontFileSystem.CreateSingleDirectory(path));
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void MoveFileAtomically_ShouldRenameTheSamePhysicalFile()
    {
        var source = Path.Join(_root, "source.ttf");
        var destination = Path.Join(_root, "字体.ttf");
        File.WriteAllBytes(source, [1, 2, 3]);
        var identity = new PlatformPhysicalFileIdentityProvider();
        var before = identity.GetIdentity(source);

        NativeFontFileSystem.MoveFileAtomically(source, destination);

        Assert.False(File.Exists(source));
        Assert.Equal([1, 2, 3], File.ReadAllBytes(destination));
        Assert.Equal(before, identity.GetIdentity(destination));
    }

    [Fact]
    public void MoveFileAtomically_ShouldReportOccupiedDestinationWithNativeError()
    {
        var source = Path.Join(_root, "source.ttf");
        var destination = Path.Join(_root, "occupied.ttf");
        File.WriteAllBytes(source, [1]);
        File.WriteAllBytes(destination, [2]);

        var exception = Assert.Throws<IOException>(() => NativeFontFileSystem.MoveFileAtomically(source, destination));

        // ERROR_ALREADY_EXISTS on Windows, EEXIST on Linux and macOS.
        Assert.Equal(OperatingSystem.IsWindows() ? 183 : 17, Assert.IsType<Win32Exception>(exception.InnerException).NativeErrorCode);
        Assert.Equal([1], File.ReadAllBytes(source));
        Assert.Equal([2], File.ReadAllBytes(destination));
    }

    [Fact]
    public void MoveRestoreFileWithoutOverwrite_ShouldPromoteThroughHardLinkWhenNoReplaceRenameIsUnsupported()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            Assert.Skip("The hard-link fallback for a missing no-replace rename exists only on Linux and macOS.");
        }

        var source = Path.Join(_root, "restore.stage");
        var destination = Path.Join(_root, "恢复字体.ttf");
        File.WriteAllBytes(source, [1, 2, 3, 4]);
        var identity = new PlatformPhysicalFileIdentityProvider();
        var before = identity.GetIdentity(source);

        NativeFontFileSystem.MoveRestoreFileWithoutOverwrite(source, destination, (_, _) => throw UnsupportedRename());

        Assert.False(File.Exists(source));
        Assert.Equal([1, 2, 3, 4], File.ReadAllBytes(destination));
        Assert.Equal(before, identity.GetIdentity(destination));
        Assert.Equal(1u, identity.GetLinkCount(destination));
    }

    [Fact]
    public void MoveRestoreFileWithoutOverwrite_ShouldKeepTheOccupiedDestinationInFallback()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            Assert.Skip("The hard-link fallback for a missing no-replace rename exists only on Linux and macOS.");
        }

        var source = Path.Join(_root, "restore.stage");
        var destination = Path.Join(_root, "occupied.ttf");
        File.WriteAllBytes(source, [1]);
        File.WriteAllBytes(destination, [2]);

        var exception = Assert.Throws<IOException>(() => NativeFontFileSystem.MoveRestoreFileWithoutOverwrite(source, destination, (_, _) => throw UnsupportedRename()));

        Assert.Equal(17, Assert.IsType<Win32Exception>(exception.InnerException).NativeErrorCode);
        Assert.Equal([1], File.ReadAllBytes(source));
        Assert.Equal([2], File.ReadAllBytes(destination));
    }

    [Theory]
    [InlineData(17)]
    [InlineData(18)]
    public void MoveRestoreFileWithoutOverwrite_ShouldNotFallBackForOtherRenameErrors(int nativeError)
    {
        var source = Path.Join(_root, "restore.stage");
        var destination = Path.Join(_root, "restored.ttf");
        File.WriteAllBytes(source, [1]);
        var failure = new IOException("rename failed", new Win32Exception(nativeError));

        var exception = Assert.Throws<IOException>(() => NativeFontFileSystem.MoveRestoreFileWithoutOverwrite(source, destination, (_, _) => throw failure));

        Assert.Same(failure, exception);
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(destination));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    // ENOTSUP on macOS, EOPNOTSUPP on Linux: the filesystem cannot rename without replacing.
    private static IOException UnsupportedRename()
        => new("Atomic no-overwrite font move failed.", new Win32Exception(OperatingSystem.IsMacOS() ? 45 : 95));
}
