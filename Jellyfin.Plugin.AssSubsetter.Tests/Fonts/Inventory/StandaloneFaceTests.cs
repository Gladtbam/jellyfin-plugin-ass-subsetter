using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;
using SkiaSharp;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;

public sealed class StandaloneFaceTests
{
    private static readonly uint _nameTag = OpenTypeTag.FromString("name");

    [Fact]
    public void Copy_ShouldHoldTheCollectionFacesTablesByteForByte()
    {
        var collection = TestFontBuilder.Collection(GeneratedAnalysisFont.Create(), DefaultFont());
        var face = OpenTypeFontReader.Read(collection).Faces[1];

        var copy = OpenTypeFontReader.Read(Assert.IsType<byte[]>(StandaloneFace.Copy(face)));

        Assert.False(copy.IsCollection);
        var standalone = Assert.Single(copy.Faces);
        Assert.Equal(face.ScalerType, standalone.ScalerType);
        Assert.Equal(face.Tables.Keys.Order(), standalone.Tables.Keys.Order());
        Assert.All(face.Tables.Values, table =>
        {
            var copied = standalone.Tables[table.Tag];
            Assert.Equal(table.Checksum, copied.Checksum);
            Assert.Equal(table.Data.ToArray(), copied.Data.ToArray());
            Assert.Equal(0, copied.Offset % 4);
        });
        Assert.Equal(FontFingerprintBuilder.BuildStrictFingerprint(face).ToArray(), FontFingerprintBuilder.BuildStrictFingerprint(standalone).ToArray());
    }

    [Fact]
    public void Copy_ShouldKeepOneCopyOfTablesThatShareARange()
    {
        // Some fonts point two tags, such as bdat and EBDT, at the same bytes.
        var source = new byte[96];
        Random.Shared.NextBytes(source);
        var face = Face(source, ("EBDT", 16, 64), ("bdat", 16, 64), ("head", 80, 16));

        var copy = Assert.IsType<byte[]>(StandaloneFace.Copy(face));

        var standalone = OpenTypeFontReader.Read(copy).Faces[0];
        Assert.Equal(standalone.Tables[OpenTypeTag.FromString("EBDT")].Offset, standalone.Tables[OpenTypeTag.FromString("bdat")].Offset);
        Assert.Equal(source.AsSpan(16, 64).ToArray(), standalone.Tables[OpenTypeTag.FromString("bdat")].Data.ToArray());
        Assert.Equal(source.AsSpan(80, 16).ToArray(), standalone.Tables[OpenTypeTag.FromString("head")].Data.ToArray());
        Assert.Equal(12 + (3 * 16) + 64 + 16, copy.Length);
    }

    [Fact]
    public void Copy_ShouldRefuseTablesThatOverlapBeyondTheBytesTheySpan()
    {
        // A crafted directory could otherwise make a small file expand into a copy many times its size.
        var source = new byte[128];
        var face = Face(source, ("glyf", 0, 128), ("loca", 1, 127), ("hmtx", 2, 126));

        Assert.Null(StandaloneFace.Copy(face));
        Assert.Null(SkiaFaceLoader.OpenStandalone(face));
    }

    [Fact]
    public void Copy_ShouldWriteAReplacedTableWithItsOwnChecksum()
    {
        var face = OpenTypeFontReader.Read(GeneratedAnalysisFont.Create()).Faces[0];
        byte[] replacement = [1, 2, 3, 4, 5];

        var copy = OpenTypeFontReader.Read(Assert.IsType<byte[]>(StandaloneFace.Copy(face, new Dictionary<uint, byte[]> { [_nameTag] = replacement }))).Faces[0];

        Assert.Equal(replacement, copy.Tables[_nameTag].Data.ToArray());
        Assert.Equal(0x01020304U + 0x05000000U, copy.Tables[_nameTag].Checksum);
        Assert.All(face.Tables.Values.Where(table => table.Tag != _nameTag), table => Assert.Equal(table.Data.ToArray(), copy.Tables[table.Tag].Data.ToArray()));
        Assert.Throws<ArgumentException>(() => StandaloneFace.Copy(face, new Dictionary<uint, byte[]> { [OpenTypeTag.FromString("GSUB")] = replacement }));
    }

    private static OpenTypeFace Face(byte[] source, params (string Tag, int Offset, int Length)[] tables)
    {
        var memory = new ReadOnlyMemory<byte>(source);
        return new OpenTypeFace(
            1,
            0,
            0x00010000,
            tables.ToDictionary(
                table => OpenTypeTag.FromString(table.Tag),
                table => new OpenTypeTable(OpenTypeTag.FromString(table.Tag), 0, table.Offset, table.Length, memory.Slice(table.Offset, table.Length))));
    }

    private static byte[] DefaultFont()
    {
        using var stream = SKTypeface.Default.OpenStream();
        using var data = SKData.Create(stream);
        return data.ToArray();
    }
}
