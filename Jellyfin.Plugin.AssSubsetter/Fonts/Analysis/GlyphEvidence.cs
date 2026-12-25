using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <summary>What the characters of one Face draw.</summary>
/// <param name="Characters">The fingerprint of each character's glyph; empty when only the mapping was read.</param>
/// <param name="BlankCharacters">The characters whose glyph draws nothing.</param>
/// <param name="Variations">The fingerprint of each variation sequence's glyph.</param>
/// <param name="GlyphMap">The glyph of each covered character, in order, as big-endian 16-bit numbers.</param>
/// <param name="VariationGlyphs">The glyph of each variation sequence.</param>
/// <param name="UnencodedGlyphs">One digest of the glyphs no character reaches, when fingerprints were read.</param>
internal sealed record GlyphEvidence(
    Dictionary<uint, ReadOnlyMemory<byte>> Characters,
    HashSet<uint> BlankCharacters,
    Dictionary<ulong, ReadOnlyMemory<byte>> Variations,
    byte[] GlyphMap,
    Dictionary<ulong, ushort> VariationGlyphs,
    ReadOnlyMemory<byte>? UnencodedGlyphs);
