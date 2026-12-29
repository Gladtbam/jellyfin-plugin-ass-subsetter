using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>
/// Reads a classic Mac OS font suitcase kept as an ordinary file: the suitcase's resource fork, which is how DynaFont's
/// TTM fonts (.ttm) and macOS data-fork suitcases (.dfont) store it. Its TrueType fonts are its sfnt resources.
/// </summary>
/// <remarks>
/// FreeType, and so libass, opens such a file as a font whose Faces are its sfnt resources in the order of their resource
/// IDs, and checks the resource fork as FT_Raccess_Get_HeaderInfo and FT_Raccess_Get_DataOffsets in src/base/ftrfork.c
/// do here. Skia, HarfBuzz and the inventory read only SFNT and TTC/OTC files. Each sfnt resource is a complete SFNT
/// font, so a suitcase with one is read as that font, and one with several as a TTC whose Faces keep the same order and
/// every table byte for byte; only their table offsets move. FreeType opens the resource fork alone, so a file that
/// keeps one after other data, as AppleSingle and MacBinary do, is not a suitcase here either.
/// </remarks>
internal static class MacFontSuitcase
{
    private const int HeaderLength = 16;
    private const int TableRecordLength = 16;
    private const int SfntHeaderLength = 12;

    // FreeType's bound: a signed 16-bit offset to the reference list leaves room for at most 2727 resources.
    private const int MaximumResources = 2727;

    private static readonly uint _sfntType = OpenTypeTag.FromString("sfnt");
    private static readonly uint[] _fontSignatures = [0x00010000, OpenTypeTag.FromString("OTTO"), OpenTypeTag.FromString("true"), OpenTypeTag.FromString("typ1"), OpenTypeTag.FromString("ttcf")];
    private static readonly uint[] _sfntSignatures = [0x00010000, OpenTypeTag.FromString("OTTO"), OpenTypeTag.FromString("true"), OpenTypeTag.FromString("typ1")];

    /// <summary>Gets a font file's bytes in the form Skia, HarfBuzz and the inventory read.</summary>
    /// <param name="data">The whole font file.</param>
    /// <returns>
    /// A suitcase's sfnt resources as one SFNT, or as a TTC when it has several. Any other file, and a suitcase without
    /// an sfnt resource that can be read, is returned as it is.
    /// </returns>
    internal static byte[] Standardize(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return ReadFont(data) ?? data;
    }

    /// <summary>Reads the font a suitcase holds.</summary>
    /// <param name="data">The bytes of the file.</param>
    /// <returns>A new SFNT or TTC, or <see langword="null"/> when the file is no suitcase that can be read.</returns>
    internal static byte[]? ReadFont(ReadOnlyMemory<byte> data) => ReadFonts(data) is { } fonts ? Combine(fonts) : null;

    /// <summary>Whether a file that is no SFNT or TTC/OTC font is a resource fork, as FreeType checks one.</summary>
    /// <param name="data">The whole file.</param>
    /// <returns>Whether the file is a resource fork, whatever resources it holds.</returns>
    internal static bool IsSuitcase(ReadOnlySpan<byte> data) => !IsFont(data) && FindTypeList(data, out _, out _);

    /// <summary>Whether a file starts as an SFNT or TTC/OTC font does.</summary>
    /// <param name="data">The file.</param>
    /// <returns>Whether it does, so that it is no suitcase.</returns>
    internal static bool IsFont(ReadOnlySpan<byte> data) => data.Length >= 4 && _fontSignatures.Contains(BinaryPrimitives.ReadUInt32BigEndian(data));

    // The resource fork header gives the resource data and the map; the map starts with a copy of the header, or with
    // zeros, and gives the offset of the type list from its own start.
    private static bool FindTypeList(ReadOnlySpan<byte> data, out long dataOffset, out long typeList)
    {
        dataOffset = 0;
        typeList = 0;
        if (data.Length < HeaderLength)
        {
            return false;
        }

        dataOffset = BinaryPrimitives.ReadUInt32BigEndian(data);
        long mapOffset = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
        long dataLength = BinaryPrimitives.ReadUInt32BigEndian(data[8..]);
        long mapLength = BinaryPrimitives.ReadUInt32BigEndian(data[12..]);
        if (mapOffset == 0
            || (dataOffset < mapOffset ? dataOffset > mapOffset - dataLength : mapOffset > dataOffset - mapLength)
            || dataOffset + dataLength > data.Length
            || mapOffset + mapLength > data.Length
            || mapOffset + 26 > data.Length)
        {
            return false;
        }

        var copy = data.Slice((int)mapOffset, HeaderLength);
        if (!copy.SequenceEqual(data[..HeaderLength]) && copy.ContainsAnyExcept((byte)0))
        {
            return false;
        }

        // The handle to the next map, the file reference number and the attributes come before the offset.
        var typeListOffset = BinaryPrimitives.ReadInt16BigEndian(data[(int)(mapOffset + 24)..]);
        typeList = mapOffset + typeListOffset;
        return typeListOffset >= 0;
    }

    // The sfnt resources in the order of their IDs, or null when the file is no suitcase or its sfnt references cannot
    // be read. Only the first type entry for sfnt is read, as FreeType reads it.
    private static List<ReadOnlyMemory<byte>>? ReadFonts(ReadOnlyMemory<byte> data)
    {
        var span = data.Span;
        if (IsFont(span) || !FindTypeList(span, out var dataOffset, out var typeList) || typeList + 2 > data.Length)
        {
            return null;
        }

        var typeCount = BinaryPrimitives.ReadInt16BigEndian(span[(int)typeList..]) + 1;
        if (typeCount > MaximumResources)
        {
            return null;
        }

        for (var index = 0; index < typeCount; index++)
        {
            var entry = typeList + 2 + (index * 8L);
            if (entry + 8 > data.Length)
            {
                return null;
            }

            if (BinaryPrimitives.ReadUInt32BigEndian(span[(int)entry..]) != _sfntType)
            {
                continue;
            }

            var count = BinaryPrimitives.ReadInt16BigEndian(span[(int)(entry + 4)..]) + 1;
            var references = typeList + BinaryPrimitives.ReadInt16BigEndian(span[(int)(entry + 6)..]);
            if (count is < 1 or > MaximumResources || references < 0 || references + (count * 12L) > data.Length)
            {
                return null;
            }

            var fonts = new List<(short Id, ReadOnlyMemory<byte> Data)>(count);
            for (var reference = 0; reference < count; reference++)
            {
                var record = span[(int)(references + (reference * 12L))..];
                var id = BinaryPrimitives.ReadInt16BigEndian(record);

                // The attributes byte comes before the 24-bit offset into the resource data; FreeType refuses a set top bit.
                var attributesAndOffset = BinaryPrimitives.ReadInt32BigEndian(record[4..]);
                var resource = dataOffset + (attributesAndOffset & 0xFFFFFF);
                if (attributesAndOffset < 0 || resource + 4 > data.Length)
                {
                    return null;
                }

                var length = BinaryPrimitives.ReadInt32BigEndian(span[(int)resource..]);
                if (length < 1 || resource + 4 + length > data.Length)
                {
                    return null;
                }

                fonts.Add((id, data.Slice((int)resource + 4, length)));
            }

            return [.. fonts.OrderBy(font => font.Id).Select(font => font.Data)];
        }

        return null;
    }

    // One sfnt resource is the font itself; several become a TTC. Null when a resource is no single SFNT whose table
    // directory lies within it, since a table it points past would be read from another resource.
    private static byte[]? Combine(List<ReadOnlyMemory<byte>> fonts)
    {
        if (fonts.Any(font => !IsSfnt(font.Span)))
        {
            return null;
        }

        if (fonts.Count == 1)
        {
            return fonts[0].ToArray();
        }

        var headerLength = SfntHeaderLength + (fonts.Count * 4L);
        var length = headerLength;
        foreach (var font in fonts)
        {
            length = Align4(length) + font.Length;
        }

        if (length > Array.MaxLength)
        {
            return null;
        }

        var collection = new byte[length];
        BinaryPrimitives.WriteUInt32BigEndian(collection, OpenTypeTag.FromString("ttcf"));
        BinaryPrimitives.WriteUInt32BigEndian(collection.AsSpan(4), 0x00010000);
        BinaryPrimitives.WriteUInt32BigEndian(collection.AsSpan(8), (uint)fonts.Count);
        var offset = (int)headerLength;
        for (var index = 0; index < fonts.Count; index++)
        {
            offset = (int)Align4(offset);
            BinaryPrimitives.WriteUInt32BigEndian(collection.AsSpan(SfntHeaderLength + (index * 4)), (uint)offset);
            var font = collection.AsSpan(offset, fonts[index].Length);
            fonts[index].Span.CopyTo(font);
            var tableCount = BinaryPrimitives.ReadUInt16BigEndian(font[4..]);
            for (var table = 0; table < tableCount; table++)
            {
                var tableOffset = font.Slice(SfntHeaderLength + (table * TableRecordLength) + 8, 4);
                BinaryPrimitives.WriteUInt32BigEndian(tableOffset, BinaryPrimitives.ReadUInt32BigEndian(tableOffset) + (uint)offset);
            }

            offset += fonts[index].Length;
        }

        return collection;
    }

    private static bool IsSfnt(ReadOnlySpan<byte> font)
    {
        if (font.Length < SfntHeaderLength || !_sfntSignatures.Contains(BinaryPrimitives.ReadUInt32BigEndian(font)))
        {
            return false;
        }

        var tableCount = BinaryPrimitives.ReadUInt16BigEndian(font[4..]);
        if (SfntHeaderLength + ((long)tableCount * TableRecordLength) > font.Length)
        {
            return false;
        }

        for (var table = 0; table < tableCount; table++)
        {
            var record = font[(SfntHeaderLength + (table * TableRecordLength))..];
            if ((long)BinaryPrimitives.ReadUInt32BigEndian(record[8..]) + BinaryPrimitives.ReadUInt32BigEndian(record[12..]) > font.Length)
            {
                return false;
            }
        }

        return true;
    }

    private static long Align4(long value) => (value + 3) & ~3L;
}
