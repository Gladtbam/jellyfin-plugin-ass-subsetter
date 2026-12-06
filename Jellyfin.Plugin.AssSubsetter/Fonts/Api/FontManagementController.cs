using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance.Naming;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Api;

/// <summary>Provides elevated administrator routes for persisted font inventory analysis and durable maintenance requests.</summary>
[ApiController]
[Route("AssSubsetter/Fonts")]
[Authorize(Policy = "RequiresElevation")]
[TypeFilter(typeof(FontCatalogReadinessFilter))]
public sealed class FontManagementController : ControllerBase
{
    /// <summary>The most operations the active-operation list returns.</summary>
    internal const int MaximumActiveOperations = 20;

    private const string StaleSelectionError = "The selected analysis batch or file selection is missing, invalid, or stale.";
    private const string StaleAllVerifiedError = "The analysis batch is missing, stale, or has no verified quarantine candidates.";
    private readonly FontManagementQuery _query;
    private readonly FontOperationRequestStore _requestStore;
    private readonly FontRenameCandidateService _renameCandidates;
    private readonly FontRenameCandidateRefreshQueue _candidateRefreshQueue;
    private readonly IFontManagementReader _repository;
    private readonly IFontOperationRequestDispatcher _operationDispatcher;
    private readonly IFontRestoreRequestDispatcher _restoreDispatcher;

    /// <summary>Initializes a new instance of the <see cref="FontManagementController"/> class.</summary>
    /// <param name="query">The persisted safe read-model query service.</param>
    /// <param name="requestStore">The durable immutable operation-request store.</param>
    /// <param name="repository">The repository used for reference validation and export.</param>
    /// <param name="operationDispatcher">Wakes pending operation scheduling only after persistence.</param>
    /// <param name="restoreDispatcher">Wakes plugin-owned restore processing after persistence.</param>
    /// <param name="candidateRefreshQueue">The durable background candidate refresh queue.</param>
    /// <param name="renameCandidates">The immutable preview and current-rule validation service.</param>
    public FontManagementController(FontManagementQuery query, FontOperationRequestStore requestStore, IFontManagementReader repository, IFontOperationRequestDispatcher operationDispatcher, IFontRestoreRequestDispatcher restoreDispatcher, FontRenameCandidateService renameCandidates, FontRenameCandidateRefreshQueue candidateRefreshQueue)
    {
        _query = query ?? throw new ArgumentNullException(nameof(query));
        _requestStore = requestStore ?? throw new ArgumentNullException(nameof(requestStore));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _operationDispatcher = operationDispatcher ?? throw new ArgumentNullException(nameof(operationDispatcher));
        _restoreDispatcher = restoreDispatcher ?? throw new ArgumentNullException(nameof(restoreDispatcher));
        _renameCandidates = renameCandidates ?? throw new ArgumentNullException(nameof(renameCandidates));
        _candidateRefreshQueue = candidateRefreshQueue ?? throw new ArgumentNullException(nameof(candidateRefreshQueue));
    }

    /// <summary>Gets the persisted font inventory overview.</summary>
    /// <param name="cancellationToken">A token that cancels the read.</param>
    /// <returns>The current overview.</returns>
    [HttpGet("overview")]
    public Task<FontOverviewDto> GetOverviewAsync(CancellationToken cancellationToken) => _query.GetOverviewAsync(cancellationToken);

    /// <summary>Gets pageable persisted duplicate-analysis reports.</summary>
    /// <param name="page">The requested one-based page.</param>
    /// <param name="pageSize">The requested page size.</param>
    /// <param name="cancellationToken">A token that cancels the read.</param>
    /// <returns>The bounded analysis-report page.</returns>
    [HttpGet("analysis-batches")]
    public Task<PagedResult<AnalysisBatchDto>> GetAnalysisBatchesAsync(int page = 1, int pageSize = 50, CancellationToken cancellationToken = default) => _query.GetAnalysisBatchesAsync(page, pageSize, cancellationToken);

    /// <summary>Gets pageable persisted relationship and unclassifiable-state report rows.</summary>
    /// <param name="page">The requested one-based page.</param>
    /// <param name="pageSize">The requested page size.</param>
    /// <param name="analysisBatchId">The optional source analysis report.</param>
    /// <param name="relationship">The optional allowlisted relationship name.</param>
    /// <param name="unclassifiable">The optional all, only, or exclude unclassifiable-state filter.</param>
    /// <param name="directory">The optional exact persisted parent directory.</param>
    /// <param name="technology">The optional allowlisted font technology.</param>
    /// <param name="action">The optional allowlisted report action.</param>
    /// <param name="cancellationToken">A token that cancels the read.</param>
    /// <returns>The bounded filtered report page.</returns>
    [HttpGet("reports")]
    public async Task<ActionResult<PagedResult<FontReportItemDto>>> GetReportsAsync(
        int page = 1,
        int pageSize = 50,
        long? analysisBatchId = null,
        string? relationship = null,
        string? unclassifiable = null,
        string? directory = null,
        string? technology = null,
        string? action = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await _query.GetReportsAsync(
                new FontReportQuery(page, pageSize, analysisBatchId, relationship, unclassifiable, directory, technology, action),
                cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { error = exception.Message });
        }
    }

    /// <summary>Gets structured safe evidence for one persisted duplicate group.</summary>
    /// <param name="analysisBatchId">The owning persisted analysis batch identifier.</param>
    /// <param name="groupId">The persisted group identifier.</param>
    /// <param name="cancellationToken">A token that cancels the read.</param>
    /// <returns>The group detail or a not-found response.</returns>
    [HttpGet("analysis-batches/{analysisBatchId:long}/groups/{groupId:long}")]
    public async Task<ActionResult<FontGroupDetailDto>> GetGroupDetailAsync(long analysisBatchId, long groupId, CancellationToken cancellationToken)
    {
        if (analysisBatchId <= 0 || groupId <= 0)
        {
            return NotFound();
        }

        var detail = await _query.GetGroupDetailAsync(analysisBatchId, groupId, cancellationToken).ConfigureAwait(false);
        return detail is null ? NotFound() : detail;
    }

    /// <summary>Gets the latest active quarantine items across batches by status.</summary>
    /// <param name="page">The requested one-based page.</param>
    /// <param name="pageSize">The requested page size.</param>
    /// <param name="status">The pending, quarantined, or failed status group.</param>
    /// <param name="cancellationToken">A token that cancels the read.</param>
    /// <returns>The bounded item page or a validation error.</returns>
    [HttpGet("quarantine/items")]
    public async Task<ActionResult<PagedResult<QuarantineItemDto>>> GetQuarantineItemPageAsync(int page = 1, int pageSize = 50, string status = "quarantined", CancellationToken cancellationToken = default)
    {
        try
        {
            return await _query.GetQuarantineItemsPageAsync(page, pageSize, status, cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { error = exception.Message });
        }
    }

    /// <summary>Gets read-only current and historical filename status rows.</summary>
    /// <param name="status">The status view.</param>
    /// <param name="page">One-based page.</param>
    /// <param name="pageSize">Bounded page size.</param>
    /// <param name="cancellationToken">Cancels reads.</param>
    /// <returns>A bounded status page or invalid-filter response.</returns>
    [HttpGet("rename/items")]
    public async Task<ActionResult<RenameStatePageDto>> GetRenameItemsAsync(string status = "pending", int page = 1, int pageSize = 50, CancellationToken cancellationToken = default)
    {
        try
        {
            return Ok(await new FontRenameStateQuery(_repository, _renameCandidates).GetPageAsync(status, page, pageSize, cancellationToken).ConfigureAwait(false));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { error = exception.Message });
        }
    }

    /// <summary>Gets durable directory outcomes without changing the file results.</summary>
    /// <param name="batchId">The filename execution or rollback batch.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The persisted directory records or not found for other operation kinds.</returns>
    [HttpGet("rename/batches/{batchId:long}/directories")]
    public async Task<ActionResult<IReadOnlyList<RenameDirectoryDto>>> GetRenameDirectoriesAsync(long batchId, CancellationToken cancellationToken)
    {
        var batch = await _repository.GetMaintenanceBatchAsync(batchId, cancellationToken).ConfigureAwait(false);
        if (batch is null || batch.Kind is not FontOperationKind.NormalizeNames and not FontOperationKind.RollbackNames)
        {
            return NotFound();
        }

        using var summary = JsonDocument.Parse(batch.SummaryJson);
        IReadOnlyList<RenameDirectoryRecord> records = summary.RootElement.TryGetProperty("Directories", out var directories)
            ? JsonSerializer.Deserialize<List<RenameDirectoryRecord>>(directories.GetRawText()) ?? []
            : [];
        return Ok(records.Select(record => new RenameDirectoryDto(record.Path, record.Action.ToString(), record.Status.ToString(), record.Error)).ToArray());
    }

    /// <summary>Gets a safe persisted operation lifecycle status.</summary>
    /// <param name="requestId">The persisted request identifier.</param>
    /// <param name="cancellationToken">A token that cancels the read.</param>
    /// <returns>The status or a not-found response.</returns>
    [HttpGet("operations/{requestId:long}")]
    public async Task<ActionResult<OperationRequestDto>> GetOperationAsync(long requestId, CancellationToken cancellationToken)
    {
        if (requestId <= 0)
        {
            return NotFound();
        }

        var request = await _query.GetOperationAsync(requestId, cancellationToken).ConfigureAwait(false);
        return request is null ? NotFound() : request;
    }

    /// <summary>Gets the pending and running operations, including those another page or a scheduled task started.</summary>
    /// <param name="cancellationToken">A token that cancels the read.</param>
    /// <returns>At most <see cref="MaximumActiveOperations"/> operations, newest first.</returns>
    [HttpGet("operations/active")]
    public Task<IReadOnlyList<OperationRequestDto>> GetActiveOperationsAsync(CancellationToken cancellationToken)
        => _query.GetActiveOperationsAsync(MaximumActiveOperations, cancellationToken);

    /// <summary>Exports one complete persisted analysis report as an on-demand JSON download.</summary>
    /// <param name="analysisBatchId">The persisted analysis batch identifier.</param>
    /// <param name="cancellationToken">A token that cancels the repository read.</param>
    /// <returns>A JSON export containing the complete persisted report, a bad-request response for a missing identifier, or a not-found response.</returns>
    [HttpGet("export")]
    public async Task<IActionResult> ExportAsync(long analysisBatchId, CancellationToken cancellationToken)
    {
        if (analysisBatchId <= 0)
        {
            return BadRequest(new { error = "The analysis batch identifier must be a positive number.", code = "invalid-analysis-batch" });
        }

        var batch = await _repository.GetAnalysisBatchAsync(analysisBatchId, cancellationToken).ConfigureAwait(false);
        return batch is null
            ? NotFound()
            : new JsonDownloadResult<AnalysisBatch>(batch, $"font-analysis-{analysisBatchId}.json");
    }

    /// <summary>Validates templates without saving settings, scanning or changing fonts.</summary>
    /// <param name="rules">The proposed filename and folder expressions.</param>
    /// <returns>Positioned errors and the canonical default expression.</returns>
    /// <remarks>Stays an instance method: ASP.NET Core does not route static actions.</remarks>
    [HttpPost("rename/templates/validate")]
    public FontNamingValidationDto ValidateNamingRules([FromBody] FontNamingRules rules)
        => new(FontNamingTemplate.ValidateRules(rules), FontNamingRules.DefaultFileNameTemplate, FontNamingRules.CurrentFormatVersion, FontNamingFieldCatalog.Fields);

    /// <summary>Persists and queues one refresh-and-analysis request.</summary>
    /// <param name="request">The idempotency-only request body.</param>
    /// <param name="cancellationToken">A token that cancels persistence before queuing.</param>
    /// <returns>The persisted request for polling.</returns>
    [HttpPost("operations/analyze")]
    public Task<ActionResult<OperationRequestDto>> QueueAnalyzeAsync([FromBody] QueueTaskRequest request, CancellationToken cancellationToken) => QueueTaskAsync(FontOperationKind.Analyze, request, cancellationToken);

    /// <summary>Accepts an explicit background recalculation of current rename candidates.</summary>
    /// <param name="request">The original retry key.</param>
    /// <param name="cancellationToken">Cancels acceptance before persistence.</param>
    /// <returns>The accepted durable request.</returns>
    [HttpPost("operations/refresh-rename-candidates")]
    public async Task<ActionResult<OperationRequestDto>> QueueRefreshRenameCandidatesAsync([FromBody] QueueTaskRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            var operation = await _candidateRefreshQueue.QueueAsync(request.IdempotencyKey, cancellationToken).ConfigureAwait(false);
            _operationDispatcher.Signal();
            return Accepted(FontManagementQuery.ToDto(operation));
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return Conflict(new { error = exception.Message });
        }
    }

    /// <summary>Persists and queues one explicitly selected quarantine request.</summary>
    /// <param name="request">The persisted analysis batch and selected physical-file identifiers.</param>
    /// <param name="cancellationToken">A token that cancels persistence before queuing.</param>
    /// <returns>The persisted request for polling or a conflict response.</returns>
    [HttpPost("operations/quarantine")]
    public async Task<ActionResult<OperationRequestDto>> QueueSelectedQuarantineAsync([FromBody] QueueSelectedQuarantineRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.SelectedFileIds is null || request.SelectedFileIds.Count == 0)
        {
            return Conflict(new { error = "At least one selected quarantine file identifier is required." });
        }

        try
        {
            var existing = await _requestStore.FindMatchingAsync(FontOperationKind.Quarantine, request.BatchId, request.SelectedFileIds, request.IdempotencyKey, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                _operationDispatcher.Signal();
                return Accepted(FontManagementQuery.ToDto(existing));
            }
        }
        catch (ArgumentException exception)
        {
            return Conflict(new { error = exception.Message });
        }
        catch (InvalidOperationException exception)
        {
            return Conflict(new { error = exception.Message });
        }

        long[] selected = [.. request.SelectedFileIds.Distinct()];
        if (selected.Any(fileId => fileId <= 0) || !await IsCurrentAnalysisAsync(request.BatchId, cancellationToken).ConfigureAwait(false))
        {
            return Conflict(new { error = StaleSelectionError, code = "analysis-stale" });
        }

        var candidates = await _repository.LoadQuarantineCandidateFileIdsAsync(request.BatchId, selected, cancellationToken).ConfigureAwait(false);
        if (candidates.Count != selected.Length)
        {
            return Conflict(new { error = StaleSelectionError, code = "analysis-stale" });
        }

        var active = await _repository.LoadActiveQuarantineFileIdsAsync(selected, cancellationToken).ConfigureAwait(false);
        if (active.Count > 0)
        {
            return ActiveQuarantineConflict(active);
        }

        return await PersistAndQueueSelectionAsync(FontOperationKind.Quarantine, request.BatchId, request.SelectedFileIds, request.IdempotencyKey, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Persists and queues an explicitly confirmed request for every verified quarantine candidate.</summary>
    /// <param name="request">The batch identifier, explicit confirmation, and retry key.</param>
    /// <param name="cancellationToken">A token that cancels persistence before queuing.</param>
    /// <returns>The persisted request for polling or a conflict response.</returns>
    [HttpPost("operations/quarantine/all-verified")]
    public async Task<ActionResult<OperationRequestDto>> QueueAllVerifiedQuarantineAsync([FromBody] QueueAllVerifiedQuarantineRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.ConfirmAllVerified)
        {
            return Conflict(new { error = "All verified quarantine candidates require explicit confirmation." });
        }

        // A retry returns what its key created, even after that request made its own files ineligible.
        if (!string.IsNullOrWhiteSpace(request.IdempotencyKey)
            && await _repository.GetOperationRequestByIdempotencyKeyAsync(request.IdempotencyKey.Trim(), cancellationToken).ConfigureAwait(false) is { } existing)
        {
            if (existing.Kind != FontOperationKind.Quarantine || existing.AnalysisBatchId != request.BatchId)
            {
                return Conflict(new { error = "The idempotency key already identifies a different immutable request." });
            }

            _operationDispatcher.Signal();
            return Accepted(FontManagementQuery.ToDto(existing));
        }

        if (!await IsCurrentAnalysisAsync(request.BatchId, cancellationToken).ConfigureAwait(false))
        {
            return Conflict(new { error = StaleAllVerifiedError, code = "analysis-stale" });
        }

        var verified = await _repository.LoadQuarantineCandidateFileIdsAsync(request.BatchId, null, cancellationToken).ConfigureAwait(false);
        if (verified.Count == 0)
        {
            return Conflict(new { error = StaleAllVerifiedError, code = "analysis-stale" });
        }

        // Files already quarantined or queued are not selected again; the rest are still verified candidates.
        HashSet<long> active = [.. await _repository.LoadActiveQuarantineFileIdsAsync(verified, cancellationToken).ConfigureAwait(false)];
        long[] candidates = [.. verified.Where(fileId => !active.Contains(fileId))];
        if (candidates.Length == 0)
        {
            return ActiveQuarantineConflict([.. active.Order()]);
        }

        return await PersistAndQueueSelectionAsync(FontOperationKind.Quarantine, request.BatchId, candidates, request.IdempotencyKey, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Persists and queues selected restore work for a durable maintenance batch.</summary>
    /// <param name="request">The persisted batch and selected file identifiers.</param>
    /// <param name="cancellationToken">A token that cancels persistence before queuing.</param>
    /// <returns>The persisted request for polling or a conflict response.</returns>
    [HttpPost("operations/restore")]
    public Task<ActionResult<OperationRequestDto>> QueueRestoreAsync([FromBody] QueueMaintenanceSelectionRequest request, CancellationToken cancellationToken) => QueueMaintenanceAsync(FontOperationKind.Restore, FontOperationKind.Quarantine, request, () => _restoreDispatcher.Signal(), cancellationToken);

    /// <summary>Persists and queues a purge request.</summary>
    /// <param name="request">The idempotency-only request body.</param>
    /// <param name="cancellationToken">A token that cancels persistence before queuing.</param>
    /// <returns>The persisted request for polling.</returns>
    [HttpPost("operations/purge")]
    public Task<ActionResult<OperationRequestDto>> QueuePurgeAsync([FromBody] QueueTaskRequest request, CancellationToken cancellationToken) => QueueTaskAsync(FontOperationKind.Purge, request, cancellationToken);

    /// <summary>Authorizes selected current filename candidates using server-computed evidence and targets.</summary>
    /// <param name="request">Displayed context and selected physical identifiers.</param>
    /// <param name="cancellationToken">Cancels authorization.</param>
    /// <returns>A durable request or a conflict requiring the page to refresh.</returns>
    [HttpPost("operations/normalize-names")]
    public async Task<ActionResult<OperationRequestDto>> QueueNormalizeAsync([FromBody] QueueRenameSelectionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            var operation = await _renameCandidates.CreateRequestAsync(request.GenerationId, request.AnalysisBatchId, request.RuleFingerprint, request.SelectedFileIds, request.IdempotencyKey, cancellationToken).ConfigureAwait(false);
            if (operation.Status == OperationRequestStatus.Pending)
            {
                _operationDispatcher.Signal();
            }

            return Accepted(FontManagementQuery.ToDto(operation));
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or JsonException)
        {
            return Conflict(new { error = exception.Message });
        }
    }

    /// <summary>Persists and queues selected completed rename items for safe rollback.</summary>
    /// <param name="request">The persisted rename batch and selected file identifiers.</param>
    /// <param name="cancellationToken">A token that cancels persistence before queuing.</param>
    /// <returns>The persisted request for polling or a conflict response.</returns>
    [HttpPost("operations/rename-rollback")]
    public Task<ActionResult<OperationRequestDto>> QueueRenameRollbackAsync([FromBody] QueueMaintenanceSelectionRequest request, CancellationToken cancellationToken) => QueueMaintenanceAsync(FontOperationKind.RollbackNames, FontOperationKind.NormalizeNames, request, () => _operationDispatcher.Signal(), cancellationToken);

    /// <summary>Persists and queues a derived-data rebuild through the refresh-and-analysis task.</summary>
    /// <param name="request">The idempotency-only request body.</param>
    /// <param name="cancellationToken">A token that cancels persistence before queuing.</param>
    /// <returns>The persisted request for polling.</returns>
    [HttpPost("operations/rebuild-derived-data")]
    public Task<ActionResult<OperationRequestDto>> QueueRebuildDerivedDataAsync([FromBody] QueueTaskRequest request, CancellationToken cancellationToken) => QueueTaskAsync(FontOperationKind.RebuildDerivedData, request, cancellationToken);

    private async Task<ActionResult<OperationRequestDto>> QueueTaskAsync(FontOperationKind kind, QueueTaskRequest request, CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            return Conflict(new { error = "An idempotency key is required." });
        }

        try
        {
            // A new analysis key joins the analysis that is still waiting instead of queuing another one. A running analysis
            // may already have read the files the administrator just changed, so one follow-up is queued behind it.
            // Two first requests racing each other can still both be queued; the second then finds nothing changed.
            if (kind == FontOperationKind.Analyze
                && await _repository.GetOperationRequestByIdempotencyKeyAsync(request.IdempotencyKey.Trim(), cancellationToken).ConfigureAwait(false) is null)
            {
                var active = await _repository.LoadActiveOperationRequestsAsync(new HashSet<FontOperationKind> { FontOperationKind.Analyze }, FontPageLimits.MaximumPageSize, cancellationToken).ConfigureAwait(false);
                var waiting = active.FirstOrDefault(operation => operation.Status == OperationRequestStatus.Pending);
                if (waiting is not null)
                {
                    _operationDispatcher.Signal();
                    return Accepted(FontManagementQuery.ToDto(waiting));
                }
            }

            var operation = await _requestStore.CreateTaskAsync(kind, request.IdempotencyKey, cancellationToken).ConfigureAwait(false);
            _operationDispatcher.Signal();
            return Accepted(FontManagementQuery.ToDto(operation));
        }
        catch (ArgumentException exception)
        {
            return Conflict(new { error = exception.Message });
        }
        catch (InvalidOperationException exception)
        {
            return Conflict(new { error = exception.Message });
        }
    }

    private async Task<ActionResult<OperationRequestDto>> QueueMaintenanceAsync(FontOperationKind kind, FontOperationKind requiredSourceKind, QueueMaintenanceSelectionRequest request, Action queue, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.SelectedFileIds is null || request.SelectedFileIds.Count == 0)
        {
            return Conflict(new { error = "At least one selected persisted file identifier is required." });
        }

        try
        {
            var existing = await _requestStore.FindMatchingAsync(kind, request.BatchId, request.SelectedFileIds, request.IdempotencyKey, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                if (existing.Status == OperationRequestStatus.Pending)
                {
                    queue();
                }

                return Accepted(FontManagementQuery.ToDto(existing));
            }
        }
        catch (ArgumentException exception)
        {
            return Conflict(new { error = exception.Message });
        }
        catch (InvalidOperationException exception)
        {
            return Conflict(new { error = exception.Message });
        }

        var batch = await _repository.GetMaintenanceBatchAsync(request.BatchId, cancellationToken).ConfigureAwait(false);
        HashSet<long> batchFileIds = batch?.Kind != requiredSourceKind
            ? []
            : kind == FontOperationKind.RollbackNames
                ? [.. batch.RenameItems.Where(item => item.Status == RenameItemStatus.Renamed).Select(item => item.FileId)]
                : [.. batch.Items.Select(item => item.FileId)];

        if (request.SelectedFileIds.Any(fileId => fileId <= 0 || !batchFileIds.Contains(fileId)))
        {
            return Conflict(new { error = "The referenced maintenance or rename batch is missing, invalid, or stale." });
        }

        try
        {
            var operation = await _requestStore.CreateAsync(kind, request.BatchId, request.SelectedFileIds, request.IdempotencyKey, cancellationToken).ConfigureAwait(false);
            queue();
            return Accepted(FontManagementQuery.ToDto(operation));
        }
        catch (ArgumentException exception)
        {
            return Conflict(new { error = exception.Message });
        }
        catch (InvalidOperationException exception)
        {
            return Conflict(new { error = exception.Message });
        }
    }

    private async Task<ActionResult<OperationRequestDto>> PersistAndQueueSelectionAsync(FontOperationKind kind, long batchId, IReadOnlyList<long> fileIds, string idempotencyKey, CancellationToken cancellationToken)
    {
        try
        {
            var operation = await _requestStore.CreateAsync(kind, batchId, fileIds, idempotencyKey, cancellationToken).ConfigureAwait(false);
            _operationDispatcher.Signal();
            return Accepted(FontManagementQuery.ToDto(operation));
        }
        catch (ArgumentException exception)
        {
            return Conflict(new { error = exception.Message });
        }
        catch (InvalidOperationException exception)
        {
            return Conflict(new { error = exception.Message });
        }
    }

    private ConflictObjectResult ActiveQuarantineConflict(IReadOnlyList<long> fileIds)
        => Conflict(new
        {
            error = "Some selected fonts are already quarantined or waiting for quarantine. Refresh the report and select again.",
            code = "quarantine-already-active",
            fileIds
        });

    private async Task<bool> IsCurrentAnalysisAsync(long batchId, CancellationToken cancellationToken)
    {
        var batch = await _repository.GetAnalysisSummaryAsync(batchId, cancellationToken).ConfigureAwait(false);
        return batch is { Status: AnalysisBatchStatus.Complete }
            && (await _query.GetAnalysisStateAsync(batch, cancellationToken).ConfigureAwait(false)).IsCurrent
            && await _repository.GetPublishedInventoryGenerationAsync(cancellationToken).ConfigureAwait(false) == batch.GenerationId;
    }
}
