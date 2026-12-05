using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Services;

/// <summary>
/// The Faces a SUP draws the characters no embedded subset covers with, and the characters each one draws. They are
/// embedded under one family name that libass uses as its default family, which it reaches both for a family that
/// matches no embedded font and for a glyph the matched family lacks, as a client's libass reaches its system fonts.
/// </summary>
internal sealed class FontFallbackPlan
{
    internal FontFallbackPlan(IReadOnlyList<FontSelectionPart> parts, IReadOnlyList<uint> uncovered)
    {
        Parts = parts;
        Uncovered = uncovered;
    }

    /// <summary>Gets the plan of a subtitle that needs no fallback.</summary>
    public static FontFallbackPlan None { get; } = new([], []);

    /// <summary>Gets the fallback Faces in the order they were chosen, each with the characters it alone draws.</summary>
    public IReadOnlyList<FontSelectionPart> Parts { get; }

    /// <summary>Gets the characters, in ascending order, that no selectable Face covers; they render blank.</summary>
    public IReadOnlyList<uint> Uncovered { get; }

    /// <summary>Gets a value indicating whether no fallback Face is needed.</summary>
    public bool IsEmpty => Parts.Count == 0;

    /// <summary>Determines whether a fallback Face lives in the file at a lease path.</summary>
    /// <param name="pathKey">A path normalized by <see cref="FontAcquisition.PathKey"/>.</param>
    /// <returns><see langword="true"/> when the plan reads that file.</returns>
    public bool Uses(string pathKey)
        => Parts.Any(part => FontPathComparison.Comparer.Equals(FontAcquisition.PathKey(part.Face.Path), pathKey));

    /// <summary>
    /// Describes exactly what the plan embeds: each Face's content and index and the characters it draws, because
    /// which Face draws a character depends on the rest of the library, not only on the subtitle.
    /// </summary>
    /// <param name="hash">Returns a Face's content hash, or <see langword="null"/> when its bytes were not read.</param>
    /// <returns>The identity, empty when no fallback is needed so that such subtitles keep their cache identity.</returns>
    internal string Identity(Func<RuntimeFontFace, string?> hash)
    {
        var builder = new StringBuilder();
        foreach (var part in Parts)
        {
            if (hash(part.Face) is not { } partHash)
            {
                return "unreadable";
            }

            builder.Append(builder.Length == 0 ? string.Empty : "+")
                .Append(SubtitleFontDependencies.FaceIdentity(partHash, part.Face.FaceIndex))
                .Append('[').AppendJoin(',', part.Characters).Append(']');
        }

        return builder.ToString();
    }
}
