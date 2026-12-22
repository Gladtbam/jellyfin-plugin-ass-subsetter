using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

/// <summary>
/// The shared font store: everything the scanner, the analyzer and maintenance write, on top of the narrower views that
/// other consumers request. All capabilities are backed by the same repository instance.
/// </summary>
public interface IFontRepository : IFontAnalysisEvidenceRepository, IFontMaintenanceExecutionRepository
{
    /// <summary>Creates an unpublished inventory generation.</summary>
    /// <param name="input">The complete scan input.</param>
    /// <param name="changeReasons">Reasons for replacing the current publication.</param>
    /// <param name="cancellationToken">A token that cancels generation creation.</param>
    /// <returns>The new generation identifier.</returns>
    Task<long> BeginGenerationAsync(FontAnalysisInputSnapshot input, IReadOnlyList<string> changeReasons, CancellationToken cancellationToken);

    /// <summary>Writes inventory records into an unpublished generation.</summary>
    /// <param name="generationId">The unpublished generation identifier.</param>
    /// <param name="files">The physical font records to persist.</param>
    /// <param name="cancellationToken">A token that cancels the write.</param>
    /// <returns>A task representing the write.</returns>
    Task WriteInventoryAsync(long generationId, IReadOnlyList<FontFileRecord> files, CancellationToken cancellationToken);

    /// <summary>Loads runtime Faces from the currently published generation.</summary>
    /// <param name="cancellationToken">A token that cancels the query.</param>
    /// <returns>The immutable runtime Face snapshot.</returns>
    Task<IReadOnlyList<RuntimeFontFace>> LoadPublishedRuntimeFacesAsync(CancellationToken cancellationToken);

    /// <summary>Loads runtime Faces for a staged or published generation before publication.</summary>
    /// <param name="generationId">The generation to prepare for publication.</param>
    /// <param name="cancellationToken">Cancels the snapshot query.</param>
    /// <returns>The generation's immutable runtime Face snapshot.</returns>
    Task<IReadOnlyList<RuntimeFontFace>> LoadRuntimeFacesAsync(long generationId, CancellationToken cancellationToken);

    /// <summary>Persists an immutable analysis report and its terminal relationships.</summary>
    /// <param name="batch">The report to persist.</param>
    /// <param name="cancellationToken">A token that cancels the write.</param>
    /// <returns>The persisted report with its generated identifier.</returns>
    /// <param name="preparedCandidates">The complete prepared candidates bound in the same publication transaction.</param>
    Task<AnalysisBatch> PublishAnalysisAsync(AnalysisBatch batch, CancellationToken cancellationToken, FontRenameCandidatePreparation? preparedCandidates = null);

    /// <summary>Marks completed reports for one inventory generation stale.</summary>
    /// <param name="generationId">The superseded inventory generation identifier.</param>
    /// <param name="cancellationToken">A token that cancels the update.</param>
    /// <returns>A task representing the guarded status update.</returns>
    Task MarkAnalysisStaleAsync(long generationId, CancellationToken cancellationToken);

    /// <summary>Persists a new durable maintenance batch.</summary>
    /// <param name="batch">The batch to persist.</param>
    /// <param name="cancellationToken">A token that cancels the write.</param>
    /// <returns>The persisted batch with its generated identifier.</returns>
    Task<MaintenanceBatch> SaveMaintenanceBatchAsync(MaintenanceBatch batch, CancellationToken cancellationToken);

    /// <summary>Updates a durable maintenance batch and upserts the supplied per-file states.</summary>
    /// <param name="batch">The persisted batch carrying its next state and any item rows to upsert.</param>
    /// <param name="cancellationToken">A token that cancels the write.</param>
    /// <returns>A task representing the transactional update.</returns>
    Task UpdateMaintenanceBatchAsync(MaintenanceBatch batch, CancellationToken cancellationToken);

    /// <summary>Imports a manifest-backed maintenance batch after derived database replacement.</summary>
    /// <param name="batch">The durable batch reconstructed from its immutable manifest.</param>
    /// <param name="analysisBatchId">The immutable analysis identity stored in the manifest.</param>
    /// <param name="idempotencyKey">The immutable operation idempotency identity.</param>
    /// <param name="requestJson">The path-free immutable operation payload.</param>
    /// <param name="cancellationToken">A token that cancels the import.</param>
    /// <returns>A task representing idempotent import.</returns>
    Task ImportMaintenanceBatchAsync(
        MaintenanceBatch batch,
        long analysisBatchId,
        string idempotencyKey,
        string requestJson,
        CancellationToken cancellationToken);

    /// <summary>Persists one local inventory or analysis performance sample.</summary>
    /// <param name="sample">The measured phase sample.</param>
    /// <param name="cancellationToken">A token that cancels persistence.</param>
    /// <returns>A task representing the write.</returns>
    Task SavePerformanceSampleAsync(PerformanceSample sample, CancellationToken cancellationToken);
}
