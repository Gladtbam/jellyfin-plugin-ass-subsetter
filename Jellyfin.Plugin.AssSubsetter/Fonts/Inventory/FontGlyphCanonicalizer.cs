using System;
using System.Buffers.Binary;
using System.IO;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>Removes validated TrueType instruction fields and storage padding from outline evidence.</summary>
internal static class FontGlyphCanonicalizer
{
    internal static bool TryBuild(OpenTypeFace face, out byte[] outlines, out byte[] instructions)
        => TryBuild(face, out outlines, out instructions, out _);

    internal static bool TryBuild(OpenTypeFace face, out byte[] outlines, out byte[] instructions, out string? error)
    {
        outlines = [];
        instructions = [];
        error = null;
        if (!face.Tables.TryGetValue(OpenTypeTag.FromString("glyf"), out var glyf)
            || !face.Tables.TryGetValue(OpenTypeTag.FromString("loca"), out var loca)
            || !face.Tables.TryGetValue(OpenTypeTag.FromString("head"), out var head)
            || !face.Tables.TryGetValue(OpenTypeTag.FromString("maxp"), out var maxp)
            || head.Length < 54 || maxp.Length < 6)
        {
            error = "Required TrueType outline tables are missing or truncated.";
            return false;
        }

        try
        {
            int count = Read16(maxp.Data.Span, 4);
            int format = BinaryPrimitives.ReadInt16BigEndian(head.Data.Span.Slice(50, 2));
            var entrySize = format switch { 0 => 2, 1 => 4, _ => throw new InvalidDataException("Unsupported loca format.") };
            if (loca.Length != (count + 1) * entrySize)
            {
                error = "Glyph location table length does not match the declared glyph count.";
                return false;
            }

            // Every glyph is parsed before anything is copied, so each output is allocated once at its final length.
            // Grown in a stream and then copied out, a large CJK Face made several times its glyf table in garbage.
            var glyphs = new GlyphLayout[count];
            long outlineLength = 0;
            long hintLength = 0;
            for (var index = 0; index < count; index++)
            {
                var start = Offset(loca.Data.Span, index, entrySize);
                var end = Offset(loca.Data.Span, index + 1, entrySize);
                if (start > end || end > glyf.Length)
                {
                    error = $"Glyph {index} has an invalid outline offset.";
                    return false;
                }

                try
                {
                    glyphs[index] = MeasureGlyph(glyf.Data.Span[start..end], start, count);
                }
                catch (InvalidDataException exception)
                {
                    error = $"Glyph {index}: {exception.Message}";
                    return false;
                }

                outlineLength += sizeof(int) + glyphs[index].OutlineLength;
                hintLength += sizeof(int) + glyphs[index].HintLength;
            }

            outlines = new byte[checked((int)outlineLength)];
            instructions = new byte[checked((int)hintLength)];
            WriteGlyphs(glyf.Data.Span, glyphs, outlines, instructions);
            return true;
        }
        catch (Exception exception) when (exception is InvalidDataException or ArgumentOutOfRangeException or OverflowException)
        {
            error = exception.Message;
            return false;
        }
    }

    // Each glyph is written as its little-endian length and bytes, in the outline and in the instruction output alike.
    private static void WriteGlyphs(ReadOnlySpan<byte> glyf, GlyphLayout[] glyphs, Span<byte> outlines, Span<byte> instructions)
    {
        foreach (var glyph in glyphs)
        {
            var data = glyf[glyph.Start..];
            BinaryPrimitives.WriteInt32LittleEndian(outlines, glyph.OutlineLength);
            outlines = outlines[sizeof(int)..];
            data[..glyph.HeadLength].CopyTo(outlines);
            if (glyph.IsComposite)
            {
                ClearInstructionFlags(outlines[..glyph.HeadLength]);
            }

            data.Slice(glyph.TailStart, glyph.TailLength).CopyTo(outlines[glyph.HeadLength..]);
            outlines = outlines[glyph.OutlineLength..];
            BinaryPrimitives.WriteInt32LittleEndian(instructions, glyph.HintLength);
            instructions = instructions[sizeof(int)..];
            data.Slice(glyph.HintStart, glyph.HintLength).CopyTo(instructions);
            instructions = instructions[glyph.HintLength..];
        }
    }

    // A simple glyph's outline is its bytes without the instruction length and instructions; a composite glyph's is
    // its component records with the flag that announces instructions cleared.
    private static GlyphLayout MeasureGlyph(ReadOnlySpan<byte> data, int start, int glyphCount)
    {
        if (data.IsEmpty)
        {
            return new GlyphLayout(start, 0, 0, 0, 0, 0, false);
        }

        Require(data, 0, 10);
        var contours = BinaryPrimitives.ReadInt16BigEndian(data);
        var cursor = 10;
        GlyphLayout layout;
        if (contours >= 0)
        {
            var points = 0;
            for (var index = 0; index < contours; index++)
            {
                int endpoint = Read16(data, cursor);
                if (endpoint < points)
                {
                    throw new InvalidDataException("Unordered contour endpoints.");
                }

                points = endpoint + 1;
                cursor += 2;
            }

            var hintOffset = cursor;
            var hintLength = data.Length == cursor && contours == 0 ? 0 : Read16(data, cursor);
            var hintFieldLength = data.Length == cursor && contours == 0 ? 0 : 2;
            cursor += hintFieldLength;
            Require(data, cursor, hintLength);
            var hintStart = cursor;
            cursor += hintLength;
            var coordinateBytes = 0;
            for (var point = 0; point < points;)
            {
                Require(data, cursor, 1);
                var flags = data[cursor++];
                var repeat = 1;
                if ((flags & 8) != 0)
                {
                    Require(data, cursor, 1);
                    repeat += data[cursor++];
                }

                if (point + repeat > points || (flags & 0x80) != 0)
                {
                    throw new InvalidDataException("Invalid simple glyph flags.");
                }

                coordinateBytes += repeat * (((flags & 2) != 0 ? 1 : (flags & 16) != 0 ? 0 : 2) + ((flags & 4) != 0 ? 1 : (flags & 32) != 0 ? 0 : 2));
                point += repeat;
            }

            Require(data, cursor, coordinateBytes);
            cursor += coordinateBytes;
            layout = new GlyphLayout(start, hintOffset, hintStart + hintLength, cursor - hintStart - hintLength, hintStart, hintLength, false);
        }
        else
        {
            if (contours != -1)
            {
                throw new InvalidDataException("Unsupported composite contour count.");
            }

            ushort flags;
            var hasInstructions = false;
            do
            {
                flags = Read16(data, cursor);
                var reference = Read16(data, cursor + 2);
                var scaleFlags = flags & 0xc8;
                // Legacy fonts set reserved bit 0x0010. Preserve it in the outline digest; it does not change field lengths.
                if (reference >= glyphCount || (flags & 0xe000) != 0 || scaleFlags is not (0 or 8 or 0x40 or 0x80))
                {
                    throw new InvalidDataException($"Invalid composite glyph component: flags=0x{flags:X4}, reference={reference}, glyphCount={glyphCount}.");
                }

                hasInstructions |= (flags & 0x100) != 0;
                cursor += 4 + ((flags & 1) != 0 ? 4 : 2);
                cursor += (flags & 8) != 0 ? 2 : (flags & 0x40) != 0 ? 4 : (flags & 0x80) != 0 ? 8 : 0;
                Require(data, 0, cursor);
            }
            while ((flags & 0x20) != 0);

            var componentsLength = cursor;
            var hintStart = 0;
            var hintLength = 0;
            if (hasInstructions)
            {
                hintLength = Read16(data, cursor);
                cursor += 2;
                Require(data, cursor, hintLength);
                hintStart = cursor;
                cursor += hintLength;
            }

            layout = new GlyphLayout(start, componentsLength, componentsLength, 0, hintStart, hintLength, true);
        }

        if (data[cursor..].IndexOfAnyExcept((byte)0) >= 0)
        {
            throw new InvalidDataException("Nonzero unparsed glyph bytes.");
        }

        return layout;
    }

    private static void ClearInstructionFlags(Span<byte> components)
    {
        var component = 10;
        ushort flags;
        do
        {
            flags = Read16(components, component);
            BinaryPrimitives.WriteUInt16BigEndian(components.Slice(component, 2), (ushort)(flags & ~0x100));
            component += 4 + ((flags & 1) != 0 ? 4 : 2);
            component += (flags & 8) != 0 ? 2 : (flags & 0x40) != 0 ? 4 : (flags & 0x80) != 0 ? 8 : 0;
        }
        while ((flags & 0x20) != 0);
    }

    private static int Offset(ReadOnlySpan<byte> data, int index, int size)
        => size == 2 ? Read16(data, index * size) * 2 : checked((int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(index * size, 4)));

    private static ushort Read16(ReadOnlySpan<byte> data, int offset)
    {
        Require(data, offset, 2);
        return BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));
    }

    private static void Require(ReadOnlySpan<byte> data, int offset, int length)
    {
        if (offset < 0 || length < 0 || offset > data.Length - length)
        {
            throw new InvalidDataException("Truncated glyph field.");
        }
    }

    /// <summary>Where one glyph's canonical outline and instructions lie in the glyf table.</summary>
    /// <param name="Start">The glyph's offset in the glyf table.</param>
    /// <param name="HeadLength">The length of the outline's first part, from the glyph's start.</param>
    /// <param name="TailStart">Where the outline's second part starts, from the glyph's start.</param>
    /// <param name="TailLength">The length of the outline's second part.</param>
    /// <param name="HintStart">Where the instructions start, from the glyph's start.</param>
    /// <param name="HintLength">The length of the instructions.</param>
    /// <param name="IsComposite">Whether the outline holds component records, whose instruction flags are cleared.</param>
    private readonly record struct GlyphLayout(int Start, int HeadLength, int TailStart, int TailLength, int HintStart, int HintLength, bool IsComposite)
    {
        public int OutlineLength => HeadLength + TailLength;
    }
}
