using System.Collections.Generic;

namespace Jellyfin.Plugin.AssSubsetter.Models;

/// <summary>
///     Format-neutral output of ASS font subsetting.
/// </summary>
/// <param name="AssContent">Rewritten ASS content without a Fonts section.</param>
/// <param name="Fonts">Separate subset font attachments.</param>
public sealed record SubsetArtifact(string AssContent, IReadOnlyList<SubsetFontAttachment> Fonts)
{
    /// <summary>Gets a value indicating whether any requested font could not be prepared.</summary>
    public bool HasMissingFonts { get; init; }

    /// <summary>
    ///     Gets the family name the fallback attachments are embedded under, which a renderer uses as its default
    ///     family, or <see langword="null" /> when the artifact has none. Only SUP artifacts carry fallback fonts.
    /// </summary>
    public string? FallbackFamily { get; init; }

    /// <summary>Gets the number of distinct characters no attachment can draw, which render blank.</summary>
    public int UncoveredCharacterCount { get; init; }
}
