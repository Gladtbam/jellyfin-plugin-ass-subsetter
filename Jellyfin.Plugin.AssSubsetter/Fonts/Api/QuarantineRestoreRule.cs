using System;
using System.IO;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Api;

/// <summary>Decides, in one place, which quarantine items the page may offer for restore.</summary>
internal static class QuarantineRestoreRule
{
    /// <summary>Decides whether a restore request may select the item.</summary>
    /// <param name="item">The persisted quarantine item.</param>
    /// <param name="fileExists">Checks whether a file exists; <see cref="File.Exists(string?)"/> outside tests.</param>
    /// <returns>
    ///     <see langword="true"/> for a quarantined item, an interrupted restore, and any other state the restore accepts
    ///     whose quarantine copy is still on disk, such as a copy left after its replacement went missing.
    /// </returns>
    public static bool CanRestore(QuarantineItemRecord item, Func<string, bool> fileExists)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(fileExists);
        return QuarantineManifestItem.CanRequestRestore(item.Status)
            && (item.Status is QuarantineItemStatus.Quarantined or QuarantineItemStatus.Restoring || fileExists(item.QuarantinePath));
    }
}
