using System.Buffers.Binary;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Native;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;

/// <summary>Checks that a subset made from the parts of a file it needs is the one made from the whole file.</summary>
public sealed class SubsetFontFileTests : IDisposable
{
    private readonly string _path = Path.Join(Path.GetTempPath(), "SubsetFontFileTests_" + Guid.NewGuid().ToString("N"));

    public static TheoryData<string> SparseFonts => ["TrueType", "CFF", "Collection", "Legacy cmap", "Short cmap and Mac post", "Unsorted directory"];

    [Theory]
    [MemberData(nameof(SparseFonts))]
    public void SubsetFont_ShouldReadTheOutlinesAGlyphIsMadeOfButNoOthers(string kind)
    {
        var post = new byte[32];
        BinaryPrimitives.WriteUInt32BigEndian(post, 0x00040000);
        var (font, faceIndex, composite) = kind switch
        {
            "TrueType" => (SparseOutlineFont.TrueType(), 0, SparseOutlineFont.Composite),
            "CFF" => (SparseOutlineFont.Cff(), 0, SparseOutlineFont.Composite),
            "Collection" => (TestFontBuilder.Collection(SparseOutlineFont.TrueType(), SparseOutlineFont.Cff(), GeneratedAnalysisFont.Create()), 1, SparseOutlineFont.Composite),
            "Legacy cmap" => (TestFontBuilder.Collection(GeneratedAnalysisFont.Create(), SparseOutlineFont.TrueType(CmapTables.Format2Big5((0xA4A4, 2)))), 1, 0x4E2Du),
            "Short cmap and Mac post" => (SparseOutlineFont.TrueType(CmapTables.Format4ThroughGlyphArray((3, 1), 4, [(0x41, 1), (0x42, 2)]), tables => tables["post"] = post), 0, 0x42u),
            _ => (WithReversedDirectory(SparseOutlineFont.TrueType(modify: tables =>
            {
                // HarfBuzz looks a table up in a directory of 16 or more by binary search.
                tables["post"] = post;
                foreach (var tag in (string[])["AAAA", "BBBB", "CCCC", "DDDD", "EEEE", "FFFF"])
                {
                    tables[tag] = [1, 2, 3, 4];
                }
            })), 0, SparseOutlineFont.Composite)
        };

        using var file = Open(font);
        var face = file.Face(faceIndex);
        AssertSameSubset(font, faceIndex, face, [composite]);

        // Both outlines are in the subset, and most of the two megabytes before and between them stayed in the file.
        Assert.InRange(face.Data.Span.Count(SparseOutlineFont.Filler), 0, 256 * 1024);
        Assert.Same(face, file.Face(faceIndex));
        file.EnsureUnchanged();
    }

    [Fact]
    public void SubsetFont_ShouldReadMoreOutlinesForALaterSubsetOfTheSameFace()
    {
        var font = SparseOutlineFont.TrueType();
        using var file = Open(font);
        var face = file.Face(0);

        AssertSameSubset(font, 0, face, [SparseOutlineFont.Component]);
        AssertSameSubset(font, 0, face, [SparseOutlineFont.Composite, SparseOutlineFont.Component]);
        AssertSameSubset(font, 0, face, [SparseOutlineFont.Composite]);
    }

    [Fact]
    public void Face_ShouldKeepAnEarlierFaceUsableWhenALaterOneNeedsOtherTables()
    {
        var font = TestFontBuilder.Collection(
            SparseOutlineFont.TrueType(CmapTables.Format2Big5((0xA4A4, 2))),
            SparseOutlineFont.TrueType(CmapTables.Format4(((3, 4), [(0xA4A4, 0xA4A4, 2)]))),
            SparseOutlineFont.Cff());
        using var file = Open(font);
        var first = file.Face(0);
        var second = file.Face(1);
        var third = file.Face(2);

        Assert.True(first.MapsThroughLegacyCmap);
        Assert.True(second.MapsThroughLegacyCmap);
        Assert.False(third.MapsThroughLegacyCmap);
        AssertSameSubset(font, 0, first, [0x4E2D]);
        AssertSameSubset(font, 2, third, [SparseOutlineFont.Composite]);
        AssertSameSubset(font, 1, second, [0x4E2D]);
    }

    [Fact]
    public void SubsetFont_ShouldKeepTheHintingOfAFaceDrawnThroughALegacyCmap()
    {
        byte[] program = [0xB0, 0x00, 0x2C];
        var font = SparseOutlineFont.TrueType(CmapTables.Format2Big5((0xA4A4, 2)), tables => tables["prep"] = program);
        using var file = Open(font);

        var subset = AssertSameSubset(font, 0, file.Face(0), [0x4E2D]);

        Assert.Equal(program, OpenTypeFontReader.Read(subset).Faces[0].Tables[OpenTypeTag.FromString("prep")].Data.ToArray());
    }

    [Fact]
    public void Face_ShouldNotReadTablesEverySubsetDrops()
    {
        string[] dropped = ["EBDT", "bdat", "SVG "];
        var font = GeneratedAnalysisFont.Create(modify: tables =>
        {
            foreach (var tag in dropped)
            {
                tables[tag] = [.. Enumerable.Repeat(SparseOutlineFont.Filler, 1024 * 1024)];
            }
        });
        using var file = Open(font);

        var subset = AssertSameSubset(font, 0, file.Face(0), [0x21]);

        Assert.InRange(file.Face(0).Data.Span.Count(SparseOutlineFont.Filler), 0, 256 * 1024);
        Assert.DoesNotContain(OpenTypeFontReader.Read(subset).Faces[0].Tables.Keys, tag => dropped.Contains(OpenTypeTag.ToString(tag)));
    }

    [Theory]
    [InlineData("Short offsets")]
    [InlineData("Unknown offset format")]
    [InlineData("Offsets out of order")]
    [InlineData("Offsets past the table")]
    [InlineData("CharStrings named twice")]
    [InlineData("Unreadable CFF")]
    [InlineData("No outlines")]
    [InlineData("Duplicate table")]
    [InlineData("Default font")]
    public void SubsetFont_ShouldTreatAnUnusualFontAsBefore(string kind)
    {
        var font = kind switch
        {
            "Short offsets" => SparseOutlineFont.TrueType(shortOffsets: true),
            "Unknown offset format" => SparseOutlineFont.TrueType(modify: tables => tables["head"][51] = 2),
            "Offsets out of order" => SparseOutlineFont.TrueType(modify: tables => BinaryPrimitives.WriteInt32BigEndian(tables["loca"].AsSpan(4), int.MaxValue)),
            "Offsets past the table" => SparseOutlineFont.TrueType(modify: tables => BinaryPrimitives.WriteInt32BigEndian(tables["loca"].AsSpan(20), int.MaxValue)),
            "CharStrings named twice" => SparseOutlineFont.Cff(repeatCharStrings: true),
            "Unreadable CFF" => GeneratedAnalysisFont.Create(modify: tables =>
            {
                tables.Remove("glyf");
                tables["CFF "] = [.. Enumerable.Repeat((byte)0xFF, 300_000)];
            }),
            "No outlines" => GeneratedAnalysisFont.Create(modify: tables =>
            {
                tables.Remove("glyf");
                tables.Remove("loca");
            }),
            "Duplicate table" => WithDuplicateTable(SparseOutlineFont.TrueType()),
            _ => DefaultFont()
        };
        using var file = Open(font);

        AssertSameSubset(font, 0, file.Face(0), [.. Enumerable.Range(0x20, 0x60).Select(character => (uint)character), 0xE9], mustSubset: false);
        AssertSameSubset(font, 7, file.Face(7), [SparseOutlineFont.Composite], mustSubset: false);
    }

    [Fact]
    public void Open_ShouldReadAMacFontSuitcaseAsItsFonts()
    {
        var suitcase = MacSuitcaseBuilder.Build(("FOND", 1, [0]), ("sfnt", 2, SparseOutlineFont.TrueType()), ("sfnt", 1, SparseOutlineFont.Cff()));
        using var file = Open(suitcase);

        AssertSameSubset(MacFontSuitcase.Standardize(suitcase), 0, file.Face(0), [SparseOutlineFont.Composite]);
        AssertSameSubset(MacFontSuitcase.Standardize(suitcase), 1, file.Face(1), [SparseOutlineFont.Composite]);
        file.EnsureUnchanged();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(200_000)]
    public void SubsetFont_ShouldNotFindAFontInOtherFiles(int length)
    {
        byte[] data = [.. Enumerable.Repeat((byte)7, length)];
        using var file = Open(data);

        AssertSameSubset(data, 0, file.Face(0), [0x41], mustSubset: false);
        Assert.Equal(data, file.Face(0).Data.ToArray());
    }

    [Fact]
    public void SubsetFont_ShouldThrowWhenAnOutlineCannotBeRead()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows does not let an open font file be cut short.");
        }

        using var file = Open(SparseOutlineFont.TrueType());
        var face = file.Face(0);
        using (var stream = new FileStream(_path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            stream.SetLength(128 * 1024);
        }

        // A subset that is missing would be taken for a font HarfBuzz cannot handle, and the subtitle published without it.
        Assert.Throws<IOException>(() => HarfBuzzSubsetNative.SubsetFont(face, [SparseOutlineFont.Component], HarfBuzzSubsetOptions.Default, NullLogger.Instance));
    }

    [Fact]
    public void Open_ShouldRefuseAFileThatChangedSinceItWasInspected()
    {
        File.WriteAllBytes(_path, SparseOutlineFont.TrueType());

        Assert.Null(SubsetFontFile.Open(_path, 1, new DateTimeOffset(File.GetLastWriteTimeUtc(_path))));
    }

    public void Dispose() => File.Delete(_path);

    private SubsetFontFile Open(byte[] font)
    {
        File.WriteAllBytes(_path, font);
        return Assert.IsType<SubsetFontFile>(SubsetFontFile.Open(_path, font.Length, new DateTimeOffset(File.GetLastWriteTimeUtc(_path))));
    }

    private static byte[] AssertSameSubset(byte[] font, int faceIndex, SubsetFontFace face, uint[] characters, bool mustSubset = true)
    {
        var expected = HarfBuzzSubsetNative.SubsetFont(font, (uint)faceIndex, characters, NullLogger.Instance);
        var actual = HarfBuzzSubsetNative.SubsetFont(face, characters, HarfBuzzSubsetOptions.Default, NullLogger.Instance);

        Assert.True(expected is not null || !mustSubset);
        Assert.Equal(expected, actual);
        return actual ?? [];
    }

    private static byte[] WithReversedDirectory(byte[] font)
    {
        var count = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(4));
        byte[] reversed = [.. Enumerable.Range(0, count).Reverse().SelectMany(index => font.AsSpan(12 + (index * 16), 16).ToArray())];
        reversed.CopyTo(font, 12);
        return font;
    }

    private static byte[] WithDuplicateTable(byte[] font)
    {
        // OS/2 becomes a second cmap, which HarfBuzz tolerates and the reader does not.
        font.AsSpan(12 + 16, 4).CopyTo(font.AsSpan(12));
        return font;
    }

    private static byte[] DefaultFont()
    {
        using var stream = SKTypeface.Default.OpenStream();
        using var data = SKData.Create(stream);
        return data.ToArray();
    }
}
