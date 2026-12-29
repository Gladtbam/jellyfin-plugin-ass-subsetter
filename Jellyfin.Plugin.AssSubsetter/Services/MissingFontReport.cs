using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.AssSubsetter.Services;

/// <summary>The fonts and characters the font library lacked for the external ASS subtitles of the media library.</summary>
/// <param name="GeneratedUtc">When the check finished.</param>
/// <param name="SubtitleCount">The number of subtitles that were read.</param>
/// <param name="UnreadableSubtitleCount">The number of subtitles that could not be read.</param>
/// <param name="AffectedVideoCount">The number of videos with at least one such font.</param>
/// <param name="Fonts">Fonts that were not found first, then fonts that lack characters, each by the number of affected videos.</param>
internal sealed record MissingFontReport(DateTimeOffset GeneratedUtc, int SubtitleCount, int UnreadableSubtitleCount, int AffectedVideoCount, IReadOnlyList<MissingFontReport.Font> Fonts)
{
    /// <summary>One font name that some subtitles ask for.</summary>
    /// <param name="FontName">The family name as the first subtitle writes it.</param>
    /// <param name="IsFound">Whether the library has the font but the font lacks characters.</param>
    /// <param name="Characters">The characters that cannot be drawn, in ascending order.</param>
    /// <param name="MatchedPaths">The font files that lack the characters; empty when the font was not found.</param>
    /// <param name="Videos">The affected videos in series and episode order.</param>
    internal sealed record Font(string FontName, bool IsFound, IReadOnlyList<uint> Characters, IReadOnlyList<string> MatchedPaths, IReadOnlyList<Video> Videos);

    /// <summary>One affected video.</summary>
    /// <param name="Id">The Jellyfin item identifier.</param>
    /// <param name="Name">The display name, with the series and episode number for an episode.</param>
    /// <param name="SubtitlePaths">The subtitles of the video that ask for the font.</param>
    internal sealed record Video(Guid Id, string Name, IReadOnlyList<string> SubtitlePaths);
}
