using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Persistence;

internal static class DeepEvidenceQueries
{
    /// <summary>Loads the evidence of one file, or null when none matches its content and the key.</summary>
    public static async Task<string?> LoadReusableDeepEvidenceAsync(this IFontAnalysisEvidenceRepository repository, FontFileRecord file, string evidenceKey, CancellationToken cancellationToken)
        => (await repository.LoadReusableDeepEvidenceAsync([file], evidenceKey, cancellationToken)).GetValueOrDefault(file.Id);
}
