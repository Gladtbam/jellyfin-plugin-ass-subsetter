using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

/// <summary>Reads inventory evidence and caches reusable deep analysis results.</summary>
public interface IFontAnalysisEvidenceRepository : IFontInventoryReader
{
    /// <summary>Loads reusable validated evidence for every unchanged physical file that has it.</summary>
    /// <param name="files">The current generation's file identities and inventory fingerprints.</param>
    /// <param name="evidenceKey">The parser and native-environment compatibility key.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The stored payload of each file that has compatible evidence, keyed by file identifier.</returns>
    Task<IReadOnlyDictionary<long, string>> LoadReusableDeepEvidenceAsync(
        IReadOnlyList<FontFileRecord> files,
        string evidenceKey,
        CancellationToken cancellationToken);

    /// <summary>Persists validated evidence for the content of one physical file, beyond the lifetime of its generation.</summary>
    /// <param name="fileId">The current persisted file identifier; nothing is stored when it no longer exists.</param>
    /// <param name="evidenceKey">The parser and native-environment compatibility key.</param>
    /// <param name="payload">The serialized comparison and quality evidence.</param>
    /// <param name="cancellationToken">Cancels persistence.</param>
    /// <returns>A task representing persistence.</returns>
    Task SaveDeepEvidenceAsync(long fileId, string evidenceKey, string payload, CancellationToken cancellationToken);
}
