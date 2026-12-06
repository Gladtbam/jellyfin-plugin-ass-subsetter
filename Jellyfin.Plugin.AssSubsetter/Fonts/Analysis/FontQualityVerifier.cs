using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Jellyfin.Plugin.AssSubsetter.Core;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Native;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <summary>Verifies quality evidence and distinguishes absent or unsupported optional capabilities.</summary>
internal static class FontQualityVerifier
{
    private const string HarfBuzzProbeFamily = "AssSubsetterQualityProbe";

    /// <summary>Runs every quality check on one Face.</summary>
    /// <param name="data">The font file the Face is read from.</param>
    /// <param name="face">The Face that renderers read.</param>
    /// <param name="inspected">The Face's inspection, whose mappings the checks look characters up by.</param>
    /// <param name="skiaSucceeded">Whether Skia mapped every character as the inspection did.</param>
    /// <param name="verifyFreeType">Replaces the FreeType check.</param>
    /// <param name="verifyLibass">Replaces the libass check.</param>
    /// <param name="source">
    /// The Face as its file holds it, when <paramref name="face"/> is a standalone copy of it with a Unicode cmap in place
    /// of a legacy one: the checksums are those of the file's own tables.
    /// </param>
    /// <param name="cancellationToken">Cancels the layout check.</param>
    /// <returns>The status of each check by name.</returns>
    internal static Dictionary<string, FontVerificationStatus> Verify(
        byte[] data,
        OpenTypeFace face,
        InspectedFontFace inspected,
        bool skiaSucceeded,
        Func<byte[], int, InspectedFontFace, FontVerificationStatus>? verifyFreeType = null,
        Func<byte[], InspectedFontFace, FontVerificationStatus>? verifyLibass = null,
        OpenTypeFace? source = null,
        CancellationToken cancellationToken = default)
    {
        // The checks open the Face at the index of the bytes they are given, which a standalone copy changes.
        var probed = inspected.FaceIndex == face.FaceIndex ? inspected : inspected with { FaceIndex = face.FaceIndex };
        return new Dictionary<string, FontVerificationStatus>(StringComparer.Ordinal)
        {
            ["checksums"] = Status((source ?? face).Tables.Values.All(HasValidChecksum)),
            ["embeddingRights"] = EmbeddingRights(face),
            ["skia"] = Status(skiaSucceeded),
            ["harfbuzz"] = VerifyHarfBuzz(data, face.FaceIndex, probed),
            ["freetype"] = (verifyFreeType ?? FreeTypeFontVerifier.Verify)(data, face.FaceIndex, probed),
            ["libass"] = (verifyLibass ?? LibassFontVerifier.Verify)(data, probed),
            ["layout"] = OpenTypeFeatureVerifier.VerifyLayout(face, data, cancellationToken),
            ["vertical"] = VerifyVertical(face),
            ["color"] = OpenTypeFeatureVerifier.VerifyColor(face),
            ["axes"] = OpenTypeFeatureVerifier.VerifyAxes(face, inspected)
        };
    }

    private static bool HasValidChecksum(OpenTypeTable table)
    {
        var data = table.Data.Span;
        uint checksum = 0;
        var head = table.Tag == OpenTypeTag.FromString("head");
        for (var offset = 0; offset < data.Length; offset += 4)
        {
            uint word = 0;
            for (var index = 0; index < 4; index++)
            {
                var position = offset + index;
                var value = position < data.Length && !(head && position is >= 8 and < 12) ? data[position] : (byte)0;
                word = (word << 8) | value;
            }

            checksum = unchecked(checksum + word);
        }

        return checksum == table.Checksum;
    }

    private static FontVerificationStatus EmbeddingRights(OpenTypeFace face)
    {
        if (!face.Tables.TryGetValue(OpenTypeTag.FromString("OS/2"), out var table) || table.Length < 10)
        {
            return FontVerificationStatus.Unknown;
        }

        // Only unrestricted installable embedding receives credit; restricted or reserved flags do not.
        return Status(BinaryPrimitives.ReadUInt16BigEndian(table.Data.Span.Slice(8, 2)) == 0);
    }

    private static FontVerificationStatus VerifyVertical(OpenTypeFace face)
    {
        var hasHeader = face.Tables.TryGetValue(OpenTypeTag.FromString("vhea"), out var header);
        var hasMetrics = face.Tables.TryGetValue(OpenTypeTag.FromString("vmtx"), out var metrics);
        if (!hasHeader && !hasMetrics)
        {
            return FontVerificationStatus.NotApplicable;
        }

        if (!hasHeader || !hasMetrics || header!.Length < 36
            || !face.Tables.TryGetValue(OpenTypeTag.FromString("maxp"), out var maxp)
            || maxp.Length < 6)
        {
            return FontVerificationStatus.Failed;
        }

        var vhea = header.Data.Span;
        int glyphCount = BinaryPrimitives.ReadUInt16BigEndian(maxp.Data.Span.Slice(4, 2));
        int verticalMetricCount = BinaryPrimitives.ReadUInt16BigEndian(vhea.Slice(34, 2));
        var expectedLength = (verticalMetricCount * 4) + ((glyphCount - verticalMetricCount) * 2);
        return Status(BinaryPrimitives.ReadUInt32BigEndian(vhea) is 0x00010000 or 0x00011000
            && verticalMetricCount > 0
            && verticalMetricCount <= glyphCount
            && metrics!.Length == expectedLength);
    }

    private static FontVerificationStatus VerifyHarfBuzz(byte[] data, int faceIndex, InspectedFontFace inspected)
    {
        if (!inspected.IsClassifiable || inspected.UnicodeMappings.Count == 0)
        {
            return FontVerificationStatus.Failed;
        }

        var scalar = inspected.UnicodeMappings.Keys.Min();
        var subset = HarfBuzzSubsetNative.SubsetFont(data, checked((uint)faceIndex), [scalar], NullLogger.Instance);

        // hb-subset keeps only US-English Windows names, and every embedded subset is renamed, which writes them where
        // missing: a Face named only in other languages or on the Macintosh platform is embedded as the renamed subset.
        subset = subset is { Length: > 0 } ? FontNameRewriter.RenameFontFamily(subset, HarfBuzzProbeFamily) : null;
        if (subset is null || subset.Length == 0)
        {
            return FontVerificationStatus.Failed;
        }

        try
        {
            var container = OpenTypeFontReader.Read(subset);
            var parsed = FontFaceInspector.Inspect(container.Faces[0]);
            return Status(parsed.IsClassifiable && parsed.UnicodeMappings.ContainsKey(scalar));
        }
        catch (InvalidDataException)
        {
            return FontVerificationStatus.Failed;
        }
    }

    private static FontVerificationStatus Status(bool passed) => passed ? FontVerificationStatus.Passed : FontVerificationStatus.Failed;
}
