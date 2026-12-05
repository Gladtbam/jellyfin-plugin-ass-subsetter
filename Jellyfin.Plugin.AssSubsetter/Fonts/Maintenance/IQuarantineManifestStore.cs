using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

/// <summary>Persists immutable recovery manifests beside quarantine contents.</summary>
public interface IQuarantineManifestStore
{
    /// <summary>Durably records the complete current manifest; a load returns it, or the state before it if the save did not finish.</summary>
    /// <param name="manifest">The complete manifest document.</param>
    /// <param name="cancellationToken">A token that cancels before anything is written.</param>
    /// <returns>A task representing durable persistence.</returns>
    Task SaveAsync(QuarantineManifest manifest, CancellationToken cancellationToken);

    /// <summary>Loads every valid durable quarantine manifest.</summary>
    /// <param name="cancellationToken">A token that cancels enumeration.</param>
    /// <returns>The valid manifests ordered by batch identifier.</returns>
    Task<IReadOnlyList<QuarantineManifest>> LoadAllAsync(CancellationToken cancellationToken);
}
