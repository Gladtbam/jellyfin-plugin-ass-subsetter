using System;
using System.Buffers.Binary;
using System.IO;

namespace Jellyfin.Plugin.AssSubsetter.Core;

/// <summary>
///     Pure C# encoder for PGS/SUP (Blu-ray Presentation Graphic Stream) format.
///     Handles run-length encoding, palette colour conversion and segment assembly.
/// </summary>
internal static class PgsEncoder
{
    /// <summary>
    ///     The most objects, each in its own window, one display set shows. The format allows two, and ffmpeg's
    ///     decoder keeps at most two object references per composition.
    /// </summary>
    internal const int MaxObjects = 2;

    // PGS segment types
    private const byte SegmentTypePcs = 0x16; // Presentation Composition Segment
    private const byte SegmentTypeWds = 0x17; // Window Definition Segment
    private const byte SegmentTypePds = 0x14; // Palette Definition Segment
    private const byte SegmentTypeOds = 0x15; // Object Definition Segment
    private const byte SegmentTypeEnd = 0x80; // End of Display Set

    // Composition states: an epoch start drops everything the decoder holds, a normal display set builds on it.
    private const byte StateEpochStart = 0x80;
    private const byte StateNormal = 0x00;

    // PGS magic number "PG"
    private const ushort PgsMagic = 0x5047;

    private const int SegmentHeaderSize = 13;
    private const int PcsBaseSize = 11;
    private const int PcsObjectSize = 8;
    private const int WindowSize = 9;
    private const int PaletteEntrySize = 5;

    // object_id (2) + version (1) + sequence flag (1), then on the first fragment data length (3) + width (2) + height (2).
    private const int OdsFirstHeaderSize = 11;
    private const int OdsNextHeaderSize = 4;

    // Fragments stay a little below the 65535-byte segment limit, as the encoder always has.
    private const int MaxOdsSegmentSize = 65515;

    // The ODS data length field is 24 bits and also counts the width and height.
    private const int MaxObjectDataLength = 0xFFFFFF - 4;

    /// <summary>Gets the most bytes <see cref="RleEncode"/> can write for a bitmap.</summary>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <returns>
    ///     Two bytes per pixel plus a two-byte end marker per line: no run takes more than two bytes per pixel, the
    ///     worst being a lone transparent pixel.
    /// </returns>
    internal static int GetMaxRleLength(int width, int height) => checked((width * height * 2) + (height * 2));

    /// <summary>
    ///     PGS RLE encoding for indexed bitmap data, using the shortest code the format allows for each run.
    /// </summary>
    /// <param name="indexedBitmap">Palette-indexed bitmap data (1 byte per pixel).</param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <param name="destination">Receives the encoding; at least <see cref="GetMaxRleLength"/> bytes.</param>
    /// <returns>The number of bytes written.</returns>
    internal static int RleEncode(ReadOnlySpan<byte> indexedBitmap, int width, int height, Span<byte> destination)
    {
        var length = 0;
        for (var y = 0; y < height; y++)
        {
            var row = indexedBitmap.Slice(y * width, width);
            var x = 0;

            while (x < width)
            {
                var color = row[x];

                // Count consecutive pixels of same color, up to the 14-bit length limit. Most runs in anti-aliased
                // text are a single pixel, so look one ahead before searching.
                int runLength;
                if (x + 1 == width || row[x + 1] != color)
                {
                    runLength = 1;
                }
                else
                {
                    var following = row.Slice(x + 1, Math.Min(width - x - 1, 16382));
                    var different = following.IndexOfAnyExcept(color);
                    runLength = 1 + (different < 0 ? following.Length : different);
                }

                if (color == 0)
                {
                    if (runLength < 64)
                    {
                        // 00 00LLLLLL: 1-63 transparent pixels
                        destination[length++] = 0x00;
                        destination[length++] = (byte)runLength;
                    }
                    else
                    {
                        // 00 01LLLLLL LLLLLLLL: 64-16383 transparent pixels
                        destination[length++] = 0x00;
                        destination[length++] = (byte)(0x40 | (runLength >> 8));
                        destination[length++] = (byte)(runLength & 0xFF);
                    }
                }
                else if (runLength <= 2)
                {
                    // CC: one pixel of a nonzero color. The 00 10LLLLLL CC form is only defined for 3-63 pixels.
                    destination[length++] = color;
                    if (runLength == 2)
                    {
                        destination[length++] = color;
                    }
                }
                else if (runLength < 64)
                {
                    // 00 10LLLLLL CC: 3-63 pixels
                    destination[length++] = 0x00;
                    destination[length++] = (byte)(0x80 | runLength);
                    destination[length++] = color;
                }
                else
                {
                    // 00 11LLLLLL LLLLLLLL CC: 64-16383 pixels
                    destination[length++] = 0x00;
                    destination[length++] = (byte)(0xC0 | (runLength >> 8));
                    destination[length++] = (byte)(runLength & 0xFF);
                    destination[length++] = color;
                }

                x += runLength;
            }

            // End of line marker: 0x00 0x00
            destination[length++] = 0x00;
            destination[length++] = 0x00;
        }

        return length;
    }

    /// <summary>Gets the byte length of the display set <see cref="WriteDisplaySet"/> writes.</summary>
    /// <param name="objects">The objects to show.</param>
    /// <param name="paletteCount">The number of palette entries.</param>
    /// <returns>The length in bytes.</returns>
    internal static int GetDisplaySetLength(ReadOnlySpan<PgsObject> objects, int paletteCount)
    {
        var length = SegmentHeaderSize + PcsBaseSize + (objects.Length * PcsObjectSize)
            + SegmentHeaderSize + 1 + (objects.Length * WindowSize)
            + GetPaletteSegmentLength(paletteCount)
            + SegmentHeaderSize;
        foreach (var obj in objects)
        {
            var firstChunk = Math.Min(obj.RleLength, MaxOdsSegmentSize - OdsFirstHeaderSize);
            var rest = obj.RleLength - firstChunk;
            const int NextChunk = MaxOdsSegmentSize - OdsNextHeaderSize;
            var fragments = (rest + NextChunk - 1) / NextChunk;
            length = checked(length + SegmentHeaderSize + OdsFirstHeaderSize + obj.RleLength + (fragments * (SegmentHeaderSize + OdsNextHeaderSize)));
        }

        return length;
    }

    /// <summary>
    ///     Writes an epoch-start display set that shows each object in its own window, sharing one palette.
    /// </summary>
    /// <param name="destination">Receives the display set; at least <see cref="GetDisplaySetLength"/> bytes.</param>
    /// <param name="pts90">Presentation timestamp in 90kHz ticks.</param>
    /// <param name="videoWidth">Full video frame width.</param>
    /// <param name="videoHeight">Full video frame height; it also picks the palette's colour matrix.</param>
    /// <param name="compositionNumber">Sequence number for this composition.</param>
    /// <param name="objects">One or two objects inside the video frame whose rectangles do not overlap.</param>
    /// <param name="rleData">The run-length encoded objects, addressed by <see cref="PgsObject.RleOffset"/>.</param>
    /// <param name="palette">Straight RGBA palette entries; index 0 is transparent.</param>
    /// <returns>The number of bytes written.</returns>
    internal static int WriteDisplaySet(
        Span<byte> destination,
        long pts90,
        int videoWidth,
        int videoHeight,
        ushort compositionNumber,
        ReadOnlySpan<PgsObject> objects,
        ReadOnlySpan<byte> rleData,
        ReadOnlySpan<uint> palette)
    {
        if (objects.IsEmpty || objects.Length > MaxObjects || palette.Length > 256)
        {
            throw new ArgumentOutOfRangeException(nameof(objects), "A display set shows one or two objects with up to 256 palette entries.");
        }

        var length = 0;

        // PCS: epoch start, so the decoder needs no state from earlier display sets.
        WritePcs(destination, ref length, pts90, videoWidth, videoHeight, compositionNumber, StateEpochStart, 0, objects);

        // WDS: one window per object, exactly covering it.
        var wds = Segment(destination, ref length, pts90, SegmentTypeWds, 1 + (objects.Length * WindowSize));
        wds[0] = (byte)objects.Length;
        for (var i = 0; i < objects.Length; i++)
        {
            WriteWindow(wds.Slice(1 + (i * WindowSize), WindowSize), i, new PgsWindow(objects[i].X, objects[i].Y, objects[i].Width, objects[i].Height));
        }

        WritePalette(destination, ref length, pts90, videoHeight, 0, palette);

        // ODS, fragmented to fit the segment size limit
        for (var i = 0; i < objects.Length; i++)
        {
            WriteObject(destination, ref length, pts90, i, objects[i], rleData.Slice(objects[i].RleOffset, objects[i].RleLength));
        }

        Segment(destination, ref length, pts90, SegmentTypeEnd, 0);
        return length;
    }

    /// <summary>Gets the byte length of the display set <see cref="WritePaletteUpdate"/> writes.</summary>
    /// <param name="objectCount">The number of objects on screen.</param>
    /// <param name="paletteCount">The number of palette entries.</param>
    /// <returns>The length in bytes.</returns>
    internal static int GetPaletteUpdateLength(int objectCount, int paletteCount)
        => SegmentHeaderSize + PcsBaseSize + (objectCount * PcsObjectSize) + GetPaletteSegmentLength(paletteCount) + SegmentHeaderSize;

    /// <summary>
    ///     Writes a display set that shows the objects of the current epoch again, where they are, in a new palette.
    /// </summary>
    /// <remarks>
    ///     The palette is complete and has an ID of its own in the epoch. libpgs, which plays PGS in browsers, uses the
    ///     first palette it finds for an ID and does not merge later ones into it, while ffmpeg's decoder keeps what an
    ///     earlier epoch left in the entries a new palette does not list.
    /// </remarks>
    /// <param name="destination">Receives the display set; at least <see cref="GetPaletteUpdateLength"/> bytes.</param>
    /// <param name="pts90">Presentation timestamp in 90kHz ticks.</param>
    /// <param name="videoWidth">Full video frame width.</param>
    /// <param name="videoHeight">Full video frame height; it also picks the palette's colour matrix.</param>
    /// <param name="compositionNumber">Sequence number for this composition.</param>
    /// <param name="paletteId">The palette ID, 1-7: an epoch has eight palettes and its first display set uses 0.</param>
    /// <param name="objects">The objects of the display set that started the epoch.</param>
    /// <param name="palette">Straight RGBA palette entries; index 0 is transparent.</param>
    /// <returns>The number of bytes written.</returns>
    internal static int WritePaletteUpdate(
        Span<byte> destination,
        long pts90,
        int videoWidth,
        int videoHeight,
        ushort compositionNumber,
        int paletteId,
        ReadOnlySpan<PgsObject> objects,
        ReadOnlySpan<uint> palette)
    {
        var length = 0;
        WritePcs(destination, ref length, pts90, videoWidth, videoHeight, compositionNumber, StateNormal, paletteId, objects);
        WritePalette(destination, ref length, pts90, videoHeight, paletteId, palette);
        Segment(destination, ref length, pts90, SegmentTypeEnd, 0);
        return length;
    }

    /// <summary>
    ///     Writes a display set that clears the screen inside the current epoch. It names the epoch's own windows, as
    ///     BDSup2Sub's end-of-caption display sets do, so decoders that clear by window wipe the right area.
    /// </summary>
    /// <param name="stream">The output stream.</param>
    /// <param name="pts90">Presentation timestamp in 90kHz ticks.</param>
    /// <param name="videoWidth">Full video frame width.</param>
    /// <param name="videoHeight">Full video frame height.</param>
    /// <param name="compositionNumber">Sequence number for this composition.</param>
    /// <param name="windows">The windows of the display set that started the epoch.</param>
    internal static void WriteClearSet(
        Stream stream,
        long pts90,
        int videoWidth,
        int videoHeight,
        ushort compositionNumber,
        ReadOnlySpan<PgsWindow> windows)
    {
        if (windows.Length > MaxObjects)
        {
            throw new ArgumentOutOfRangeException(nameof(windows), "An epoch has at most two windows.");
        }

        Span<byte> buffer = stackalloc byte[(3 * SegmentHeaderSize) + PcsBaseSize + 1 + (MaxObjects * WindowSize)];
        var length = 0;

        // PCS with no composition objects, as a normal update within the epoch.
        WritePcs(buffer, ref length, pts90, videoWidth, videoHeight, compositionNumber, StateNormal, 0, []);

        var wds = Segment(buffer, ref length, pts90, SegmentTypeWds, 1 + (windows.Length * WindowSize));
        wds[0] = (byte)windows.Length;
        for (var i = 0; i < windows.Length; i++)
        {
            WriteWindow(wds.Slice(1 + (i * WindowSize), WindowSize), i, windows[i]);
        }

        Segment(buffer, ref length, pts90, SegmentTypeEnd, 0);
        stream.Write(buffer[..length]);
    }

    /// <summary>
    ///     Gets whether palettes for a video of this height use BT.709. ffmpeg's decoder, which Kodi, mpv and Jellyfin
    ///     use, reads PGS palettes as BT.709 above 576 lines and as BT.601 otherwise; there is no field to say which.
    /// </summary>
    /// <param name="videoHeight">The video height from the composition segment.</param>
    /// <returns><see langword="true"/> for BT.709.</returns>
    internal static bool UsesBt709(int videoHeight) => videoHeight > 576;

    /// <summary>Converts an RGB colour to limited-range YCbCr, rounding to nearest.</summary>
    /// <param name="r">Red.</param>
    /// <param name="g">Green.</param>
    /// <param name="b">Blue.</param>
    /// <param name="bt709">Whether to use BT.709 rather than BT.601 coefficients.</param>
    /// <param name="y">Luma, 16-235.</param>
    /// <param name="cb">Blue difference, 16-240.</param>
    /// <param name="cr">Red difference, 16-240.</param>
    internal static void RgbToYcbcr(byte r, byte g, byte b, bool bt709, out byte y, out byte cb, out byte cr)
    {
        var kr = bt709 ? 0.2126 : 0.299;
        var kb = bt709 ? 0.0722 : 0.114;
        var luma = (kr * r) + ((1 - kr - kb) * g) + (kb * b);
        y = Limit(16 + (luma * 219 / 255), 235);
        cb = Limit(128 + ((b - luma) * 112 / (255 * (1 - kb))), 240);
        cr = Limit(128 + ((r - luma) * 112 / (255 * (1 - kr))), 240);

        static byte Limit(double value, int max) => (byte)Math.Clamp((int)Math.Round(value, MidpointRounding.AwayFromZero), 16, max);
    }

    private static Span<byte> Segment(Span<byte> destination, ref int length, long pts90, byte segmentType, int dataSize)
    {
        var header = destination.Slice(length, SegmentHeaderSize);
        BinaryPrimitives.WriteUInt16BigEndian(header, PgsMagic);
        BinaryPrimitives.WriteUInt32BigEndian(header[2..], (uint)(pts90 & 0xFFFFFFFF));
        BinaryPrimitives.WriteUInt32BigEndian(header[6..], 0); // DTS = 0
        header[10] = segmentType;
        BinaryPrimitives.WriteUInt16BigEndian(header[11..], checked((ushort)dataSize));
        var data = destination.Slice(length + SegmentHeaderSize, dataSize);
        length += SegmentHeaderSize + dataSize;
        return data;
    }

    private static int GetPaletteSegmentLength(int paletteCount) => SegmentHeaderSize + 2 + (paletteCount * PaletteEntrySize);

    private static void WritePcs(
        Span<byte> destination,
        ref int length,
        long pts90,
        int videoWidth,
        int videoHeight,
        ushort compositionNumber,
        byte state,
        int paletteId,
        ReadOnlySpan<PgsObject> objects)
    {
        var data = Segment(destination, ref length, pts90, SegmentTypePcs, PcsBaseSize + (objects.Length * PcsObjectSize));
        BinaryPrimitives.WriteUInt16BigEndian(data, (ushort)videoWidth);
        BinaryPrimitives.WriteUInt16BigEndian(data[2..], (ushort)videoHeight);
        data[4] = 0x10; // Frame rate: 24fps in BD spec, but often ignored
        BinaryPrimitives.WriteUInt16BigEndian(data[5..], compositionNumber);
        data[7] = state;
        data[8] = paletteId == 0 ? (byte)0x00 : (byte)0x80; // Palette update flag: only the palette changes
        data[9] = (byte)paletteId;
        data[10] = (byte)objects.Length;
        for (var i = 0; i < objects.Length; i++)
        {
            var entry = data.Slice(PcsBaseSize + (i * PcsObjectSize), PcsObjectSize);
            BinaryPrimitives.WriteUInt16BigEndian(entry, (ushort)i); // Object ID
            entry[2] = (byte)i; // Window ID
            entry[3] = 0x00; // Not cropped
            BinaryPrimitives.WriteUInt16BigEndian(entry[4..], (ushort)objects[i].X);
            BinaryPrimitives.WriteUInt16BigEndian(entry[6..], (ushort)objects[i].Y);
        }
    }

    private static void WritePalette(Span<byte> destination, ref int length, long pts90, int videoHeight, int paletteId, ReadOnlySpan<uint> palette)
    {
        var pds = Segment(destination, ref length, pts90, SegmentTypePds, 2 + (palette.Length * PaletteEntrySize));
        pds[0] = (byte)paletteId;
        pds[1] = 0x00; // Palette version
        var bt709 = UsesBt709(videoHeight);
        for (var i = 0; i < palette.Length; i++)
        {
            var rgba = palette[i];
            RgbToYcbcr((byte)(rgba >> 24), (byte)(rgba >> 16), (byte)(rgba >> 8), bt709, out var y, out var cb, out var cr);
            var entry = pds.Slice(2 + (i * PaletteEntrySize), PaletteEntrySize);
            entry[0] = (byte)i;
            entry[1] = y;
            entry[2] = cr;
            entry[3] = cb;
            entry[4] = (byte)rgba; // Alpha (0 = transparent, 255 = opaque)
        }
    }

    private static void WriteWindow(Span<byte> entry, int id, PgsWindow window)
    {
        entry[0] = (byte)id;
        BinaryPrimitives.WriteUInt16BigEndian(entry[1..], (ushort)window.X);
        BinaryPrimitives.WriteUInt16BigEndian(entry[3..], (ushort)window.Y);
        BinaryPrimitives.WriteUInt16BigEndian(entry[5..], (ushort)window.Width);
        BinaryPrimitives.WriteUInt16BigEndian(entry[7..], (ushort)window.Height);
    }

    private static void WriteObject(Span<byte> destination, ref int length, long pts90, int id, PgsObject obj, ReadOnlySpan<byte> rleData)
    {
        if (rleData.Length > MaxObjectDataLength)
        {
            throw new InvalidDataException("The run-length encoded object exceeds the 24-bit PGS object data length.");
        }

        var chunk = Math.Min(rleData.Length, MaxOdsSegmentSize - OdsFirstHeaderSize);
        var first = Segment(destination, ref length, pts90, SegmentTypeOds, OdsFirstHeaderSize + chunk);
        BinaryPrimitives.WriteUInt16BigEndian(first, (ushort)id);
        first[2] = 0x00; // Version
        first[3] = chunk == rleData.Length ? (byte)0xC0 : (byte)0x80; // First (and last) fragment
        var dataLength = rleData.Length + 4; // Width and height count towards the object data length.
        first[4] = (byte)(dataLength >> 16);
        first[5] = (byte)(dataLength >> 8);
        first[6] = (byte)dataLength;
        BinaryPrimitives.WriteUInt16BigEndian(first[7..], (ushort)obj.Width);
        BinaryPrimitives.WriteUInt16BigEndian(first[9..], (ushort)obj.Height);
        rleData[..chunk].CopyTo(first[OdsFirstHeaderSize..]);

        for (var offset = chunk; offset < rleData.Length; offset += chunk)
        {
            chunk = Math.Min(rleData.Length - offset, MaxOdsSegmentSize - OdsNextHeaderSize);
            var next = Segment(destination, ref length, pts90, SegmentTypeOds, OdsNextHeaderSize + chunk);
            BinaryPrimitives.WriteUInt16BigEndian(next, (ushort)id);
            next[2] = 0x00;
            next[3] = offset + chunk == rleData.Length ? (byte)0x40 : (byte)0x00; // Last or middle fragment
            rleData.Slice(offset, chunk).CopyTo(next[OdsNextHeaderSize..]);
        }
    }
}
