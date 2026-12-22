using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

/// <summary>Provides read-only inventory, report, operation, rename and health views for administration.</summary>
public interface IFontManagementReader : IFontInventoryReader, IFontOperationReader, IFontRenameReader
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

    /// <summary>Returns the newest completed duplicate-analysis report.</summary>
    /// <param name="cancellationToken">A token that cancels the query.</param>
    /// <returns>The newest complete report, or <see langword="null"/>.</returns>
    Task<AnalysisBatch?> GetLatestCompleteAnalysisAsync(CancellationToken cancellationToken);

    /// <summary>Reads the current publication and completed batch metadata from one database snapshot.</summary>
    /// <param name="validateFaceScores">Checks that the report's saved Face scores can be read before reusing it.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The published generation, its latest completed batch, and saved input. A missing or invalid batch has no identifier or evidence version.</returns>
    Task<(long? GenerationId, long? BatchId, int? EvidenceVersion, FontAnalysisInputSnapshot? Input)> GetPublishedAnalysisForReuseAsync(
        bool validateFaceScores, CancellationToken cancellationToken);

    /// <summary>Loads one immutable duplicate-analysis report by identifier.</summary>
    /// <param name="batchId">The persisted analysis batch identifier.</param>
    /// <param name="cancellationToken">A token that cancels the query.</param>
    /// <returns>The report, or <see langword="null"/> when it does not exist.</returns>
    Task<AnalysisBatch?> GetAnalysisBatchAsync(long batchId, CancellationToken cancellationToken);

    /// <summary>Loads a durable maintenance batch.</summary>
    /// <param name="batchId">The persisted batch identifier.</param>
    /// <param name="cancellationToken">A token that cancels the query.</param>
    /// <returns>The batch, or <see langword="null"/> when it does not exist.</returns>
    Task<MaintenanceBatch?> GetMaintenanceBatchAsync(long batchId, CancellationToken cancellationToken);

    /// <summary>Loads the durable maintenance batch assigned to an immutable operation request.</summary>
    /// <param name="operationRequestId">The immutable operation request identifier.</param>
    /// <param name="cancellationToken">A token that cancels the query.</param>
    /// <returns>The batch, or <see langword="null"/> when the request has not started one.</returns>
    Task<MaintenanceBatch?> GetMaintenanceBatchByOperationRequestAsync(long operationRequestId, CancellationToken cancellationToken);

    /// <summary>Loads the latest quarantine state per source path across operation batches.</summary>
    /// <param name="offset">The zero-based row offset.</param>
    /// <param name="pageSize">The bounded page size.</param>
    /// <param name="statuses">The item states included in this view.</param>
    /// <param name="includeStopped">
    ///     Whether the view lists stopped items: items left pending, staged, promoted or cancelled by a quarantine request
    ///     that is no longer pending or running. Such an item never matches <paramref name="statuses"/>.
    /// </param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The matching items and exact total count.</returns>
    Task<FontRepositoryPage<QuarantineItemRecord>> LoadQuarantineItemPageAsync(long offset, int pageSize, IReadOnlySet<QuarantineItemStatus> statuses, bool includeStopped, CancellationToken cancellationToken);

    /// <summary>Returns an administrator-facing database health snapshot.</summary>
    /// <param name="cancellationToken">A token that cancels the query.</param>
    /// <returns>The current database health snapshot.</returns>
    Task<FontDatabaseHealth> GetDatabaseHealthAsync(CancellationToken cancellationToken);

    /// <summary>Loads the newest local performance samples.</summary>
    /// <param name="maximumCount">The maximum number of samples to return.</param>
    /// <param name="cancellationToken">A token that cancels the query.</param>
    /// <returns>The samples ordered newest first.</returns>
    Task<IReadOnlyList<PerformanceSample>> LoadRecentPerformanceSamplesAsync(int maximumCount, CancellationToken cancellationToken);
}
