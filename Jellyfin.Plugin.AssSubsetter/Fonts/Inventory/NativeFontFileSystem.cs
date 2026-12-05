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

    internal static string? GetFileSystemIdentity(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                const uint BackupSemantics = 0x02000000;
                using var handle = CreateFile(path, 0, FileShare.ReadWrite | FileShare.Delete, nint.Zero, 3, BackupSemantics, nint.Zero);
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

    internal static bool? CreateSingleDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return CreateDirectory(path, nint.Zero) ? true : Marshal.GetLastWin32Error() == 183 && Directory.Exists(path) ? false : null;
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            return Mkdir(path, 0x1ff) == 0 ? true : Marshal.GetLastWin32Error() == UnixFileExists && Directory.Exists(path) ? false : null;
        }

        return null;
    }

    internal static void MoveFileAtomically(string source, string destination)
    {
        try
        {
            var moved = OperatingSystem.IsWindows()
                ? MoveFileEx(source, destination, 0)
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

    internal static void MoveRestoreFileWithoutOverwrite(string source, string destination)
        => MoveRestoreFileWithoutOverwrite(source, destination, MoveFileAtomically);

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

    // Intel macOS keeps the legacy 32-bit-inode struct behind plain "stat"; the 144-byte layout is "stat$INODE64".
    // Apple silicon only has the 64-bit-inode layout, exported as plain "stat".
    internal static int MacStat(string path, out MacStatBuffer buffer)
        => RuntimeInformation.ProcessArchitecture == Architecture.X64
            ? MacStatInode64(path, out buffer)
            : MacStatNative(path, out buffer);

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int Link([MarshalAs(UnmanagedType.LPUTF8Str)] string source, [MarshalAs(UnmanagedType.LPUTF8Str)] string destination);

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
