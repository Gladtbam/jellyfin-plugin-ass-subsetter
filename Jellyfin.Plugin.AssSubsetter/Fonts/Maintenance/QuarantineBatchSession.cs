using System;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

/// <summary>One quarantine batch being worked on: its row and the latest copy of its manifest, which are saved together.</summary>
/// <param name="store">Saves both.</param>
/// <param name="batch">The batch row.</param>
/// <param name="manifest">The manifest as last saved.</param>
internal sealed class QuarantineBatchSession(QuarantineBatchStore store, MaintenanceBatch batch, QuarantineManifest manifest)
{
    internal QuarantineManifest Current { get; private set; } = manifest;

    internal async Task<QuarantineManifestItem> SaveAsync(int index, QuarantineManifestItem item)
    {
        QuarantineManifestItem[] items = [.. Current.Items];
        items[index] = item;
        Current = Current with { Items = items };
        await store.PersistItemAsync(batch, Current, index).ConfigureAwait(false);
        return item;
    }

    internal async Task<bool> SaveIfChangedAsync(int index, QuarantineManifestItem item)
    {
        if (item == Current.Items[index])
        {
            return false;
        }

        await SaveAsync(index, item).ConfigureAwait(false);
        return true;
    }

    internal async Task<MaintenanceBatch> FinishAsync(MaintenanceBatchStatus status, DateTimeOffset completedUtc)
    {
        // Every item was saved when it changed, so only the batch's own columns are left to write.
        var finished = QuarantineBatchStore.BatchWithManifest(batch, Current, status, completedUtc);
        await store.PersistAsync(finished with { Items = [] }, Current, default).ConfigureAwait(false);
        return finished;
    }
}
