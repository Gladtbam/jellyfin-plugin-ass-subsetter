using System;
using System.IO;
using Microsoft.Win32.SafeHandles;
using static Jellyfin.Plugin.AssSubsetter.Fonts.Inventory.NativeFontFileSystem;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>
/// Uses native volume/device and file/inode identifiers to recognize hard-linked paths.
/// </summary>
public sealed class PlatformPhysicalFileIdentityProvider : IPhysicalFileIdentityProvider
{
    /// <summary>Reads native hard-link evidence without guessing when the platform cannot supply it.</summary>
    /// <param name="path">The existing file path.</param>
    /// <returns>The native count, or null on unsupported platforms or failed reads.</returns>
    public uint? GetLinkCount(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return GetFileInformationByHandle(handle, out var information) ? information._numberOfLinks : null;
            }

            if (OperatingSystem.IsLinux())
            {
                const uint LinkCountMask = 0x00000004;
                return Statx(AtFileDescriptorCurrentWorkingDirectory, path, 0, LinkCountMask, out var information) == 0
                    && (information._mask & LinkCountMask) != 0
                        ? information._numberOfLinks
                        : null;
            }

            if (OperatingSystem.IsMacOS())
            {
                return MacStat(path, out var information) == 0 ? information._numberOfLinks : null;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }

        return null;
    }

    /// <summary>Returns a native physical file identity, falling back conservatively to the normalized path.</summary>
    /// <remarks>
    /// On Windows the file is opened for its attributes only, which neither needs read access nor conflicts with how
    /// another process shares it, so a locked font still has its identity. A file system that reports no usable
    /// identifier gets the path, which never merges two paths.
    /// </remarks>
    /// <param name="path">An existing physical font path.</param>
    /// <returns>The platform volume/device and file/inode identity.</returns>
    public string GetIdentity(string path) => GetPhysicalIdentity(path) ?? Path.GetFullPath(path);

    /// <summary>Returns the identity of the file an open handle refers to, which on Windows is read from the handle itself.</summary>
    /// <param name="handle">An open handle to the file.</param>
    /// <param name="path">The path the handle was opened from.</param>
    /// <returns>The platform volume/device and file/inode identity.</returns>
    public string GetIdentity(SafeFileHandle handle, string path)
    {
        ArgumentNullException.ThrowIfNull(handle);
        return OperatingSystem.IsWindows() ? GetWindowsIdentity(handle) ?? Path.GetFullPath(path) : GetIdentity(path);
    }
}
