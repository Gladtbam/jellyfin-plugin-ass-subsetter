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
    public void DropCachedPages_ShouldAdviseTheKernelOnlyOn64BitLinux()
    {
        var file = Path.Join(_root, "font.ttf");
        File.WriteAllBytes(file, new byte[64 * 1024]);
        var handle = File.OpenHandle(file);
        try
        {
            Assert.Equal(OperatingSystem.IsLinux() && Environment.Is64BitProcess, NativeFontFileSystem.DropCachedPages(handle));
        }
        finally
        {
            handle.Dispose();
        }

        Assert.False(NativeFontFileSystem.DropCachedPages(handle));
        Assert.Equal([.. new byte[64 * 1024]], File.ReadAllBytes(file));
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

    [Fact]
    public void FormatWindowsIdentity_ShouldKeepTheNtfsStringAndWidenOnlyLongerIdentifiers()
    {
        // The string earlier releases built from BY_HANDLE_FILE_INFORMATION alone: the 32-bit volume serial number and
        // nFileIndexHigh:nFileIndexLow.
        static string Legacy(uint serial, uint indexHigh, uint indexLow) => $"win:{serial:x8}:{((ulong)indexHigh << 32) | indexLow:x16}";
        const ulong NtfsIndex = 0x0005000000012f3a;
        var expected = Legacy(0x1a2b3c4d, 0x00050000, 0x00012f3a);

        // NTFS reports its 64-bit file reference number in FILE_ID_INFO widened with zeros, so its strings do not change.
        Assert.Equal("win:1a2b3c4d:0005000000012f3a", expected);
        Assert.Equal(expected, NativeFontFileSystem.FormatWindowsIdentity(0x1a2b3c4d, NtfsIndex, true, NtfsIndex, 0));
        Assert.Equal(expected, NativeFontFileSystem.FormatWindowsIdentity(0x1a2b3c4d, NtfsIndex, true, 0, NtfsIndex));
        Assert.Equal(expected, NativeFontFileSystem.FormatWindowsIdentity(0x1a2b3c4d, NtfsIndex, false, 0, 0));
        Assert.Equal(expected, NativeFontFileSystem.FormatWindowsIdentity(0x1a2b3c4d, NtfsIndex, true, 0, 0));

        // ReFS and Dev Drive identifiers need all 128 bits, so two files that share an index stay apart.
        Assert.Equal("win:0000beef:00000000000000020000000000000567", NativeFontFileSystem.FormatWindowsIdentity(0xbeef, 0x567, true, 0x567, 2));
        Assert.NotEqual(
            NativeFontFileSystem.FormatWindowsIdentity(0xbeef, 0x567, true, 0x567, 2),
            NativeFontFileSystem.FormatWindowsIdentity(0xbeef, 0x567, true, 0x567, 3));
        Assert.Equal("win:0000beef:00000000000000000000000000000999", NativeFontFileSystem.FormatWindowsIdentity(0xbeef, 0x567, true, 0x999, 0));
        Assert.Equal("win:0000beef:00000000000000000000000000000999", NativeFontFileSystem.FormatWindowsIdentity(0xbeef, 0, true, 0x999, 0));

        // A zero index without a wider identifier proves nothing, so the caller falls back to the path.
        Assert.Null(NativeFontFileSystem.FormatWindowsIdentity(0xbeef, 0, false, 0, 0));
        Assert.Null(NativeFontFileSystem.FormatWindowsIdentity(0xbeef, 0, true, 0, 0));
    }

    [Theory]
    [InlineData(362)]
    [InlineData(1920)]
    [InlineData(1921)]
    [InlineData(0x20)]
    public void CreateWindowsPathException_ShouldTurnErrorsDotNetHasNoTypeForIntoIOExceptions(int error)
    {
        // Marshal.GetExceptionForHR returns a COMException for these, which a caller handling IOException misses.
        var exception = NativeFontFileSystem.CreateWindowsPathException(error, @"C:\Fonts\link.ttf");

        Assert.Equal(typeof(IOException), exception.GetType());
        Assert.Equal(unchecked((int)0x80070000) | error, exception.HResult);
        Assert.Contains(@"C:\Fonts\link.ttf", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CreateWindowsPathException_ShouldKeepTheTypesDotNetUsesForMissingPathsAndDeniedAccess()
    {
        Assert.IsType<FileNotFoundException>(NativeFontFileSystem.CreateWindowsPathException(2, "a"));
        Assert.IsType<DirectoryNotFoundException>(NativeFontFileSystem.CreateWindowsPathException(3, "a"));
        Assert.IsType<UnauthorizedAccessException>(NativeFontFileSystem.CreateWindowsPathException(5, "a"));
    }

    [Fact]
    public void ToWindowsNativePath_ShouldPrefixOnlyPathsTooLongForWin32()
    {
        var limit = @"C:\Fonts\" + new string('a', 238);
        Assert.Equal(247, limit.Length);
        Assert.Equal(limit, NativeFontFileSystem.ToWindowsNativePath(limit));
        Assert.Equal(@"\\?\" + limit + "a", NativeFontFileSystem.ToWindowsNativePath(limit + "a"));
        var share = @"\\server\share\" + new string('b', 300);
        Assert.Equal(@"\\?\UNC\server\share\" + new string('b', 300), NativeFontFileSystem.ToWindowsNativePath(share));
        Assert.Equal(@"\\?\" + limit + "a", NativeFontFileSystem.ToWindowsNativePath(@"\\?\" + limit + "a"));
        Assert.Equal(@"\\.\" + limit + "a", NativeFontFileSystem.ToWindowsNativePath(@"\\.\" + limit + "a"));
    }

    [Fact]
    public void NativeFileOperations_ShouldReachPathsLongerThanTheWin32Limit()
    {
        var directory = _root;
        while (directory.Length < 300)
        {
            directory = Path.Join(directory, new string('d', 60));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(directory)!);
        Assert.True(NativeFontFileSystem.CreateSingleDirectory(directory));
        var source = Path.Join(directory, "source.ttf");
        File.WriteAllBytes(source, [1, 2, 3]);
        var identity = NativeFontFileSystem.GetPhysicalIdentity(source);
        Assert.NotNull(identity);
        Assert.NotNull(NativeFontFileSystem.GetFileSystemIdentity(source));

        var destination = Path.Join(directory, "destination.ttf");
        NativeFontFileSystem.MoveFileAtomically(source, destination);

        Assert.False(File.Exists(source));
        Assert.Equal(identity, NativeFontFileSystem.GetPhysicalIdentity(destination));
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
