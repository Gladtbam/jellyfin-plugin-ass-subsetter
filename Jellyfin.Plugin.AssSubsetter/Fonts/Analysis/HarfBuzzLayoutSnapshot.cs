namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <summary>The layout HarfBuzz loads from one face.</summary>
/// <param name="SubstitutionLookupCount">The GSUB lookup count HarfBuzz sees.</param>
/// <param name="PositioningLookupCount">The GPOS lookup count HarfBuzz sees.</param>
/// <param name="HasGlyphClasses">Whether HarfBuzz sees GDEF glyph classes.</param>
internal sealed record HarfBuzzLayoutSnapshot(int SubstitutionLookupCount, int PositioningLookupCount, bool HasGlyphClasses);
