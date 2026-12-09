using System;
using System.Buffers.Binary;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>Writes a version 3.0 post table in place of one hb-subset cannot read.</summary>
/// <remarks>
/// hb-subset refuses a whole Face whose post table it cannot read, and HarfBuzz reads only version 1.0, version 3.0
/// and a version 2.0 whose glyph name index fits, each in at least 32 bytes. Apple's version 4.0, which Mac fonts such
/// as DynaFont's TTM fonts carry, and the deprecated version 2.5 are among those it refuses. FreeType, and so libass,
/// draws such a Face as any other: past its header the post table only names or encodes glyphs, which neither uses.
/// The version 3.0 table keeps the header (italic angle, underline position and thickness, fixed pitch and memory
/// hints), with zeros for whatever part of it a short table lacks, and names no glyphs.
/// </remarks>
internal static class PostTable
{
    private const int HeaderLength = 32;
    private const uint Version3 = 0x00030000;
    private static readonly uint _postTag = OpenTypeTag.FromString("post");

    /// <summary>Gets the tag of the post table.</summary>
    internal static uint Tag => _postTag;

    /// <summary>Builds the version 3.0 post table that replaces a Face's own when HarfBuzz cannot read it.</summary>
    /// <param name="face">The bounds-checked Face table directory.</param>
    /// <returns>The replacement table, or <see langword="null"/> when the Face has no post table or HarfBuzz reads it.</returns>
    internal static byte[]? Replacement(OpenTypeFace face)
    {
        ArgumentNullException.ThrowIfNull(face);
        if (!face.Tables.TryGetValue(_postTag, out var table) || IsReadable(table.Data.Span))
        {
            return null;
        }

        var post = new byte[HeaderLength];
        table.Data.Span[..Math.Min(table.Length, HeaderLength)].CopyTo(post);
        BinaryPrimitives.WriteUInt32BigEndian(post, Version3);
        return post;
    }

    // hb-ot-post-table.hh: a version 2.0 table also needs its glyph name index array, after the glyph count at byte 32.
    private static bool IsReadable(ReadOnlySpan<byte> post)
        => post.Length >= HeaderLength && BinaryPrimitives.ReadUInt32BigEndian(post) switch
        {
            0x00010000 or Version3 => true,
            0x00020000 => post.Length >= HeaderLength + 2 && post.Length - HeaderLength - 2 >= BinaryPrimitives.ReadUInt16BigEndian(post[HeaderLength..]) * 2,
            _ => false
        };
}
