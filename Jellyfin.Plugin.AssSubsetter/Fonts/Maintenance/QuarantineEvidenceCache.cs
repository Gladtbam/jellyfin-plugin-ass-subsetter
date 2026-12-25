using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

/// <summary>
///     Reuses a file's hash within one run while its length, modification time, identity and link count are unchanged,
///     so a replacement retained for many duplicates is read once.
/// </summary>
/// <param name="fileSystem">The no-overwrite filesystem adapter.</param>
internal sealed class QuarantineEvidenceCache(IQuarantineFileSystem fileSystem)
{
    private readonly Dictionary<string, QuarantineFileEvidence> _evidence = new(FontPathComparison.Comparer);

    public async Task<QuarantineFileEvidence?> ReadAsync(string path, CancellationToken cancellationToken)
    {
        if (_evidence.TryGetValue(path, out var cached))
        {
            var metadata = await fileSystem.ReadMetadataAsync(path, cancellationToken).ConfigureAwait(false);
            if (metadata is not null
                && metadata.Size == cached.Size
                && metadata.ModifiedUtc == cached.ModifiedUtc
                && string.Equals(metadata.PhysicalIdentity, cached.PhysicalIdentity, StringComparison.Ordinal)
                && metadata.LinkCount == cached.LinkCount)
            {
                return cached;
            }
        }

        var current = await fileSystem.ReadEvidenceAsync(path, cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            _evidence.Remove(path);
        }
        else
        {
            _evidence[path] = current;
        }

        return current;
    }
}
