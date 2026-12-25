using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

internal static class NativeFontFileSystem
{
    internal const int AtFileDescriptorCurrentWorkingDirectory = -100;
    internal const uint StatxBasicStats = 0x000007ff;

    // EEXIST has the same value on Linux and macOS.
    private const int UnixFileExists = 17;
    private const uint LinuxRenameNoReplace = 1;
    private const uint MacRenameExclusive = 4;

    // MOVEFILE_WRITE_THROUGH: returns only once the move is on disk.
    private const uint WindowsMoveWriteThrough = 0x8;

    // O_RDONLY, which is all a directory can be opened with, has the same value on Linux and macOS.
    private const int UnixOpenReadOnly = 0;

    // POSIX_FADV_DONTNEED on Linux.
    private const int LinuxAdviseDontNeed = 4;

    // CreateFileW: FILE_READ_ATTRIBUTES, OPEN_EXISTING, and FILE_FLAG_BACKUP_SEMANTICS, which also opens directories.
    private const uint WindowsReadAttributes = 0x80;
    private const uint WindowsOpenExisting = 3;
    private const uint WindowsBackupSemantics = 0x02000000;

    // FILE_INFO_BY_HANDLE_CLASS.FileIdInfo.
    private const int WindowsFileIdInfo = 18;

    // The length from which .NET itself adds the extended-length prefix: MAX_PATH less room for a file name in a directory.
    private const int WindowsMaxShortDirectoryPath = 248;

    internal static string? GetFileSystemIdentity(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var handle = OpenWindowsAttributes(path);
                return !handle.IsInvalid && GetFileInformationByHandle(handle, out var information)
                    ? $"win:{information._volumeSerialNumber:x8}"
                    : null;
            }

            if (OperatingSystem.IsLinux())
            {
                const uint MountIdMask = 0x00001000;
                return Statx(AtFileDescriptorCurrentWorkingDirectory, path, 0, StatxBasicStats | MountIdMask, out var information) == 0
                    && (information._mask & MountIdMask) != 0
                        ? $"unix:{information._deviceMajor:x8}:{information._deviceMinor:x8}:{information._mountId:x16}"
                        : null;
            }

            if (OperatingSystem.IsMacOS())
            {
                // Every mounted macOS volume, including each APFS volume in a container, has its own st_dev.
                return MacStat(path, out var information) == 0 ? $"mac:{information._device:x8}" : null;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }

        return null;
    }

    /// <summary>
    /// Reads the native identity of an existing file or directory, following links, without opening it for reading,
    /// so a file another process has locked still has one.
    /// </summary>
    /// <param name="path">The file or directory path.</param>
    /// <returns>The identity, or <see langword="null"/> when the platform or file system cannot supply a reliable one.</returns>
    /// <exception cref="IOException">The path cannot be opened for its attributes.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the path's attributes is denied.</exception>
    internal static string? GetPhysicalIdentity(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            using var handle = OpenWindowsAttributes(path);
            if (handle.IsInvalid)
            {
                throw CreateWindowsPathException(Marshal.GetLastWin32Error(), path);
            }

            return GetWindowsIdentity(handle);
        }

        if (OperatingSystem.IsLinux())
        {
            return Statx(AtFileDescriptorCurrentWorkingDirectory, path, 0, StatxBasicStats, out var information) == 0
                ? $"unix:{information._deviceMajor:x8}:{information._deviceMinor:x8}:{information._inode:x16}"
                : null;
        }

        if (OperatingSystem.IsMacOS())
        {
            return MacStat(path, out var information) == 0 ? $"mac:{information._device:x8}:{information._inode:x16}" : null;
        }

        return null;
    }

    /// <summary>
    /// Maps the Win32 error of opening a path to the exception .NET's own file APIs throw, so a caller that handles
    /// <see cref="IOException"/> and <see cref="UnauthorizedAccessException"/> sees every failure. An error .NET has no
    /// type for, such as a symbolic link loop (1921), a file the system cannot access (1920) or a cloud file whose
    /// provider is not running (362), becomes an <see cref="IOException"/> carrying its HRESULT, where
    /// <c>Marshal.GetExceptionForHR</c> would return a <c>COMException</c>.
    /// </summary>
    /// <param name="error">The Win32 error code.</param>
    /// <param name="path">The path that could not be opened.</param>
    /// <returns>The exception to throw.</returns>
    internal static Exception CreateWindowsPathException(int error, string path)
    {
        var message = $"{new Win32Exception(error).Message} : '{path}'";
        return error switch
        {
            2 => new FileNotFoundException(message, path),
            3 => new DirectoryNotFoundException(message),
            5 => new UnauthorizedAccessException(message),
            _ => new IOException(message, unchecked((int)0x80070000) | (error & 0xFFFF))
        };
    }

    /// <summary>Reads the identity of the file an open Windows handle refers to.</summary>
    /// <param name="handle">An open handle with at least attribute access.</param>
    /// <returns>The identity, or <see langword="null"/> when the file system supplies none.</returns>
    internal static string? GetWindowsIdentity(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var information))
        {
            return null;
        }

        var legacyIndex = ((ulong)information._fileIndexHigh << 32) | information._fileIndexLow;
        var hasFileId = GetFileInformationByHandleEx(handle, WindowsFileIdInfo, out var fileId, (uint)Marshal.SizeOf<FileIdInformation>());
        return FormatWindowsIdentity(information._volumeSerialNumber, legacyIndex, hasFileId, fileId._fileIdLow, fileId._fileIdHigh);
    }

    /// <summary>
    /// Formats a Windows physical identity. The 64-bit index of <c>GetFileInformationByHandle</c> is unique on NTFS,
    /// where the 128-bit <c>FileIdInfo</c> identifier is that index widened with zeros, but not on ReFS or Dev Drive,
    /// whose identifiers need all 128 bits. So an identifier that is the index widened with zeros, in either half, or
    /// that is missing or zero, keeps the format earlier releases stored in the catalog and in maintenance manifests,
    /// character for character, and only a wider one is written in full. An index that is zero with no wider identifier
    /// proves nothing and is refused, so it can never merge two files.
    /// </summary>
    /// <param name="volumeSerialNumber">The 32-bit volume serial number of <c>BY_HANDLE_FILE_INFORMATION</c>.</param>
    /// <param name="legacyIndex">The 64-bit file index of <c>BY_HANDLE_FILE_INFORMATION</c>.</param>
    /// <param name="hasFileId">Whether <c>GetFileInformationByHandleEx(FileIdInfo)</c> succeeded.</param>
    /// <param name="fileIdLow">The low 64 bits of the 128-bit identifier, read little-endian.</param>
    /// <param name="fileIdHigh">The high 64 bits of the 128-bit identifier, read little-endian.</param>
    /// <returns>The identity, or <see langword="null"/> when no nonzero identifier exists.</returns>
    internal static string? FormatWindowsIdentity(uint volumeSerialNumber, ulong legacyIndex, bool hasFileId, ulong fileIdLow, ulong fileIdHigh)
    {
        var widensIndex = !hasFileId
            || (fileIdHigh == 0 && (fileIdLow == 0 || fileIdLow == legacyIndex))
            || (fileIdLow == 0 && fileIdHigh == legacyIndex);
        if (!widensIndex)
        {
            return $"win:{volumeSerialNumber:x8}:{fileIdHigh:x16}{fileIdLow:x16}";
        }

        return legacyIndex == 0 ? null : $"win:{volumeSerialNumber:x8}:{legacyIndex:x16}";
    }

    /// <summary>
    /// Adds the Windows extended-length prefix to a full path that is too long for the classic Win32 limit, as .NET does
    /// before its own native calls, so the raw calls here reach the same files.
    /// </summary>
    /// <param name="fullPath">A full, normalized Windows path.</param>
    /// <returns>The path, with <c>\\?\</c> or <c>\\?\UNC\</c> when it needs one.</returns>
    internal static string ToWindowsNativePath(string fullPath)
    {
        ArgumentNullException.ThrowIfNull(fullPath);
        if (fullPath.Length < WindowsMaxShortDirectoryPath
            || fullPath.StartsWith(@"\\?\", StringComparison.Ordinal)
            || fullPath.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return fullPath;
        }

        return fullPath.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + fullPath[2..] : @"\\?\" + fullPath;
    }

    internal static bool? CreateSingleDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return CreateDirectory(WindowsPath(path), nint.Zero) ? true : Marshal.GetLastWin32Error() == 183 && Directory.Exists(path) ? false : null;
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            return Mkdir(path, 0x1ff) == 0 ? true : Marshal.GetLastWin32Error() == UnixFileExists && Directory.Exists(path) ? false : null;
        }

        return null;
    }

    internal static void MoveFileAtomically(string source, string destination) => MoveFileAtomically(source, destination, false);

    private static void MoveFileAtomically(string source, string destination, bool writeThrough)
    {
        try
        {
            var moved = OperatingSystem.IsWindows()
                ? MoveFileEx(WindowsPath(source), WindowsPath(destination), writeThrough ? WindowsMoveWriteThrough : 0)
                : OperatingSystem.IsLinux()
                    ? RenameAt2(AtFileDescriptorCurrentWorkingDirectory, source, AtFileDescriptorCurrentWorkingDirectory, destination, LinuxRenameNoReplace) == 0
                    : OperatingSystem.IsMacOS() && RenameX(source, destination, MacRenameExclusive) == 0;
            if (!moved)
            {
                throw new IOException("Atomic no-overwrite font move failed.", new Win32Exception(Marshal.GetLastWin32Error()));
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new IOException("Atomic no-overwrite font move is unavailable.", exception);
        }
    }

    /// <summary>
    ///     Moves a restored font to its unoccupied path and waits until the move is on disk, because the caller then deletes
    ///     the quarantine copy, which can be on another volume whose changes reach its disk first.
    /// </summary>
    /// <param name="source">The verified restore copy.</param>
    /// <param name="destination">The unoccupied restore path.</param>
    internal static void MoveRestoreFileWithoutOverwrite(string source, string destination)
    {
        MoveRestoreFileWithoutOverwrite(source, destination, static (from, to) => MoveFileAtomically(from, to, true));
        FlushDirectory(Path.GetDirectoryName(Path.GetFullPath(destination))!);
    }

    internal static void MoveRestoreFileWithoutOverwrite(string source, string destination, Action<string, string> moveFileAtomically)
    {
        ArgumentNullException.ThrowIfNull(moveFileAtomically);
        try
        {
            moveFileAtomically(source, destination);
        }
        catch (IOException exception) when (IsNoReplaceRenameUnsupported(exception.InnerException))
        {
            // link() creates the destination atomically and rejects occupied paths and cross-volume moves.
            // Keep both links if unlink fails; the durable Restoring intent reconciles that state.
            if (Link(source, destination) != 0)
            {
                throw new IOException("No-overwrite restore hard-link promotion failed.", new Win32Exception(Marshal.GetLastWin32Error()));
            }

            if (Unlink(source) != 0)
            {
                throw new IOException("Restore destination was created, but source link removal failed; reconciliation is required.", new Win32Exception(Marshal.GetLastWin32Error()));
            }
        }
    }

    /// <summary>
    ///     Writes a Unix directory's entries to disk, so a file just moved into it is still there after a power loss. Some
    ///     network and FUSE mounts refuse this, and the move itself has succeeded, so a failure is ignored.
    /// </summary>
    /// <param name="directory">The directory whose entries changed.</param>
    private static void FlushDirectory(string directory)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        try
        {
            var descriptor = Open(directory, UnixOpenReadOnly);
            if (descriptor >= 0)
            {
                _ = Fsync(descriptor);
                _ = Close(descriptor);
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            // The move stays as durable as the file system makes it by itself.
        }
    }

    // Errors meaning the filesystem or C library cannot do a no-replace rename, not that the move itself is invalid.
    // Linux: EINVAL, ENOSYS, EOPNOTSUPP. macOS: EINVAL, ENOTSUP, ENOSYS, EOPNOTSUPP.
    // EEXIST and EXDEV are not listed; link() would fail with them as well.
    private static bool IsNoReplaceRenameUnsupported(Exception? error) => error switch
    {
        EntryPointNotFoundException => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(),
        Win32Exception { NativeErrorCode: var code } when OperatingSystem.IsLinux() => code is 22 or 38 or 95,
        Win32Exception { NativeErrorCode: var code } when OperatingSystem.IsMacOS() => code is 22 or 45 or 78 or 102,
        _ => false,
    };

    /// <summary>
    /// Asks Linux to drop the cached pages of a file that was just read through once. The page cache a read fills is
    /// charged to the reader's cgroup, so reading a whole font library would count every byte read against the Jellyfin
    /// service, up to most of the machine's memory, and push other files out of the cache. Pages another process has
    /// mapped, or that are dirty, stay. Elsewhere, and in a 32-bit process, whose off_t may be 32 bits, nothing happens.
    /// </summary>
    /// <param name="handle">An open handle to the file.</param>
    /// <returns>Whether the kernel accepted the advice.</returns>
    internal static bool DropCachedPages(SafeFileHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (!OperatingSystem.IsLinux() || !Environment.Is64BitProcess || handle.IsInvalid || handle.IsClosed)
        {
            return false;
        }

        var added = false;
        try
        {
            handle.DangerousAddRef(ref added);

            // posix_fadvise returns the error number instead of setting errno; a length of zero means to the end of the file.
            return PosixFadvise((int)handle.DangerousGetHandle(), 0, 0, LinuxAdviseDontNeed) == 0;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or ObjectDisposedException)
        {
            return false;
        }
        finally
        {
            if (added)
            {
                handle.DangerousRelease();
            }
        }
    }

    // Intel macOS keeps the legacy 32-bit-inode struct behind plain "stat"; the 144-byte layout is "stat$INODE64".
    // Apple silicon only has the 64-bit-inode layout, exported as plain "stat".
    internal static int MacStat(string path, out MacStatBuffer buffer)
        => RuntimeInformation.ProcessArchitecture == Architecture.X64
            ? MacStatInode64(path, out buffer)
            : MacStatNative(path, out buffer);

    private static string WindowsPath(string path) => ToWindowsNativePath(Path.GetFullPath(path));

    private static SafeFileHandle OpenWindowsAttributes(string path)
        => CreateFile(WindowsPath(path), WindowsReadAttributes, FileShare.ReadWrite | FileShare.Delete, nint.Zero, WindowsOpenExisting, WindowsBackupSemantics, nint.Zero);

    [DllImport("libc", EntryPoint = "posix_fadvise")]
    private static extern int PosixFadvise(int fileDescriptor, long offset, long length, int advice);

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int Link([MarshalAs(UnmanagedType.LPUTF8Str)] string source, [MarshalAs(UnmanagedType.LPUTF8Str)] string destination);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int Fsync(int fileDescriptor);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int Close(int fileDescriptor);

    [DllImport("libc", EntryPoint = "unlink", SetLastError = true)]
    private static extern int Unlink([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string source, string destination, uint flags);

    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int RenameAt2(int sourceDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string source, int targetDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string destination, uint flags);

    [DllImport("libc", EntryPoint = "renamex_np", SetLastError = true)]
    private static extern int RenameX([MarshalAs(UnmanagedType.LPUTF8Str)] string source, [MarshalAs(UnmanagedType.LPUTF8Str)] string destination, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass, out FileIdInformation information, uint bufferSize);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    internal static extern int Statx(int directoryFileDescriptor, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out StatxBuffer buffer);

    [DllImport("libc", EntryPoint = "stat$INODE64", SetLastError = true)]
    private static extern int MacStatInode64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out MacStatBuffer buffer);

    [DllImport("libc", EntryPoint = "stat", SetLastError = true)]
    private static extern int MacStatNative([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out MacStatBuffer buffer);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string fileName, uint access, FileShare share, nint security, uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectory(string path, nint security);

    [DllImport("libc", EntryPoint = "mkdir", SetLastError = true)]
    private static extern int Mkdir([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    [StructLayout(LayoutKind.Sequential)]
    internal struct ByHandleFileInformation
    {
        public uint _fileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME _creationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME _lastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME _lastWriteTime;
        public uint _volumeSerialNumber;
        public uint _fileSizeHigh;
        public uint _fileSizeLow;
        public uint _numberOfLinks;
        public uint _fileIndexHigh;
        public uint _fileIndexLow;
    }

    // FILE_ID_INFO: a 64-bit volume serial number, then the 16 bytes of FILE_ID_128, read here as two little-endian halves.
    [StructLayout(LayoutKind.Sequential)]
    internal struct FileIdInformation
    {
        public ulong _volumeSerialNumber;
        public ulong _fileIdLow;
        public ulong _fileIdHigh;
    }

    // Linux uapi statx: device IDs at 0x88/0x8c, mount ID at 0x90.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    internal struct StatxBuffer
    {
        [FieldOffset(0)]
        public uint _mask;

        [FieldOffset(16)]
        public uint _numberOfLinks;

        [FieldOffset(32)]
        public ulong _inode;

        [FieldOffset(136)]
        public uint _deviceMajor;

        [FieldOffset(140)]
        public uint _deviceMinor;

        [FieldOffset(144)]
        public ulong _mountId;
    }

    // macOS 64-bit-inode struct stat (same on arm64 and x86_64): st_dev int32 at 0, st_nlink uint16 at 6, st_ino uint64 at 8.
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    internal struct MacStatBuffer
    {
        [FieldOffset(0)]
        public uint _device;

        [FieldOffset(6)]
        public ushort _numberOfLinks;

        [FieldOffset(8)]
        public ulong _inode;
    }
}
