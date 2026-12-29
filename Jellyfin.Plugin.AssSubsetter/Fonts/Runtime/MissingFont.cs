using System.Collections.Generic;
using System.Globalization;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Runtime;

/// <summary>A font request of a subtitle that the library cannot fully draw.</summary>
/// <param name="FontName">The family name the subtitle asks for.</param>
/// <param name="MatchedPath">The font file that was matched but lacks the characters, or <see langword="null"/> when no font matched.</param>
/// <param name="Characters">The visible characters that cannot be drawn, in ascending order; never empty.</param>
internal sealed record MissingFont(string FontName, string? MatchedPath, IReadOnlyList<uint> Characters)
{
    /// <summary>Whether a character leaves a visible gap when its glyph is missing, unlike spaces and control characters.</summary>
    /// <param name="character">The Unicode scalar value.</param>
    /// <returns>Whether the character is drawn.</returns>
    internal static bool IsVisible(uint character)
        => !IsVariationSelector(character) && CharUnicodeInfo.GetUnicodeCategory((int)character) is not (
            UnicodeCategory.Control
            or UnicodeCategory.Format
            or UnicodeCategory.Surrogate
            or UnicodeCategory.SpaceSeparator
            or UnicodeCategory.LineSeparator
            or UnicodeCategory.ParagraphSeparator);

    private static bool IsVariationSelector(uint character) => character is (>= 0xFE00 and <= 0xFE0F) or (>= 0xE0100 and <= 0xE01EF);
}
