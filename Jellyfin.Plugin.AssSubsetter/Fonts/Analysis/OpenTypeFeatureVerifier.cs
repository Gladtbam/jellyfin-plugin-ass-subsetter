using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <summary>Checks supported optional OpenType table structures without crediting unsupported formats.</summary>
internal static class OpenTypeFeatureVerifier
{
    private static readonly string[] _layoutTags = ["GDEF", "GPOS", "GSUB", "BASE", "JSTF", "MATH", "kern", "kerx", "morx"];
    // EBDT and EBLC hold monochrome or grayscale bitmaps, not color glyphs: hb-subset drops them, and libass loads every
    // glyph with FT_LOAD_NO_BITMAP, so no subset is drawn from them. Faces are still compared on them, in the
    // ColorAndBitmap semantic group.
    private static readonly string[] _colorTags = ["COLR", "CPAL", "CBDT", "CBLC", "sbix", "SVG "];
    private static readonly string[] _variationTags = ["fvar", "gvar", "CFF2", "avar", "HVAR", "VVAR", "MVAR", "STAT", "cvar"];

    /// <summary>
    /// Validates every layout table HarfBuzz uses while libass shapes text (GDEF, GSUB, GPOS, kern) plus BASE and JSTF.
    /// MATH and the Apple 'morx' and 'kerx' tables are not parsed and leave the result unknown.
    /// </summary>
    /// <param name="face">The parsed face.</param>
    /// <param name="data">The complete font file, used to confirm HarfBuzz loads the same lookups; optional.</param>
    /// <param name="cancellationToken">Cancels validation.</param>
    /// <returns>The validation status.</returns>
    internal static FontVerificationStatus VerifyLayout(OpenTypeFace face, byte[]? data = null, CancellationToken cancellationToken = default)
    {
        string[] present = [.. _layoutTags.Where(tag => Has(face, tag))];
        if (present.Length == 0)
        {
            return FontVerificationStatus.NotApplicable;
        }

        var glyphCount = GlyphCount(face);
        if (glyphCount <= 0)
        {
            return FontVerificationStatus.Failed;
        }

        var glyphDefinitions = OpenTypeGlyphDefinitionSummary.Absent;
        var statuses = new List<FontVerificationStatus>();
        if (Has(face, "GDEF"))
        {
            statuses.Add(OpenTypeLayoutValidator.ValidateGlyphDefinitions(Get(face, "GDEF").Data, glyphCount, out glyphDefinitions, cancellationToken));
        }

        var lookupCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var tag in present)
        {
            switch (tag)
            {
                case "GDEF":
                    continue;
                case "GSUB":
                case "GPOS":
                    statuses.Add(OpenTypeLayoutValidator.ValidateLookupTable(Get(face, tag).Data, tag == "GSUB", glyphCount, glyphDefinitions, out var lookups, cancellationToken));
                    lookupCounts[tag] = lookups;
                    break;
                case "kern":
                    statuses.Add(OpenTypeLayoutValidator.ValidateKerning(Get(face, tag).Data, glyphCount, cancellationToken));
                    break;
                case "BASE":
                    statuses.Add(OpenTypeLayoutValidator.ValidateBaseline(Get(face, tag).Data, glyphCount, cancellationToken));
                    break;
                case "JSTF":
                    // JstfModList entries index the GSUB and GPOS lookup lists, so JSTF is read after both.
                    continue;
                default:
                    statuses.Add(FontVerificationStatus.Unknown);
                    break;
            }
        }

        if (Has(face, "JSTF"))
        {
            statuses.Add(OpenTypeLayoutValidator.ValidateJustification(
                Get(face, "JSTF").Data,
                glyphCount,
                lookupCounts.GetValueOrDefault("GSUB"),
                lookupCounts.GetValueOrDefault("GPOS"),
                glyphDefinitions,
                cancellationToken));
        }

        if (statuses.Contains(FontVerificationStatus.Failed))
        {
            return FontVerificationStatus.Failed;
        }

        var result = statuses.Contains(FontVerificationStatus.Unknown) ? FontVerificationStatus.Unknown : FontVerificationStatus.Passed;
        if (result != FontVerificationStatus.Passed || data is null)
        {
            return result;
        }

        // HarfBuzz drops a whole table it rejects or blocklists. Withhold credit when it does not load what was
        // validated, because libass would then shape with different layout data.
        var loaded = HarfBuzzLayoutProbe.Read(data, face.FaceIndex);
        if (loaded is null
            || (lookupCounts.TryGetValue("GSUB", out var substitutions) && substitutions != loaded.SubstitutionLookupCount)
            || (lookupCounts.TryGetValue("GPOS", out var positionings) && positionings != loaded.PositioningLookupCount)
            || (glyphDefinitions.HasGlyphClasses && !loaded.HasGlyphClasses))
        {
            return FontVerificationStatus.Unknown;
        }

        return FontVerificationStatus.Passed;
    }

    internal static FontVerificationStatus VerifyColor(OpenTypeFace face)
    {
        string[] present = [.. _colorTags.Where(tag => Has(face, tag))];
        if (present.Length == 0)
        {
            return FontVerificationStatus.NotApplicable;
        }

        if (!Has(face, "COLR") || !Has(face, "CPAL") || present.Length != 2)
        {
            return FontVerificationStatus.Unknown;
        }

        var colr = Get(face, "COLR").Data.Span;
        var cpal = Get(face, "CPAL").Data.Span;
        if (colr.Length < 14 || cpal.Length < 12)
        {
            return FontVerificationStatus.Failed;
        }

        if (Read16(colr, 0) != 0 || Read16(cpal, 0) != 0)
        {
            return FontVerificationStatus.Unknown;
        }

        if (!TryReadOffset(colr, 4, out var baseOffset)
            || !TryReadOffset(colr, 8, out var layerOffset)
            || !TryReadOffset(cpal, 8, out var colorOffset))
        {
            return FontVerificationStatus.Failed;
        }

        int baseCount = Read16(colr, 2);
        int layerCount = Read16(colr, 12);
        int entriesPerPalette = Read16(cpal, 2);
        int paletteCount = Read16(cpal, 4);
        int colorCount = Read16(cpal, 6);
        var glyphCount = GlyphCount(face);
        if (glyphCount <= 0 || baseCount == 0 || layerCount == 0 || entriesPerPalette == 0 || paletteCount == 0
            || baseOffset < 14 || layerOffset < 14 || colorOffset < 12 + (paletteCount * 2)
            || !Fits(colr, baseOffset, baseCount * 6) || !Fits(colr, layerOffset, layerCount * 4)
            || RangesOverlap(baseOffset, baseCount * 6, layerOffset, layerCount * 4)
            || !Fits(cpal, 12, paletteCount * 2) || !Fits(cpal, colorOffset, colorCount * 4))
        {
            return FontVerificationStatus.Failed;
        }

        for (var palette = 0; palette < paletteCount; palette++)
        {
            if (Read16(cpal, 12 + (palette * 2)) + entriesPerPalette > colorCount)
            {
                return FontVerificationStatus.Failed;
            }
        }

        var previousGlyph = -1;
        for (var index = 0; index < baseCount; index++)
        {
            var offset = baseOffset + (index * 6);
            int glyph = Read16(colr, offset);
            int firstLayer = Read16(colr, offset + 2);
            int layers = Read16(colr, offset + 4);
            if (glyph <= previousGlyph || glyph >= glyphCount || layers == 0 || firstLayer + layers > layerCount)
            {
                return FontVerificationStatus.Failed;
            }

            previousGlyph = glyph;
        }

        for (var index = 0; index < layerCount; index++)
        {
            var offset = layerOffset + (index * 4);
            int paletteIndex = Read16(colr, offset + 2);
            if (Read16(colr, offset) >= glyphCount || (paletteIndex != 0xFFFF && paletteIndex >= entriesPerPalette))
            {
                return FontVerificationStatus.Failed;
            }
        }

        return FontVerificationStatus.Passed;
    }

    internal static FontVerificationStatus VerifyAxes(OpenTypeFace face, InspectedFontFace inspected)
    {
        string[] present = [.. _variationTags.Where(tag => Has(face, tag))];
        if (present.Length == 0 || (present.Length == 1 && present[0] == "STAT"))
        {
            return FontVerificationStatus.NotApplicable;
        }

        if (!Has(face, "fvar"))
        {
            return FontVerificationStatus.Failed;
        }

        if (inspected.VariationAxes.Count == 0 || inspected.VariationAxes.Select(axis => axis.Tag).Distinct().Count() != inspected.VariationAxes.Count)
        {
            return FontVerificationStatus.Failed;
        }

        if (present.Any(tag => tag is not "fvar" and not "gvar"))
        {
            return FontVerificationStatus.Unknown;
        }

        if (!Has(face, "glyf") || !Has(face, "gvar"))
        {
            return FontVerificationStatus.Unknown;
        }

        var gvar = Get(face, "gvar").Data.Span;
        if (gvar.Length < 20 || Read32(gvar, 0) != 0x00010000)
        {
            return FontVerificationStatus.Failed;
        }

        if (!TryReadOffset(gvar, 8, out var sharedTupleOffset)
            || !TryReadOffset(gvar, 16, out var dataOffset))
        {
            return FontVerificationStatus.Failed;
        }

        int axisCount = Read16(gvar, 4);
        int sharedTupleCount = Read16(gvar, 6);
        int glyphCount = Read16(gvar, 12);
        int flags = Read16(gvar, 14);
        var offsetWidth = (flags & 1) != 0 ? 4 : 2;
        var sharedTupleBytes = (long)sharedTupleCount * axisCount * 2;
        var offsetArrayEnd = 20 + ((glyphCount + 1) * offsetWidth);
        if (axisCount != inspected.VariationAxes.Count || glyphCount != GlyphCount(face)
            || (flags & ~1) != 0 || !Fits(gvar, 20, (glyphCount + 1) * offsetWidth)
            || sharedTupleBytes > int.MaxValue || !Fits(gvar, sharedTupleOffset, (int)sharedTupleBytes)
            || (sharedTupleCount > 0 && (sharedTupleOffset < offsetArrayEnd || sharedTupleOffset + sharedTupleBytes > dataOffset))
            || dataOffset < offsetArrayEnd || dataOffset > gvar.Length)
        {
            return FontVerificationStatus.Failed;
        }

        uint previous = 0;
        for (var index = 0; index <= glyphCount; index++)
        {
            var relative = offsetWidth == 4 ? Read32(gvar, 20 + (index * 4)) : (uint)(Read16(gvar, 20 + (index * 2)) * 2);
            if (relative < previous || relative > gvar.Length - dataOffset)
            {
                return FontVerificationStatus.Failed;
            }

            previous = relative;
        }

        // A nonempty glyph variation record also contains packed point and delta
        // streams. The header check above does not establish that those decode.
        return previous == 0 ? FontVerificationStatus.Passed : FontVerificationStatus.Unknown;
    }

    private static int GlyphCount(OpenTypeFace face)
    {
        return Has(face, "maxp") && Get(face, "maxp").Length >= 6 ? Read16(Get(face, "maxp").Data.Span, 4) : -1;
    }

    private static bool Has(OpenTypeFace face, string tag) => face.Tables.ContainsKey(OpenTypeTag.FromString(tag));

    private static OpenTypeTable Get(OpenTypeFace face, string tag) => face.Tables[OpenTypeTag.FromString(tag)];

    private static bool Fits(ReadOnlySpan<byte> data, int offset, int length) => offset >= 0 && length >= 0 && offset <= data.Length - length;

    private static bool RangesOverlap(int firstOffset, int firstLength, int secondOffset, int secondLength)
        => firstOffset < secondOffset + secondLength && secondOffset < firstOffset + firstLength;

    private static bool TryReadOffset(ReadOnlySpan<byte> data, int offset, out int value)
    {
        var raw = Read32(data, offset);
        value = raw <= int.MaxValue ? (int)raw : 0;
        return raw <= int.MaxValue;
    }

    private static ushort Read16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));

    private static uint Read32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
}
