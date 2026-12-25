using System.Text;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>Normalizes names read from fonts and subtitles, which can hold any character.</summary>
internal static class FontNameText
{
    // .NET refuses to normalize text with this noncharacter, as it does text with an unpaired surrogate.
    private const int ReversedByteOrderMark = 0xfffe;

    /// <summary>
    /// Applies the Unicode compatibility composition names are compared by. What cannot be normalized, U+FFFE and
    /// unpaired surrogates, is read as U+FFFD, so one odd name neither stops a scan nor fails a subtitle.
    /// </summary>
    /// <param name="value">The name.</param>
    /// <returns>The name in normalization form KC.</returns>
    internal static string ToCompatibilityForm(string value)
    {
        var text = IsNormalizable(value) ? value : Replace(value);
        return text.IsNormalized(NormalizationForm.FormKC) ? text : text.Normalize(NormalizationForm.FormKC);
    }

    /// <summary>Reports whether .NET can normalize a text, which it refuses when it holds U+FFFE or an unpaired surrogate.</summary>
    /// <param name="value">The text.</param>
    /// <returns>Whether the text can be normalized.</returns>
    internal static bool IsNormalizable(string value)
    {
        for (var position = 0; position < value.Length;)
        {
            if (!Rune.TryGetRuneAt(value, position, out var rune) || rune.Value == ReversedByteOrderMark)
            {
                return false;
            }

            position += rune.Utf16SequenceLength;
        }

        return true;
    }

    private static string Replace(string value)
    {
        var result = new StringBuilder(value.Length);

        // Enumerating runes already reads an unpaired surrogate as U+FFFD.
        foreach (var rune in value.EnumerateRunes())
        {
            result.Append((rune.Value == ReversedByteOrderMark ? Rune.ReplacementChar : rune).ToString());
        }

        return result.ToString();
    }
}
