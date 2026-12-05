using System;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Jellyfin.Plugin.AssSubsetter.Core;

/// <summary>
///     Quantizes composed RGBA frames and writes them as PGS display sets, reusing its buffers from frame to frame.
/// </summary>
internal sealed class PgsFrameEncoder
{
    private const int MaxPaletteColors = 256;
    private const int PaletteTableBits = 10;
    private const int OverflowCacheBits = 16;

    private static readonly int[] _laneIndexes = CreateLaneIndexes();

    // Open addressing over the at most 255 visible palette colors. A visible color has a nonzero alpha byte,
    // so 0 marks an empty slot.
    private readonly uint[] _tableColors = new uint[1 << PaletteTableBits];
    private readonly byte[] _tableIndexes = new byte[1 << PaletteTableBits];
    private readonly uint[] _palette = new uint[MaxPaletteColors];
    private readonly int[] _red = new int[MaxPaletteColors];
    private readonly int[] _green = new int[MaxPaletteColors];
    private readonly int[] _blue = new int[MaxPaletteColors];
    private readonly int[] _alpha = new int[MaxPaletteColors];

    // A full palette is fixed for the rest of its frame, so each overflow color always maps to the same index;
    // the cache only decides how often that index is searched for, never which index it is.
    private readonly uint[] _overflowColors = new uint[1 << OverflowCacheBits];
    private readonly byte[] _overflowIndexes = new byte[1 << OverflowCacheBits];
    private readonly int[] _overflowFrames = new int[1 << OverflowCacheBits];
    private int _frame;
    private byte[] _indexed = [];
    private byte[] _rle = [];

    /// <summary>
    ///     Maps each pixel to a palette index: index 0 is fully transparent, the first 255 other colors get their own
    ///     entries in the order they appear, and later colors take the nearest entry, the earliest on a tie.
    /// </summary>
    /// <param name="rgba">Big-endian RGBA pixels.</param>
    /// <param name="indexed">Receives one palette index per pixel.</param>
    /// <returns>The number of palette entries in use.</returns>
    internal int Quantize(ReadOnlySpan<byte> rgba, Span<byte> indexed)
    {
        if (++_frame == 0)
        {
            Array.Clear(_overflowFrames);
            _frame = 1;
        }

        Array.Clear(_tableColors);
        _palette[0] = 0;
        var count = 1;
        var pixels = MemoryMarshal.Cast<byte, uint>(rgba)[..indexed.Length];
        var lastColor = 0u;
        byte lastIndex = 0;
        for (var i = 0; i < pixels.Length; i++)
        {
            var raw = pixels[i];
            if (raw == 0)
            {
                // Composed frames are mostly empty space between glyphs.
                var run = pixels[i..].IndexOfAnyExcept(0u);
                run = run < 0 ? pixels.Length - i : run;
                indexed.Slice(i, run).Clear();
                i += run - 1;
                continue;
            }

            var color = BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(raw) : raw;
            if ((color & 0xFF) == 0)
            {
                indexed[i] = 0;
                continue;
            }

            // Neighboring pixels usually share a color. A visible color is never 0, so the first one always misses.
            if (color != lastColor)
            {
                lastIndex = Lookup(color, ref count);
                lastColor = color;
            }

            indexed[i] = lastIndex;
        }

        return count;
    }

    /// <summary>Gets the palette entries filled by the last <see cref="Quantize"/>.</summary>
    /// <param name="count">The entry count it returned.</param>
    /// <returns>The RGBA palette entries.</returns>
    internal ReadOnlySpan<uint> Palette(int count) => _palette.AsSpan(0, count);

    /// <summary>Quantizes, run-length encodes, and writes one composed frame as a display set.</summary>
    /// <param name="stream">The output stream.</param>
    /// <param name="pts90">Presentation timestamp in 90kHz ticks.</param>
    /// <param name="videoWidth">Full video frame width.</param>
    /// <param name="videoHeight">Full video frame height.</param>
    /// <param name="rgba">The composed RGBA object bitmap.</param>
    /// <param name="objectX">Object X position on screen.</param>
    /// <param name="objectY">Object Y position on screen.</param>
    /// <param name="objectWidth">Object bitmap width.</param>
    /// <param name="objectHeight">Object bitmap height.</param>
    /// <param name="compositionNumber">Sequence number for this composition.</param>
    internal void WriteDisplaySet(
        Stream stream,
        long pts90,
        int videoWidth,
        int videoHeight,
        ReadOnlySpan<byte> rgba,
        int objectX,
        int objectY,
        int objectWidth,
        int objectHeight,
        ushort compositionNumber)
    {
        var pixels = objectWidth * objectHeight;
        if (_indexed.Length < pixels)
        {
            _indexed = new byte[pixels];
        }

        var indexed = _indexed.AsSpan(0, pixels);
        var count = Quantize(rgba, indexed);
        var capacity = PgsEncoder.GetMaxRleLength(objectWidth, objectHeight);
        if (_rle.Length < capacity)
        {
            _rle = new byte[capacity];
        }

        var length = PgsEncoder.RleEncode(indexed, objectWidth, objectHeight, _rle);
        PgsEncoder.WriteDisplaySet(
            stream,
            pts90,
            videoWidth,
            videoHeight,
            _rle.AsSpan(0, length),
            Palette(count),
            objectX,
            objectY,
            objectWidth,
            objectHeight,
            compositionNumber);
    }

    private static int[] CreateLaneIndexes()
    {
        var lanes = new int[Vector<int>.Count];
        for (var i = 0; i < lanes.Length; i++)
        {
            lanes[i] = i;
        }

        return lanes;
    }

    private static int Hash(uint color, int bits) => (int)((color * 0x9E3779B1u) >> (32 - bits));

    private byte Lookup(uint color, ref int count)
    {
        const int Mask = (1 << PaletteTableBits) - 1;
        for (var slot = Hash(color, PaletteTableBits); ; slot = (slot + 1) & Mask)
        {
            var stored = _tableColors[slot];
            if (stored == color)
            {
                return _tableIndexes[slot];
            }

            if (stored != 0)
            {
                continue;
            }

            if (count == MaxPaletteColors)
            {
                return FindClosestColor(color);
            }

            var index = (byte)count;
            _tableColors[slot] = color;
            _tableIndexes[slot] = index;
            _palette[count] = color;
            if (++count == MaxPaletteColors)
            {
                SplitPaletteChannels();
            }

            return index;
        }
    }

    private void SplitPaletteChannels()
    {
        for (var i = 0; i < MaxPaletteColors; i++)
        {
            var color = _palette[i];
            _red[i] = (byte)(color >> 24);
            _green[i] = (byte)(color >> 16);
            _blue[i] = (byte)(color >> 8);
            _alpha[i] = (byte)color;
        }
    }

    private byte FindClosestColor(uint color)
    {
        var slot = Hash(color, OverflowCacheBits);
        if (_overflowFrames[slot] == _frame && _overflowColors[slot] == color)
        {
            return _overflowIndexes[slot];
        }

        var closest = FindClosestVectorized(color);
        _overflowFrames[slot] = _frame;
        _overflowColors[slot] = color;
        _overflowIndexes[slot] = closest;
        return closest;
    }

    // Vector<int> is exact on every platform; without hardware support it is only slower.
    private byte FindClosestVectorized(uint color)
    {
        var red = new Vector<int>((byte)(color >> 24));
        var green = new Vector<int>((byte)(color >> 16));
        var blue = new Vector<int>((byte)(color >> 8));
        var alpha = new Vector<int>((byte)color);
        var lanes = new Vector<int>(_laneIndexes);
        var step = new Vector<int>(Vector<int>.Count);
        var bestDistances = new Vector<int>(int.MaxValue);
        var bestIndexes = Vector<int>.Zero;

        // Each lane keeps its earliest index at its smallest distance, so the overall earliest wins below.
        for (var i = 0; i < MaxPaletteColors; i += Vector<int>.Count)
        {
            var dr = new Vector<int>(_red, i) - red;
            var dg = new Vector<int>(_green, i) - green;
            var db = new Vector<int>(_blue, i) - blue;
            var da = new Vector<int>(_alpha, i) - alpha;
            var distances = (dr * dr) + (dg * dg) + (db * db) + (da * da);
            var closer = Vector.LessThan(distances, bestDistances);
            bestDistances = Vector.ConditionalSelect(closer, distances, bestDistances);
            bestIndexes = Vector.ConditionalSelect(closer, lanes, bestIndexes);
            lanes += step;
        }

        var minDistance = int.MaxValue;
        var closest = int.MaxValue;
        for (var lane = 0; lane < Vector<int>.Count; lane++)
        {
            var distance = bestDistances[lane];
            if (distance < minDistance || (distance == minDistance && bestIndexes[lane] < closest))
            {
                minDistance = distance;
                closest = bestIndexes[lane];
            }
        }

        return (byte)closest;
    }
}
