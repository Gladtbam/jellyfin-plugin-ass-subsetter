using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>
/// Builds container-independent SHA-256 evidence from validated OpenType table views.
/// </summary>
public static class FontFingerprintBuilder
{
    private static readonly uint _headTag = OpenTypeTag.FromString("head");

    // The bytes of each table that lay out every glyph. What a redrawn glyph moves is left out: head's bounding box,
    // the maxima, minima and long-metric counts in hhea and vhea, and OS/2's average width; so are versions, dates,
    // checksums, the vendor ID, post's glyph names and the TrueType loca and glyf formats.
    private static readonly (uint Tag, int MinimumLength, (int Start, int End)[] Ranges)[] _fontMetricsRanges =
    [
        (OpenTypeTag.FromString("head"), 54, [(16, 20), (44, 50)]),
        (OpenTypeTag.FromString("hhea"), 36, [(0, 10), (18, 34)]),
        (OpenTypeTag.FromString("maxp"), 6, [(4, 6)]),
        (OpenTypeTag.FromString("OS/2"), 62, [(0, 2), (4, 58), (62, int.MaxValue)]),
        (OpenTypeTag.FromString("post"), 16, [(4, 16)]),
        (OpenTypeTag.FromString("vhea"), 36, [(0, 10), (18, 34)])
    ];

    /// <summary>Builds strict and semantic digests for one validated Face.</summary>
    /// <param name="face">The validated Face table directory.</param>
    /// <returns>The canonical Face fingerprints.</returns>
    public static FontFaceFingerprints BuildFace(OpenTypeFace face) => BuildFace(face, FontFaceInspector.Inspect(face));

    /// <summary>Builds strict and semantic digests for one validated Face that was already inspected.</summary>
    /// <param name="face">The validated Face table directory.</param>
    /// <param name="inspected">Its inspection.</param>
    /// <returns>The canonical Face fingerprints.</returns>
    internal static FontFaceFingerprints BuildFace(OpenTypeFace face, InspectedFontFace inspected)
    {
        var strict = BuildStrictFingerprint(face);
        var semantic = new Dictionary<FontSemanticGroup, ReadOnlyMemory<byte>>();
        var semanticTables = FontSemanticCanonicalizer.Build(face, inspected, out var complete);
        foreach (var group in semanticTables.GroupBy(table => table.Key))
        {
            semantic.Add(group.Key, HashTables(group.Select(table => table.Value).OrderBy(table => table.Tag)));
        }

        return new FontFaceFingerprints(strict, semantic) { IsSemanticEvidenceComplete = complete };
    }

    /// <summary>
    /// Builds the digest of a Face's font-wide metrics: units per em, line, caret, strikeout and underline metrics, the
    /// OS/2 classification and the glyph count. Two releases that redraw some glyphs keep it when nothing else changed.
    /// </summary>
    /// <param name="face">The validated Face table directory.</param>
    /// <returns>The SHA-256 digest.</returns>
    internal static ReadOnlyMemory<byte> BuildFontMetrics(OpenTypeFace face)
    {
        ArgumentNullException.ThrowIfNull(face);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> header = stackalloc byte[8];
        Span<byte> length = stackalloc byte[4];
        foreach (var (tag, minimumLength, ranges) in _fontMetricsRanges)
        {
            BinaryPrimitives.WriteUInt32BigEndian(header[..4], tag);
            if (!face.Tables.TryGetValue(tag, out var table))
            {
                BinaryPrimitives.WriteInt32BigEndian(header.Slice(4, 4), -1);
                hash.AppendData(header);
                continue;
            }

            var data = table.Data.Span;
            if (data.Length < minimumLength)
            {
                // Too short to hold the fields: the whole table counts.
                BinaryPrimitives.WriteInt32BigEndian(header.Slice(4, 4), -2);
                hash.AppendData(header);
                AppendWithLength(hash, data, length);
                continue;
            }

            BinaryPrimitives.WriteInt32BigEndian(header.Slice(4, 4), ranges.Length);
            hash.AppendData(header);
            foreach (var (start, end) in ranges)
            {
                AppendWithLength(hash, data[start..Math.Min(end, data.Length)], length);
            }
        }

        return hash.GetHashAndReset();
    }

    /// <summary>Builds the strict digest for one validated Face.</summary>
    /// <param name="face">The validated Face table directory.</param>
    /// <returns>The canonical strict Face fingerprint.</returns>
    internal static ReadOnlyMemory<byte> BuildStrictFingerprint(OpenTypeFace face)
    {
        ArgumentNullException.ThrowIfNull(face);
        return HashTables(face.Tables.Values.OrderBy(table => table.Tag));
    }

    private static ReadOnlyMemory<byte> HashTables(IEnumerable<OpenTypeTable> tables)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> header = stackalloc byte[8];
        foreach (var table in tables)
        {
            BinaryPrimitives.WriteUInt32BigEndian(header[..4], table.Tag);
            BinaryPrimitives.WriteUInt32BigEndian(header.Slice(4, 4), checked((uint)table.Length));
            hash.AppendData(header);
            AppendCanonicalTable(hash, table);
        }

        return hash.GetHashAndReset();
    }

    private static void AppendWithLength(IncrementalHash hash, ReadOnlySpan<byte> data, Span<byte> length)
    {
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        hash.AppendData(length);
        hash.AppendData(data);
    }

    private static void AppendCanonicalTable(IncrementalHash hash, OpenTypeTable table)
    {
        var data = table.Data.Span;
        if (table.Tag != _headTag || data.Length < 12)
        {
            hash.AppendData(data);
            return;
        }

        hash.AppendData(data[..8]);
        Span<byte> zeroAdjustment = stackalloc byte[4];
        zeroAdjustment.Clear();
        hash.AppendData(zeroAdjustment);
        hash.AppendData(data[12..]);
    }

    internal static FontSemanticGroup Classify(uint tag)
    {
        var value = OpenTypeTag.ToString(tag);
        return value switch
        {
            "name" or "DSIG" or "meta" => FontSemanticGroup.Metadata,
            "cmap" => FontSemanticGroup.Mapping,
            "GDEF" or "GPOS" or "GSUB" or "BASE" or "JSTF" or "MATH" or "kern" or "kerx" or "morx" or "feat" => FontSemanticGroup.Layout,
            "cvt " or "fpgm" or "prep" or "gasp" or "LTSH" or "VDMX" or "hdmx" => FontSemanticGroup.Hinting,
            "COLR" or "CPAL" or "CBDT" or "CBLC" or "sbix" or "SVG " or "EBDT" or "EBLC" => FontSemanticGroup.ColorAndBitmap,
            "fvar" or "gvar" or "avar" or "HVAR" or "VVAR" or "MVAR" or "STAT" or "cvar" => FontSemanticGroup.Variation,
            "glyf" or "loca" or "CFF " or "CFF2" or "hmtx" or "vmtx" or "hhea" or "vhea" or "maxp" or "head" or "OS/2" or "post" => FontSemanticGroup.OutlinesAndMetrics,
            _ => FontSemanticGroup.OtherFunctional
        };
    }
}
