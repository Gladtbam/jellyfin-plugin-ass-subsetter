using System.Buffers.Binary;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Native;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;

public sealed class PostTableTests
{
    private static readonly uint _postTag = OpenTypeTag.FromString("post");
    private static readonly uint _cmapTag = OpenTypeTag.FromString("cmap");

    [Theory]
    [InlineData(0x00010000u, 32, -1)]
    [InlineData(0x00010000u, 40, -1)]
    [InlineData(0x00030000u, 32, -1)]
    [InlineData(0x00020000u, 34 + (2 * GeneratedAnalysisFont.GlyphCount), GeneratedAnalysisFont.GlyphCount)]
    public void Replacement_ShouldLeaveAPostTableHarfBuzzReads(uint version, int length, int glyphCount)
    {
        var font = Font(version, length, glyphCount);

        Assert.Null(PostTable.Replacement(OpenTypeFontReader.Read(font).Faces[0]));
        Assert.NotNull(HarfBuzzSubsetNative.SubsetFont(font, 0, [0x21], NullLogger.Instance));
    }

    [Theory]
    [InlineData(0x00040000u, 32 + (2 * GeneratedAnalysisFont.GlyphCount), -1)] // Apple's, as in DynaFont's TTM fonts.
    [InlineData(0x00025000u, 34 + GeneratedAnalysisFont.GlyphCount, -1)]
    [InlineData(0x00050000u, 32, -1)]
    [InlineData(0x00010000u, 31, -1)]
    [InlineData(0x00020000u, 33, -1)] // No room for the glyph count.
    [InlineData(0x00020000u, 33 + (2 * GeneratedAnalysisFont.GlyphCount), GeneratedAnalysisFont.GlyphCount)] // One byte short of the index.
    public void Replacement_ShouldWriteAVersion3TableWithTheHeaderInPlaceOfOneHarfBuzzRefuses(uint version, int length, int glyphCount)
    {
        var font = Font(version, length, glyphCount);
        var post = OpenTypeFontReader.Read(font).Faces[0].Tables[_postTag].Data.ToArray();

        var replacement = Assert.IsType<byte[]>(PostTable.Replacement(OpenTypeFontReader.Read(font).Faces[0]));

        Assert.Equal(32, replacement.Length);
        Assert.Equal(0x00030000u, BinaryPrimitives.ReadUInt32BigEndian(replacement));
        var kept = Math.Min(length, 32);
        Assert.Equal(post[4..kept], replacement[4..kept]);
        Assert.All(replacement[kept..], value => Assert.Equal(0, value));

        // The subset keeps the header too: the underline libass draws and the fixed pitch FreeType reports.
        var subset = Assert.IsType<byte[]>(HarfBuzzSubsetNative.SubsetFont(font, 0, [0x21], NullLogger.Instance));
        var subsetPost = OpenTypeFontReader.Read(subset).Faces[0].Tables[_postTag].Data.ToArray();
        Assert.Equal(0x00030000u, BinaryPrimitives.ReadUInt32BigEndian(subsetPost));
        Assert.Equal(replacement[4..16], subsetPost[4..16]);
        Assert.Contains(0x21u, FontFaceInspector.Inspect(OpenTypeFontReader.Read(subset).Faces[0]).UnicodeMappings.Keys);
    }

    [Fact]
    public void Replacement_ShouldLeaveAFaceWithoutAPostTable()
    {
        var font = GeneratedAnalysisFont.Create(modify: tables => tables.Remove("post"));

        Assert.Null(PostTable.Replacement(OpenTypeFontReader.Read(font).Faces[0]));
        Assert.Null(SubsetSource.For(font, 0));
    }

    [Fact]
    public void SubsetSource_ShouldReplaceTheCmapAndThePostTableTogetherAndKeepHintingOnlyForALegacyCmap()
    {
        var legacy = GeneratedAnalysisFont.Create(CmapTables.Format2Big5((0xA4A4, 2)), tables => tables["post"] = Post(0x00040000, 42, -1));
        var lengthened = GeneratedAnalysisFont.Create(CmapTables.Format4ThroughGlyphArray((3, 1), 4, [(0x41, 1), (0x42, 3)], 0), tables => tables["post"] = Post(0x00040000, 42, -1));
        var postOnly = Font(0x00040000, 42, -1);

        var fromLegacy = Assert.IsType<SubsetSource>(SubsetSource.For(legacy, 0));
        var fromLengthened = Assert.IsType<SubsetSource>(SubsetSource.For(lengthened, 0));
        var fromPostOnly = Assert.IsType<SubsetSource>(SubsetSource.For(postOnly, 0));

        Assert.True(fromLegacy.KeepsHinting);
        Assert.False(fromLengthened.KeepsHinting);
        Assert.False(fromPostOnly.KeepsHinting);
        foreach (var (source, copy, cmapReplaced) in new[] { (legacy, fromLegacy, true), (lengthened, fromLengthened, true), (postOnly, fromPostOnly, false) })
        {
            var original = OpenTypeFontReader.Read(source).Faces[0];
            var face = OpenTypeFontReader.Read(copy.Data).Faces[0];
            Assert.Equal(0x00030000u, BinaryPrimitives.ReadUInt32BigEndian(face.Tables[_postTag].Data.Span));
            Assert.Equal(cmapReplaced, !original.Tables[_cmapTag].Data.Span.SequenceEqual(face.Tables[_cmapTag].Data.Span));
            Assert.All(original.Tables.Values.Where(table => table.Tag != _postTag && table.Tag != _cmapTag), table => Assert.Equal(table.Data.ToArray(), face.Tables[table.Tag].Data.ToArray()));
        }

        Assert.Contains(0x4E2Du, FontFaceInspector.Inspect(OpenTypeFontReader.Read(fromLegacy.Data).Faces[0]).UnicodeMappings.Keys);
        Assert.NotNull(HarfBuzzSubsetNative.SubsetFont(legacy, 0, [0x4E2D], NullLogger.Instance));
        Assert.NotNull(HarfBuzzSubsetNative.SubsetFont(lengthened, 0, [0x42], NullLogger.Instance));
    }

    private static byte[] Font(uint version, int length, int glyphCount)
        => GeneratedAnalysisFont.Create(modify: tables => tables["post"] = Post(version, length, glyphCount));

    // A post table with an italic angle of -12, an underline at -75 that is 50 thick, and fixed pitch, then zeros.
    private static byte[] Post(uint version, int length, int glyphCount)
    {
        var post = new byte[length];
        var header = new byte[32];
        BinaryPrimitives.WriteUInt32BigEndian(header, version);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), -12 << 16);
        BinaryPrimitives.WriteInt16BigEndian(header.AsSpan(8), -75);
        BinaryPrimitives.WriteInt16BigEndian(header.AsSpan(10), 50);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(12), 1);
        header.AsSpan(0, Math.Min(length, 32)).CopyTo(post);
        if (glyphCount >= 0)
        {
            BinaryPrimitives.WriteUInt16BigEndian(post.AsSpan(32), (ushort)glyphCount);
        }

        return post;
    }
}
