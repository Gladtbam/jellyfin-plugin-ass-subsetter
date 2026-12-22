using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

/// <summary>
///     Decides which quarantined source paths readers must not lease: those the published inventory still lists with the
///     quarantined file's physical identity although that file is no longer at the path.
/// </summary>
public sealed class QuarantineFenceCalculator
{
    private readonly IQuarantineManifestStore _manifests;
    private readonly IFontInventoryReader _repository;
    private readonly ILogger _logger;
    private readonly IPhysicalFileIdentityProvider _identity;

    /// <summary>Initializes a new instance of the <see cref="QuarantineFenceCalculator"/> class.</summary>
    /// <param name="manifests">The durable quarantine journal.</param>
    /// <param name="repository">The published inventory.</param>
    /// <param name="logger">Receives unreadable manifests and calculation failures.</param>
    /// <param name="identity">Reads the physical identity of the file now at a path.</param>
    public QuarantineFenceCalculator(IQuarantineManifestStore manifests, IFontInventoryReader repository, ILogger<QuarantineFenceCalculator> logger, IPhysicalFileIdentityProvider? identity = null)
    {
        _manifests = manifests ?? throw new ArgumentNullException(nameof(manifests));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _identity = identity ?? new PlatformPhysicalFileIdentityProvider();
    }

    /// <summary>Loads every readable manifest, logging and skipping a damaged one.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The readable manifests.</returns>
    public Task<IReadOnlyList<QuarantineManifest>> LoadManifestsAsync(CancellationToken cancellationToken)
        => _manifests.LoadReadableAsync(
            (path, exception) => _logger.LogError(exception, "[AssSubsetter] A quarantine manifest could not be read; its fonts are not fenced. Path: {ManifestPath}.", path),
            cancellationToken);

    /// <summary>Computes the fences against the current publication.</summary>
    /// <param name="cancellationToken">Cancels the calculation.</param>
    /// <returns>The paths to fence, or <see langword="null"/> when they could not be computed and the current fences should stay.</returns>
    public async Task<IReadOnlyCollection<string>?> ComputeAsync(CancellationToken cancellationToken)
    {
        try
        {
            var manifests = await LoadManifestsAsync(cancellationToken).ConfigureAwait(false);
            var published = await _repository.LoadPublishedFileEvidenceByPathAsync(CandidatePaths(manifests), cancellationToken).ConfigureAwait(false);
            return Compute(manifests, published.ToLookup(file => file.Path, FontPathComparison.Comparer));
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(exception, "[AssSubsetter] Quarantine fences could not be recomputed; the previous fences stay in place.");
            return null;
        }
    }

    /// <summary>Lists the source paths that may need a fence.</summary>
    /// <param name="manifests">The quarantine manifests.</param>
    /// <returns>The distinct source paths of items that are not restored to their original path.</returns>
    public static HashSet<string> CandidatePaths(IEnumerable<QuarantineManifest> manifests)
        => manifests.SelectMany(manifest => manifest.Items).Where(MayNeedFence).Select(item => item.SourcePath).ToHashSet(FontPathComparison.Comparer);

    /// <summary>Computes the fences from loaded manifests and published file evidence.</summary>
    /// <param name="manifests">The quarantine manifests.</param>
    /// <param name="publishedByPath">The published identity evidence of the candidate paths.</param>
    /// <returns>The paths to fence.</returns>
    public IReadOnlyCollection<string> Compute(
        IEnumerable<QuarantineManifest> manifests,
        ILookup<string, (string Path, string PhysicalIdentity, long GenerationId)> publishedByPath)
    {
        ArgumentNullException.ThrowIfNull(publishedByPath);
        var fences = new HashSet<string>(FontPathComparison.Comparer);
        foreach (var item in manifests.SelectMany(manifest => manifest.Items).Where(MayNeedFence))
        {
            if (!fences.Contains(item.SourcePath)
                && publishedByPath[item.SourcePath].Any(file => string.Equals(file.PhysicalIdentity, item.SourcePhysicalIdentity, StringComparison.Ordinal))
                && !OriginalFilePresent(item.SourcePath, item.SourcePhysicalIdentity))
            {
                fences.Add(item.SourcePath);
            }
        }

        return fences;
    }

    /// <summary>
    ///     A font restored to its original path is readable there again, even when a cross-volume restore gave it a new
    ///     physical identity. Every other item, including one restored beside an occupied original path, keeps its fence
    ///     while the publication still lists the quarantined file.
    /// </summary>
    private static bool MayNeedFence(QuarantineManifestItem item)
        => item.Status != QuarantineItemStatus.Restored || item.RestoredPath is not null;

    /// <summary>Checks whether the file now at a path is still the one with the given physical identity.</summary>
    /// <param name="path">The original path of a moved font.</param>
    /// <param name="identity">The moved font's physical identity.</param>
    /// <returns><see langword="true"/> when that font is at the path; an unreadable path counts as absent.</returns>
    internal bool OriginalFilePresent(string path, string identity)
    {
        try
        {
            return File.Exists(path) && string.Equals(_identity.GetIdentity(path), identity, StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
