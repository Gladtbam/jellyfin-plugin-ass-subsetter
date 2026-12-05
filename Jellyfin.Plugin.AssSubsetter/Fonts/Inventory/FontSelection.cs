using System;
using System.Collections.Generic;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>
/// The Faces one ASS font request is drawn from: the Face that best matches its style, followed by Faces of the same
/// family that supply characters it lacks, in the order libass would reach for them.
/// </summary>
public sealed class FontSelection
{
    /// <summary>Initializes a new instance of the <see cref="FontSelection"/> class.</summary>
    /// <param name="parts">The primary part first, then the supplementary parts.</param>
    public FontSelection(IReadOnlyList<FontSelectionPart> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        ArgumentOutOfRangeException.ThrowIfZero(parts.Count);
        Parts = parts;
    }

    /// <summary>Gets the Face chosen by style.</summary>
    public RuntimeFontFace Primary => Parts[0].Face;

    /// <summary>Gets the primary part first, then the supplementary parts.</summary>
    public IReadOnlyList<FontSelectionPart> Parts { get; }
}
