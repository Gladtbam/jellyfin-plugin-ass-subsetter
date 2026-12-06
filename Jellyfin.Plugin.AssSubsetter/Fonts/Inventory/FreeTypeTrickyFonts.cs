using System;
using System.Linq;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>
///     The fonts FreeType calls "tricky": their glyphs are assembled by their hinting programs, so FreeType runs those
///     programs even when libass asks for no hinting, and without them the strokes land in the wrong places.
/// </summary>
/// <remarks>
///     FreeType recognises them by a family name that contains one of these names (tt_check_trickyness_family in
///     src/truetype/ttobjs.c), or by the checksums of their cvt, fpgm and prep tables.
/// </remarks>
internal static class FreeTypeTrickyFonts
{
    /// <summary>
    ///     The name a font that needs its hinting programs, but is not one FreeType knows, carries in the family name
    ///     FreeType reads, so that FreeType runs them as well: a DynaLab name from the list, like the old fonts that need it.
    /// </summary>
    internal const string BorrowedName = "DFKaiShu";

    private static readonly string[] _familyNames =
    [
        "cpop", "DFGirl-W6-WIN-BF", "DFGothic-EB", "DFGyoSho-Lt", "DFHei", "DFHSGothic-W5", "DFHSMincho-W3",
        "DFHSMincho-W7", "DFKaiSho-SB", "DFKaiShu", "DFKai-SB", "DFMing", "DLC", "HuaTianKaiTi?", "HuaTianSongTi?",
        "Ming(for ISO10646)", "MingLiU", "MingMedium", "PMingLiU", "MingLi43"
    ];

    /// <summary>Finds the name FreeType recognises in a family name: a case-sensitive substring, as FreeType matches it.</summary>
    /// <param name="familyName">The family name.</param>
    /// <returns>The first matching name, or <see langword="null"/>.</returns>
    internal static string? Match(string? familyName)
    {
        if (string.IsNullOrEmpty(familyName))
        {
            return null;
        }

        foreach (var name in _familyNames)
        {
            if (familyName.Contains(name, StringComparison.Ordinal))
            {
                return name;
            }
        }

        return null;
    }

    /// <summary>Finds the name FreeType recognises among a Face's family names.</summary>
    /// <param name="face">The Face.</param>
    /// <returns>The first matching name, or <see langword="null"/>.</returns>
    internal static string? Match(RuntimeFontFace face)
    {
        // FreeType compares the one family name it picks for the Face, which may be any of these.
        return Match(face.FamilyName)
            ?? face.NameRecords.Where(record => record.NameId is 1 or 16).Select(record => Match(record.Value)).FirstOrDefault(name => name is not null);
    }

    /// <summary>
    ///     Whether a name can follow a renamed family in a script: a \fn name ends at a backslash, and an opening
    ///     parenthesis would read as tag arguments.
    /// </summary>
    /// <param name="name">A name <see cref="Match(string)"/> returned.</param>
    /// <returns>Whether the name has only ASCII letters, digits and hyphens.</returns>
    internal static bool CanFollowFamilyName(string name) => name.All(character => char.IsAsciiLetterOrDigit(character) || character == '-');
}
