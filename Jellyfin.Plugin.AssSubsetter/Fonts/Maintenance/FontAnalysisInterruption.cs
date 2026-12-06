using System;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

/// <summary>An analysis that the previous process left running.</summary>
/// <param name="RequestId">The interrupted analysis request.</param>
/// <param name="Kind">The request kind.</param>
/// <param name="Stage">The last stage the analysis entered.</param>
/// <param name="StartedUtc">When the analysis started.</param>
/// <param name="Abnormal">Whether the process died without beginning a clean shutdown.</param>
/// <param name="ConsecutiveAbnormalExits">The analyses in a row, this one included, that ended with the process dying.</param>
public sealed record FontAnalysisInterruption(
    long RequestId,
    FontOperationKind Kind,
    string Stage,
    DateTimeOffset StartedUtc,
    bool Abnormal,
    int ConsecutiveAbnormalExits)
{
    /// <summary>Gets a value indicating whether analyses keep taking the process down, so startup must not queue another.</summary>
    public bool StopsAutomaticAnalysis => Abnormal && ConsecutiveAbnormalExits >= FontAnalysisRunJournal.AbnormalExitLimit;
}
