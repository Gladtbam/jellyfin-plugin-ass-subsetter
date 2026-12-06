using System.Buffers.Binary;
using System.Text;
using Jellyfin.Plugin.AssSubsetter.Core;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Core;

public sealed class FontNameRewriterTests
{
    private const string NewName = "SHAREDFAMILY";

    [Fact]
    public void RenameFontFamily_ShouldAddWindowsNamesWhenOnlyMacNamesExist()
    {
        var post = Enumerable.Range(0, 32).Select(value => (byte)value).ToArray();
        var font = TestFontBuilder.Sfnt()
            .WithNameRecords((1, 0, 0, 1, "Helvetica"), (1, 0, 0, 2, "Regular"), (1, 0, 0, 4, "Helvetica"), (1, 0, 0, 6, "Helvetica"))
            .WithTable("post", post)
            .Build();

        var renamed = Assert.IsType<byte[]>(FontNameRewriter.RenameFontFamily(font, NewName));

        Assert.Equal(
            [
                (1, 0, 0, 1, NewName), (1, 0, 0, 2, "Regular"), (1, 0, 0, 4, NewName), (1, 0, 0, 6, NewName),
                (3, 1, 0x0409, 1, NewName), (3, 1, 0x0409, 4, NewName), (3, 1, 0x0409, 6, NewName),
            ],
            ReadNames(renamed));
        var face = OpenTypeFontReader.Read(renamed).Faces[0];
        Assert.Equal(post, face.Tables[OpenTypeTag.FromString("post")].Data.ToArray());
    }

    [Fact]
    public void RenameFontFamily_ShouldAddUsEnglishWhenWindowsNamesUseAnotherLanguage()
    {
        var font = TestFontBuilder.Sfnt()
            .WithNameRecords((3, 1, 0x0804, 1, "黑体"), (3, 1, 0x0804, 2, "常规"), (3, 1, 0x0804, 4, "黑体"))
            .Build();

        var renamed = Assert.IsType<byte[]>(FontNameRewriter.RenameFontFamily(font, NewName));

        Assert.Equal(
            [
                (3, 1, 0x0409, 1, NewName), (3, 1, 0x0409, 4, NewName), (3, 1, 0x0409, 6, NewName),
                (3, 1, 0x0804, 1, NewName), (3, 1, 0x0804, 2, "常规"), (3, 1, 0x0804, 4, NewName),
            ],
            ReadNames(renamed));
    }

    [Fact]
    public void RenameFontFamily_ShouldOnlyReplaceExistingUsEnglishWindowsNames()
    {
        var font = TestFontBuilder.Sfnt()
            .WithNames((1, "Example"), (2, "Bold"), (4, "Example Bold"), (6, "Example-Bold"), (16, "Example"))
            .Build();

        var renamed = Assert.IsType<byte[]>(FontNameRewriter.RenameFontFamily(font, NewName));

        Assert.Equal(
            [
                (3, 1, 0x0409, 1, NewName), (3, 1, 0x0409, 2, "Bold"), (3, 1, 0x0409, 4, NewName),
                (3, 1, 0x0409, 6, NewName), (3, 1, 0x0409, 16, NewName),
            ],
            ReadNames(renamed));
    }

    [Fact]
    public void RenameFontFamily_ShouldWriteAGivenTypographicFamilyWhereverItGoes()
    {
        const string Typographic = NewName + "-DFKaiShu";
        var withOne = TestFontBuilder.Sfnt().WithNameRecords((1, 0, 0, 16, "Example"), (3, 1, 0x0409, 1, "Example"), (3, 1, 0x0409, 16, "Example")).Build();
        var withoutOne = TestFontBuilder.Sfnt().WithNameRecords((3, 1, 0x0409, 1, "Example")).Build();

        Assert.Equal(
            [
                (1, 0, 0, 16, Typographic), (3, 1, 0x0409, 1, NewName), (3, 1, 0x0409, 4, NewName),
                (3, 1, 0x0409, 6, NewName), (3, 1, 0x0409, 16, Typographic),
            ],
            ReadNames(Assert.IsType<byte[]>(FontNameRewriter.RenameFontFamily(withOne, NewName, Typographic))));
        Assert.Equal(
            [(3, 1, 0x0409, 1, NewName), (3, 1, 0x0409, 4, NewName), (3, 1, 0x0409, 6, NewName), (3, 1, 0x0409, 16, Typographic)],
            ReadNames(Assert.IsType<byte[]>(FontNameRewriter.RenameFontFamily(withoutOne, NewName, Typographic))));
    }

    [Fact]
    public void RenameFontFamily_ShouldKeepSymbolEncodingForAddedWindowsNames()
    {
        var font = TestFontBuilder.Sfnt().WithNameRecords((3, 0, 0x0409, 2, "Regular")).Build();

        var renamed = Assert.IsType<byte[]>(FontNameRewriter.RenameFontFamily(font, NewName));

        Assert.Equal(
            [(3, 0, 0x0409, 1, NewName), (3, 0, 0x0409, 2, "Regular"), (3, 0, 0x0409, 4, NewName), (3, 0, 0x0409, 6, NewName)],
            ReadNames(renamed));
    }

    [Fact]
    public void RenameFontFamily_ShouldRecomputeTableChecksumsAndTheChecksumAdjustment()
    {
        var renamed = Assert.IsType<byte[]>(FontNameRewriter.RenameFontFamily(GeneratedAnalysisFont.Create(), NewName));

        Assert.Equal(0xB1B0AFBAu, Checksum(renamed));
        var numTables = BinaryPrimitives.ReadUInt16BigEndian(renamed.AsSpan(4, 2));
        for (var index = 0; index < numTables; index++)
        {
            var record = renamed.AsSpan(12 + (index * 16), 16);
            var data = renamed.AsSpan((int)BinaryPrimitives.ReadUInt32BigEndian(record[8..]), (int)BinaryPrimitives.ReadUInt32BigEndian(record[12..])).ToArray();
            if (BinaryPrimitives.ReadUInt32BigEndian(record) == OpenTypeTag.FromString("head"))
            {
                // The head checksum is taken with checksumAdjustment zeroed.
                data.AsSpan(8, 4).Clear();
            }

            Assert.Equal(BinaryPrimitives.ReadUInt32BigEndian(record[4..]), Checksum(data));
        }
    }

    [Fact]
    public void GetFileType_ShouldFollowTheOutlineFormat()
    {
        Assert.Equal((".otf", "font/otf"), FontNameRewriter.GetFileType("OTTO\0\0"u8));
        Assert.Equal((".ttf", "font/ttf"), FontNameRewriter.GetFileType(GeneratedAnalysisFont.Create()));
    }

    private static uint Checksum(byte[] data)
    {
        var sum = 0u;
        Span<byte> word = stackalloc byte[4];
        for (var offset = 0; offset < data.Length; offset += 4)
        {
            word.Clear();
            data.AsSpan(offset, Math.Min(4, data.Length - offset)).CopyTo(word);
            sum = unchecked(sum + BinaryPrimitives.ReadUInt32BigEndian(word));
        }

        return sum;
    }

    internal static List<(int PlatformId, int EncodingId, int LanguageId, int NameId, string Value)> ReadNames(byte[] font)
    {
        var name = OpenTypeFontReader.Read(font).Faces[0].Tables[OpenTypeTag.FromString("name")].Data.ToArray();
        var count = BinaryPrimitives.ReadUInt16BigEndian(name.AsSpan(2));
        var storage = BinaryPrimitives.ReadUInt16BigEndian(name.AsSpan(4));
        var records = new List<(int, int, int, int, string)>(count);
        for (var index = 0; index < count; index++)
        {
            var record = name.AsSpan(6 + (index * 12), 12);
            var platform = BinaryPrimitives.ReadUInt16BigEndian(record);
            var value = name.AsSpan(storage + BinaryPrimitives.ReadUInt16BigEndian(record[10..]), BinaryPrimitives.ReadUInt16BigEndian(record[8..]));
            records.Add((
                platform,
                BinaryPrimitives.ReadUInt16BigEndian(record[2..]),
                BinaryPrimitives.ReadUInt16BigEndian(record[4..]),
                BinaryPrimitives.ReadUInt16BigEndian(record[6..]),
                platform == 1 ? Encoding.Latin1.GetString(value) : Encoding.BigEndianUnicode.GetString(value)));
        }

        return records;
    }
}
