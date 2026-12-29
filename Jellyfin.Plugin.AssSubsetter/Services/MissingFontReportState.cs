namespace Jellyfin.Plugin.AssSubsetter.Services;

/// <summary>The latest report and the progress of the check that will replace it.</summary>
/// <param name="IsRunning">Whether a check is running.</param>
/// <param name="CheckedVideoCount">The number of videos the running check has finished.</param>
/// <param name="TotalVideoCount">The number of videos the running check covers; zero until they are listed.</param>
/// <param name="HasFailed">Whether the latest check stopped on an error, which leaves the previous report in place.</param>
/// <param name="Report">The latest finished report, or <see langword="null"/> when none finished since the server started.</param>
/// <param name="IsStale">Whether the font library or the subtitle mode changed after the report was made.</param>
internal sealed record MissingFontReportState(bool IsRunning, int CheckedVideoCount, int TotalVideoCount, bool HasFailed, MissingFontReport? Report, bool IsStale);
