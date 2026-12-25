using System.Collections.Generic;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>What <see cref="CmapReader"/> read from a cmap.</summary>
/// <param name="Coverage">The characters it maps to one glyph each, in order.</param>
/// <param name="Selectors">The variation selectors it supports.</param>
/// <param name="VariationMappings">Its variation sequences, empty when only the inventory asked.</param>
/// <param name="Mappings">The glyph of every covered character, empty when only the inventory asked.</param>
/// <param name="IsComplete">Whether these describe the whole cmap.</param>
/// <param name="ValidCount">How many Unicode or symbol encoding records could be read.</param>
/// <param name="Failure">Why a subtable was left out, or no character is covered.</param>
internal sealed record CmapCoverage(
    IReadOnlyList<UnicodeRange> Coverage,
    IReadOnlyList<uint> Selectors,
    IReadOnlyList<UnicodeVariationMapping> VariationMappings,
    IReadOnlyDictionary<uint, ushort> Mappings,
    bool IsComplete,
    int ValidCount,
    string? Failure);
