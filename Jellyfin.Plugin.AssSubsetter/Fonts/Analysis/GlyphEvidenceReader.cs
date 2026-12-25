using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using SkiaSharp;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <summary>Checks a Face's character mapping with Skia and fingerprints the glyphs it draws.</summary>
internal static class GlyphEvidenceReader
{
    internal static GlyphEvidence? Read(
        SKData data,
        OpenTypeFace face,
        InspectedFontFace inspected,
        bool includeFingerprints,
        CancellationToken cancellationToken,
        out string? error)
    {
        var variations = new Dictionary<ulong, ReadOnlyMemory<byte>>();
        var variationGlyphs = new Dictionary<ulong, ushort>();
        error = null;
        using var typeface = SkiaFaceLoader.Open(data, face);
        if (typeface is null)
        {
            error = "Skia could not open this Face.";
            return null;
        }

        if (!inspected.IsMappingComplete)
        {
            error = "OpenType cmap mappings are incomplete or unsupported.";
            return null;
        }

        float emSize = inspected.UnitsPerEm > 0 ? inspected.UnitsPerEm : 1000;
        using var font = new SKFont(typeface, emSize);
        using var paint = new SKPaint();
        using var glyphHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var vertical = VerticalMetrics.Read(face);
        var glyphCache = new Dictionary<ushort, (ReadOnlyMemory<byte> Fingerprint, bool IsBlank)>();
        var characters = new Dictionary<uint, ReadOnlyMemory<byte>>();
        var blankCharacters = new HashSet<uint>();
        var scalarCount = inspected.UnicodeCoverage.Sum(range => (long)range.End - range.Start + 1);
        if (scalarCount > int.MaxValue / 2)
        {
            error = "OpenType cmap coverage is too large.";
            return null;
        }

        var glyphMap = new byte[scalarCount * 2];
        var glyphOffset = 0;
        foreach (var range in inspected.UnicodeCoverage)
        {
            for (var codePoint = range.Start; codePoint <= range.End; codePoint++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var glyph = typeface.GetGlyph(checked((int)codePoint));
                if (!inspected.UnicodeMappings.TryGetValue(codePoint, out var parsedGlyph) || glyph == 0 || glyph != parsedGlyph)
                {
                    error = $"U+{codePoint:X4}: Skia glyph {glyph} differs from OpenType cmap glyph {parsedGlyph}.";
                    return null;
                }

                BinaryPrimitives.WriteUInt16BigEndian(glyphMap.AsSpan(glyphOffset, 2), glyph);
                glyphOffset += 2;
                if (includeFingerprints)
                {
                    (var fingerprint, var isBlank) = GetFingerprint(glyph);
                    characters.Add(codePoint, fingerprint);
                    if (isBlank)
                    {
                        blankCharacters.Add(codePoint);
                    }
                }

                if (codePoint == uint.MaxValue)
                {
                    break;
                }
            }
        }

        foreach (var mapping in inspected.VariationMappings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var glyph = mapping.GlyphId ?? typeface.GetGlyph(checked((int)mapping.CodePoint));
            if (glyph == 0 || glyph >= typeface.GlyphCount)
            {
                error = $"U+{mapping.CodePoint:X4} variation selector U+{mapping.Selector:X4}: glyph {glyph} is outside the Skia glyph range.";
                return null;
            }

            var key = ((ulong)mapping.Selector << 21) | mapping.CodePoint;
            variationGlyphs[key] = glyph;
            if (includeFingerprints)
            {
                variations.Add(key, GetFingerprint(glyph).Fingerprint);
            }
        }

        return new GlyphEvidence(characters, blankCharacters, variations, glyphMap, variationGlyphs, includeFingerprints ? FingerprintUnencodedGlyphs() : null);

        ReadOnlyMemory<byte> FingerprintUnencodedGlyphs()
        {
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> id = stackalloc byte[2];
            for (var glyph = 0; glyph < typeface.GlyphCount; glyph++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (glyphCache.ContainsKey((ushort)glyph))
                {
                    continue;
                }

                BinaryPrimitives.WriteUInt16BigEndian(id, (ushort)glyph);
                digest.AppendData(id);
                digest.AppendData(FingerprintGlyph(font, paint, (ushort)glyph, vertical, glyphHash).Fingerprint.Span);
            }

            return digest.GetHashAndReset();
        }

        (ReadOnlyMemory<byte> Fingerprint, bool IsBlank) GetFingerprint(ushort glyph)
        {
            if (!glyphCache.TryGetValue(glyph, out var fingerprint))
            {
                fingerprint = FingerprintGlyph(font, paint, glyph, vertical, glyphHash);
                glyphCache.Add(glyph, fingerprint);
            }

            return fingerprint;
        }
    }

    /// <summary>
    ///     Hashes an outline verb by verb. It walks the path and rounds the coordinates as Skia does to write SVG path
    ///     data, so two outlines hash alike exactly when that text is the same; formatting the text took most of the
    ///     time a glyph needs.
    /// </summary>
    /// <param name="path">The outline.</param>
    /// <param name="hash">Receives the outline.</param>
    internal static void AppendOutline(SKPath path, IncrementalHash hash)
    {
        using var verbs = path.CreateIterator(forceClose: false);
        Span<SKPoint> points = stackalloc SKPoint[4];
        Span<byte> buffer = stackalloc byte[1024];
        var length = 0;
        for (var verb = verbs.Next(points); verb != SKPathVerb.Done; verb = verbs.Next(points))
        {
            // Every verb but a move repeats the point the one before it ended at.
            var added = verb switch
            {
                SKPathVerb.Move => points[..1],
                SKPathVerb.Line => points[1..2],
                SKPathVerb.Quad => points[1..3],
                SKPathVerb.Conic => points[1..3],
                SKPathVerb.Cubic => points[1..4],
                _ => []
            };
            if (length + 1 + MemoryMarshal.AsBytes(points).Length > buffer.Length)
            {
                hash.AppendData(buffer[..length]);
                length = 0;
            }

            buffer[length++] = (byte)verb;
            foreach (var coordinate in MemoryMarshal.Cast<SKPoint, float>(added))
            {
                BitConverter.TryWriteBytes(buffer[length..], RoundCoordinate(coordinate));
                length += sizeof(float);
            }

            if (verb == SKPathVerb.Conic)
            {
                BitConverter.TryWriteBytes(buffer[length..], verbs.ConicWeight());
                length += sizeof(float);
            }
        }

        hash.AppendData(buffer[..length]);
    }

    private static (ReadOnlyMemory<byte> Fingerprint, bool IsBlank) FingerprintGlyph(SKFont font, SKPaint paint, ushort glyph, VerticalMetrics vertical, IncrementalHash hash)
    {
        Span<ushort> glyphs = [glyph];
        Span<float> widths = stackalloc float[1];
        Span<SKRect> bounds = stackalloc SKRect[1];
        font.GetGlyphWidths(glyphs, widths, bounds, paint);
        Span<byte> metrics = stackalloc byte[20];
        BinaryPrimitives.WriteInt32LittleEndian(metrics[..4], BitConverter.SingleToInt32Bits(widths[0]));
        BinaryPrimitives.WriteInt32LittleEndian(metrics.Slice(4, 4), BitConverter.SingleToInt32Bits(bounds[0].Left));
        BinaryPrimitives.WriteInt32LittleEndian(metrics.Slice(8, 4), BitConverter.SingleToInt32Bits(bounds[0].Top));
        BinaryPrimitives.WriteInt32LittleEndian(metrics.Slice(12, 4), BitConverter.SingleToInt32Bits(bounds[0].Right));
        BinaryPrimitives.WriteInt32LittleEndian(metrics.Slice(16, 4), BitConverter.SingleToInt32Bits(bounds[0].Bottom));
        hash.AppendData(metrics);

        // Skia measures glyphs horizontally only; vertical subtitles use the vmtx advance and top side bearing.
        Span<byte> verticalMetrics = stackalloc byte[4];
        if (vertical.TryGet(glyph, verticalMetrics))
        {
            hash.AppendData(verticalMetrics);
        }

        using var glyphPath = font.GetGlyphPath(glyph);
        if (glyphPath is not null)
        {
            AppendOutline(glyphPath, hash);
        }

        return (hash.GetHashAndReset(), bounds[0].Width <= 0 || bounds[0].Height <= 0);
    }

    // Six significant digits. The digits after them hold the noise of scaling a Face to its em, which differs between
    // Faces that hold the same outline.
    private static float RoundCoordinate(float value)
    {
        if (float.IsInteger(value) && Math.Abs(value) < 1_000_000)
        {
            return value;
        }

        var scale = Math.Pow(10, 5 - Math.Floor(Math.Log10(Math.Abs((double)value))));
        return (float)(Math.Round(value * scale) / scale);
    }

    /// <summary>A Face's vmtx entries. Glyphs past the long entries keep the last advance, as FreeType reads them.</summary>
    private readonly struct VerticalMetrics
    {
        private static readonly uint _vheaTag = OpenTypeTag.FromString("vhea");
        private static readonly uint _vmtxTag = OpenTypeTag.FromString("vmtx");
        private readonly ReadOnlyMemory<byte> _vmtx;
        private readonly int _longMetrics;

        private VerticalMetrics(ReadOnlyMemory<byte> vmtx, int longMetrics)
        {
            _vmtx = vmtx;
            _longMetrics = longMetrics;
        }

        /// <summary>Reads the vertical metrics, or none when the Face has no usable vhea and vmtx.</summary>
        public static VerticalMetrics Read(OpenTypeFace face)
        {
            if (!face.Tables.TryGetValue(_vheaTag, out var vhea)
                || vhea.Length < 36
                || !face.Tables.TryGetValue(_vmtxTag, out var vmtx))
            {
                return default;
            }

            var longMetrics = BinaryPrimitives.ReadUInt16BigEndian(vhea.Data.Span.Slice(34, 2));
            return longMetrics == 0 || longMetrics * 4L > vmtx.Length ? default : new VerticalMetrics(vmtx.Data, longMetrics);
        }

        /// <summary>Writes a glyph's advance height and top side bearing, big-endian as vmtx stores them.</summary>
        public bool TryGet(ushort glyph, Span<byte> destination)
        {
            if (_longMetrics == 0)
            {
                return false;
            }

            var entries = _vmtx.Span;
            if (glyph < _longMetrics)
            {
                entries.Slice(glyph * 4, 4).CopyTo(destination);
                return true;
            }

            var bearing = (_longMetrics * 4) + ((glyph - _longMetrics) * 2);
            if (bearing + 2 > entries.Length)
            {
                return false;
            }

            entries.Slice((_longMetrics - 1) * 4, 2).CopyTo(destination);
            entries.Slice(bearing, 2).CopyTo(destination[2..]);
            return true;
        }
    }
}
