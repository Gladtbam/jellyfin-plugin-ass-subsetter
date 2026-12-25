using System;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>Compares a physical identity stored earlier with one read now.</summary>
/// <remarks>
/// A Unix identity is a device number and an inode number. The kernel hands out the device number when it mounts a file
/// system, and btrfs, ZFS, overlay and network mounts, like macOS volumes, can get another one after a restart, while the
/// inode number belongs to the file. So a stored identity can name the same file under another device number. Within one
/// run identities are compared as they are, because there the device number is what tells two file systems apart.
/// </remarks>
internal static class PhysicalFileIdentity
{
    /// <summary>
    /// Reports whether an identity stored earlier can still be that of the file at the same path. The inode number alone
    /// does not tell two file systems apart, so the caller must also have matched the path, length and modification time.
    /// </summary>
    /// <param name="stored">The identity recorded earlier.</param>
    /// <param name="current">The identity read now.</param>
    /// <returns><see langword="true"/> when the identities are equal, or differ only in the Unix device number.</returns>
    internal static bool IsSameFile(string? stored, string? current)
    {
        if (string.IsNullOrEmpty(stored) || string.IsNullOrEmpty(current))
        {
            return false;
        }

        if (string.Equals(stored, current, StringComparison.Ordinal))
        {
            return true;
        }

        var storedInode = Inode(stored);
        return !storedInode.IsEmpty && storedInode.SequenceEqual(Inode(current));
    }

    // The inode part of "unix:major:minor:inode" and "mac:device:inode"; empty for a Windows identity or a path.
    private static ReadOnlySpan<char> Inode(string identity)
        => identity.StartsWith("unix:", StringComparison.Ordinal) || identity.StartsWith("mac:", StringComparison.Ordinal)
            ? identity.AsSpan(identity.LastIndexOf(':') + 1)
            : [];
}
