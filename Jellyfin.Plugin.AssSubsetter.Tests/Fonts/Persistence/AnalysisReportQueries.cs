using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Persistence;

internal static class AnalysisReportQueries
{
    /// <summary>Loads the whole latest completed report, which the plugin itself only ever reads in parts.</summary>
    public static async Task<AnalysisBatch?> GetLatestCompleteAnalysisAsync(this IFontManagementReader reader, CancellationToken cancellationToken)
        => await reader.GetLatestCompleteAnalysisSummaryAsync(cancellationToken) is { } latest
            ? await reader.GetAnalysisBatchAsync(latest.Summary.Id, cancellationToken)
            : null;
}
