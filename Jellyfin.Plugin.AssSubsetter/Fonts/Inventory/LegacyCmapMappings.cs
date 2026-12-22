using System.Collections.Generic;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>The characters a renderer draws through a Face's legacy cmap.</summary>
/// <param name="Mappings">Unicode scalar to glyph mappings, in scalar order.</param>
/// <param name="Complete">Whether no character's code is mapped to two glyphs.</param>
internal sealed record LegacyCmapMappings(IReadOnlyDictionary<uint, ushort> Mappings, bool Complete);
