using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

/// <summary>Loads reusable deep evidence for a batch of unchanged files in one query.</summary>
public interface IFontDeepEvidenceBatchReader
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
}
