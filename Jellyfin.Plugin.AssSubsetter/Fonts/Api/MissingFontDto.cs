using System.Collections.Generic;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Api;

/// <summary>Describes a font that subtitles ask for and the library lacks, or one that lacks characters.</summary>
/// <param name="FontName">The family name the subtitles ask for.</param>
/// <param name="IsFound">Whether the library has the font but the font lacks characters.</param>
/// <param name="Characters">The first characters that cannot be drawn, as Unicode scalar values.</param>
/// <param name="CharacterCount">The number of all characters that cannot be drawn.</param>
/// <param name="MatchedPaths">The font files that lack the characters, for administrator review only.</param>
/// <param name="VideoCount">The number of affected videos.</param>
public sealed record MissingFontDto(string FontName, bool IsFound, IReadOnlyList<uint> Characters, int CharacterCount, IReadOnlyList<string> MatchedPaths, int VideoCount);
