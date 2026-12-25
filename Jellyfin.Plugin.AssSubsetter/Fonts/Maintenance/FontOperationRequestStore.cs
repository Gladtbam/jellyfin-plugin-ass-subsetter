using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

/// <summary>Creates immutable, durable idempotent requests for physical-file maintenance and fileless scheduled Analyze or Purge operations.</summary>
public sealed class FontOperationRequestStore
{
    private readonly IFontOperationRepository _repository;
    private readonly TimeProvider _timeProvider;

    /// <summary>Initializes a new instance of the <see cref="FontOperationRequestStore"/> class.</summary>
    /// <param name="repository">The durable font repository.</param>
    /// <param name="timeProvider">The UTC clock used for immutable creation timestamps.</param>
    public FontOperationRequestStore(IFontOperationRepository repository, TimeProvider timeProvider)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <summary>Creates an idempotent maintenance request containing only persisted physical-file identifiers.</summary>
    /// <param name="kind">The requested maintenance operation.</param>
    /// <param name="batchId">The immutable analysis or maintenance batch that owns the selection.</param>
    /// <param name="selectedFileIds">The selected persisted physical-file identifiers.</param>
    /// <param name="idempotencyKey">The administrator-generated unique retry key.</param>
    /// <param name="cancellationToken">A token that cancels request persistence.</param>
    /// <returns>The new request, or the existing identical request for the key.</returns>
    /// <exception cref="ArgumentException">Thrown when the selection or key is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when a batch or file identifier is not positive.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the key already identifies a different immutable request.</exception>
    public Task<OperationRequest> CreateAsync(
        FontOperationKind kind,
        long batchId,
        IReadOnlyList<long> selectedFileIds,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        if (kind == FontOperationKind.NormalizeNames)
        {
            throw new ArgumentException("Filename execution requires server-computed authorization.", nameof(kind));
        }

        return PersistAsync(
            kind,
            kind == FontOperationKind.Quarantine ? batchId : null,
            idempotencyKey,
            FontOperationRequestPayloadCodec.CreateSelectionJson(batchId, selectedFileIds),
            cancellationToken);
    }

    /// <summary>Persists exact server-side evidence and targets for authorized file moves.</summary>
    /// <param name="payload">The immutable rules and published references.</param>
    /// <param name="idempotencyKey">The unique retry key.</param>
    /// <param name="cancellationToken">Cancels persistence.</param>
    /// <returns>The new request or the identical existing request.</returns>
    public Task<OperationRequest> CreateRenameExecutionAsync(FontRenameExecutionPayload payload, string idempotencyKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        return PersistAsync(
            FontOperationKind.NormalizeNames,
            payload.AnalysisBatchId,
            idempotencyKey,
            FontOperationRequestPayloadCodec.CreateRenameExecutionJson(payload),
            cancellationToken);
    }

    /// <summary>Finds an existing immutable selection request only when its key identifies the exact proposed operation.</summary>
    /// <param name="kind">The requested maintenance operation.</param>
    /// <param name="batchId">The immutable analysis or maintenance batch that owns the selection.</param>
    /// <param name="selectedFileIds">The selected persisted physical-file identifiers.</param>
    /// <param name="idempotencyKey">The administrator-generated unique retry key.</param>
    /// <param name="cancellationToken">A token that cancels the repository lookup.</param>
    /// <returns>The existing matching request, or <see langword="null"/> when the key is unused.</returns>
    /// <exception cref="ArgumentException">Thrown when the selection or key is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when a batch or file identifier is not positive.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the key identifies a different immutable request.</exception>
    public async Task<OperationRequest?> FindMatchingAsync(
        FontOperationKind kind,
        long batchId,
        IReadOnlyList<long> selectedFileIds,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        var payloadJson = FontOperationRequestPayloadCodec.CreateSelectionJson(batchId, selectedFileIds);
        var existing = await _repository.GetOperationRequestByIdempotencyKeyAsync(idempotencyKey.Trim(), cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return null;
        }

        if (existing.Kind != kind || !string.Equals(existing.RequestJson, payloadJson, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The idempotency key already identifies a different immutable request.");
        }

        return existing;
    }

    /// <summary>
    ///     Queues one analysis to catch up with fonts that were just moved, unless an analysis or derived-data rebuild is still
    ///     waiting to start and will see the change anyway. A running analysis does not count, because it may already have read
    ///     the files the change touched. Neither does a finished one with the same key: the caller has just moved fonts again.
    /// </summary>
    /// <param name="idempotencyKey">Names what moved the fonts; a repeated follow-up gets a retry key.</param>
    /// <param name="cancellationToken">A token that cancels the lookup or persistence.</param>
    /// <returns>The queued analysis, or <see langword="null"/> when one was already waiting.</returns>
    public async Task<OperationRequest?> QueueFollowUpAnalysisAsync(string idempotencyKey, CancellationToken cancellationToken)
    {
        var pending = await _repository.LoadPendingOperationKindsAsync(cancellationToken).ConfigureAwait(false);
        if (pending.Contains(FontOperationKind.Analyze) || pending.Contains(FontOperationKind.RebuildDerivedData))
        {
            return null;
        }

        var latest = await _repository.GetLatestAttemptAsync(idempotencyKey, cancellationToken).ConfigureAwait(false);
        var key = latest is null ? idempotencyKey : OperationAttemptKey.Next(idempotencyKey, latest.Id);
        return await CreateTaskAsync(FontOperationKind.Analyze, key, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Queues the quarantine of every candidate of one analysis, or finds the request that already did it. A failed or
    ///     cancelled request is tried again. So is a key that an earlier catalog left behind: analysis identifiers restart in a
    ///     recreated catalog, while recovery imports the old requests from their manifests without an analysis.
    /// </summary>
    /// <param name="analysisBatchId">The current complete analysis.</param>
    /// <param name="selectedFileIds">The files that analysis marked as quarantine candidates.</param>
    /// <param name="cancellationToken">A token that cancels the lookup or persistence.</param>
    /// <returns>The new request, or the one that is waiting, running or complete for this analysis.</returns>
    public async Task<OperationRequest> CreateScheduledQuarantineAsync(long analysisBatchId, IReadOnlyList<long> selectedFileIds, CancellationToken cancellationToken)
    {
        var key = "scheduled-quarantine:" + analysisBatchId.ToString(CultureInfo.InvariantCulture);
        var latest = await _repository.GetLatestAttemptAsync(key, cancellationToken).ConfigureAwait(false);
        if (latest is not null)
        {
            if (latest.AnalysisBatchId == analysisBatchId && latest.Status is not (OperationRequestStatus.Failed or OperationRequestStatus.Cancelled))
            {
                return latest;
            }

            key = OperationAttemptKey.Next(key, latest.Id);
        }

        return await CreateAsync(FontOperationKind.Quarantine, analysisBatchId, selectedFileIds, key, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Gets the key under which work may run now: its own, that of an attempt still active, or a new retry key.</summary>
    /// <param name="baseKey">The key of the first attempt.</param>
    /// <param name="cancellationToken">A token that cancels the lookup.</param>
    /// <returns>The key to create the request with.</returns>
    internal async Task<string> NextAttemptKeyAsync(string baseKey, CancellationToken cancellationToken)
    {
        var latest = await _repository.GetLatestAttemptAsync(baseKey, cancellationToken).ConfigureAwait(false);
        return latest switch
        {
            null => baseKey,
            { Status: OperationRequestStatus.Pending or OperationRequestStatus.Running } => latest.IdempotencyKey,
            _ => OperationAttemptKey.Next(baseKey, latest.Id)
        };
    }

    /// <summary>Creates an idempotent scheduled task request that intentionally selects no physical files.</summary>
    /// <param name="kind">The supported scheduled operation.</param>
    /// <param name="idempotencyKey">The unique retry key for this scheduled invocation.</param>
    /// <param name="cancellationToken">A token that cancels request persistence.</param>
    /// <returns>The new request, or the existing identical request for the key.</returns>
    /// <exception cref="ArgumentException">Thrown when the operation is not a task-only operation or the key is empty.</exception>
    public Task<OperationRequest> CreateTaskAsync(
        FontOperationKind kind,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (kind is not FontOperationKind.Analyze and not FontOperationKind.Purge and not FontOperationKind.RebuildDerivedData)
        {
            throw new ArgumentException("Only analysis, purge, and derived-data rebuild can be created without a physical file selection.", nameof(kind));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        return PersistAsync(kind, null, idempotencyKey, "{}", cancellationToken);
    }

    private async Task<OperationRequest> PersistAsync(FontOperationKind kind, long? analysisBatchId, string idempotencyKey, string requestJson, CancellationToken cancellationToken)
    {
        var request = new OperationRequest
        {
            Kind = kind,
            Status = OperationRequestStatus.Pending,
            AnalysisBatchId = analysisBatchId,
            IdempotencyKey = idempotencyKey.Trim(),
            RequestJson = requestJson,
            CreatedUtc = _timeProvider.GetUtcNow()
        };
        var persisted = await _repository.CreateOperationRequestAsync(request, cancellationToken).ConfigureAwait(false);
        if (persisted.Kind != request.Kind || !string.Equals(persisted.RequestJson, request.RequestJson, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The idempotency key already identifies a different immutable request.");
        }

        return persisted;
    }
}
