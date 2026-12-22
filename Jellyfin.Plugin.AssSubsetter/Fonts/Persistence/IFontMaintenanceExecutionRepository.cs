using System;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

/// <summary>Provides the durable queue, candidate lifecycle, read views and retention needed by maintenance task execution.</summary>
public interface IFontMaintenanceExecutionRepository : IFontManagementReader, IFontOperationRepository, IFontRenameRepository
{
    /// <summary>Opens the catalog and brings its schema up to date, replacing a damaged catalog with an empty one.</summary>
    /// <param name="cancellationToken">A token that cancels initialization.</param>
    /// <returns><see langword="true"/> when a damaged catalog was set aside, which also drops every queued request.</returns>
    Task<bool> InitializeAsync(CancellationToken cancellationToken);

    /// <summary>Deletes superseded inventory and abandoned staged inventory that have no retained report.</summary>
    /// <param name="publishedGenerationRetentionCount">Number of recent published generations to keep; zero retains them all.</param>
    /// <param name="abandonedBeforeUtc">Building generations created before this UTC instant can be removed.</param>
    /// <param name="progress">Reports completed generation deletions from zero through one hundred.</param>
    /// <param name="cancellationToken">Cancels pruning between generations or during a deletion.</param>
    /// <returns>The number of inventory generations removed.</returns>
    Task<int> PruneObsoleteGenerationsAsync(int publishedGenerationRetentionCount, DateTimeOffset abandonedBeforeUtc, IProgress<double>? progress, CancellationToken cancellationToken);

    /// <summary>Retains the newest completed analysis batches and batches required by active work.</summary>
    /// <param name="retentionCount">Number of newest results to retain; zero retains all results.</param>
    /// <param name="cancellationToken">A token that cancels pruning.</param>
    /// <returns>The number of reports deleted.</returns>
    Task<int> PruneAnalysisBatchesAsync(int retentionCount, CancellationToken cancellationToken);

    /// <summary>Optimizes query statistics and reclaims unused catalog space when practical.</summary>
    /// <param name="cancellationToken">Cancels the maintenance operation between SQLite commands.</param>
    /// <returns>The bytes reclaimed from the main database and any reason compaction was deferred.</returns>
    Task<(long ReclaimedBytes, string? DeferredReason)> OptimizeDatabaseAsync(CancellationToken cancellationToken);
}
