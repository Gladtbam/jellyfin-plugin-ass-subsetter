using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

/// <summary>Keeps the durable manifest of a quarantine batch and its database rows in step.</summary>
/// <param name="repository">The durable font repository.</param>
/// <param name="manifestStore">The durable recovery-manifest store.</param>
/// <param name="logger">Records what was skipped or failed.</param>
internal sealed class QuarantineBatchStore(IFontRepository repository, IQuarantineManifestStore manifestStore, ILogger logger)
{
    internal static MaintenanceBatch BatchWithManifest(
        MaintenanceBatch batch,
        QuarantineManifest manifest,
        MaintenanceBatchStatus status,
        DateTimeOffset? completedUtc)
        => WithManifestSummary(batch, manifest) with
        {
            Status = status,
            CompletedUtc = completedUtc,
            Items = [.. manifest.Items.Select(item => ToRecord(batch.Id, item))]
        };

    /// <summary>Finds one batch's manifest without letting another batch's damaged manifest stop the request.</summary>
    /// <param name="match">Selects the wanted manifest.</param>
    /// <param name="cancellationToken">Cancels the load.</param>
    /// <returns>The manifest if it can be read, and the error of the first one that cannot.</returns>
    internal async Task<(QuarantineManifest? Manifest, Exception? Unreadable)> FindManifestAsync(Func<QuarantineManifest, bool> match, CancellationToken cancellationToken)
    {
        Exception? unreadable = null;
        var manifests = await manifestStore.LoadReadableAsync(
            (path, exception) =>
            {
                unreadable ??= exception;
                logger.LogWarning(exception, "[AssSubsetter] A quarantine manifest could not be read. Path: {ManifestPath}.", path);
            },
            cancellationToken).ConfigureAwait(false);
        return (manifests.SingleOrDefault(match), unreadable);
    }

    internal Task PersistItemAsync(MaintenanceBatch batch, QuarantineManifest manifest, int index)
        => PersistAsync(
            WithManifestSummary(batch, manifest) with { Items = [ToRecord(batch.Id, manifest.Items[index])] },
            manifest,
            CancellationToken.None);

    internal async Task PersistAsync(
        MaintenanceBatch batch,
        QuarantineManifest manifest,
        CancellationToken cancellationToken)
    {
        await manifestStore.SaveAsync(manifest, cancellationToken).ConfigureAwait(false);
        await repository.UpdateMaintenanceBatchAsync(batch, cancellationToken).ConfigureAwait(false);
    }

    internal Task ReplayManifestAsync(MaintenanceBatch batch, QuarantineManifest manifest, CancellationToken cancellationToken)
    {
        // The manifest can be ahead of SQLite after an interrupted write, including for terminal items.
        var stored = batch.Items.ToDictionary(item => item.FileId);
        QuarantineItemRecord[] changed =
        [
            .. manifest.Items.Select(item => ToRecord(batch.Id, item)).Where(item =>
                !stored.TryGetValue(item.FileId, out var previous)
                || !MatchesProjection(previous, item))
        ];
        var next = WithManifestSummary(batch, manifest);
        return changed.Length == 0 && next.SummaryJson == batch.SummaryJson
            ? Task.CompletedTask
            : repository.UpdateMaintenanceBatchAsync(next with { Items = changed }, cancellationToken);
    }

    private static bool MatchesProjection(QuarantineItemRecord stored, QuarantineItemRecord manifestItem)
    {
        var projection = stored with { Id = manifestItem.Id, Sha256 = manifestItem.Sha256 };
        return projection == manifestItem && stored.Sha256.Span.SequenceEqual(manifestItem.Sha256.Span);
    }

    private static QuarantineItemRecord ToRecord(long batchId, QuarantineManifestItem item)
        => new()
        {
            MaintenanceBatchId = batchId,
            FileId = item.FileId,
            SourcePath = item.SourcePath,
            StagingPath = item.StagingPath,
            QuarantinePath = item.QuarantinePath,
            Sha256 = item.Sha256,
            Size = item.Size,
            Status = item.Status,
            QuarantinedUtc = item.QuarantinedUtc,
            ExpiresUtc = item.ExpiresUtc,
            RestoredUtc = item.RestoredUtc,
            Error = item.Error
        };

    private static MaintenanceBatch WithManifestSummary(MaintenanceBatch batch, QuarantineManifest manifest)
    {
        var quarantined = manifest.Items.Count(item => item.Status == QuarantineItemStatus.Quarantined);
        var summary = JsonSerializer.Serialize(
            new
            {
                items = manifest.Items.Count,
                quarantined,
                failed = manifest.Items.Count - quarantined
            },
            JsonSerializerOptions.Web);
        return batch with { SummaryJson = summary };
    }
}
