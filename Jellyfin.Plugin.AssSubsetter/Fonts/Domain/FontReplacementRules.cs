namespace Jellyfin.Plugin.AssSubsetter.Fonts.Domain;

/// <summary>Which Face relationships retention and quarantine act on.</summary>
internal static class FontReplacementRules
{
    /// <summary>
    /// Whether retention and quarantine act on the relationship. Exact copies, equivalent content and coverage supersets
    /// always count, so they join one retention component whichever way they replace. A small glyph difference counts
    /// only when it replaces, which it does when a newer release of the same font redraws a few glyphs; otherwise it is
    /// a finding for the report.
    /// </summary>
    /// <param name="kind">The relationship.</param>
    /// <param name="direction">The direction the relationship records.</param>
    /// <returns>Whether the relationship can let one Face stand in for the other.</returns>
    internal static bool IsAutomatic(FontRelationshipKind kind, FontReplacementDirection direction) => kind switch
    {
        FontRelationshipKind.IdenticalFileHash
            or FontRelationshipKind.StrictFaceDuplicate
            or FontRelationshipKind.RenderingAndLayoutEquivalent
            or FontRelationshipKind.MetadataOnlyDifference
            or FontRelationshipKind.CoverageSuperset => true,
        FontRelationshipKind.SmallGlyphDifference => direction != FontReplacementDirection.None,
        _ => false
    };

    /// <summary>Whether one Face of a related pair can replace the other.</summary>
    /// <param name="direction">The direction the relationship records, whose left Face has the lower identifier.</param>
    /// <param name="replacementFaceId">The Face that stays.</param>
    /// <param name="replacedFaceId">The Face that goes.</param>
    /// <returns>Whether the direction lets the first Face replace the second.</returns>
    internal static bool Replaces(FontReplacementDirection direction, long replacementFaceId, long replacedFaceId)
        => direction == FontReplacementDirection.Both
            || direction == (replacementFaceId < replacedFaceId ? FontReplacementDirection.LeftReplacesRight : FontReplacementDirection.RightReplacesLeft);
}
