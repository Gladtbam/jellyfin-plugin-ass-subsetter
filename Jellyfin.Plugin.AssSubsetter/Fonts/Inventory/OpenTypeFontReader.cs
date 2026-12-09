using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>
/// Parses SFNT and TTC/OTC directories using checked arithmetic before exposing any table bytes.
/// </summary>
public static class OpenTypeFontReader
{
    private const uint TrueTypeCollectionTag = 0x74746366;
    private const uint TrueTypeScaler = 0x00010000;
    private const uint CffScaler = 0x4f54544f;
    private const uint AppleTrueScaler = 0x74727565;
    private const uint TypeOneScaler = 0x74797031;
    private const int MaximumFaceCount = 4096;
    private const int MaximumTableCount = 4096;

    /// <summary>Parses one complete font container from memory.</summary>
    /// <param name="data">The complete SFNT, TTC, or OTC bytes.</param>
    /// <returns>The validated container and its Face table directories.</returns>
    /// <exception cref="InvalidDataException">Thrown when a signature, count, offset, length, or duplicate tag is invalid.</exception>
    public static OpenTypeContainer Read(ReadOnlyMemory<byte> data)
    {
        EnsureRange(data.Length, 0, 4, "font signature");
        var signature = BinaryPrimitives.ReadUInt32BigEndian(data.Span[..4]);
        if (signature != TrueTypeCollectionTag)
        {
            return new OpenTypeContainer(false, [ReadFace(data, 0, 0)]);
        }

        EnsureRange(data.Length, 0, 12, "collection header");
        var version = BinaryPrimitives.ReadUInt32BigEndian(data.Span.Slice(4, 4));
        if (version is not 0x00010000 and not 0x00020000)
        {
            throw new InvalidDataException("The TTC/OTC version is unsupported.");
        }

        var rawFaceCount = BinaryPrimitives.ReadUInt32BigEndian(data.Span.Slice(8, 4));
        if (rawFaceCount is 0 or > MaximumFaceCount)
        {
            throw new InvalidDataException("The TTC/OTC Face count is outside the supported range.");
        }

        var faceCount = checked((int)rawFaceCount);
        var offsetsLength = CheckedMultiply(faceCount, 4, "collection Face offsets");
        EnsureRange(data.Length, 12, offsetsLength, "collection Face offsets");
        var faces = new List<OpenTypeFace>(faceCount);
        for (var faceIndex = 0; faceIndex < faceCount; faceIndex++)
        {
            var rawOffset = BinaryPrimitives.ReadUInt32BigEndian(data.Span.Slice(12 + (faceIndex * 4), 4));
            if (rawOffset > int.MaxValue)
            {
                throw new InvalidDataException("A TTC/OTC Face offset exceeds the supported address range.");
            }

            faces.Add(ReadFace(data, (int)rawOffset, faceIndex));
        }

        return new OpenTypeContainer(true, faces);
    }

    /// <summary>Parses one Face of a font file.</summary>
    /// <param name="font">The whole font file.</param>
    /// <param name="faceIndex">The Face's index in the file.</param>
    /// <returns>The Face, or <see langword="null"/> when the file cannot be parsed or has no Face at that index.</returns>
    internal static OpenTypeFace? FindFace(byte[] font, int faceIndex)
    {
        ArgumentNullException.ThrowIfNull(font);
        try
        {
            var faces = Read(font).Faces;
            return faceIndex >= 0 && faceIndex < faces.Count ? faces[faceIndex] : null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static OpenTypeFace ReadFace(ReadOnlyMemory<byte> data, int directoryOffset, int faceIndex)
    {
        EnsureRange(data.Length, directoryOffset, 12, "SFNT offset table");
        var header = data.Span.Slice(directoryOffset, 12);
        var scalerType = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
        if (scalerType is not TrueTypeScaler and not CffScaler and not AppleTrueScaler and not TypeOneScaler)
        {
            // A suitcase that MacFontSuitcase could read would have been given as its SFNT or TTC instead.
            throw new InvalidDataException(directoryOffset == 0 && MacFontSuitcase.IsSuitcase(data.Span)
                ? "The Mac font suitcase holds no sfnt (TrueType) resource that can be read."
                : "The SFNT scaler signature is unsupported.");
        }

        var tableCount = BinaryPrimitives.ReadUInt16BigEndian(header.Slice(4, 2));
        if (tableCount is 0 or > MaximumTableCount)
        {
            throw new InvalidDataException("The SFNT table count is outside the supported range.");
        }

        var tableDirectoryOffset = CheckedAdd(directoryOffset, 12, "SFNT table directory");
        var tableDirectoryLength = CheckedMultiply(tableCount, 16, "SFNT table directory");
        EnsureRange(data.Length, tableDirectoryOffset, tableDirectoryLength, "SFNT table directory");
        var tables = new Dictionary<uint, OpenTypeTable>(tableCount);
        for (var tableIndex = 0; tableIndex < tableCount; tableIndex++)
        {
            var recordOffset = CheckedAdd(tableDirectoryOffset, CheckedMultiply(tableIndex, 16, "SFNT table record"), "SFNT table record");
            var record = data.Span.Slice(recordOffset, 16);
            var tag = BinaryPrimitives.ReadUInt32BigEndian(record[..4]);
            var checksum = BinaryPrimitives.ReadUInt32BigEndian(record.Slice(4, 4));
            var tableOffset = CheckedUInt32ToInt(BinaryPrimitives.ReadUInt32BigEndian(record.Slice(8, 4)), "table offset");
            var tableLength = CheckedUInt32ToInt(BinaryPrimitives.ReadUInt32BigEndian(record.Slice(12, 4)), "table length");
            EnsureRange(data.Length, tableOffset, tableLength, $"table {OpenTypeTag.ToString(tag)}");
            var table = new OpenTypeTable(tag, checksum, tableOffset, tableLength, data.Slice(tableOffset, tableLength));
            if (!tables.TryAdd(tag, table))
            {
                throw new InvalidDataException($"The SFNT directory contains duplicate table tag {OpenTypeTag.ToString(tag)}.");
            }
        }

        return new OpenTypeFace(faceIndex, directoryOffset, scalerType, tables);
    }

    private static void EnsureRange(int sourceLength, int offset, int length, string field)
    {
        if (offset < 0 || length < 0 || offset > sourceLength - length)
        {
            throw new InvalidDataException($"The {field} range lies outside the font container.");
        }
    }

    private static int CheckedAdd(int left, int right, string field)
    {
        try
        {
            return checked(left + right);
        }
        catch (OverflowException exception)
        {
            throw new InvalidDataException($"The {field} range overflows the supported address space.", exception);
        }
    }

    private static int CheckedMultiply(int left, int right, string field)
    {
        try
        {
            return checked(left * right);
        }
        catch (OverflowException exception)
        {
            throw new InvalidDataException($"The {field} length overflows the supported address space.", exception);
        }
    }

    private static int CheckedUInt32ToInt(uint value, string field)
    {
        if (value > int.MaxValue)
        {
            throw new InvalidDataException($"The {field} exceeds the supported address space.");
        }

        return (int)value;
    }
}
