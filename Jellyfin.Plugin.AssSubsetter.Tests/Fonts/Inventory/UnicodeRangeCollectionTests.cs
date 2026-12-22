using System.Text.Json;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;

public sealed class UnicodeRangeCollectionTests
{
    public static TheoryData<uint, uint> Edges => new()
    {
        { 0, 0 }, { 0, 63 }, { 0, 64 }, { 63, 64 }, { 64, 127 }, { 1, 255 }, { 0, 255 }, { 255, 256 }, { 256, 511 },
        { 0x4E00, 0x9FFF }, { 0xFFFF, 0x10000 }, { 0x10FFFF, 0x10FFFF }, { 0, 0x10FFFF }
    };

    [Theory]
    [MemberData(nameof(Edges))]
    public void Create_ShouldKeepARangeAtTheEdgesOfItsPages(uint start, uint end)
    {
        UnicodeRangeCollection coverage = [new UnicodeRange(start, end)];

        Assert.Equal(new UnicodeRange(start, end), Assert.Single(coverage));
        Assert.Single(coverage, range => range.Start == start);
        Assert.Equal((int)(end - start + 1), coverage.CharacterCount);
        Assert.True(coverage.Contains(start));
        Assert.True(coverage.Contains(end));
        Assert.False(coverage.Contains(end + 1));
        Assert.False(coverage.Contains(unchecked(start - 1)));
    }

    [Fact]
    public void Coverage_ShouldAnswerAsTheListOfItsRanges()
    {
        var random = new Random(1);
        for (var round = 0; round < 200; round++)
        {
            // Gaps and lengths from a few characters to several pages, always with a gap between two ranges.
            var ranges = new List<UnicodeRange>();
            var next = (uint)random.Next(300);
            while (ranges.Count < 60)
            {
                var start = next + (uint)random.Next(random.Next(4) == 0 ? 2000 : 20);
                var end = start + (uint)random.Next(random.Next(4) == 0 ? 700 : 5);
                ranges.Add(new UnicodeRange(start, end));
                next = end + 2;
            }

            UnicodeRangeCollection coverage = [.. ranges];

            Assert.Equal(ranges, coverage);
            Assert.Equal(ranges.Count, coverage.Count);
            Assert.Equal(ranges.Sum(range => (int)(range.End - range.Start + 1)), coverage.CharacterCount);
            uint[] characters = [.. Enumerable.Range(0, (int)next + 600).Where(_ => random.Next(1 + (round % 40)) == 0).Select(character => (uint)character)];
            uint[] covered = [.. characters.Where(character => ranges.Any(range => range.Start <= character && character <= range.End))];
            Assert.Equal(covered, characters.Where(coverage.Contains));
            Assert.Equal(covered.Length, coverage.CountOf(characters));
        }
    }

    [Fact]
    public void Empty_ShouldCoverNothing()
    {
        UnicodeRangeCollection coverage = [];

        Assert.Same(UnicodeRangeCollection.Empty, coverage);
        Assert.Empty(coverage);
        Assert.Equal(0, coverage.CharacterCount);
        Assert.False(coverage.Contains(0));
        Assert.Equal(0, coverage.CountOf([0, 'A', 0x10FFFF]));
    }

    [Fact]
    public void Create_ShouldListTouchingRangesAsOne()
    {
        UnicodeRangeCollection coverage = [new UnicodeRange(10, 63), new UnicodeRange(64, 255), new UnicodeRange(256, 300), new UnicodeRange(302, 302)];

        Assert.Equal([new UnicodeRange(10, 300), new UnicodeRange(302, 302)], coverage);
        Assert.Equal(2, coverage.Count);
    }

    [Theory]
    [InlineData(5u, 4u, 9u, 9u)]
    [InlineData(5u, 7u, 7u, 9u)]
    [InlineData(5u, 7u, 1u, 2u)]
    [InlineData(5u, 7u, 9u, 0x110000u)]
    public void Create_ShouldRefuseRangesThatAreNotSortedAndDisjoint(uint firstStart, uint firstEnd, uint secondStart, uint secondEnd)
        => Assert.Throws<ArgumentException>(() => UnicodeRangeCollection.Create([new UnicodeRange(firstStart, firstEnd), new UnicodeRange(secondStart, secondEnd)]));

    [Fact]
    public void Json_ShouldBeTheArrayOfRangesEarlierVersionsWrote()
    {
        UnicodeRange[] ranges = [new UnicodeRange(0x20, 0x7E), new UnicodeRange(0x4E00, 0x4E01), new UnicodeRange(0x10FFFF, 0x10FFFF)];
        var json = JsonSerializer.Serialize<IReadOnlyList<UnicodeRange>>(ranges);
        UnicodeRangeCollection coverage = [.. ranges];

        Assert.Equal(json, JsonSerializer.Serialize(coverage));
        Assert.Equal(ranges, JsonSerializer.Deserialize<UnicodeRangeCollection>(json)!);
        Assert.Equal("[]", JsonSerializer.Serialize(UnicodeRangeCollection.Empty));
        Assert.Empty(JsonSerializer.Deserialize<UnicodeRangeCollection>("[]")!);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<UnicodeRangeCollection>("""[{"Start":9,"End":9},{"Start":3,"End":4}]"""));
    }

    [Fact]
    public void Pages_ShouldKeepEachDistinctPageOnce()
    {
        var pages = new CoveragePages();
        ulong[] page = [1, 2, 3, 4];

        var kept = pages.Share(page);

        Assert.Equal(page, kept);
        Assert.NotSame(page, kept);
        Assert.Same(kept, pages.Share([1, 2, 3, 4]));
        Assert.NotSame(kept, pages.Share([1, 2, 3, 5]));
    }
}
