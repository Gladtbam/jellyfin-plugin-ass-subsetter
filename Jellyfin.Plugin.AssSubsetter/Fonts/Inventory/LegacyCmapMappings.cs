using System.Collections.Generic;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>The characters a renderer draws through a Face's legacy cmap.</summary>
/// <param name="EncodingId">The Windows cmap encoding the mappings come from.</param>
/// <param name="CodePage">The Windows code page characters are encoded in to look them up.</param>
/// <param name="Mappings">Unicode scalar to glyph mappings, in scalar order.</param>
/// <param name="Complete">Whether no character's code is mapped to two glyphs.</param>
internal sealed record LegacyCmapMappings(ushort EncodingId, int CodePage, IReadOnlyDictionary<uint, ushort> Mappings, bool Complete);
