using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using SkiaSharp;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>
/// Extracts deterministic OpenType name, style, coverage, vertical, color, and variation evidence.
/// </summary>
public static class FontFaceInspector
{
    private static readonly uint _nameTag = OpenTypeTag.FromString("name");
    private static readonly uint _cmapTag = OpenTypeTag.FromString("cmap");
    private static readonly uint _headTag = OpenTypeTag.FromString("head");
    private static readonly uint _os2Tag = OpenTypeTag.FromString("OS/2");
    private static readonly uint _postTag = OpenTypeTag.FromString("post");
    private static readonly uint _fvarTag = OpenTypeTag.FromString("fvar");

    /// <summary>The technology of a Face whose outlines are CFF2, which HarfBuzz 8.3 cannot pin to an instance.</summary>
    public const string Cff2Technology = "OpenType CFF2";

    /// <summary>The <see cref="InspectionVersion"/> on every platform but macOS, which adds one to it.</summary>
    internal const int BaseInspectionVersion = 9;

    /// <summary>
    /// Gets the version of the evidence this inspector extracts. Inventory records written by an earlier version are
    /// inspected again on the next scan instead of being reused.
    /// </summary>
    /// <remarks>
    /// Version 1 decoded legacy CJK and Macintosh name encodings as UTF-16 or Latin-1, and refused fonts that map
    /// characters only through a Windows symbol cmap. Version 2 recorded neither the variation axes nor the named
    /// instances that lookup now resolves instance names and weights to. Version 3 refused a cmap format 4 subtable
    /// whose length runs past the end of the cmap table, which FreeType and HarfBuzz cut to fit. On macOS, version 4
    /// also refused every collection Face past the first, which Skia could not open there by its index; macOS is one
    /// version ahead, so those files were inspected again there while Windows and Linux kept what they inspected.
    /// Version 4, 5 on macOS, refused a Face whose Unicode cmap maps a character to two glyphs or maps a surrogate,
    /// where it now leaves those characters out of the coverage. Version 5, 6 on macOS, refused a Face that maps
    /// characters only through a Windows legacy CJK cmap, which it now reads by the cmap's code page. Version 6, 7 on
    /// macOS, refused a cmap format 4 subtable that looks glyph IDs up past its declared length, within the cmap table,
    /// where FreeType reads them. Version 7, 8 on macOS, refused a Mac font suitcase, which the inventory now reads
    /// through its sfnt resources, whatever the file's extension. Version 8, 9 on macOS, recorded a weight class below 10
    /// as it is written and every Face without an OS/2 table as upright and regular, which are now read as libass reads
    /// them; preferred a platform 0 cmap to the Windows symbol cmap that libass draws from; and refused a Face for one
    /// name record whose value lies outside the table.
    /// </remarks>
    public static int InspectionVersion { get; } = OperatingSystem.IsMacOS() ? BaseInspectionVersion + 1 : BaseInspectionVersion;

    /// <summary>Extracts deterministic evidence from a validated Face without opening the source file again.</summary>
    /// <param name="face">The bounds-checked Face table directory.</param>
    /// <returns>A classifiable result, or a refusal result with the failed proof.</returns>
    public static InspectedFontFace Inspect(OpenTypeFace face) => Inspect(face, inventoryOnly: false);

    /// <summary>
    /// Extracts only what the inventory stores, and verifies that Skia can open the Face. The classification, coverage,
    /// names and style are those of the full inspection, but <see cref="InspectedFontFace.UnicodeMappings"/> and
    /// <see cref="InspectedFontFace.VariationMappings"/> are left empty, which spares building them for every Face of a
    /// library on each scan.
    /// </summary>
    /// <param name="data">The whole font file, shared by every Face of a collection.</param>
    /// <param name="face">The bounds-checked Face table directory parsed from the same bytes.</param>
    /// <returns>A classifiable result only when both direct parsing and Skia validation succeed.</returns>
    internal static InspectedFontFace InspectForInventory(SKData data, OpenTypeFace face)
    {
        ArgumentNullException.ThrowIfNull(data);
        var inspected = Inspect(face, inventoryOnly: true);
        if (!inspected.IsClassifiable)
        {
            return inspected;
        }

        using var typeface = SkiaFaceLoader.Open(data, face);
        return typeface is null
            ? InspectedFontFace.Unclassifiable(inspected.FaceIndex, "Skia could not open the parsed physical Face.")
            : inspected;
    }

    private static InspectedFontFace Inspect(OpenTypeFace face, bool inventoryOnly)
    {
        ArgumentNullException.ThrowIfNull(face);
        try
        {
            var nameRecords = ReadNames(GetRequiredTable(face, _nameTag));
            var familyName = SelectName(nameRecords, 16) ?? SelectName(nameRecords, 1) ?? SelectName(nameRecords, 4) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(familyName))
            {
                return InspectedFontFace.Unclassifiable(face.FaceIndex, "No usable family identity exists in the name table.");
            }

            var styleName = SelectName(nameRecords, 17) ?? SelectName(nameRecords, 2) ?? "Regular";
            (var coverage, var selectors, var mappings, var ordinary, var complete, var validCmaps, var coverageError) = ReadCoverage(GetRequiredTable(face, _cmapTag), inventoryOnly);
            if (coverage.Count == 0)
            {
                return InspectedFontFace.Unclassifiable(face.FaceIndex, coverageError ?? "No valid encoded Unicode coverage could be proven from cmap.");
            }

            (var weight, var width, var italic) = ReadStyle(face);
            var unitsPerEm = ReadUnitsPerEm(face);
            var axes = ReadVariationAxes(face);
            var instances = axes.Count == 0
                ? []
                : FontNamedInstanceReader.Read(face.Tables[_fvarTag].Data.Span, axes, nameRecords, weight, width, italic);
            var headRevision = ReadHeadVersion(face);
            var version = SelectName(nameRecords, 5) ?? headRevision;
            string[] aliases =
            [
                .. nameRecords
                    .Where(record => record.NameId is 1 or 4 or 6 or 16)
                    .Select(record => record.Value)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            ];

            return new InspectedFontFace
            {
                FaceIndex = face.FaceIndex,
                IsClassifiable = true,
                FamilyName = familyName,
                StyleName = styleName,
                Names = aliases,
                NameRecords = nameRecords,
                Weight = weight,
                Width = width,
                Slant = italic ? 1 : 0,
                IsItalic = italic,
                IsFixedPitch = ReadFixedPitch(face),
                Technology = GetTechnology(face),
                UnitsPerEm = unitsPerEm,
                Version = version,
                HeadRevision = headRevision,
                VendorId = ReadVendorId(face),
                ValidCmapCount = validCmaps,

                // Characters with neither a valid Unicode nor a symbol subtable can only come from a legacy one.
                MapsThroughLegacyCmap = validCmaps == 0,
                UnicodeCoverage = coverage,
                UnicodeMappings = ordinary.Dictionary ?? new Dictionary<uint, ushort>(),
                IsMappingComplete = complete,
                VariationSelectors = selectors,
                VariationMappings = mappings ?? [],
                VariationAxes = axes,
                NamedInstances = instances
            };
        }
        catch (InvalidDataException exception)
        {
            return InspectedFontFace.Unclassifiable(face.FaceIndex, exception.Message);
        }
    }

    private static OpenTypeTable GetRequiredTable(OpenTypeFace face, uint tag)
    {
        if (!face.Tables.TryGetValue(tag, out var table))
        {
            throw new InvalidDataException($"Required table {OpenTypeTag.ToString(tag)} is missing.");
        }

        return table;
    }

    private static List<OpenTypeNameRecord> ReadNames(OpenTypeTable table)
    {
        var data = table.Data.Span;
        EnsureRange(data.Length, 0, 6, "name header");
        var format = BinaryPrimitives.ReadUInt16BigEndian(data[..2]);
        if (format is not 0 and not 1)
        {
            throw new InvalidDataException("The name-table format is unsupported.");
        }

        var count = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
        var stringOffset = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(4, 2));
        EnsureRange(data.Length, 6, checked(count * 12), "name records");
        if (stringOffset > data.Length)
        {
            throw new InvalidDataException("The name string storage offset lies outside the table.");
        }

        var records = new List<OpenTypeNameRecord>(count);
        for (var index = 0; index < count; index++)
        {
            var offset = 6 + (index * 12);
            var platformId = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));
            var encodingId = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 2, 2));
            var languageId = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 4, 2));
            var nameId = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 6, 2));
            var length = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 8, 2));
            var relativeOffset = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 10, 2));
            var valueOffset = checked(stringOffset + relativeOffset);
            if (valueOffset > data.Length - length)
            {
                // FreeType leaves out only the record whose value is not in the table.
                continue;
            }

            var value = FontNameDecoder.Decode(platformId, encodingId, languageId, data.Slice(valueOffset, length))?.TrimEnd('\0');
            if (!string.IsNullOrWhiteSpace(value) && value.All(character => !char.IsControl(character)))
            {
                records.Add(new OpenTypeNameRecord(platformId, encodingId, languageId, nameId, value.Trim()));
            }
        }

        return records;
    }

    private static string? SelectName(IReadOnlyList<OpenTypeNameRecord> records, ushort nameId)
    {
        return OpenTypeNameSelector.SelectPreferred(records.Where(record => record.NameId == nameId));
    }

    private static (List<UnicodeRange> Coverage, uint[] Selectors, List<UnicodeVariationMapping>? Mappings, GlyphMap Ordinary, bool Complete, int ValidCount, string? Failure) ReadCoverage(OpenTypeTable table, bool inventoryOnly)
    {
        var data = table.Data.Span;
        EnsureRange(data.Length, 0, 4, "cmap header");
        var count = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
        EnsureRange(data.Length, 4, checked(count * 8), "cmap encoding records");
        var ranges = new List<UnicodeRange>();
        var selectors = new SortedSet<uint>();
        var mappings = inventoryOnly ? null : new List<UnicodeVariationMapping>();
        var variationMappingCount = 0;
        var ordinary = new GlyphMap(inventoryOnly);
        GlyphMap? reusableSubtableMappings = null;
        var excluded = new ScalarSet();
        var subtableExcluded = new ScalarSet();
        var complete = true;
        var validCount = 0;
        var sawUnicodeRecord = false;
        string? failure = null;

        // Several records usually share one subtable, which maps the same characters each time.
        var readOffsets = new HashSet<int>();
        var symbolOffset = SymbolSubtable(data);
        if (symbolOffset is { } symbolSubtable && ReadSymbolCoverage(data[symbolSubtable..], ranges, ordinary))
        {
            // libass draws through this cmap alone, whatever other platforms map.
            validCount = 1;
            count = 0;
        }

        for (var index = 0; index < count; index++)
        {
            var recordOffset = 4 + (index * 8);
            var platform = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(recordOffset, 2));
            var encoding = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(recordOffset + 2, 2));
            var rawOffset = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(recordOffset + 4, 4));
            var unicodeRecord = platform == 0 || (platform == 3 && encoding is 1 or 10);
            sawUnicodeRecord |= unicodeRecord;
            if (rawOffset > int.MaxValue || rawOffset > data.Length - 2)
            {
                if (platform == 0 && encoding == 5)
                {
                    throw new InvalidDataException("The Unicode variation subtable offset is outside cmap.");
                }

                complete = false;
                if (unicodeRecord)
                {
                    failure ??= "A Unicode cmap record points outside the table.";
                }

                continue;
            }

            if (!unicodeRecord)
            {
                // A valid legacy mapping is separate from the Unicode evidence.
                continue;
            }

            var subtableOffset = (int)rawOffset;
            if (readOffsets.Contains(subtableOffset))
            {
                validCount++;
                continue;
            }

            var format = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(subtableOffset, 2));
            var subtableRanges = new List<UnicodeRange>();
            var subtableMappings = inventoryOnly ? (reusableSubtableMappings ??= new GlyphMap(compact: true)) : new GlyphMap(compact: false);
            subtableMappings.Clear();
            subtableExcluded.Clear();
            try
            {
                switch (format)
                {
                    case 4:
                        ReadFormat4(data[subtableOffset..], subtableRanges, subtableMappings, subtableExcluded);
                        validCount++;
                        break;
                    case 12:
                        ReadFormat12(data[subtableOffset..], subtableRanges, subtableMappings, subtableExcluded);
                        validCount++;
                        break;
                    case 14:
                        if (platform != 0 || encoding != 5)
                        {
                            throw new InvalidDataException("The variation subtable has an invalid encoding record.");
                        }

                        ReadFormat14(data[subtableOffset..], selectors, mappings, ref variationMappingCount);
                        validCount++;
                        break;
                    default:
                        complete = false;
                        failure ??= $"Unicode cmap format {format} is unsupported.";
                        break;
                }
            }
            catch (InvalidDataException exception) when (format != 14)
            {
                // A malformed cmap subtable is excluded while independent valid subtables remain usable evidence.
                complete = false;
                failure ??= exception.Message;
                continue;
            }

            if (format is 4 or 12)
            {
                readOffsets.Add(subtableOffset);
            }

            ranges.AddRange(subtableRanges);
            excluded.UnionWith(subtableExcluded);
            foreach (var pair in subtableMappings.Pairs)
            {
                AddMapping(ordinary, excluded, pair.Key, pair.Value);
            }
        }

        if (!sawUnicodeRecord && symbolOffset is null && LegacyCmap.Read(data) is { } legacy)
        {
            // Renderers draw a font with neither a Unicode nor a symbol cmap through its first Windows legacy cmap, by
            // each character's code in that cmap's code page. That is still no Unicode cmap, so it is not counted valid.
            complete &= legacy.Complete;
            foreach (var (scalar, glyph) in legacy.Mappings)
            {
                AddMapping(ordinary, excluded, scalar, glyph);
                ranges.Add(new UnicodeRange(scalar, scalar));
            }
        }

        // A character the Unicode subtables map to two glyphs, within one subtable or across them, is drawn with
        // whichever glyph a reader's search reaches first, so it is no evidence for either; a surrogate is no character
        // at all. Both are left out rather than costing the Face its other characters, and the mappings no longer
        // describe the whole cmap.
        var coverage = MergeRanges(ranges);
        if (!excluded.IsEmpty)
        {
            complete = false;
            coverage = WithoutRanges(coverage, excluded.Ranges());

            // Only the full inspection returns its mappings; the inventory's compact map has done its checking.
            if (ordinary.Dictionary is { } returned)
            {
                foreach (var range in excluded.Ranges())
                {
                    for (var scalar = range.Start; scalar <= range.End; scalar++)
                    {
                        returned.Remove(scalar);
                    }
                }
            }
        }

        if (coverage.Count == 0)
        {
            failure ??= sawUnicodeRecord
                ? "Unicode cmap has no valid nonzero glyph mappings."
                : "Only legacy cmap encoding records are present; no Unicode mapping can be proven.";
        }

        return (coverage, [.. selectors], mappings, ordinary, complete, validCount, failure);
    }

    /// <summary>
    ///     Finds the Windows symbol (3,0) subtable that libass draws a font through. libass prefers any Windows cmap to those
    ///     of other platforms, and a Windows Unicode cmap to the symbol one.
    /// </summary>
    /// <param name="cmap">The cmap table.</param>
    /// <returns>The subtable's offset, or <see langword="null"/> when libass draws through another cmap.</returns>
    internal static int? SymbolSubtable(ReadOnlySpan<byte> cmap)
    {
        if (cmap.Length < 4)
        {
            return null;
        }

        var count = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(2, 2));
        int? symbol = null;
        for (var index = 0; index < count && 4 + ((index + 1) * 8) <= cmap.Length; index++)
        {
            var record = cmap.Slice(4 + (index * 8), 8);
            if (BinaryPrimitives.ReadUInt16BigEndian(record) != 3)
            {
                continue;
            }

            var encoding = BinaryPrimitives.ReadUInt16BigEndian(record[2..]);
            var offset = BinaryPrimitives.ReadUInt32BigEndian(record[4..]);
            if (encoding is 1 or 10)
            {
                return null;
            }

            if (encoding == 0 && offset <= (uint)cmap.Length - 2)
            {
                symbol ??= (int)offset;
            }
        }

        return symbol;
    }

    /// <summary>
    /// Reads a Windows symbol (3,0) subtable as the characters libass can draw from it. libass looks a character up at the cmap's first-character page plus its low byte,
    /// as GDI does: a font mapping U+F020-F0FF draws 0x20-0xFF and U+F020-F0FF alike.
    /// </summary>
    /// <returns>Whether the subtable was valid.</returns>
    private static bool ReadSymbolCoverage(ReadOnlySpan<byte> data, List<UnicodeRange> ranges, GlyphMap ordinary)
    {
        if (ReadSymbolMappings(data) is not { } raw)
        {
            return false;
        }

        var offset = LibassSymbolOffset(raw.Keys.Min());
        var mappings = new SortedDictionary<uint, ushort>();
        foreach (var (code, glyph) in raw)
        {
            // Characters past the low byte are looked up unchanged.
            mappings.TryAdd(code, glyph);
            if (code >= offset + 0x20 && code - offset <= 0xFF)
            {
                mappings.TryAdd(code - offset, glyph);
                mappings.TryAdd(0xF000 | (code - offset), glyph);
            }
        }

        foreach (var (code, glyph) in mappings)
        {
            if (code is < 0xd800 or > 0xdfff)
            {
                ordinary.TryAdd(code, glyph);
                ranges.Add(new UnicodeRange(code, code));
            }
        }

        return true;
    }

    /// <summary>
    ///     Reads the offset libass adds to a character's low byte to look it up in a font it draws through a Windows
    ///     symbol (3,0) subtable.
    /// </summary>
    /// <param name="cmap">The cmap table.</param>
    /// <returns>The offset, or <see langword="null"/> when there is no readable format 4 symbol subtable.</returns>
    internal static uint? ReadSymbolOffset(ReadOnlySpan<byte> cmap)
        => SymbolSubtable(cmap) is { } offset && ReadSymbolMappings(cmap[offset..]) is { } mappings ? LibassSymbolOffset(mappings.Keys.Min()) : null;

    // libass addresses the whole subtable from its first character, which a contradictory one leaves unproven.
    private static Dictionary<uint, ushort>? ReadSymbolMappings(ReadOnlySpan<byte> data)
    {
        if (data.Length < 2 || BinaryPrimitives.ReadUInt16BigEndian(data[..2]) != 4)
        {
            return null;
        }

        var mappings = new GlyphMap(compact: false);
        var excluded = new ScalarSet();
        try
        {
            ReadFormat4(data, [], mappings, excluded);
        }
        catch (InvalidDataException)
        {
            return null;
        }

        return mappings.Count == 0 || !excluded.IsEmpty ? null : mappings.Dictionary;
    }

    /// <summary>
    ///     The offset libass adds to a character's low byte in a symbol font, as GDI does: from the page of the cmap's
    ///     first character, so a font mapping U+F020 onwards is addressed from U+F000, and one starting elsewhere from
    ///     its first character less 0x20.
    /// </summary>
    private static uint LibassSymbolOffset(uint firstCharacter) => (firstCharacter & 0xFF00) switch
    {
        0xF000 => 0xF000U,
        0x0000 or 0xE000 => 0U,
        _ => firstCharacter - 0x20
    };

    private static void ReadFormat12(ReadOnlySpan<byte> data, List<UnicodeRange> ranges, GlyphMap mappings, ScalarSet excluded)
    {
        EnsureRange(data.Length, 0, 16, "cmap format 12 header");
        var rawLength = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4, 4));
        var length = OpenTypeFontReader.CheckedUInt32ToInt(rawLength, "cmap format 12 length");
        EnsureRange(data.Length, 0, length, "cmap format 12");
        var groupCount = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(12, 4));
        if (groupCount > 0x20000)
        {
            throw new InvalidDataException("The cmap format 12 group count is unreasonable.");
        }

        var groupBytes = checked((int)groupCount * 12);
        EnsureRange(length, 16, groupBytes, "cmap format 12 groups");
        long previousEnd = -1;
        for (var index = 0; index < groupCount; index++)
        {
            var offset = 16 + (index * 12);
            var start = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
            var end = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset + 4, 4));
            var startGlyph = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset + 8, 4));
            // FreeType refuses a subtable whose groups are not in ascending order without overlaps.
            if (start > end || start <= previousEnd || end > 0x10ffff || (ulong)startGlyph + end - start > ushort.MaxValue)
            {
                throw new InvalidDataException("A cmap format 12 group has an invalid scalar range.");
            }

            previousEnd = end;

            if (startGlyph == 0)
            {
                if (start == end)
                {
                    continue;
                }

                start++;
                startGlyph++;
            }

            ranges.Add(new UnicodeRange(start, end));
            for (var scalar = start; scalar <= end; scalar++)
            {
                AddMapping(mappings, excluded, scalar, checked((ushort)(startGlyph + scalar - start)));
            }
        }
    }

    private static void ReadFormat4(ReadOnlySpan<byte> data, List<UnicodeRange> ranges, GlyphMap mappings, ScalarSet excluded)
    {
        EnsureRange(data.Length, 0, 16, "cmap format 4 header");

        // FreeType and HarfBuzz cut a length that runs past the end of the table to fit, and map what remains.
        var length = Math.Min(BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2)), data.Length);
        var segmentCount = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(6, 2)) / 2;
        if (segmentCount is <= 0 or > 0x2000)
        {
            throw new InvalidDataException("The cmap format 4 segment count is invalid.");
        }

        var endCodes = 14;
        var startCodes = checked(endCodes + (segmentCount * 2) + 2);
        var deltas = checked(startCodes + (segmentCount * 2));
        var rangeOffsets = checked(deltas + (segmentCount * 2));
        EnsureRange(length, rangeOffsets, segmentCount * 2, "cmap format 4 arrays");
        var covered = ArrayPool<bool>.Shared.Rent(0x10000);
        try
        {
            Array.Clear(covered, 0, 0x10000);
            ReadFormat4Segments(data, segmentCount, endCodes, startCodes, deltas, rangeOffsets, covered, mappings, excluded);
            AddBooleanRanges(covered.AsSpan(0, 0x10000), ranges);
        }
        finally
        {
            ArrayPool<bool>.Shared.Return(covered);
        }
    }

    private static void ReadFormat4Segments(
        ReadOnlySpan<byte> data, int segmentCount, int endCodes, int startCodes, int deltas, int rangeOffsets, bool[] covered, GlyphMap mappings, ScalarSet excluded)
    {
        // FreeType looks glyph IDs up as far as the end of the cmap table, past a length some DynaLab fonts declare four
        // bytes short; HarfBuzz 8.3 only as far as the declared length, so such a Face is subset from a copy whose
        // subtables declare the length they use (see Format4Length). A length declares at most 64 KiB, and no copy makes
        // HarfBuzz find a glyph ID beyond that.
        var glyphIdLimit = Math.Min(data.Length, ushort.MaxValue);
        for (var segment = 0; segment < segmentCount; segment++)
        {
            var end = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(endCodes + (segment * 2), 2));
            var start = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(startCodes + (segment * 2), 2));
            var delta = BinaryPrimitives.ReadInt16BigEndian(data.Slice(deltas + (segment * 2), 2));
            var rangeOffset = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(rangeOffsets + (segment * 2), 2));
            if (start > end)
            {
                throw new InvalidDataException("A cmap format 4 segment starts after it ends.");
            }

            for (int codePoint = start; codePoint <= end && codePoint != 0xffff; codePoint++)
            {
                int glyph;
                if (rangeOffset == 0)
                {
                    glyph = (codePoint + delta) & 0xffff;
                }
                else
                {
                    var rangeWord = rangeOffsets + (segment * 2);
                    var glyphOffset = checked(rangeWord + rangeOffset + ((codePoint - start) * 2));
                    if (glyphOffset > glyphIdLimit - 2)
                    {
                        throw new InvalidDataException("The cmap format 4 glyph array reference lies outside the cmap table or past 64 KiB of its subtable.");
                    }

                    glyph = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(glyphOffset, 2));
                    if (glyph != 0)
                    {
                        glyph = (glyph + delta) & 0xffff;
                    }
                }

                covered[codePoint] = glyph != 0;
                if (glyph != 0)
                {
                    AddMapping(mappings, excluded, (uint)codePoint, checked((ushort)glyph));
                }
            }
        }
    }

    // A surrogate, or a scalar already mapped to another glyph, goes into excluded; the first glyph stays mapped so a
    // third mapping is compared with it too.
    private static void AddMapping(GlyphMap mappings, ScalarSet excluded, uint scalar, ushort glyph)
    {
        if (scalar is >= 0xd800 and <= 0xdfff || (mappings.TryGetValue(scalar, out var previous) && previous != glyph))
        {
            excluded.Add(scalar);
            return;
        }

        mappings.Set(scalar, glyph);
    }

    private static void ReadFormat14(ReadOnlySpan<byte> data, SortedSet<uint> selectors, List<UnicodeVariationMapping>? mappings, ref int mappingCount)
    {
        EnsureRange(data.Length, 0, 10, "cmap format 14 header");
        var length = OpenTypeFontReader.CheckedUInt32ToInt(BinaryPrimitives.ReadUInt32BigEndian(data.Slice(2, 4)), "cmap format 14 length");
        EnsureRange(data.Length, 0, length, "cmap format 14");
        var recordCount = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(6, 4));
        if (recordCount > 0x1000)
        {
            throw new InvalidDataException("The cmap format 14 selector count is unreasonable.");
        }

        EnsureRange(length, 10, checked((int)recordCount * 11), "cmap format 14 selector records");
        for (var index = 0; index < recordCount; index++)
        {
            var offset = 10 + (index * 11);
            var selector = ReadUInt24(data, offset);
            if (selector is not (>= 0xfe00 and <= 0xfe0f) and not (>= 0xe0100 and <= 0xe01ef)
                || !selectors.Add(selector))
            {
                throw new InvalidDataException("A cmap format 14 selector is invalid or duplicated.");
            }

            var defaultOffset = OpenTypeFontReader.CheckedUInt32ToInt(BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset + 3, 4)), "default UVS offset");
            var explicitOffset = OpenTypeFontReader.CheckedUInt32ToInt(BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset + 7, 4)), "non-default UVS offset");
            var baseScalars = new HashSet<uint>();
            ReadVariationMappings(data[..length], defaultOffset, selector, true, baseScalars, mappings, ref mappingCount);
            ReadVariationMappings(data[..length], explicitOffset, selector, false, baseScalars, mappings, ref mappingCount);
        }
    }

    // The inventory needs only the selectors and the proof that the mappings are valid, so it counts them instead of keeping them.
    private static void ReadVariationMappings(
        ReadOnlySpan<byte> data, int offset, uint selector, bool isDefault, HashSet<uint> scalars, List<UnicodeVariationMapping>? mappings, ref int mappingCount)
    {
        if (offset == 0)
        {
            return;
        }

        EnsureRange(data.Length, offset, 4, "UVS mapping count");
        var count = OpenTypeFontReader.CheckedUInt32ToInt(BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4)), "UVS mapping count");
        var recordSize = isDefault ? 4 : 5;
        if (count > 0x110000 / recordSize || count > (data.Length - offset - 4) / recordSize)
        {
            throw new InvalidDataException("A cmap format 14 mapping array is outside its subtable.");
        }

        for (var index = 0; index < count; index++)
        {
            var recordOffset = offset + 4 + (index * recordSize);
            var start = ReadUInt24(data, recordOffset);
            var end = start + (isDefault ? data[recordOffset + 3] : 0U);
            ushort? glyph = isDefault ? null : BinaryPrimitives.ReadUInt16BigEndian(data.Slice(recordOffset + 3, 2));
            for (var scalar = start; scalar <= end; scalar++)
            {
                if (scalar > 0x10ffff || scalar is >= 0xd800 and <= 0xdfff || glyph == 0 || !scalars.Add(scalar) || mappingCount >= 0x110000)
                {
                    throw new InvalidDataException("A cmap format 14 mapping is invalid, overlapping, or unreasonable.");
                }

                mappings?.Add(new UnicodeVariationMapping(scalar, selector, glyph));
                mappingCount++;
            }
        }
    }

    private static uint ReadUInt24(ReadOnlySpan<byte> data, int offset)
        => ((uint)data[offset] << 16) | ((uint)data[offset + 1] << 8) | data[offset + 2];

    private static void AddBooleanRanges(ReadOnlySpan<bool> covered, List<UnicodeRange> ranges)
    {
        var index = 0;
        while (index < covered.Length)
        {
            if (!covered[index])
            {
                index++;
                continue;
            }

            var start = index;
            while (index + 1 < covered.Length && covered[index + 1])
            {
                index++;
            }

            ranges.Add(new UnicodeRange((uint)start, (uint)index));
            index++;
        }
    }

    private static List<UnicodeRange> MergeRanges(IEnumerable<UnicodeRange> ranges)
    {
        var result = new List<UnicodeRange>();
        foreach (var range in ranges.OrderBy(value => value.Start).ThenBy(value => value.End))
        {
            if (result.Count == 0 || range.Start > result[^1].End + 1)
            {
                result.Add(range);
                continue;
            }

            var previous = result[^1];
            result[^1] = previous with { End = Math.Max(previous.End, range.End) };
        }

        return result;
    }

    // Both lists are sorted and disjoint, as MergeRanges and ScalarSet.Ranges return them.
    private static List<UnicodeRange> WithoutRanges(List<UnicodeRange> coverage, IEnumerable<UnicodeRange> removed)
    {
        var result = new List<UnicodeRange>(coverage.Count);
        using var cut = removed.GetEnumerator();
        var hasCut = cut.MoveNext();
        foreach (var range in coverage)
        {
            var start = range.Start;
            while (hasCut && cut.Current.End < start)
            {
                hasCut = cut.MoveNext();
            }

            while (hasCut && cut.Current.Start <= range.End)
            {
                if (cut.Current.Start > start)
                {
                    result.Add(new UnicodeRange(start, cut.Current.Start - 1));
                }

                if (cut.Current.End >= range.End)
                {
                    // The cut may reach into the next range, so it is kept for that one.
                    start = range.End + 1;
                    break;
                }

                start = cut.Current.End + 1;
                hasCut = cut.MoveNext();
            }

            if (start <= range.End)
            {
                result.Add(new UnicodeRange(start, range.End));
            }
        }

        return result;
    }

    // The style as FreeType and libass read it: from head.macStyle when there is no OS/2 table, with fsSelection's oblique
    // bit counted as italic, and with weight classes 1-9 on the scale old Windows fonts wrote them in.
    private static (int Weight, int Width, bool Italic) ReadStyle(OpenTypeFace face)
    {
        if (!face.Tables.TryGetValue(_os2Tag, out var table))
        {
            var macStyle = face.Tables.TryGetValue(_headTag, out var head) && head.Data.Length >= 46
                ? BinaryPrimitives.ReadUInt16BigEndian(head.Data.Span.Slice(44, 2))
                : 0;
            return ((macStyle & 1) != 0 ? 700 : 400, 5, (macStyle & 2) != 0);
        }

        var data = table.Data.Span;
        EnsureRange(data.Length, 4, 4, "OS/2 weight and width");
        int weightClass = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(4, 2));
        int width = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(6, 2));
        var selection = data.Length >= 64 ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(62, 2)) : 0;
        var weight = weightClass switch
        {
            0 => (selection & 0x20) != 0 ? 700 : 400,
            4 => 350,
            5 => 400,
            <= 3 or (>= 6 and <= 9) => weightClass * 100,
            _ => weightClass
        };
        return (weight, width, (selection & 0x201) != 0);
    }

    private static bool ReadFixedPitch(OpenTypeFace face)
    {
        return face.Tables.TryGetValue(_postTag, out var table)
            && table.Data.Length >= 16
            && BinaryPrimitives.ReadUInt32BigEndian(table.Data.Span.Slice(12, 4)) != 0;
    }

    private static int ReadUnitsPerEm(OpenTypeFace face)
    {
        if (!face.Tables.TryGetValue(_headTag, out var table) || table.Data.Length < 20)
        {
            return 0;
        }

        return BinaryPrimitives.ReadUInt16BigEndian(table.Data.Span.Slice(18, 2));
    }

    private static string? ReadHeadVersion(OpenTypeFace face)
    {
        if (!face.Tables.TryGetValue(_headTag, out var table) || table.Data.Length < 8)
        {
            return null;
        }

        var raw = BinaryPrimitives.ReadInt32BigEndian(table.Data.Span.Slice(4, 4));
        return (raw / 65536f).ToString("0.###", CultureInfo.InvariantCulture);
    }

    private static string? ReadVendorId(OpenTypeFace face)
    {
        if (!face.Tables.TryGetValue(_os2Tag, out var table) || table.Data.Length < 62)
        {
            return null;
        }

        var vendorId = Encoding.ASCII.GetString(table.Data.Span.Slice(58, 4)).Trim();
        return vendorId.Length > 0 && vendorId.All(character => !char.IsControl(character))
            ? vendorId
            : null;
    }

    private static List<FontVariationAxis> ReadVariationAxes(OpenTypeFace face)
    {
        if (!face.Tables.TryGetValue(_fvarTag, out var table))
        {
            return [];
        }

        var data = table.Data.Span;
        EnsureRange(data.Length, 0, 16, "fvar header");
        int axesOffset = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(4, 2));
        int axisCount = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(8, 2));
        int axisSize = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(10, 2));
        if (axisCount > 64 || axisSize < 20)
        {
            throw new InvalidDataException("The fvar axis layout is invalid.");
        }

        EnsureRange(data.Length, axesOffset, checked(axisCount * axisSize), "fvar axes");
        var axes = new List<FontVariationAxis>(axisCount);
        for (var index = 0; index < axisCount; index++)
        {
            var offset = axesOffset + (index * axisSize);
            var tag = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
            var minimum = ReadFixed(data.Slice(offset + 4, 4));
            var defaultValue = ReadFixed(data.Slice(offset + 8, 4));
            var maximum = ReadFixed(data.Slice(offset + 12, 4));
            if (minimum > defaultValue || defaultValue > maximum)
            {
                throw new InvalidDataException("An fvar axis default lies outside its bounds.");
            }

            axes.Add(new FontVariationAxis(
                tag,
                minimum,
                defaultValue,
                maximum,
                BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 16, 2)),
                BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 18, 2))));
        }

        return axes;
    }

    private static string GetTechnology(OpenTypeFace face)
    {
        if (HasAnyTable(face, "CFF2"))
        {
            return Cff2Technology;
        }

        if (HasAnyTable(face, "CFF "))
        {
            return "OpenType CFF";
        }

        if (HasTables(face, "glyf", "loca"))
        {
            return "TrueType";
        }

        return "OpenType";
    }

    private static bool HasTables(OpenTypeFace face, params string[] tags) => tags.All(tag => face.Tables.ContainsKey(OpenTypeTag.FromString(tag)));

    private static bool HasAnyTable(OpenTypeFace face, params string[] tags) => tags.Any(tag => face.Tables.ContainsKey(OpenTypeTag.FromString(tag)));

    private static float ReadFixed(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadInt32BigEndian(data) / 65536f;

    /// <summary>Checks that a range lies inside a table.</summary>
    /// <param name="sourceLength">The table's length.</param>
    /// <param name="offset">The range's offset.</param>
    /// <param name="length">The range's length.</param>
    /// <param name="field">What the range holds, for the error.</param>
    /// <exception cref="InvalidDataException">The range lies outside the table.</exception>
    internal static void EnsureRange(int sourceLength, int offset, int length, string field)
    {
        if (offset < 0 || length < 0 || offset > sourceLength - length)
        {
            throw new InvalidDataException($"The {field} range lies outside its OpenType table.");
        }
    }

    /// <summary>
    /// Unicode scalar to glyph mappings. The full inspection keeps them in a dictionary in the order the cmap gives them,
    /// which callers read; the inventory, which only needs the same consistency checks, keeps them in pages of 256
    /// scalars, a fraction of the memory.
    /// </summary>
    private sealed class GlyphMap
    {
        private const int PageBits = 8;
        private const int PageSize = 1 << PageBits;

        // Pages are found through a small table per plane, allocated when the plane is first used.
        private const int PlaneBits = 16 - PageBits;

        private readonly ushort[]?[]?[]? _planes;
        private readonly List<int>? _pageOrder;
        private readonly ulong[]? _listed;
        private int _usedPages;
        private int _compactCount;

        public GlyphMap(bool compact)
        {
            if (compact)
            {
                _planes = new ushort[]?[]?[17];
                _pageOrder = [];
                _listed = new ulong[((17 << PlaneBits) + 63) / 64];
            }
            else
            {
                Dictionary = [];
            }
        }

        public Dictionary<uint, ushort>? Dictionary { get; }

        public int Count => Dictionary?.Count ?? _compactCount;

        public IEnumerable<KeyValuePair<uint, ushort>> Pairs
        {
            get
            {
                if (Dictionary is not null)
                {
                    foreach (var pair in Dictionary)
                    {
                        yield return pair;
                    }

                    yield break;
                }

                for (var order = 0; order < _usedPages; order++)
                {
                    var pageIndex = _pageOrder![order];
                    var page = Page(pageIndex)!;
                    for (var index = 0; index < PageSize; index++)
                    {
                        if (page[index] != 0)
                        {
                            yield return new KeyValuePair<uint, ushort>(((uint)pageIndex << PageBits) | (uint)index, page[index]);
                        }
                    }
                }
            }
        }

        // Empties a compact map but keeps its pages, so one map serves every subtable of a cmap.
        public void Clear()
        {
            if (Dictionary is not null)
            {
                Dictionary.Clear();
            }
            else
            {
                for (var order = 0; order < _usedPages; order++)
                {
                    Array.Clear(Page(_pageOrder![order])!);
                }

                Array.Clear(_listed!);
                _usedPages = 0;
                _compactCount = 0;
            }
        }

        public bool TryGetValue(uint scalar, out ushort glyph)
        {
            if (Dictionary is not null)
            {
                return Dictionary.TryGetValue(scalar, out glyph);
            }

            var page = Page((int)(scalar >> PageBits));
            glyph = page is null ? (ushort)0 : page[scalar & (PageSize - 1)];
            return glyph != 0;
        }

        public void TryAdd(uint scalar, ushort glyph)
        {
            if (!TryGetValue(scalar, out _))
            {
                Set(scalar, glyph);
            }
        }

        public void Set(uint scalar, ushort glyph)
        {
            if (Dictionary is not null)
            {
                Dictionary[scalar] = glyph;
                return;
            }

            // Glyph 0 is .notdef, which no mapping ever records, so a zero slot is free.
            ArgumentOutOfRangeException.ThrowIfZero(glyph);
            var pageIndex = (int)(scalar >> PageBits);
            var plane = _planes![pageIndex >> PlaneBits] ??= new ushort[]?[1 << PlaneBits];
            ref var page = ref plane[pageIndex & ((1 << PlaneBits) - 1)];
            if (page is null)
            {
                page = new ushort[PageSize];
            }

            ref var listed = ref _listed![pageIndex >> 6];
            if ((listed & (1UL << pageIndex)) == 0)
            {
                listed |= 1UL << pageIndex;
                if (_usedPages == _pageOrder!.Count)
                {
                    _pageOrder.Add(pageIndex);
                }
                else
                {
                    _pageOrder[_usedPages] = pageIndex;
                }

                _usedPages++;
            }

            ref var slot = ref page[scalar & (PageSize - 1)];
            if (slot == 0)
            {
                _compactCount++;
            }

            slot = glyph;
        }

        private ushort[]? Page(int pageIndex) => _planes![pageIndex >> PlaneBits]?[pageIndex & ((1 << PlaneBits) - 1)];
    }

    /// <summary>
    /// A set of Unicode scalars, one bit each, allocated when the first is added: a well-formed cmap adds none, and a
    /// contradictory one can add every scalar a format 12 group spans.
    /// </summary>
    private sealed class ScalarSet
    {
        private const int WordCount = 0x110000 / 64;

        private ulong[]? _bits;

        public bool IsEmpty { get; private set; } = true;

        public void Add(uint scalar)
        {
            (_bits ??= new ulong[WordCount])[scalar >> 6] |= 1UL << (int)(scalar & 63);
            IsEmpty = false;
        }

        public void UnionWith(ScalarSet other)
        {
            if (other.IsEmpty)
            {
                return;
            }

            var bits = _bits ??= new ulong[WordCount];
            for (var index = 0; index < WordCount; index++)
            {
                bits[index] |= other._bits![index];
            }

            IsEmpty = false;
        }

        public void Clear()
        {
            if (!IsEmpty)
            {
                Array.Clear(_bits!);
                IsEmpty = true;
            }
        }

        // The runs of consecutive scalars, in order.
        public IEnumerable<UnicodeRange> Ranges()
        {
            if (_bits is null)
            {
                yield break;
            }

            uint? start = null;
            for (var index = 0; index < WordCount; index++)
            {
                var word = _bits[index];
                if (word == (start is null ? 0UL : ulong.MaxValue))
                {
                    continue;
                }

                for (var bit = 0; bit < 64; bit++)
                {
                    var scalar = (uint)((index * 64) + bit);
                    var set = (word & (1UL << bit)) != 0;
                    if (set && start is null)
                    {
                        start = scalar;
                    }
                    else if (!set && start is { } first)
                    {
                        yield return new UnicodeRange(first, scalar - 1);
                        start = null;
                    }
                }
            }

            if (start is { } last)
            {
                yield return new UnicodeRange(last, 0x10FFFF);
            }
        }
    }
}
