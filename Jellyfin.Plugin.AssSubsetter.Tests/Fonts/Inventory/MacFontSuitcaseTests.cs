using System.Buffers.Binary;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;

public sealed class MacFontSuitcaseTests
{
    private static readonly byte[] _family = [0, 1, 2, 3];

    [Fact]
    public void Standardize_ShouldReadASuitcaseWithOneSfntResourceAsThatFont()
    {
        var font = Font("Kaisho");
        var suitcase = MacSuitcaseBuilder.Build(("FOND", 300, _family), ("sfnt", 300, font), ("vers", 1, [1, 0]));

        Assert.True(MacFontSuitcase.IsSuitcase(suitcase));
        Assert.Equal(font, MacFontSuitcase.Standardize(suitcase));
    }

    [Fact]
    public void Standardize_ShouldReadSeveralSfntResourcesAsACollectionOfThemInTheOrderOfTheirIds()
    {
        // Rez keeps the order resources were added in; FreeType numbers the Faces by resource ID. A resource need not
        // end on a four-byte boundary, but each Face of a TTC starts on one.
        var bold = Font("Bold");
        byte[] regular = [.. Font("Regular"), 0];
        var italic = Font("Italic", padding: 3);
        var suitcase = MacSuitcaseBuilder.Build(("sfnt", 20, bold), ("FOND", 10, _family), ("sfnt", -5, regular), ("sfnt", 30, italic));

        var standardized = MacFontSuitcase.Standardize(suitcase);
        var collection = OpenTypeFontReader.Read(standardized);

        Assert.True(collection.IsCollection);
        Assert.All(Enumerable.Range(0, 3), index => Assert.Equal(0u, BinaryPrimitives.ReadUInt32BigEndian(standardized.AsSpan(12 + (index * 4))) % 4));
        Assert.Equal(3, collection.Faces.Count);
        byte[][] expected = [regular, bold, italic];
        for (var index = 0; index < expected.Length; index++)
        {
            var source = OpenTypeFontReader.Read(expected[index]).Faces[0];
            var face = collection.Faces[index];
            Assert.Equal(source.ScalerType, face.ScalerType);
            Assert.Equal(source.Tables.Keys.Order(), face.Tables.Keys.Order());
            Assert.All(source.Tables.Values, table =>
            {
                Assert.Equal(table.Checksum, face.Tables[table.Tag].Checksum);
                Assert.Equal(table.Data.ToArray(), face.Tables[table.Tag].Data.ToArray());
            });
            Assert.Equal(FontFaceInspector.Inspect(source).FamilyName, FontFaceInspector.Inspect(face).FamilyName);
        }
    }

    [Fact]
    public void Standardize_ShouldAcceptAMapThatStartsWithZerosInsteadOfACopyOfTheHeader()
    {
        var font = Font("Zeros");
        var suitcase = MacSuitcaseBuilder.Build(("sfnt", 1, font));
        suitcase.AsSpan(BinaryPrimitives.ReadInt32BigEndian(suitcase.AsSpan(4)), 16).Clear();

        Assert.Equal(font, MacFontSuitcase.Standardize(suitcase));
    }

    [Fact]
    public void Standardize_ShouldLeaveAResourceForkWhoseHeaderStartsAsAFontDoes()
    {
        // Resource data at 64 KiB makes the header start as a TrueType font does; FreeType tries the font drivers first.
        var suitcase = MacSuitcaseBuilder.Build(0x10000, ("sfnt", 1, Font("Shadowed")));

        Assert.False(MacFontSuitcase.IsSuitcase(suitcase));
        Assert.Same(suitcase, MacFontSuitcase.Standardize(suitcase));
    }

    [Fact]
    public void Standardize_ShouldLeaveFontsAndOtherFilesAsTheyAre()
    {
        var font = Font("Plain");
        byte[][] files = [font, TestFontBuilder.Collection(font, Font("Second")), [0, 0, 1], new byte[64]];

        Assert.All(files, file => Assert.Same(file, MacFontSuitcase.Standardize(file)));
        Assert.All(files, file => Assert.False(MacFontSuitcase.IsSuitcase(file)));
    }

    [Theory]
    [InlineData("map header copy")] // The map starts with neither a copy of the header nor zeros.
    [InlineData("overlap")] // The map lies inside the resource data.
    [InlineData("map past end")]
    [InlineData("negative type list")]
    public void Standardize_ShouldLeaveAFileThatIsNoResourceForkAsItIs(string damage)
    {
        var suitcase = MacSuitcaseBuilder.Build(("sfnt", 1, Font("Damaged")));
        var map = BinaryPrimitives.ReadInt32BigEndian(suitcase.AsSpan(4));
        switch (damage)
        {
            case "map header copy":
                suitcase[map + 3] ^= 1;
                break;
            case "overlap":
                var dataLength = BinaryPrimitives.ReadInt32BigEndian(suitcase.AsSpan(8)) + 8;
                BinaryPrimitives.WriteInt32BigEndian(suitcase.AsSpan(8), dataLength);
                BinaryPrimitives.WriteInt32BigEndian(suitcase.AsSpan(map + 8), dataLength);
                break;
            case "map past end":
                BinaryPrimitives.WriteInt32BigEndian(suitcase.AsSpan(12), suitcase.Length - map + 1);
                BinaryPrimitives.WriteInt32BigEndian(suitcase.AsSpan(map + 12), suitcase.Length - map + 1);
                break;
            default:
                BinaryPrimitives.WriteInt16BigEndian(suitcase.AsSpan(map + 24), -2);
                break;
        }

        Assert.False(MacFontSuitcase.IsSuitcase(suitcase));
        Assert.Same(suitcase, MacFontSuitcase.Standardize(suitcase));
        Assert.Equal("The SFNT scaler signature is unsupported.", Assert.Throws<InvalidDataException>(() => OpenTypeFontReader.Read(suitcase)).Message);
    }

    [Theory]
    [InlineData("no sfnt")] // Only bitmap fonts.
    [InlineData("attributes")] // The top bit of the attributes, which FreeType refuses.
    [InlineData("resource past end")]
    [InlineData("empty resource")]
    [InlineData("negative resource length")]
    [InlineData("collection resource")]
    [InlineData("table outside resource")] // It would be read from the next resource of the collection.
    public void Standardize_ShouldLeaveASuitcaseWithoutSfntResourcesItCanReadAsItIs(string damage)
    {
        var font = Font("First");
        var other = damage switch
        {
            "collection resource" => TestFontBuilder.Collection(font, Font("Inner")),
            "table outside resource" => TestFontBuilder.Sfnt().WithName("Outside").BuildWithOutOfBoundsTable("name"),
            _ => Font("Second")
        };
        var suitcase = damage == "no sfnt"
            ? MacSuitcaseBuilder.Build(("FOND", 1, _family), ("NFNT", 2, font))
            : MacSuitcaseBuilder.Build(("sfnt", 1, font), ("sfnt", 2, other));
        var reference = damage == "no sfnt" ? 0 : MacSuitcaseBuilder.Reference(suitcase, "sfnt") + 12;
        var second = MacSuitcaseBuilder.DefaultDataOffset + BinaryPrimitives.ReadInt32BigEndian(suitcase.AsSpan(reference + 4));
        switch (damage)
        {
            case "attributes":
                suitcase[reference + 4] = 0x80;
                break;
            case "resource past end":
                BinaryPrimitives.WriteInt32BigEndian(suitcase.AsSpan(second), suitcase.Length);
                break;
            case "empty resource":
                BinaryPrimitives.WriteInt32BigEndian(suitcase.AsSpan(second), 0);
                break;
            case "negative resource length":
                BinaryPrimitives.WriteInt32BigEndian(suitcase.AsSpan(second), -1);
                break;
        }

        Assert.True(MacFontSuitcase.IsSuitcase(suitcase));
        Assert.Same(suitcase, MacFontSuitcase.Standardize(suitcase));
        Assert.Equal(
            "The Mac font suitcase holds no sfnt (TrueType) resource that can be read.",
            Assert.Throws<InvalidDataException>(() => OpenTypeFontReader.Read(suitcase)).Message);
    }

    private static byte[] Font(string family, int padding = 0)
        => TestFontBuilder.Sfnt().WithNames((1, family), (2, "Regular"), (4, family + " Regular"), (6, family + "-Regular")).WithCmapFormat4(0x41, 0x5A).PadTablesBy(padding).Build();
}
