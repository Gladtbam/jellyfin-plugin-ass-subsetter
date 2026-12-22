using System.Collections.Generic;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>
/// An inclusive, normalized Unicode scalar-value range covered by a font Face.
/// </summary>
/// <param name="Start">The first covered scalar value.</param>
/// <param name="End">The last covered scalar value.</param>
public readonly record struct UnicodeRange(uint Start, uint End)
{
    /// <summary>Determines whether recorded coverage includes a character.</summary>
    /// <param name="ranges">Sorted, disjoint coverage ranges.</param>
    /// <param name="character">The character.</param>
    /// <returns><see langword="true"/> when the character is covered.</returns>
    internal static bool Covers(IReadOnlyList<UnicodeRange> ranges, uint character)
    {
        var low = 0;
        var high = ranges.Count - 1;
        while (low <= high)
        {
            var middle = low + ((high - low) / 2);
            var range = ranges[middle];
            if (character < range.Start)
            {
                high = middle - 1;
            }
            else if (character > range.End)
            {
                low = middle + 1;
            }
            else
            {
                return true;
            }
        }

        return false;
    }
}
