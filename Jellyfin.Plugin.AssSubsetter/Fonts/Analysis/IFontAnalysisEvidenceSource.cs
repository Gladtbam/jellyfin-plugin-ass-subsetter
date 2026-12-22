using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <summary>Loads the evidence one inventory generation is analyzed by.</summary>
public interface IFontAnalysisEvidenceSource
{
    /// <summary>Loads what the scan recorded about every Face and file of the generation, without opening the files.</summary>
    /// <param name="generationId">The inventory generation to analyze.</param>
    /// <param name="cancellationToken">A token that cancels evidence loading.</param>
    /// <returns>The immutable analysis snapshot.</returns>
    Task<FontAnalysisSnapshot> LoadAsync(long generationId, CancellationToken cancellationToken);

    /// <summary>Inspects selected files, or reuses the verified evidence of an earlier inspection.</summary>
    /// <param name="generationId">The inventory generation being analyzed.</param>
    /// <param name="fileIds">The distinct candidate physical-file identifiers.</param>
    /// <param name="glyphFaceIds">The Faces whose rendered glyphs are fingerprinted, or <see langword="null"/> for every Face.</param>
    /// <param name="cancellationToken">A token that cancels file reading or glyph evidence construction.</param>
    /// <returns>The replacement deep Face and file-quality evidence.</returns>
    Task<FontDeepAnalysisEvidence> LoadFilesAsync(
        long generationId,
        IReadOnlyList<long> fileIds,
        IReadOnlySet<long>? glyphFaceIds,
        CancellationToken cancellationToken);

    /// <summary>Releases what the source kept for an analysis of the generation, once that analysis has ended.</summary>
    /// <param name="generationId">The inventory generation the analysis read.</param>
    void Release(long generationId);
}
