using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Microsoft.EntityFrameworkCore;
using static Jellyfin.Plugin.AssSubsetter.Fonts.Persistence.FontDatabaseRows;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

/// <content>Maintenance records and typed projections for durable item history.</content>
public sealed partial class SqliteFontRepository
{
    // A quarantine item in these states holds the only copy of its font, or is putting it back.
    private static readonly int[] _heldQuarantineStatuses = [(int)QuarantineItemStatus.Quarantined, (int)QuarantineItemStatus.Restoring];

    // A quarantine item in these states is in progress only while its quarantine request is still pending or running. Once
    // the request ended (cancelled, failed, or interrupted and closed at startup), the request no longer carries it: its
    // source font is still in its folder, so the file may be selected again, and the item is shown as stopped instead of
    // waiting forever. Recovery may still finish a staged or promoted copy at the next startup or analysis; the item then
    // becomes quarantined and holds the file again.
    private static readonly int[] _inFlightQuarantineStatuses =
    [
        (int)QuarantineItemStatus.Pending, (int)QuarantineItemStatus.Staged, (int)QuarantineItemStatus.Promoted,
        (int)QuarantineItemStatus.Cancelled
    ];

    private static readonly int[] _settledQuarantineStatuses = [(int)QuarantineItemStatus.Restored, (int)QuarantineItemStatus.Purged];

    /// <summary>Loads a durable maintenance batch.</summary>
    /// <param name="batchId">The persisted batch identifier.</param>
    /// <param name="cancellationToken">A token that cancels the query.</param>
    /// <returns>The batch, or <see langword="null"/> when it does not exist.</returns>
    public async Task<MaintenanceBatch?> GetMaintenanceBatchAsync(long batchId, CancellationToken cancellationToken)
    {
        var context = await _database.OpenContextAsync(cancellationToken).ConfigureAwait(false);
        await using var scope = context.ConfigureAwait(false);
        var transaction = await BeginReadSnapshotAsync(context, cancellationToken).ConfigureAwait(false);
        await using var transactionScope = transaction.ConfigureAwait(false);
        MaintenanceBatchRow? row = await context.Set<MaintenanceBatchRow>().SingleOrDefaultAsync(row => row.Id == batchId, cancellationToken).ConfigureAwait(false);
        return row is null ? null : (await LoadMaintenanceRecordsAsync(context, [row], cancellationToken).ConfigureAwait(false))[0];
    }

    /// <summary>Loads the durable maintenance batch assigned to an immutable operation request.</summary>
    /// <param name="operationRequestId">The immutable operation request identifier.</param>
    /// <param name="cancellationToken">A token that cancels the query.</param>
    /// <returns>The batch, or <see langword="null"/> when the request has not started one.</returns>
    public async Task<MaintenanceBatch?> GetMaintenanceBatchByOperationRequestAsync(long operationRequestId, CancellationToken cancellationToken)
    {
        var context = await _database.OpenContextAsync(cancellationToken).ConfigureAwait(false);
        await using var scope = context.ConfigureAwait(false);
        var transaction = await BeginReadSnapshotAsync(context, cancellationToken).ConfigureAwait(false);
        await using var transactionScope = transaction.ConfigureAwait(false);
        MaintenanceBatchRow? row = await context.Set<MaintenanceBatchRow>().SingleOrDefaultAsync(row => row.OperationRequestId == operationRequestId, cancellationToken).ConfigureAwait(false);
        return row is null ? null : (await LoadMaintenanceRecordsAsync(context, [row], cancellationToken).ConfigureAwait(false))[0];
    }

    /// <summary>Loads one deterministic administrator page of durable maintenance batches.</summary>
    /// <param name="offset">The zero-based row offset.</param>
    /// <param name="pageSize">The bounded number of batches to load.</param>
    /// <param name="kinds">The optional fixed set of persisted operation kinds to include.</param>
    /// <param name="cancellationToken">A token that cancels the query.</param>
    /// <returns>The page and exact total matching batch count.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="offset"/> is negative or <paramref name="pageSize"/> is outside 1 through <see cref="FontPageLimits.MaximumPageSize"/>.</exception>
    public async Task<FontRepositoryPage<MaintenanceBatch>> LoadMaintenanceBatchPageAsync(long offset, int pageSize, IReadOnlySet<FontOperationKind>? kinds, CancellationToken cancellationToken)
    {
        ValidatePage(offset, pageSize);
        if (kinds is { Count: 0 })
        {
            return new FontRepositoryPage<MaintenanceBatch>([], 0);
        }

        var context = await _database.OpenContextAsync(cancellationToken).ConfigureAwait(false);
        await using var scope = context.ConfigureAwait(false);
        var transaction = await BeginReadSnapshotAsync(context, cancellationToken).ConfigureAwait(false);
        await using var transactionScope = transaction.ConfigureAwait(false);
        var kindValues = kinds?.Select(kind => (int)kind).ToArray();
        var count = await CountMaintenanceBatchesAsync(context, kindValues, cancellationToken).ConfigureAwait(false);
        var rows = await SelectMaintenanceBatchPage(context, offset, pageSize, kindValues).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new FontRepositoryPage<MaintenanceBatch>(await LoadMaintenanceRecordsAsync(context, rows, cancellationToken).ConfigureAwait(false), count);
    }

    private static Task<long> CountMaintenanceBatchesAsync(FontDbContext context, int[]? kindValues, CancellationToken cancellationToken)
    {
        IQueryable<MaintenanceBatchRow> rows = context.Set<MaintenanceBatchRow>();
        return kindValues is null
            ? rows.LongCountAsync(cancellationToken)
            : rows.LongCountAsync(row => kindValues.Contains(row.OperationKind), cancellationToken);
    }

    private static IQueryable<MaintenanceBatchRow> SelectMaintenanceBatchPage(FontDbContext context, long offset, int pageSize, int[]? kindValues)
    {
        var kindsJson = JsonSerializer.Serialize(kindValues ?? []);
        var filter = kindValues is null ? 0 : 1;
        var ids = context.Database.SqlQuery<long>($"""
            SELECT id AS Value FROM maintenance_batch
            WHERE ({filter} = 0 OR operation_kind IN (SELECT value FROM json_each({kindsJson})))
            ORDER BY COALESCE(completed_utc, started_utc) DESC, id DESC
            LIMIT {pageSize} OFFSET {offset}
            """);
        return context.Set<MaintenanceBatchRow>().Where(batch => ids.Contains(batch.Id))
            .OrderByDescending(batch => batch.CompletedUtc ?? batch.StartedUtc).ThenByDescending(batch => batch.Id);
    }

    /// <summary>Loads the latest quarantine state per source path across operation batches.</summary>
    /// <param name="offset">The zero-based row offset.</param>
    /// <param name="pageSize">The bounded page size.</param>
    /// <param name="statuses">The item states included in this view.</param>
    /// <param name="includeStopped">
    ///     Whether the view lists stopped items: items left in a quarantine state (pending, staged, promoted or cancelled)
    ///     by a request that is no longer pending or running. Such an item never matches <paramref name="statuses"/>, because
    ///     nothing will carry it on.
    /// </param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The matching items and exact total count.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="offset"/> is negative or <paramref name="pageSize"/> is outside 1 through <see cref="FontPageLimits.MaximumPageSize"/>.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="statuses"/> is <see langword="null"/>.</exception>
    public async Task<FontRepositoryPage<QuarantineItemRecord>> LoadQuarantineItemPageAsync(long offset, int pageSize, IReadOnlySet<QuarantineItemStatus> statuses, bool includeStopped, CancellationToken cancellationToken)
    {
        ValidatePage(offset, pageSize);
        ArgumentNullException.ThrowIfNull(statuses);
        if (statuses.Count == 0 && !includeStopped)
        {
            return new FontRepositoryPage<QuarantineItemRecord>([], 0);
        }

        var context = await _database.OpenContextAsync(cancellationToken).ConfigureAwait(false);
        await using var scope = context.ConfigureAwait(false);
        var transaction = await BeginReadSnapshotAsync(context, cancellationToken).ConfigureAwait(false);
        await using var transactionScope = transaction.ConfigureAwait(false);
        var json = JsonSerializer.Serialize(statuses.Select(status => (int)status));
        var held = JsonSerializer.Serialize(_heldQuarantineStatuses);
        var inFlight = JsonSerializer.Serialize(_inFlightQuarantineStatuses);
        var settled = JsonSerializer.Serialize(_settledQuarantineStatuses);
        var stopped = includeStopped ? 1 : 0;
        var kind = (int)FontOperationKind.Quarantine;
        var pending = (int)OperationRequestStatus.Pending;
        var running = (int)OperationRequestStatus.Running;
        var batchRunning = (int)MaintenanceBatchStatus.Running;
        // Rank once: a correlated newer-row lookup would repeatedly scan unindexed source paths. Show the newest row for
        // each source path, and also every older row that is still active, so a later failure or no-op cannot hide a copy
        // that only an older row can restore. A request decides whether its batch is still active; only a batch whose
        // request row is gone falls back to its own status. The total rides along on every row, so one query reads the page
        // and count.
        var rows = await context.Database.SqlQuery<QuarantineItemPageRow>($"""
            WITH ranked AS (
                SELECT qi.*, ROW_NUMBER() OVER (PARTITION BY qi.source_path ORDER BY qi.id DESC) AS source_rank,
                    CASE WHEN r.id IS NULL THEN b.status = {batchRunning} ELSE r.status IN ({pending}, {running}) END AS request_active
                FROM quarantine_item qi JOIN maintenance_batch b ON b.id = qi.maintenance_batch_id
                LEFT JOIN operation_request r ON r.id = b.operation_request_id
                WHERE b.operation_kind = {kind}
            ), classified AS (
                SELECT *, status IN (SELECT value FROM json_each({inFlight})) AND NOT request_active AS stopped FROM ranked
            ), visible AS (
                SELECT * FROM classified
                WHERE (CASE WHEN stopped THEN {stopped} = 1 ELSE status IN (SELECT value FROM json_each({json})) END)
                  AND (source_rank = 1
                      OR status IN (SELECT value FROM json_each({held}))
                      OR (status IN (SELECT value FROM json_each({inFlight})) AND request_active)
                      OR (quarantined_utc IS NOT NULL AND status NOT IN (SELECT value FROM json_each({settled}))))
            )
            SELECT id AS Id, maintenance_batch_id AS MaintenanceBatchId, file_id AS FileId, source_path AS SourcePath,
                staging_path AS StagingPath, quarantine_path AS QuarantinePath, sha256 AS Sha256, size AS Size, status AS Status,
                quarantined_utc AS QuarantinedUtc, expires_utc AS ExpiresUtc, restored_utc AS RestoredUtc, error AS Error,
                COUNT(*) OVER () AS TotalCount
            FROM visible ORDER BY id DESC LIMIT {pageSize} OFFSET {offset}
            """).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (rows.Count > 0)
        {
            return new FontRepositoryPage<QuarantineItemRecord>([.. rows.Select(ToQuarantineItem)], rows[0].TotalCount);
        }

        // A page past the end carries no row to read the total from.
        if (offset == 0)
        {
            return new FontRepositoryPage<QuarantineItemRecord>([], 0);
        }

        var counts = await context.Database.SqlQuery<long>($"""
            WITH ranked AS (
                SELECT qi.status, qi.quarantined_utc, ROW_NUMBER() OVER (PARTITION BY qi.source_path ORDER BY qi.id DESC) AS source_rank,
                    CASE WHEN r.id IS NULL THEN b.status = {batchRunning} ELSE r.status IN ({pending}, {running}) END AS request_active
                FROM quarantine_item qi JOIN maintenance_batch b ON b.id = qi.maintenance_batch_id
                LEFT JOIN operation_request r ON r.id = b.operation_request_id
                WHERE b.operation_kind = {kind}
            ), classified AS (
                SELECT *, status IN (SELECT value FROM json_each({inFlight})) AND NOT request_active AS stopped FROM ranked
            )
            SELECT COUNT(*) AS Value FROM classified
            WHERE (CASE WHEN stopped THEN {stopped} = 1 ELSE status IN (SELECT value FROM json_each({json})) END)
              AND (source_rank = 1
                  OR status IN (SELECT value FROM json_each({held}))
                  OR (status IN (SELECT value FROM json_each({inFlight})) AND request_active)
                  OR (quarantined_utc IS NOT NULL AND status NOT IN (SELECT value FROM json_each({settled}))))
            """).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new FontRepositoryPage<QuarantineItemRecord>([], counts.Single());
    }

    /// <summary>Finds the files that a new quarantine request must not select again.</summary>
    /// <param name="fileIds">The physical-file identifiers to check.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>
    ///     The identifiers that a pending or running quarantine request selects, that have a quarantine item holding or
    ///     restoring a copy, or that have a quarantine item still in progress under a pending or running request.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="fileIds"/> is <see langword="null"/>.</exception>
    public async Task<IReadOnlyList<long>> LoadActiveQuarantineFileIdsAsync(IReadOnlyCollection<long> fileIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fileIds);
        if (fileIds.Count == 0)
        {
            return [];
        }

        var context = await _database.OpenContextAsync(cancellationToken).ConfigureAwait(false);
        await using var scope = context.ConfigureAwait(false);
        var busy = await LoadBusyQuarantineFileIdsAsync(context, cancellationToken).ConfigureAwait(false);
        return [.. fileIds.Where(busy.Contains).Distinct().Order()];
    }

    // Every file selected by a pending or running quarantine request, whose items may not exist yet; with an item that holds
    // or is restoring a copy, or that once reached quarantine and was not since restored or purged; or with an item still in
    // progress under a pending or running request. An item left in progress by a request that ended (cancelled, failed, or
    // interrupted and closed at startup) does not count: its request will not resume it, and an unchanged rescan keeps the
    // file's identifier, so counting it would refuse every new request for the file.
    private static async Task<HashSet<long>> LoadBusyQuarantineFileIdsAsync(FontDbContext context, CancellationToken cancellationToken)
    {
        var held = JsonSerializer.Serialize(_heldQuarantineStatuses);
        var inFlight = JsonSerializer.Serialize(_inFlightQuarantineStatuses);
        var settled = JsonSerializer.Serialize(_settledQuarantineStatuses);
        var kind = (int)FontOperationKind.Quarantine;
        var pending = (int)OperationRequestStatus.Pending;
        var running = (int)OperationRequestStatus.Running;
        var batchRunning = (int)MaintenanceBatchStatus.Running;
        var ids = await context.Database.SqlQuery<long>($"""
            SELECT qi.file_id AS Value FROM quarantine_item qi JOIN maintenance_batch b ON b.id = qi.maintenance_batch_id
            LEFT JOIN operation_request r ON r.id = b.operation_request_id
            WHERE b.operation_kind = {kind}
              AND (qi.status IN (SELECT value FROM json_each({held}))
                  OR (qi.status IN (SELECT value FROM json_each({inFlight}))
                      AND CASE WHEN r.id IS NULL THEN b.status = {batchRunning} ELSE r.status IN ({pending}, {running}) END)
                  OR (qi.quarantined_utc IS NOT NULL AND qi.status NOT IN (SELECT value FROM json_each({settled}))))
            UNION
            SELECT selected.value AS Value FROM operation_request r
            CROSS JOIN json_each(CASE WHEN json_valid(r.request_json) THEN r.request_json ELSE json_object() END, '$.selectedFileIds') AS selected
            WHERE r.operation_kind = {kind} AND r.status IN ({pending}, {running}) AND selected.type = 'integer'
            """).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. ids];
    }

    /// <summary>Loads all durable filename item outcomes with their owning identities.</summary>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>Execution outcomes.</returns>
    public async Task<IReadOnlyList<RenameItemRecord>> LoadRenameStateItemsAsync(CancellationToken cancellationToken)
    {
        var context = await _database.OpenContextAsync(cancellationToken).ConfigureAwait(false);
        await using var scope = context.ConfigureAwait(false);
        var rows = await (
            from item in context.Set<RenameItemRow>()
            join batch in context.Set<MaintenanceBatchRow>() on item.MaintenanceBatchId equals batch.Id
            orderby batch.Id, item.FileId
            select new { item.ItemJson, BatchId = batch.Id, batch.OperationRequestId }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(row => JsonSerializer.Deserialize<RenameItemRecord>(row.ItemJson)! with { MaintenanceBatchId = row.BatchId, OperationRequestId = row.OperationRequestId })];
    }

    private static async Task<IReadOnlyList<MaintenanceBatch>> LoadMaintenanceRecordsAsync(FontDbContext context, List<MaintenanceBatchRow> rows, CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        long[] ids = [.. rows.Select(row => row.Id)];
        var items = await context.Set<QuarantineItemRow>().Where(row => ids.Contains(row.MaintenanceBatchId))
            .OrderBy(row => row.FileId).ToListAsync(cancellationToken).ConfigureAwait(false);
        var renames = await context.Set<RenameItemRow>().Where(row => ids.Contains(row.MaintenanceBatchId)).OrderBy(row => row.FileId)
            .Select(row => new { row.MaintenanceBatchId, row.ItemJson }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var itemsByBatch = items.ToLookup(row => row.MaintenanceBatchId);
        var renamesByBatch = renames.ToLookup(row => row.MaintenanceBatchId);
        return
        [
            .. rows.Select(row => new MaintenanceBatch
            {
                Id = row.Id,
                OperationRequestId = row.OperationRequestId,
                Kind = (FontOperationKind)row.OperationKind,
                Status = (MaintenanceBatchStatus)row.Status,
                StartedUtc = ParseDate(row.StartedUtc),
                CompletedUtc = ParseNullableDate(row.CompletedUtc),
                SummaryJson = row.SummaryJson,
                Items = [.. itemsByBatch[row.Id].Select(ToQuarantineItem)],
                RenameItems = [.. renamesByBatch[row.Id].Select(item => JsonSerializer.Deserialize<RenameItemRecord>(item.ItemJson)!)]
            })
        ];
    }

    private static QuarantineItemRecord ToQuarantineItem(QuarantineItemPageRow row) => new()
    {
        Id = row.Id, MaintenanceBatchId = row.MaintenanceBatchId, FileId = row.FileId,
        SourcePath = row.SourcePath, StagingPath = row.StagingPath, QuarantinePath = row.QuarantinePath,
        Sha256 = row.Sha256, Size = row.Size, Status = (QuarantineItemStatus)row.Status,
        QuarantinedUtc = ParseNullableDate(row.QuarantinedUtc), ExpiresUtc = ParseNullableDate(row.ExpiresUtc),
        RestoredUtc = ParseNullableDate(row.RestoredUtc), Error = row.Error
    };

    private static QuarantineItemRecord ToQuarantineItem(QuarantineItemRow row) => new()
    {
        Id = row.Id, MaintenanceBatchId = row.MaintenanceBatchId, FileId = row.FileId,
        SourcePath = row.SourcePath, StagingPath = row.StagingPath, QuarantinePath = row.QuarantinePath,
        Sha256 = row.Sha256, Size = row.Size, Status = (QuarantineItemStatus)row.Status,
        QuarantinedUtc = ParseNullableDate(row.QuarantinedUtc), ExpiresUtc = ParseNullableDate(row.ExpiresUtc),
        RestoredUtc = ParseNullableDate(row.RestoredUtc), Error = row.Error
    };

    // One page row of the quarantine view, read by column alias, with the view's total on every row.
    private sealed class QuarantineItemPageRow
    {
        public long Id { get; set; }

        public long MaintenanceBatchId { get; set; }

        public long FileId { get; set; }

        public string SourcePath { get; set; } = null!;

        public string StagingPath { get; set; } = null!;

        public string QuarantinePath { get; set; } = null!;

        public byte[] Sha256 { get; set; } = [];

        public long Size { get; set; }

        public int Status { get; set; }

        public string? QuarantinedUtc { get; set; }

        public string? ExpiresUtc { get; set; }

        public string? RestoredUtc { get; set; }

        public string? Error { get; set; }

        public long TotalCount { get; set; }
    }
}
