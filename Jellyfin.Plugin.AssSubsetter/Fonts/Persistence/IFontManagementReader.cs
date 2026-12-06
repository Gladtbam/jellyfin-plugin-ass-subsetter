using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

/// <summary>Provides read-only inventory, report, operation, rename and health views for administration.</summary>
public interface IFontManagementReader : IFontInventoryReader, IFontAnalysisReader, IFontMaintenanceReader, IFontDiagnosticsReader, IFontOperationReader, IFontRenameReader
{
    /// <summary>Counts the files and Faces in the published inventory.</summary>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The file and Face totals from one database snapshot.</returns>
    Task<(long FileCount, long FaceCount)> GetPublishedInventoryCountsAsync(CancellationToken cancellationToken);

    /// <summary>Reads the published generation and its current analysis identity.</summary>
    /// <param name="includeInput">Whether to include the inventory's saved analysis input.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The generation, latest completed analysis identifier and optional saved input from one database snapshot.</returns>
    Task<(long? GenerationId, long? LatestAnalysisId, FontAnalysisInputSnapshot? Input)> GetPublishedAnalysisStateAsync(bool includeInput, CancellationToken cancellationToken);

    /// <summary>Reads the latest complete report's summary and counts distinct candidate files.</summary>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The summary and candidate count, or null before a completed publication.</returns>
    Task<(AnalysisBatchSummary Summary, long EligibleQuarantineCount)?> GetLatestCompleteAnalysisSummaryAsync(CancellationToken cancellationToken);

    /// <summary>Reads a page of analysis summaries and its total count.</summary>
    /// <param name="offset">The zero-based row offset.</param>
    /// <param name="pageSize">The bounded number of reports to load.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The requested page and total count.</returns>
    Task<FontRepositoryPage<AnalysisBatchSummary>> LoadAnalysisSummaryPageAsync(long offset, int pageSize, CancellationToken cancellationToken);

    /// <summary>Loads one group's displayed members, their files, and their pair relations.</summary>
    /// <param name="analysisBatchId">The owning report identifier.</param>
    /// <param name="groupId">The persisted group identifier.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The group detail, or null if the group does not belong to the report.</returns>
    Task<(DuplicateGroupSummary Group, IReadOnlyList<FontFileRecord> Files, IReadOnlyList<FontRelationRecord> Relations)?> GetDuplicateGroupDetailAsync(
        long analysisBatchId, long groupId, CancellationToken cancellationToken);

    internal Task<TResult> ReadReportAsync<TResult>(
        long? analysisBatchId, Func<FontReportSnapshot?, Task<TResult>> readPage, CancellationToken cancellationToken)
        => FontReportSnapshot.ReadFromRepositoryAsync(this, analysisBatchId, readPage, cancellationToken);

    /// <summary>Finds the files that a new quarantine request must not select again.</summary>
    /// <param name="fileIds">The physical-file identifiers to check.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>
    /// The identifiers that have a quarantine item still in progress or still holding a copy, or that a pending or running
    /// quarantine request already selects.
    /// </returns>
    Task<IReadOnlyList<long>> LoadActiveQuarantineFileIdsAsync(IReadOnlyCollection<long> fileIds, CancellationToken cancellationToken);

    /// <summary>Reads one analysis report's summary without its groups, relations or scores.</summary>
    /// <param name="analysisBatchId">The persisted report identifier.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The summary, or null when the report does not exist.</returns>
    Task<AnalysisBatchSummary?> GetAnalysisSummaryAsync(long analysisBatchId, CancellationToken cancellationToken);

    /// <summary>Reads the distinct files that one report marks as quarantine candidates.</summary>
    /// <param name="analysisBatchId">The persisted report identifier.</param>
    /// <param name="fileIds">Limits the result to these files, or null for every candidate.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The candidate physical-file identifiers in ascending order.</returns>
    Task<IReadOnlyList<long>> LoadQuarantineCandidateFileIdsAsync(long analysisBatchId, IReadOnlyCollection<long>? fileIds, CancellationToken cancellationToken);

    /// <summary>Reads the newest pending or running operation requests without their request payloads.</summary>
    /// <param name="kinds">The operation kinds to include, or null for every kind.</param>
    /// <param name="maximumCount">The maximum number of requests, from 1 through <see cref="FontPageLimits.MaximumPageSize"/>.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The active requests, newest first, each with an empty <see cref="OperationRequest.RequestJson"/>.</returns>
    Task<IReadOnlyList<OperationRequest>> LoadActiveOperationRequestsAsync(IReadOnlySet<FontOperationKind>? kinds, int maximumCount, CancellationToken cancellationToken);
}
