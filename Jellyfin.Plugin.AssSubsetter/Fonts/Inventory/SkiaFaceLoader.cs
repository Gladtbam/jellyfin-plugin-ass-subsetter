using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>
/// Opens one Face of a font file with Skia, including a collection Face past the first on macOS.
/// </summary>
/// <remarks>
/// SkiaSharp's macOS font manager (CoreText) returns no typeface for any collection index above 0, whether the bytes
/// come from memory, a stream or a file. There Skia is given that Face as a standalone SFNT instead: a new table
/// directory followed by byte-for-byte copies of the Face's own tables, so it reads the same outlines, metrics, cmap
/// and names. Windows and Linux open every index directly, as before.
/// </remarks>
internal static class SkiaFaceLoader
{
    private const int SfntHeaderLength = 12;
    private const int TableRecordLength = 16;

    /// <summary>Opens a Face from the whole file's bytes, which the Face was parsed from.</summary>
    /// <param name="file">The whole font file, shared by every Face of a collection.</param>
    /// <param name="face">The bounds-checked Face table directory parsed from the same bytes.</param>
    /// <returns>The typeface, or <see langword="null"/> when Skia cannot open the Face.</returns>
    internal static SKTypeface? Open(SKData file, OpenTypeFace face)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(face);
        return OpensByIndex(face) ? SKTypeface.FromData(file, face.FaceIndex) : OpenStandalone(face);
    }

    /// <summary>Opens a Face from the whole file's bytes, which the Face was parsed from.</summary>
    /// <param name="file">The whole font file, shared by every Face of a collection.</param>
    /// <param name="face">The bounds-checked Face table directory parsed from the same bytes.</param>
    /// <returns>The typeface, or <see langword="null"/> when Skia cannot open the Face.</returns>
    internal static SKTypeface? Open(byte[] file, OpenTypeFace face)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(face);
        if (!OpensByIndex(face))
        {
            return OpenStandalone(face);
        }

        using var data = SKData.CreateCopy(file);
        return SKTypeface.FromData(data, face.FaceIndex);
    }

    /// <summary>Opens a Face of the font file at a path, which the Face was parsed from.</summary>
    /// <param name="path">The physical font file path.</param>
    /// <param name="face">The bounds-checked Face table directory parsed from that file.</param>
    /// <returns>The typeface, or <see langword="null"/> when Skia cannot open the Face.</returns>
    internal static SKTypeface? Open(string path, OpenTypeFace face)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(face);
        return OpensByIndex(face) ? SKTypeface.FromFile(path, face.FaceIndex) : OpenStandalone(face);
    }

    /// <summary>Opens a Face from a standalone SFNT of its own tables, the way it is opened on macOS.</summary>
    /// <param name="face">The bounds-checked Face table directory.</param>
    /// <returns>The typeface, or <see langword="null"/> when Skia cannot open the Face or it cannot stand alone.</returns>
    internal static SKTypeface? OpenStandalone(OpenTypeFace face)
    {
        var standalone = CopyFace(face);
        if (standalone is null)
        {
            return null;
        }

        using var data = Wrap(standalone);
        return SKTypeface.FromData(data, 0);
    }

    /// <summary>
    /// Builds a standalone SFNT holding one Face's tables. Each table keeps its bytes and directory checksum; tables
    /// that share one range of the source share one copy. The head checksum adjustment is not recomputed.
    /// </summary>
    /// <param name="face">The bounds-checked Face table directory.</param>
    /// <returns>
    /// The SFNT bytes, or <see langword="null"/> when the Face's tables overlap so much that the copy would be larger
    /// than the part of the source file they span.
    /// </returns>
    internal static byte[]? CopyFace(OpenTypeFace face)
    {
        ArgumentNullException.ThrowIfNull(face);
        var tables = face.Tables.Values.OrderBy(table => table.Tag).ToArray();
        var directoryLength = SfntHeaderLength + ((long)tables.Length * TableRecordLength);
        var ranges = new Dictionary<(int Offset, int Length), int>();
        long sourceEnd = 0;
        long copied = 0;
        var length = Align4(directoryLength);
        foreach (var table in tables)
        {
            sourceEnd = Math.Max(sourceEnd, (long)table.Offset + table.Length);
            if (ranges.TryAdd((table.Offset, table.Length), 0))
            {
                copied += table.Length;
                length = Align4(length + table.Length);
            }
        }

        // Ranges that do not overlap fit in the bytes they span, so only a crafted directory can exceed that bound.
        if (copied > sourceEnd || length > Array.MaxLength)
        {
            return null;
        }

        var font = new byte[length];
        var span = font.AsSpan();
        BinaryPrimitives.WriteUInt32BigEndian(span[..4], face.ScalerType);
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(4, 2), (ushort)tables.Length);
        var power = 1;
        var log = 0;
        while (power * 2 <= tables.Length)
        {
            power *= 2;
            log++;
        }

        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(6, 2), unchecked((ushort)(power * TableRecordLength)));
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(8, 2), (ushort)log);
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(10, 2), (ushort)((tables.Length - power) * TableRecordLength));
        var offset = (int)Align4(directoryLength);
        for (var index = 0; index < tables.Length; index++)
        {
            var table = tables[index];
            var key = (table.Offset, table.Length);
            var tableOffset = ranges[key];
            if (tableOffset == 0)
            {
                tableOffset = offset;
                ranges[key] = tableOffset;
                table.Data.Span.CopyTo(span[tableOffset..]);
                offset = (int)Align4((long)offset + table.Length);
            }

            var record = span.Slice(SfntHeaderLength + (index * TableRecordLength), TableRecordLength);
            BinaryPrimitives.WriteUInt32BigEndian(record[..4], table.Tag);
            BinaryPrimitives.WriteUInt32BigEndian(record.Slice(4, 4), table.Checksum);
            BinaryPrimitives.WriteUInt32BigEndian(record.Slice(8, 4), (uint)tableOffset);
            BinaryPrimitives.WriteUInt32BigEndian(record.Slice(12, 4), (uint)table.Length);
        }

        return font;
    }

    /// <summary>Wraps bytes for Skia without copying them; they stay pinned until Skia releases the data.</summary>
    /// <param name="data">The bytes to wrap.</param>
    /// <returns>The Skia view of the bytes.</returns>
    internal static SKData Wrap(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            return SKData.Create(pin.AddrOfPinnedObject(), data.Length, static (_, context) => ((GCHandle)context).Free(), pin)
                ?? throw new InvalidOperationException("Skia could not wrap the font bytes.");
        }
        catch
        {
            if (pin.IsAllocated)
            {
                pin.Free();
            }

            throw;
        }
    }

    private static bool OpensByIndex(OpenTypeFace face) => face.FaceIndex == 0 || !OperatingSystem.IsMacOS();

    private static long Align4(long value) => (value + 3) & ~3L;
}
