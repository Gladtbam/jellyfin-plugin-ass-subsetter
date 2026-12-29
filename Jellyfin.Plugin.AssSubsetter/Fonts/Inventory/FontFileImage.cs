using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Win32.SafeHandles;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>
/// A font file in memory at its own offsets, holding only the parts that were asked for; the rest is zero and takes up
/// next to no memory.
/// </summary>
/// <remarks>
/// A memory mapping would do the same with less code, but when a file is cut short or its network drive goes away, the
/// system ends the process that touches the mapping. Here the read fails with an <see cref="IOException"/>.
/// </remarks>
internal sealed class FontFileImage : IDisposable
{
    // Parts this close together are read at once. A hard disk or network drive passes over that much about as fast as it
    // starts another read, and an SSD in a fraction of a millisecond.
    private const int MaximumGap = 256 * 1024;

    private readonly SafeFileHandle? _handle;
    private readonly string _path;
    private readonly long _size;
    private readonly DateTimeOffset _modified;
    private Memory<byte> _data;
    private IDisposable? _owner;

    // The parts in memory, in order and apart from each other. None is read twice, so bytes changed here stay changed.
    private List<(int Start, int End)> _present;

    private FontFileImage(SafeFileHandle handle, string path, int size, DateTimeOffset modified)
    {
        var block = new NativeMemoryBlock(size);
        (_handle, _path, _size, _modified) = (handle, path, size, modified);
        (_data, _owner, _present) = (block.Memory, block, []);
    }

    private FontFileImage(byte[] data)
    {
        _path = string.Empty;
        (_data, _present) = (data, [(0, data.Length)]);
    }

    /// <summary>Gets the file, followed by whatever <see cref="Append"/> added. Appending replaces this memory.</summary>
    internal ReadOnlyMemory<byte> Data => _data;

    /// <summary>Opens a file without reading it, if it still has the size and modification time it was inspected with.</summary>
    /// <param name="path">The file path.</param>
    /// <param name="size">The size it was inspected with.</param>
    /// <param name="modified">The modification time it was inspected with.</param>
    /// <returns>The image, or <see langword="null"/> when the file has another size or time.</returns>
    /// <exception cref="IOException">The file cannot be opened.</exception>
    internal static FontFileImage? Open(string path, long size, DateTimeOffset modified)
    {
        var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (size <= Array.MaxLength && ReadMetadata(handle) == (size, modified))
            {
                var image = new FontFileImage(handle, path, (int)size, modified);
                handle = null;
                return image;
            }

            return null;
        }
        finally
        {
            handle?.Dispose();
        }
    }

    /// <summary>Wraps a file that is in memory already.</summary>
    /// <param name="data">The whole file.</param>
    /// <returns>The image, whose every part is present.</returns>
    internal static FontFileImage FromBytes(byte[] data) => new(data);

    /// <summary>Reads the parts that are not in memory yet, in file order.</summary>
    /// <param name="ranges">The parts, each from its first byte to the one after its last; what lies outside the file is left out.</param>
    /// <returns>Whether any of them had to be read.</returns>
    /// <exception cref="IOException">The file cannot be read, or has become shorter.</exception>
    internal bool Read(IEnumerable<(long Start, long End)> ranges)
    {
        var runs = new List<(int Start, int End)>();
        foreach (var (start, end) in ranges
                     .Select(range => (Start: (int)Math.Clamp(range.Start, 0, _data.Length), End: (int)Math.Clamp(range.End, 0, _data.Length)))
                     .Where(range => range.Start < range.End && !IsPresent(range.Start, range.End))
                     .Order())
        {
            if (runs.Count > 0 && start - (long)runs[^1].End <= MaximumGap)
            {
                runs[^1] = (runs[^1].Start, Math.Max(runs[^1].End, end));
            }
            else
            {
                runs.Add((start, end));
            }
        }

        foreach (var run in runs)
        {
            var position = run.Start;
            foreach (var (start, end) in _present.Where(part => part.End > run.Start && part.Start < run.End))
            {
                ReadPart(position, start);
                position = Math.Max(position, end);
            }

            ReadPart(position, run.End);
        }

        AddPresent(runs);
        return runs.Count > 0;
    }

    /// <summary>Reads everything that is not in memory yet.</summary>
    internal void ReadAll() => Read([(0, _data.Length)]);

    /// <summary>Adds bytes after the end of the file, in memory only.</summary>
    /// <param name="bytes">The bytes.</param>
    /// <returns>Their offset, a multiple of four.</returns>
    internal int Append(ReadOnlySpan<byte> bytes)
    {
        var offset = checked((_data.Length + 3) & ~3);
        var block = new NativeMemoryBlock(checked(offset + bytes.Length));
        var data = block.Memory;
        foreach (var (start, end) in _present)
        {
            _data[start..end].CopyTo(data[start..]);
        }

        bytes.CopyTo(data.Span[offset..]);
        _owner?.Dispose();
        (_data, _owner) = (data, block);
        AddPresent([(offset, data.Length)]);
        return offset;
    }

    /// <summary>Changes bytes that are in memory, not in the file.</summary>
    /// <param name="offset">The offset of the first byte.</param>
    /// <param name="bytes">The new bytes.</param>
    internal void Overwrite(int offset, ReadOnlySpan<byte> bytes)
    {
        if (!IsPresent(offset, offset + bytes.Length))
        {
            throw new InvalidOperationException("Only bytes that were read can be changed.");
        }

        bytes.CopyTo(_data.Span[offset..]);
    }

    /// <summary>Checks that the file is still the one that was opened, after the last part was read from it.</summary>
    /// <exception cref="IOException">The file was written to.</exception>
    internal void EnsureUnchanged()
    {
        if (_handle is not null && ReadMetadata(_handle) != (_size, _modified))
        {
            throw new IOException("Font changed while being read: " + _path);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _handle?.Dispose();
        _owner?.Dispose();
        (_data, _owner, _present) = (default, null, []);
    }

    private static (long Size, DateTimeOffset Modified) ReadMetadata(SafeFileHandle handle)
        => (RandomAccess.GetLength(handle), new DateTimeOffset(File.GetLastWriteTimeUtc(handle)));

    private bool IsPresent(int start, int end)
    {
        var index = _present.BinarySearch((start, int.MaxValue));
        index = index < 0 ? ~index - 1 : index;
        return index >= 0 && _present[index].End >= end;
    }

    private void AddPresent(List<(int Start, int End)> parts)
    {
        var merged = new List<(int Start, int End)>();
        foreach (var (start, end) in _present.Concat(parts).Order())
        {
            if (merged.Count > 0 && start <= merged[^1].End)
            {
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, end));
            }
            else
            {
                merged.Add((start, end));
            }
        }

        _present = merged;
    }

    private void ReadPart(int start, int end)
    {
        while (start < end)
        {
            var read = RandomAccess.Read(_handle!, _data.Span[start..end], start);
            if (read == 0)
            {
                throw new IOException("Font became shorter while being read: " + _path);
            }

            start += read;
        }
    }
}
