using System;
using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>
/// Reads font files that maintenance goes through once each, so their pages leave the Linux page cache again when read.
/// </summary>
/// <remarks>
/// A scan or an analysis reads every font it inspects, which in a large library is tens of gigabytes. Kept cached, those
/// pages count towards the memory of the Jellyfin service until the kernel needs them back, as a cgroup is charged for
/// the cache its reads fill, and they push out files Jellyfin reads again. Fonts read for subtitles are not read here.
/// </remarks>
internal static class FontFileContent
{
    private const int MaximumHashBufferSize = 512 * 1024;

    /// <summary>Reads a whole font file.</summary>
    /// <param name="path">The file path.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The file's bytes; fewer than its length when it was shortened while being read.</returns>
    /// <exception cref="IOException">The file cannot be read, or is larger than an array can hold.</exception>
    internal static async Task<byte[]> ReadAllBytesAsync(string path, CancellationToken cancellationToken)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var size = RandomAccess.GetLength(handle);
        if (size > Array.MaxLength)
        {
            throw new IOException($"The file is {size} bytes, more than can be read at once: {path}");
        }

        var data = GC.AllocateUninitializedArray<byte>((int)size);
        var read = await ReadAsync(handle, data, cancellationToken).ConfigureAwait(false);
        return read == data.Length ? data : data[..read];
    }

    /// <summary>Reads the whole file behind a handle.</summary>
    /// <param name="handle">The open file.</param>
    /// <param name="size">The length the file had when opened.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The bytes, or <see langword="null"/> when the file ends before its length, which means it changed while being read.</returns>
    internal static async Task<byte[]?> ReadAllAsync(SafeFileHandle handle, int size, CancellationToken cancellationToken)
    {
        var data = GC.AllocateUninitializedArray<byte>(size);
        return await ReadAsync(handle, data, cancellationToken).ConfigureAwait(false) == size ? data : null;
    }

    /// <summary>Hashes the whole file behind a handle without holding it in memory.</summary>
    /// <param name="handle">The open file.</param>
    /// <param name="size">The length the file had when opened, which sizes the read buffer.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The SHA-256 digest of the content.</returns>
    internal static async Task<byte[]> ReadHashAsync(SafeFileHandle handle, long size, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var bufferSize = (int)Math.Clamp(size, 16 * 1024, MaximumHashBufferSize);
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            long offset = 0;
            int read;
            while ((read = await RandomAccess.ReadAsync(handle, buffer.AsMemory(0, bufferSize), offset, cancellationToken).ConfigureAwait(false)) != 0)
            {
                hash.AppendData(buffer.AsSpan(0, read));
                offset += read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            NativeFontFileSystem.DropCachedPages(handle);
        }

        return hash.GetHashAndReset();
    }

    private static async Task<int> ReadAsync(SafeFileHandle handle, byte[] data, CancellationToken cancellationToken)
    {
        var offset = 0;
        try
        {
            while (offset < data.Length)
            {
                var read = await RandomAccess.ReadAsync(handle, data.AsMemory(offset), offset, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                offset += read;
            }
        }
        finally
        {
            NativeFontFileSystem.DropCachedPages(handle);
        }

        return offset;
    }
}
