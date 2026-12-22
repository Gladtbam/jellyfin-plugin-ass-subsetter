using System;
using System.Collections;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>
/// The characters a Face maps, as one bit each in pages of 256, listed as sorted ranges with a gap between any two.
/// </summary>
/// <remarks>
/// The characters of a national CJK standard lie scattered over the Han block, so a list of their ranges takes about
/// 26 KB for a Face. In pages they take about 1 KB, as most of a library's Faces cover the same few standards and
/// <see cref="CoveragePages"/> keeps each page they share once.
/// </remarks>
[CollectionBuilder(typeof(UnicodeRangeCollection), nameof(Create))]
[JsonConverter(typeof(UnicodeRangeCollectionConverter))]
public sealed class UnicodeRangeCollection : IReadOnlyCollection<UnicodeRange>
{
    /// <summary>The number of 64-bit words in a page.</summary>
    internal const int PageWords = 4;

    private const uint LastCharacter = 0x10FFFF;

    // The upper bits of the characters on each page, ascending, and the pages, none of which is empty.
    private readonly ushort[] _numbers;
    private readonly ulong[][] _pages;

    private UnicodeRangeCollection(ushort[] numbers, ulong[][] pages, int rangeCount)
    {
        _numbers = numbers;
        _pages = pages;
        Count = rangeCount;
    }

    /// <summary>Gets the set of no characters.</summary>
    public static UnicodeRangeCollection Empty { get; } = new([], [], 0);

    /// <summary>Gets the number of ranges.</summary>
    public int Count { get; }

    /// <summary>Gets the number of characters.</summary>
    internal int CharacterCount
    {
        get
        {
            var count = 0;
            foreach (var page in _pages)
            {
                foreach (var word in page)
                {
                    count += BitOperations.PopCount(word);
                }
            }

            return count;
        }
    }

    /// <summary>Creates a set that shares its pages with no other.</summary>
    /// <param name="ranges">Sorted, disjoint ranges.</param>
    /// <returns>The set.</returns>
    public static UnicodeRangeCollection Create(ReadOnlySpan<UnicodeRange> ranges) => Create(ranges, new CoveragePages());

    /// <inheritdoc/>
    public IEnumerator<UnicodeRange> GetEnumerator()
    {
        // The open range, which the next word may continue; its end is exclusive.
        uint start = 0;
        uint end = 0;
        for (var index = 0; index < _pages.Length; index++)
        {
            for (var word = 0; word < PageWords; word++)
            {
                var bits = _pages[index][word];
                var first = ((uint)_numbers[index] << 8) + ((uint)word * 64);
                while (bits != 0)
                {
                    var skipped = BitOperations.TrailingZeroCount(bits);
                    var length = BitOperations.TrailingZeroCount(~(bits >> skipped));
                    if (first + skipped != end)
                    {
                        if (end > start)
                        {
                            yield return new UnicodeRange(start, end - 1);
                        }

                        start = first + (uint)skipped;
                    }

                    end = first + (uint)(skipped + length);
                    bits = skipped + length == 64 ? 0 : bits >> (skipped + length) << (skipped + length);
                }
            }
        }

        if (end > start)
        {
            yield return new UnicodeRange(start, end - 1);
        }
    }

    /// <inheritdoc/>
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>Creates a set.</summary>
    /// <param name="ranges">Sorted, disjoint ranges.</param>
    /// <param name="pages">The pages the set shares with the other sets created with them.</param>
    /// <returns>The set.</returns>
    internal static UnicodeRangeCollection Create(ReadOnlySpan<UnicodeRange> ranges, CoveragePages pages)
    {
        ArgumentNullException.ThrowIfNull(pages);
        if (ranges.IsEmpty)
        {
            return Empty;
        }

        var numbers = new List<ushort>();
        var shared = new List<ulong[]>();
        Span<ulong> page = stackalloc ulong[PageWords];
        page.Clear();
        var number = ranges[0].Start >> 8;
        var count = 0;
        var previousEnd = uint.MaxValue;
        foreach (var range in ranges)
        {
            if (range.Start > range.End || range.End > LastCharacter || (count > 0 && range.Start <= previousEnd))
            {
                throw new ArgumentException("The ranges must be sorted, disjoint and within Unicode.", nameof(ranges));
            }

            // Ranges that touch are listed as one.
            count += count > 0 && range.Start == previousEnd + 1 ? 0 : 1;
            previousEnd = range.End;
            for (var word = range.Start >> 6; word <= range.End >> 6; word++)
            {
                if (word >> 2 != number)
                {
                    numbers.Add((ushort)number);
                    shared.Add(pages.Share(page));
                    page.Clear();
                    number = word >> 2;
                }

                var low = Math.Max(range.Start, word << 6) & 63;
                var high = Math.Min(range.End, (word << 6) + 63) & 63;
                page[(int)(word & 3)] |= (ulong.MaxValue >> (int)(63 - high + low)) << (int)low;
            }
        }

        numbers.Add((ushort)number);
        shared.Add(pages.Share(page));
        return new UnicodeRangeCollection([.. numbers], [.. shared], count);
    }

    /// <summary>Determines whether the set has a character.</summary>
    /// <param name="character">The character.</param>
    /// <returns><see langword="true"/> when it does.</returns>
    internal bool Contains(uint character)
    {
        if (character > LastCharacter)
        {
            return false;
        }

        var index = Array.BinarySearch(_numbers, (ushort)(character >> 8));
        return index >= 0 && Has(_pages[index], character);
    }

    /// <summary>Counts the characters of a text that the set has.</summary>
    /// <param name="characters">Distinct characters in ascending order.</param>
    /// <returns>The number of them in the set.</returns>
    internal int CountOf(ReadOnlySpan<uint> characters)
    {
        // Goes through the pages the set and the text have in common.
        var count = 0;
        var index = 0;
        while (!characters.IsEmpty)
        {
            var number = characters[0] >> 8;
            while (index < _numbers.Length && _numbers[index] < number)
            {
                index++;
            }

            if (index == _numbers.Length)
            {
                break;
            }

            if (_numbers[index] > number)
            {
                var next = characters.BinarySearch((uint)_numbers[index] << 8);
                characters = characters[(next < 0 ? ~next : next)..];
                continue;
            }

            var page = _pages[index];
            var read = 0;
            while (read < characters.Length && characters[read] >> 8 == number)
            {
                count += Has(page, characters[read]) ? 1 : 0;
                read++;
            }

            characters = characters[read..];
        }

        return count;
    }

    private static bool Has(ulong[] page, uint character) => ((page[(int)(character >> 6) & 3] >> (int)(character & 63)) & 1) != 0;
}
