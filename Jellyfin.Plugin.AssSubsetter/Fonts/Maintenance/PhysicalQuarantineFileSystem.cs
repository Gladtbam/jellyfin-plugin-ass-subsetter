using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

/// <summary>Executes no-overwrite quarantine filesystem transitions on the host platform.</summary>
public sealed class PhysicalQuarantineFileSystem : IQuarantineFileSystem
{
    private readonly PlatformPhysicalFileIdentityProvider _identity = new();

    /// <summary>Checks whether an exact file path exists.</summary>
    /// <param name="path">The exact file path.</param>
    /// <returns><see langword="true"/> when the file exists.</returns>
    public bool FileExists(string path) => File.Exists(path);

    /// <summary>Checks whether an exact directory path exists.</summary>
    /// <param name="path">The exact directory path.</param>
    /// <returns><see langword="true"/> when the directory exists.</returns>
    public bool DirectoryExists(string path) => Directory.Exists(path);

    /// <summary>Checks whether both paths resolve under the same mounted volume.</summary>
    /// <param name="sourcePath">The source path.</param>
    /// <param name="destinationPath">The destination path.</param>
    /// <returns><see langword="true"/> when both paths share the same mounted volume.</returns>
    /// <remarks>
    ///     On Windows the volume mount point comes from the system, so UNC shares and folders mounted inside a drive count as
    ///     their own volumes; drive letters alone would miss both.
    /// </remarks>
    public bool IsSameVolume(string sourcePath, string destinationPath)
        => OperatingSystem.IsWindows()
            ? string.Equals(GetWindowsVolumePath(sourcePath), GetWindowsVolumePath(destinationPath), StringComparison.OrdinalIgnoreCase)
            : string.Equals(FindDrive(sourcePath).Name, FindDrive(destinationPath).Name, FontPathComparison.Comparison);

    /// <summary>Checks every existing path component for filesystem redirection.</summary>
    /// <param name="path">The exact path whose existing ancestors are inspected.</param>
    /// <returns><see langword="true"/> only when no existing component is a reparse point or symbolic link.</returns>
    public bool IsPhysicalPath(string path) => IsPhysicalPath(path, null);

    internal static bool IsPhysicalPath(string path, IDictionary<string, bool>? componentCache)
    {
        try
        {
            for (FileSystemInfo? info = new FileInfo(Path.GetFullPath(path)); info is not null; info = info is FileInfo file ? file.Directory : ((DirectoryInfo)info).Parent)
            {
                bool physical;
                if (componentCache is null || !componentCache.TryGetValue(info.FullName, out physical))
                {
                    physical = info.LinkTarget is null && (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) == 0);
                    componentCache?.Add(info.FullName, physical);
                }

                if (!physical)
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Gets available free bytes for the destination drive.</summary>
    /// <param name="destinationPath">A path on the destination drive.</param>
    /// <param name="cancellationToken">A token that cancels before the query.</param>
    /// <returns>The available byte count.</returns>
    public Task<long> GetAvailableSpaceAsync(string destinationPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(OperatingSystem.IsWindows() ? GetWindowsAvailableSpace(destinationPath) : FindDrive(destinationPath).AvailableFreeSpace);
    }

    /// <summary>Creates a generated batch-local directory.</summary>
    /// <param name="path">The generated directory path.</param>
    /// <param name="cancellationToken">A token that cancels before creation.</param>
    /// <returns>A completed task.</returns>
    public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(path);
        return Task.CompletedTask;
    }

    /// <summary>Reads current file length, last-write time, and SHA-256 evidence.</summary>
    /// <param name="path">The exact file path.</param>
    /// <param name="cancellationToken">A token that cancels hashing.</param>
    /// <returns>The current evidence, or <see langword="null"/> when absent.</returns>
    public async Task<QuarantineFileEvidence?> ReadEvidenceAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var info = new FileInfo(path);
        var size = info.Length;
        DateTimeOffset modifiedUtc = info.LastWriteTimeUtc;
        var physicalIdentity = _identity.GetIdentity(path);
        var linkCount = _identity.GetLinkCount(path);
        var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var streamScope = stream.ConfigureAwait(false);
        var digest = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        NativeFontFileSystem.DropCachedPages(stream.SafeFileHandle);
        info.Refresh();
        if (!info.Exists || info.Length != size || info.LastWriteTimeUtc != modifiedUtc.UtcDateTime
            || !string.Equals(physicalIdentity, _identity.GetIdentity(path), StringComparison.Ordinal)
            || linkCount != _identity.GetLinkCount(path))
        {
            return null;
        }

        return new QuarantineFileEvidence(size, modifiedUtc, digest, physicalIdentity, linkCount);
    }

    /// <summary>Reads current file length, last-write time, physical identity, and link count without reading content.</summary>
    /// <param name="path">The exact file path.</param>
    /// <param name="cancellationToken">A token that cancels before the read.</param>
    /// <returns>The current evidence with an empty SHA-256, or <see langword="null"/> when absent or changing.</returns>
    public Task<QuarantineFileEvidence?> ReadMetadataAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(path))
        {
            return Task.FromResult<QuarantineFileEvidence?>(null);
        }

        var info = new FileInfo(path);
        var size = info.Length;
        DateTimeOffset modifiedUtc = info.LastWriteTimeUtc;
        var physicalIdentity = _identity.GetIdentity(path);
        var linkCount = _identity.GetLinkCount(path);
        info.Refresh();
        // The identity and link count come from separate calls, so a file swapped between them reads as changing.
        return Task.FromResult(
            !info.Exists || info.Length != size || info.LastWriteTimeUtc != modifiedUtc.UtcDateTime
            || !string.Equals(physicalIdentity, _identity.GetIdentity(path), StringComparison.Ordinal)
                ? null
                : new QuarantineFileEvidence(size, modifiedUtc, ReadOnlyMemory<byte>.Empty, physicalIdentity, linkCount));
    }

    /// <summary>Copies a source into a new staging path without overwriting.</summary>
    /// <param name="sourcePath">The source path.</param>
    /// <param name="destinationPath">The new staging path.</param>
    /// <param name="cancellationToken">A token that cancels copying.</param>
    /// <returns>A task representing the copy.</returns>
    public async Task CopyAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        var source = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var sourceScope = source.ConfigureAwait(false);
        var destination = new FileStream(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var destinationScope = destination.ConfigureAwait(false);
        await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // A font restored from this copy then keeps its modification time, as one moved on the same volume does.
            File.SetLastWriteTimeUtc(destination.SafeFileHandle, File.GetLastWriteTimeUtc(source.SafeFileHandle));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Some network and FUSE mounts refuse it; the content alone is verified.
        }

        RandomAccess.FlushToDisk(destination.SafeFileHandle);

        // Flushed to disk, the copy's pages are clean, so both files leave the page cache, as a scan's reads do.
        NativeFontFileSystem.DropCachedPages(source.SafeFileHandle);
        NativeFontFileSystem.DropCachedPages(destination.SafeFileHandle);
    }

    /// <summary>Atomically moves a file without overwriting an occupied destination.</summary>
    /// <param name="sourcePath">The source path.</param>
    /// <param name="destinationPath">The unoccupied destination path.</param>
    /// <param name="cancellationToken">A token that cancels before movement.</param>
    /// <returns>A completed task.</returns>
    public Task MoveAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        NativeFontFileSystem.MoveFileAtomically(sourcePath, destinationPath);
        return Task.CompletedTask;
    }

    /// <summary>Promotes a restore copy without overwriting, allowing a recoverable hard-link move when atomic rename is unsupported.</summary>
    /// <param name="sourcePath">The verified restore copy.</param>
    /// <param name="destinationPath">The unoccupied original path.</param>
    /// <param name="cancellationToken">A token that cancels before promotion.</param>
    /// <returns>A task representing restore promotion.</returns>
    public Task MoveForRestoreAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        NativeFontFileSystem.MoveRestoreFileWithoutOverwrite(sourcePath, destinationPath);
        return Task.CompletedTask;
    }

    /// <summary>Deletes an exact authorized path.</summary>
    /// <param name="path">The exact path.</param>
    /// <param name="cancellationToken">A token that cancels before deletion.</param>
    /// <returns>A completed task.</returns>
    public Task DeleteAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        File.Delete(path);
        return Task.CompletedTask;
    }

    /// <summary>Deletes a plugin-owned quarantine or staging copy, clearing a read-only attribute it carried over on Windows.</summary>
    /// <param name="path">The exact path of the owned copy.</param>
    /// <param name="cancellationToken">A token that cancels before deletion.</param>
    /// <returns>A completed task.</returns>
    public Task DeleteOwnedCopyAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Windows refuses to delete a read-only file, and a same-volume move keeps the attribute of the user's file.
        // Elsewhere deletion depends on the directory's permissions, not the file's.
        if (OperatingSystem.IsWindows() && File.Exists(path))
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            }
        }

        File.Delete(path);
        return Task.CompletedTask;
    }

    private static string GetWindowsVolumePath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var buffer = new char[Math.Max(fullPath.Length + 2, 261)];
        if (!GetVolumePathName(fullPath, buffer, (uint)buffer.Length))
        {
            throw new IOException($"No mounted volume contains path '{fullPath}'.", new Win32Exception(Marshal.GetLastPInvokeError()));
        }

        return new string(buffer, 0, Array.IndexOf(buffer, '\0'));
    }

    private static long GetWindowsAvailableSpace(string path)
    {
        // The query needs an existing directory; a generated destination may not exist yet.
        var directory = Path.GetFullPath(path);
        while (!Directory.Exists(directory))
        {
            directory = Path.GetDirectoryName(directory)
                ?? throw new IOException($"No existing directory contains path '{path}'.");
        }

        if (!GetDiskFreeSpaceEx(directory, out var available, out _, out _))
        {
            throw new IOException($"Free space for '{directory}' is unavailable.", new Win32Exception(Marshal.GetLastPInvokeError()));
        }

        return checked((long)available);
    }

    [DllImport("kernel32.dll", EntryPoint = "GetVolumePathNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathName(string fileName, [Out] char[] volumePathName, uint bufferLength);

    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directoryName, out ulong freeBytesAvailable, out ulong totalNumberOfBytes, out ulong totalNumberOfFreeBytes);

    private static DriveInfo FindDrive(string path)
    {
        var fullPath = Path.GetFullPath(path);
        return DriveInfo.GetDrives()
            .Where(drive => FontPathComparison.IsWithin(fullPath, drive.RootDirectory.FullName))
            .OrderByDescending(drive => drive.RootDirectory.FullName.Length)
            .FirstOrDefault()
            ?? throw new IOException($"No mounted drive contains path '{fullPath}'.");
    }
}
