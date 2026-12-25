using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>Reads which characters a cmap maps, and to which glyphs, as FreeType and libass read it.</summary>
internal static class CmapReader
{
    /// <summary>Reads every Unicode subtable of a cmap, or the symbol or legacy one renderers draw through when it has none.</summary>
    /// <param name="data">The cmap table.</param>
    /// <param name="inventoryOnly">Leaves the mappings out of the result, which the inventory does not store.</param>
    /// <returns>The characters the cmap maps, with why it maps none or leaves some out.</returns>
    /// <exception cref="InvalidDataException">The table's encoding records or its variation subtable cannot be read.</exception>
    internal static CmapCoverage Read(ReadOnlySpan<byte> data, bool inventoryOnly)
    {
        OpenTypeFontReader.EnsureRange(data.Length, 0, 4, "cmap header");
        var count = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
        OpenTypeFontReader.EnsureRange(data.Length, 4, checked(count * 8), "cmap encoding records");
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
                    case 4 or 12:
                        ReadSubtable(data[subtableOffset..], subtableRanges, subtableMappings, subtableExcluded);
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

        return new CmapCoverage(coverage, [.. selectors], mappings ?? [], ordinary.Dictionary ?? [], complete, validCount, failure);
    }

    /// <summary>
    /// Whether a character the Unicode subtables map is missing from the one libass draws the font through. It uses a
    /// single subtable, a Windows one if there is any, where <see cref="Read"/> gives the characters of all of them.
    /// </summary>
    /// <param name="cmap">The cmap table.</param>
    /// <returns>Whether a renderer leaves out a character the coverage promises.</returns>
    /// <exception cref="InvalidDataException">The table's encoding records or its variation subtable cannot be read.</exception>
    internal static bool SpreadsOverSubtables(ReadOnlySpan<byte> cmap)
    {
        if (DrawnSubtable(cmap) is not { } drawnOffset)
        {
            return false;
        }

        var drawn = ReadDrawn(cmap, drawnOffset, compact: true);
        foreach (var range in Read(cmap, inventoryOnly: true).Coverage)
        {
            for (var scalar = range.Start; scalar <= range.End; scalar++)
            {
                if (!drawn.TryGetValue(scalar, out _))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Reads the one subtable libass draws a font with several Unicode ones through.</summary>
    /// <param name="cmap">The cmap table.</param>
    /// <returns>The glyph of each character it maps, or nothing when it cannot be read or libass does not choose one.</returns>
    internal static IEnumerable<KeyValuePair<uint, ushort>> DrawnMappings(ReadOnlySpan<byte> cmap)
        => DrawnSubtable(cmap) is { } offset ? ReadDrawn(cmap, offset, compact: false).Pairs : [];

    /// <summary>Finds the variation (0,5) subtable.</summary>
    /// <param name="cmap">The cmap table.</param>
    /// <returns>The subtable, or an empty span when there is none.</returns>
    internal static ReadOnlySpan<byte> VariationSubtable(ReadOnlySpan<byte> cmap)
    {
        var count = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(2, 2));
        for (var index = 0; index < count; index++)
        {
            var record = cmap.Slice(4 + (index * 8), 8);
            if (BinaryPrimitives.ReadUInt32BigEndian(record) != 5)
            {
                continue;
            }

            var offset = OpenTypeFontReader.CheckedUInt32ToInt(BinaryPrimitives.ReadUInt32BigEndian(record[4..]), "variation subtable offset");
            OpenTypeFontReader.EnsureRange(cmap.Length, offset, 6, "cmap variation subtable");
            var subtable = cmap[offset..];
            if (BinaryPrimitives.ReadUInt16BigEndian(subtable) == 14)
            {
                var length = OpenTypeFontReader.CheckedUInt32ToInt(BinaryPrimitives.ReadUInt32BigEndian(subtable.Slice(2, 4)), "cmap format 14 length");
                OpenTypeFontReader.EnsureRange(subtable.Length, 0, length, "cmap format 14");
                return subtable[..length];
            }
        }

        return [];
    }

    private static GlyphMap ReadDrawn(ReadOnlySpan<byte> cmap, int offset, bool compact)
    {
        var drawn = new GlyphMap(compact);
        try
        {
            ReadSubtable(cmap[offset..], [], drawn, new ScalarSet());
        }
        catch (InvalidDataException)
        {
            // Nothing it maps is proven, so Read left it out as well.
            drawn.Clear();
        }

        return drawn;
    }

    // The subtable libass draws a font with several Unicode ones through, or null when they are all the same one or
    // libass uses none of them. Without a Windows one it keeps FreeType's choice, the last that reaches past the BMP or
    // else the last there is.
    private static int? DrawnSubtable(ReadOnlySpan<byte> cmap)
    {
        if (cmap.Length < 4 || SymbolSubtable(cmap) is not null)
        {
            return null;
        }

        var count = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(2, 2));
        var offsets = new HashSet<int>();
        (int Rank, int Offset)? drawn = null;
        for (var index = 0; index < count && 4 + ((index + 1) * 8) <= cmap.Length; index++)
        {
            var record = cmap.Slice(4 + (index * 8), 8);
            var rank = (BinaryPrimitives.ReadUInt16BigEndian(record), BinaryPrimitives.ReadUInt16BigEndian(record[2..])) switch
            {
                (3, 10) => 4,
                (3, 1) => 3,
                (0, 4) => 2,
                (0, 5) => 0,
                (0, _) => 1,
                _ => 0
            };
            var offset = BinaryPrimitives.ReadUInt32BigEndian(record[4..]);
            if (rank == 0 || offset > (uint)cmap.Length - 2)
            {
                continue;
            }

            offsets.Add((int)offset);
            if (drawn is not { } best || rank >= best.Rank)
            {
                drawn = (rank, (int)offset);
            }
        }

        return offsets.Count > 1 ? drawn?.Offset : null;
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

    private static void ReadSubtable(ReadOnlySpan<byte> data, List<UnicodeRange> ranges, GlyphMap mappings, ScalarSet excluded)
    {
        switch (BinaryPrimitives.ReadUInt16BigEndian(data))
        {
            case 4:
                ReadFormat4(data, ranges, mappings, excluded);
                break;
            case 12:
                ReadFormat12(data, ranges, mappings, excluded);
                break;
        }
    }

    private static void ReadFormat12(ReadOnlySpan<byte> data, List<UnicodeRange> ranges, GlyphMap mappings, ScalarSet excluded)
    {
        OpenTypeFontReader.EnsureRange(data.Length, 0, 16, "cmap format 12 header");
        var rawLength = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4, 4));
        var length = OpenTypeFontReader.CheckedUInt32ToInt(rawLength, "cmap format 12 length");
        OpenTypeFontReader.EnsureRange(data.Length, 0, length, "cmap format 12");
        var groupCount = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(12, 4));
        if (groupCount > 0x20000)
        {
            throw new InvalidDataException("The cmap format 12 group count is unreasonable.");
        }

        var groupBytes = checked((int)groupCount * 12);
        OpenTypeFontReader.EnsureRange(length, 16, groupBytes, "cmap format 12 groups");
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
        OpenTypeFontReader.EnsureRange(data.Length, 0, 16, "cmap format 4 header");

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
        OpenTypeFontReader.EnsureRange(length, rangeOffsets, segmentCount * 2, "cmap format 4 arrays");
        var buffer = ArrayPool<bool>.Shared.Rent(0x20000);
        try
        {
            var covered = buffer.AsSpan(0, 0x10000);
            var unmapped = buffer.AsSpan(0x10000, 0x10000);
            covered.Clear();
            unmapped.Clear();
            ReadFormat4Segments(data, segmentCount, endCodes, startCodes, deltas, rangeOffsets, covered, unmapped, mappings, excluded);
            AddBooleanRanges(covered, ranges);
        }
        finally
        {
            ArrayPool<bool>.Shared.Return(buffer);
        }
    }

    private static void ReadFormat4Segments(
        ReadOnlySpan<byte> data,
        int segmentCount,
        int endCodes,
        int startCodes,
        int deltas,
        int rangeOffsets,
        Span<bool> covered,
        Span<bool> unmapped,
        GlyphMap mappings,
        ScalarSet excluded)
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

                if (glyph != 0)
                {
                    covered[codePoint] = true;
                    AddMapping(mappings, excluded, (uint)codePoint, checked((ushort)glyph));
                }
                else
                {
                    unmapped[codePoint] = true;
                }

                // Of two overlapping segments, one that maps the character and one that does not, a binary search finds
                // either: FreeType can draw a glyph that hb-subset leaves out. Another Face has to supply it.
                if (covered[codePoint] && unmapped[codePoint])
                {
                    excluded.Add((uint)codePoint);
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
        OpenTypeFontReader.EnsureRange(data.Length, 0, 10, "cmap format 14 header");
        var length = OpenTypeFontReader.CheckedUInt32ToInt(BinaryPrimitives.ReadUInt32BigEndian(data.Slice(2, 4)), "cmap format 14 length");
        OpenTypeFontReader.EnsureRange(data.Length, 0, length, "cmap format 14");
        var recordCount = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(6, 4));
        if (recordCount > 0x1000)
        {
            throw new InvalidDataException("The cmap format 14 selector count is unreasonable.");
        }

        OpenTypeFontReader.EnsureRange(length, 10, checked((int)recordCount * 11), "cmap format 14 selector records");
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

        OpenTypeFontReader.EnsureRange(data.Length, offset, 4, "UVS mapping count");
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
