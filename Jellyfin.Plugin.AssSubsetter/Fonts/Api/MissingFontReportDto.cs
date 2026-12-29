using System;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Api;

/// <summary>Describes the latest missing-font report, one page of its fonts, and the progress of a running check.</summary>
/// <param name="IsRunning">Whether a check is running.</param>
/// <param name="CheckedVideoCount">The number of videos the running check has finished.</param>
/// <param name="TotalVideoCount">The number of videos the running check covers; zero until they are listed.</param>
/// <param name="HasFailed">Whether the latest check stopped on an error.</param>
/// <param name="GeneratedUtc">When the report was made, or <see langword="null"/> when there is none.</param>
/// <param name="IsStale">Whether the font library or the subtitle mode changed after the report was made.</param>
/// <param name="SubtitleCount">The number of subtitles the report covers.</param>
/// <param name="UnreadableSubtitleCount">The number of subtitles that could not be read.</param>
/// <param name="AffectedVideoCount">The number of videos with at least one listed font.</param>
/// <param name="Fonts">The requested page of fonts.</param>
public sealed record MissingFontReportDto(
    bool IsRunning,
    int CheckedVideoCount,
    int TotalVideoCount,
    bool HasFailed,
    DateTimeOffset? GeneratedUtc,
    bool IsStale,
    int SubtitleCount,
    int UnreadableSubtitleCount,
    int AffectedVideoCount,
    PagedResult<MissingFontDto> Fonts);
