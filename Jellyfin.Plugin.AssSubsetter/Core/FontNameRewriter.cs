using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.AssSubsetter.Core;

/// <summary>
///     Rewrites the OpenType 'name' table in a font binary to replace the font family name
///     with a unique random prefix, enabling correct font matching in ASS subtitle embedding.
/// </summary>
public static class FontNameRewriter
{
    private const uint NameTag = 0x6E616D65; // 'name' in big-endian
    private const uint HeadTag = 0x68656164; // 'head' in big-endian
    private const uint OpenTypeCffVersion = 0x4F54544F; // 'OTTO'
    private const uint ChecksumMagic = 0xB1B0AFBA;

    private const ushort WindowsPlatformId = 3;
    private const ushort UnicodeBmpEncodingId = 1;
    private const ushort UsEnglishLanguageId = 0x0409;

    // Name IDs that contain font family/identity information and must be renamed.
    private static readonly ushort[] _targetNameIds = [1, 4, 6, 16];

    // Family, full and PostScript names that renderers (libass, GDI) read from US-English Windows records.
    private static readonly ushort[] _requiredWindowsNameIds = [1, 4, 6];

    // The same, when the typographic family is given a name of its own, which FreeType reads before the family.
    private static readonly ushort[] _requiredWindowsNameIdsWithTypographicFamily = [1, 4, 6, 16];

    /// <summary>
    ///     Generates a random 8-character uppercase alphanumeric prefix, matching the style used by mkvlib/mkvtool.
    /// </summary>
    /// <returns>An 8-character random string.</returns>
    public static string GenerateRandomPrefix()
    {
        const string Chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        return RandomNumberGenerator.GetString(Chars, 8);
    }

    /// <summary>
    ///     Renames the font family in the binary font data by replacing name table entries
    ///     (Name IDs 1, 4, 6, 16) with the specified new family name.
    /// </summary>
    /// <param name="fontData">The raw binary font data (TTF/OTF).</param>
    /// <param name="newFamilyName">The new family name to set (e.g., a random 8-char prefix).</param>
    /// <returns>The modified font binary with the renamed family, or null if the operation failed.</returns>
    public static byte[]? RenameFontFamily(byte[] fontData, string newFamilyName) => RenameFontFamily(fontData, newFamilyName, null);

    /// <summary>
    ///     Renames the font family, giving the typographic family (Name ID 16) a name of its own when one is given.
    ///     FreeType names a Face by its typographic family before its family; libass, and GDI, match only the family
    ///     and full names.
    /// </summary>
    /// <param name="fontData">The raw binary font data (TTF/OTF).</param>
    /// <param name="newFamilyName">The new family name to set.</param>
    /// <param name="typographicFamilyName">
    ///     The typographic family to write, with a US-English Windows record where there is none, or
    ///     <see langword="null"/> to give it the new family name as well.
    /// </param>
    /// <returns>The modified font binary with the renamed family, or null if the operation failed.</returns>
    internal static byte[]? RenameFontFamily(byte[] fontData, string newFamilyName, string? typographicFamilyName)
    {
        if (fontData == null || fontData.Length < 12)
        {
            return null;
        }

        // Parse the offset table (font directory)
        // sfVersion (4 bytes) | numTables (2) | searchRange (2) | entrySelector (2) | rangeShift (2)
        var sfVersion = BinaryPrimitives.ReadInt32BigEndian(fontData.AsSpan(0, 4));

        // Accept TrueType (0x00010000 or 'true') and OpenType ('OTTO')
        var isTrueType = sfVersion == 0x00010000 || sfVersion == 0x74727565; // 'true'
        var isOpenType = sfVersion == 0x4F54544F; // 'OTTO'
        if (!isTrueType && !isOpenType)
        {
            return null;
        }

        var numTables = BinaryPrimitives.ReadUInt16BigEndian(fontData.AsSpan(4, 2));

        // Find the 'name' table in the table directory
        var nameTableOffset = -1;
        var nameTableLength = -1;
        var nameTableDirEntryOffset = -1;

        for (var i = 0; i < numTables; i++)
        {
            var dirOffset = 12 + (i * 16);
            if (dirOffset + 16 > fontData.Length)
            {
                return null;
            }

            var tag = BinaryPrimitives.ReadUInt32BigEndian(fontData.AsSpan(dirOffset, 4));
            if (tag == NameTag)
            {
                nameTableDirEntryOffset = dirOffset;
                nameTableOffset = (int)BinaryPrimitives.ReadUInt32BigEndian(fontData.AsSpan(dirOffset + 8, 4));
                nameTableLength = (int)BinaryPrimitives.ReadUInt32BigEndian(fontData.AsSpan(dirOffset + 12, 4));
                break;
            }
        }

        if (nameTableOffset < 0 || nameTableOffset + nameTableLength > fontData.Length)
        {
            return null;
        }

        var newNameTable = BuildRenamedNameTable(fontData.AsSpan(nameTableOffset, nameTableLength), newFamilyName, typographicFamilyName);
        if (newNameTable is null)
        {
            return null;
        }

        // Now rebuild the entire font with the new name table
        return RebuildFontWithNewNameTable(fontData, nameTableDirEntryOffset, nameTableOffset, nameTableLength, newNameTable, numTables);
    }

    /// <summary>Builds the name table <see cref="RenameFontFamily(byte[], string, string?)"/> writes in place of a font's own.</summary>
    /// <param name="nameSpan">The font's name table.</param>
    /// <param name="newFamilyName">The new family name to set.</param>
    /// <param name="typographicFamilyName">The typographic family to write, or <see langword="null"/> to give it the new family name as well.</param>
    /// <returns>The renamed name table, or <see langword="null"/> when the font's own is truncated.</returns>
    internal static byte[]? BuildRenamedNameTable(ReadOnlySpan<byte> nameSpan, string newFamilyName, string? typographicFamilyName)
    {
        // Parse the 'name' table
        // format (2) | count (2) | stringOffset (2) | nameRecords[count] (12 each)
        if (nameSpan.Length < 6)
        {
            return null;
        }

        var nameCount = BinaryPrimitives.ReadUInt16BigEndian(nameSpan.Slice(2, 2));
        var storageOffset = BinaryPrimitives.ReadUInt16BigEndian(nameSpan.Slice(4, 2));

        ArgumentNullException.ThrowIfNull(newFamilyName);

        // Build new name records and string storage
        var newRecords = new List<NameRecord>();
        var newStringData = new List<byte>();

        for (var i = 0; i < nameCount; i++)
        {
            var recordOffset = 6 + (i * 12);
            if (recordOffset + 12 > nameSpan.Length)
            {
                break;
            }

            var platformId = BinaryPrimitives.ReadUInt16BigEndian(nameSpan.Slice(recordOffset, 2));
            var encodingId = BinaryPrimitives.ReadUInt16BigEndian(nameSpan.Slice(recordOffset + 2, 2));
            var languageId = BinaryPrimitives.ReadUInt16BigEndian(nameSpan.Slice(recordOffset + 4, 2));
            var nameId = BinaryPrimitives.ReadUInt16BigEndian(nameSpan.Slice(recordOffset + 6, 2));
            var length = BinaryPrimitives.ReadUInt16BigEndian(nameSpan.Slice(recordOffset + 8, 2));
            var offset = BinaryPrimitives.ReadUInt16BigEndian(nameSpan.Slice(recordOffset + 10, 2));

            byte[] stringBytes;
            var isTargetNameId = Array.IndexOf(_targetNameIds, nameId) >= 0;

            if (isTargetNameId)
            {
                // Replace with new family name, PostScript name: ASCII, no spaces
                stringBytes = GetEncodedString(nameId == 16 ? typographicFamilyName ?? newFamilyName : newFamilyName, platformId, nameId == 6);
            }
            else
            {
                // Keep original string data
                var srcStart = storageOffset + offset;
                stringBytes = srcStart + length <= nameSpan.Length ? [.. nameSpan.Slice(srcStart, length)] : [];
            }

            var newOffset = (ushort)newStringData.Count;
            newRecords.Add(new NameRecord
            {
                _platformId = platformId,
                _encodingId = encodingId,
                _languageId = languageId,
                _nameId = nameId,
                _length = (ushort)stringBytes.Length,
                _offset = newOffset
            });
            newStringData.AddRange(stringBytes);
        }

        AddMissingWindowsNames(newRecords, newStringData, newFamilyName, typographicFamilyName);

        // Build the new name table
        var newNameTableSize = 6 + (newRecords.Count * 12) + newStringData.Count;
        var newNameTable = new byte[newNameTableSize];
        var newNameSpan = newNameTable.AsSpan();

        // Header
        BinaryPrimitives.WriteUInt16BigEndian(newNameSpan[..2], 0); // format
        BinaryPrimitives.WriteUInt16BigEndian(newNameSpan.Slice(2, 2), (ushort)newRecords.Count);
        var newStorageOffset = (ushort)(6 + (newRecords.Count * 12));
        BinaryPrimitives.WriteUInt16BigEndian(newNameSpan.Slice(4, 2), newStorageOffset);

        // Records
        for (var i = 0; i < newRecords.Count; i++)
        {
            var recOff = 6 + (i * 12);
            var rec = newRecords[i];
            BinaryPrimitives.WriteUInt16BigEndian(newNameSpan.Slice(recOff, 2), rec._platformId);
            BinaryPrimitives.WriteUInt16BigEndian(newNameSpan.Slice(recOff + 2, 2), rec._encodingId);
            BinaryPrimitives.WriteUInt16BigEndian(newNameSpan.Slice(recOff + 4, 2), rec._languageId);
            BinaryPrimitives.WriteUInt16BigEndian(newNameSpan.Slice(recOff + 6, 2), rec._nameId);
            BinaryPrimitives.WriteUInt16BigEndian(newNameSpan.Slice(recOff + 8, 2), rec._length);
            BinaryPrimitives.WriteUInt16BigEndian(newNameSpan.Slice(recOff + 10, 2), rec._offset);
        }

        // String storage
        newStringData.CopyTo(0, newNameTable, newStorageOffset, newStringData.Count);

        return newNameTable;
    }

    /// <summary>
    ///     HarfBuzz keeps only US-English Windows name records when subsetting, so a font whose family names
    ///     were Mac-only or in other languages comes back without them, and renaming has nothing to replace.
    ///     Add the renamed family, full and PostScript names, and a given typographic family, as US-English Windows
    ///     records where missing, then restore the record order the OpenType specification requires.
    /// </summary>
    private static void AddMissingWindowsNames(List<NameRecord> records, List<byte> stringData, string newFamilyName, string? typographicFamilyName)
    {
        // Follow the encoding the font already uses on the Windows platform, e.g. 0 for symbol fonts.
        var encodingId = UnicodeBmpEncodingId;
        foreach (var record in records)
        {
            if (record._platformId == WindowsPlatformId)
            {
                encodingId = record._encodingId;
                break;
            }
        }

        var nameIds = typographicFamilyName is null ? _requiredWindowsNameIds : _requiredWindowsNameIdsWithTypographicFamily;
        foreach (var nameId in nameIds)
        {
            if (records.Exists(record => record._platformId == WindowsPlatformId && record._languageId == UsEnglishLanguageId && record._nameId == nameId))
            {
                continue;
            }

            var bytes = GetEncodedString(nameId == 16 ? typographicFamilyName! : newFamilyName, WindowsPlatformId, nameId == 6);
            records.Add(new NameRecord
            {
                _platformId = WindowsPlatformId,
                _encodingId = encodingId,
                _languageId = UsEnglishLanguageId,
                _nameId = nameId,
                _length = (ushort)bytes.Length,
                _offset = (ushort)stringData.Count
            });
            stringData.AddRange(bytes);
        }

        // OrderBy is stable, so an already ordered table keeps its exact record order.
        var sorted = records
            .OrderBy(record => record._platformId)
            .ThenBy(record => record._encodingId)
            .ThenBy(record => record._languageId)
            .ThenBy(record => record._nameId)
            .ToList();
        records.Clear();
        records.AddRange(sorted);
    }

    private static byte[] GetEncodedString(string text, ushort platformId, bool isPostScript)
    {
        // PostScript names must be ASCII, no spaces, max 63 chars
        var value = isPostScript ? text.Replace(" ", string.Empty, StringComparison.Ordinal) : text;
        if (platformId == 1)
        {
            // Every Macintosh encoding extends ASCII, and generated family names are ASCII.
            return isPostScript ? Encoding.ASCII.GetBytes(value) : Encoding.UTF8.GetBytes(value);
        }

        // Unicode (0) and Windows (3) strings are UTF-16BE for every encoding, symbol fonts (3, 0) included.
        return Encoding.BigEndianUnicode.GetBytes(value);
    }

    private static byte[]? RebuildFontWithNewNameTable(
        byte[] originalFont,
        int nameTableDirEntryOffset,
        int oldNameTableOffset,
        int oldNameTableLength,
        byte[] newNameTable,
        ushort numTables)
    {
        // Pad old and new name tables to 4-byte boundaries
        var oldPaddedLen = (oldNameTableLength + 3) & ~3;
        var newPaddedLen = (newNameTable.Length + 3) & ~3;
        var sizeDelta = newPaddedLen - oldPaddedLen;

        // Build the new font
        var newFont = new byte[originalFont.Length + sizeDelta];

        // Copy everything before the name table
        Array.Copy(originalFont, 0, newFont, 0, oldNameTableOffset);

        // Copy new name table (with padding)
        Array.Copy(newNameTable, 0, newFont, oldNameTableOffset, newNameTable.Length);
        // Zero-fill padding
        for (var i = newNameTable.Length; i < newPaddedLen; i++)
        {
            newFont[oldNameTableOffset + i] = 0;
        }

        // Copy everything after the old name table
        var afterOldNameTable = oldNameTableOffset + oldPaddedLen;
        if (afterOldNameTable < originalFont.Length)
        {
            Array.Copy(originalFont, afterOldNameTable, newFont, oldNameTableOffset + newPaddedLen, originalFont.Length - afterOldNameTable);
        }

        // Update the table directory entry for 'name': offset stays the same, update length
        BinaryPrimitives.WriteUInt32BigEndian(newFont.AsSpan(nameTableDirEntryOffset + 12, 4), (uint)newNameTable.Length);

        // Update offsets for all tables that come after the name table
        for (var i = 0; i < numTables; i++)
        {
            var dirOffset = 12 + (i * 16);
            var tableOffset = BinaryPrimitives.ReadUInt32BigEndian(newFont.AsSpan(dirOffset + 8, 4));
            if (tableOffset > (uint)oldNameTableOffset)
            {
                var adjusted = (uint)((int)tableOffset + sizeDelta);
                BinaryPrimitives.WriteUInt32BigEndian(newFont.AsSpan(dirOffset + 8, 4), adjusted);
            }
        }

        UpdateChecksums(newFont, numTables);
        return newFont;
    }

    /// <summary>
    ///     Recomputes every table checksum and head.checksumAdjustment, which the OpenType specification requires after
    ///     any table changes and which Windows' font loader checks for some fonts.
    /// </summary>
    /// <param name="font">A single-face SFNT font, changed in place.</param>
    /// <param name="numTables">The number of tables in its directory.</param>
    internal static void UpdateChecksums(byte[] font, ushort numTables)
    {
        var headOffset = -1;
        for (var i = 0; i < numTables; i++)
        {
            var dirOffset = 12 + (i * 16);
            if (BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(dirOffset, 4)) == HeadTag)
            {
                var offset = BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(dirOffset + 8, 4));
                if (offset + 12L <= font.Length)
                {
                    headOffset = (int)offset;

                    // The head checksum and the font checksum are both defined with the adjustment set to zero.
                    BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(headOffset + 8, 4), 0);
                }
            }
        }

        for (var i = 0; i < numTables; i++)
        {
            var dirOffset = 12 + (i * 16);
            var tableOffset = BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(dirOffset + 8, 4));
            var tableLength = BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(dirOffset + 12, 4));
            if ((ulong)tableOffset + tableLength <= (ulong)font.Length)
            {
                var checksum = CalcTableChecksum(font, (int)tableOffset, (int)((tableLength + 3) & ~3));
                BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(dirOffset + 4, 4), checksum);
            }
        }

        if (headOffset >= 0)
        {
            var adjustment = unchecked(ChecksumMagic - CalcTableChecksum(font, 0, font.Length));
            BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(headOffset + 8, 4), adjustment);
        }
    }

    /// <summary>Chooses the attachment file extension and MIME type from the outline format of an SFNT font.</summary>
    /// <param name="fontData">A single-face SFNT font, such as a subset.</param>
    /// <returns>.otf and font/otf for CFF outlines; otherwise .ttf and font/ttf.</returns>
    public static (string Extension, string MimeType) GetFileType(ReadOnlySpan<byte> fontData)
        => fontData.Length >= 4 && BinaryPrimitives.ReadUInt32BigEndian(fontData) == OpenTypeCffVersion
            ? (".otf", "font/otf")
            : (".ttf", "font/ttf");

    private static uint CalcTableChecksum(byte[] data, int offset, int length)
    {
        uint sum = 0;
        var end = Math.Min(offset + length, data.Length);
        for (var i = offset; i + 3 < end; i += 4)
        {
            sum += BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(i, 4));
        }

        // Handle remaining bytes (if length not multiple of 4)
        var remaining = end - (((end - offset) / 4 * 4) + offset);
        if (remaining > 0)
        {
            var lastStart = end - remaining;
            uint val = 0;
            for (var i = 0; i < remaining; i++)
            {
                val |= (uint)data[lastStart + i] << (24 - (i * 8));
            }

            sum += val;
        }

        return sum;
    }

    private struct NameRecord
    {
        public ushort _platformId;
        public ushort _encodingId;
        public ushort _languageId;
        public ushort _nameId;
        public ushort _length;
        public ushort _offset;
    }
}
