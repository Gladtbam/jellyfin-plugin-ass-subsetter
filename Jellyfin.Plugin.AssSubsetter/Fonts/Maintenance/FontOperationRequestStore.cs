using System;
using System.Collections.Generic;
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
    public async Task<OperationRequest> CreateAsync(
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

        var payloadJson = FontOperationRequestPayloadCodec.CreateSelectionJson(batchId, selectedFileIds);
        var request = new OperationRequest
        {
            Kind = kind,
            Status = OperationRequestStatus.Pending,
            AnalysisBatchId = kind == FontOperationKind.Quarantine ? batchId : null,
            IdempotencyKey = idempotencyKey.Trim(),
            RequestJson = payloadJson,
            CreatedUtc = _timeProvider.GetUtcNow()
        };
        var persisted = await _repository.CreateOperationRequestAsync(request, cancellationToken).ConfigureAwait(false);
        if (persisted.Kind != request.Kind || !string.Equals(persisted.RequestJson, request.RequestJson, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The idempotency key already identifies a different immutable request.");
        }

        return persisted;
    }

    /// <summary>Persists exact server-side evidence and targets for authorized file moves.</summary>
    /// <param name="payload">The immutable rules and published references.</param>
    /// <param name="idempotencyKey">The unique retry key.</param>
    /// <param name="cancellationToken">Cancels persistence.</param>
    /// <returns>The new request or the identical existing request.</returns>
    public async Task<OperationRequest> CreateRenameExecutionAsync(FontRenameExecutionPayload payload, string idempotencyKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        var request = new OperationRequest
        {
            Kind = FontOperationKind.NormalizeNames,
            Status = OperationRequestStatus.Pending,
            AnalysisBatchId = payload.AnalysisBatchId,
            IdempotencyKey = idempotencyKey.Trim(),
            RequestJson = FontOperationRequestPayloadCodec.CreateRenameExecutionJson(payload),
            CreatedUtc = _timeProvider.GetUtcNow()
        };
        var persisted = await _repository.CreateOperationRequestAsync(request, cancellationToken).ConfigureAwait(false);
        if (persisted.Kind != request.Kind || persisted.RequestJson != request.RequestJson)
        {
            throw new InvalidOperationException("The idempotency key already identifies a different immutable request.");
        }

        return persisted;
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
    ///     the files the change touched.
    /// </summary>
    /// <param name="idempotencyKey">The unique key for this follow-up.</param>
    /// <param name="cancellationToken">A token that cancels the lookup or persistence.</param>
    /// <returns>The queued analysis, or <see langword="null"/> when one was already waiting.</returns>
    public async Task<OperationRequest?> QueueFollowUpAnalysisAsync(string idempotencyKey, CancellationToken cancellationToken)
    {
        var pending = await _repository.LoadPendingOperationKindsAsync(cancellationToken).ConfigureAwait(false);
        if (pending.Contains(FontOperationKind.Analyze) || pending.Contains(FontOperationKind.RebuildDerivedData))
        {
            return null;
        }

        return await CreateTaskAsync(FontOperationKind.Analyze, idempotencyKey, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Creates an idempotent scheduled task request that intentionally selects no physical files.</summary>
    /// <param name="kind">The supported scheduled operation.</param>
    /// <param name="idempotencyKey">The unique retry key for this scheduled invocation.</param>
    /// <param name="cancellationToken">A token that cancels request persistence.</param>
    /// <returns>The new request, or the existing identical request for the key.</returns>
    /// <exception cref="ArgumentException">Thrown when the operation is not a task-only operation or the key is empty.</exception>
    public async Task<OperationRequest> CreateTaskAsync(
        FontOperationKind kind,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (kind is not FontOperationKind.Analyze and not FontOperationKind.Purge and not FontOperationKind.RebuildDerivedData)
        {
            throw new ArgumentException("Only analysis, purge, and derived-data rebuild can be created without a physical file selection.", nameof(kind));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        var request = new OperationRequest
        {
            Kind = kind,
            Status = OperationRequestStatus.Pending,
            IdempotencyKey = idempotencyKey.Trim(),
            RequestJson = "{}",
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
