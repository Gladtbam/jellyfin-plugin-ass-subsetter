using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Naming;
using Jellyfin.Plugin.AssSubsetter.Fonts.Runtime;
using Jellyfin.Plugin.AssSubsetter.Models;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Maintenance;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;

public sealed class InventoryNameRecordsTests
{
    private static readonly (ushort Platform, ushort Encoding, ushort Language, string Suffix)[] _slots =
        [(3, 1, 0x0409, "en"), (3, 1, 0x0804, "zh"), (1, 0, 0, "mac")];

    // The IDs a name table usually holds, and two instance names from 256 up.
    private static readonly ushort[] _nameIds = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 18, 19, 20, 21, 22, 25, 256, 257];

    [Fact]
    public void Trim_ShouldKeepTheNamesTheInventoryReadsInEveryPlatformAndLanguageInOrder()
    {
        var all = AllNames();

        var kept = InventoryNameRecords.Trim(all);

        Assert.Equal([1, 2, 4, 6, 8, 16, 17, 21, 22], kept.Select(record => (int)record.NameId).Distinct().Order());
        Assert.All(kept.GroupBy(record => record.NameId), group => Assert.Equal(_slots.Length, group.Count()));
        Assert.Equal(all.Where(kept.Contains), kept);
    }

    [Fact]
    public void Trim_ShouldCopyOnlyTheFacesOfAFileThatHoldUnreadNames()
    {
        var file = FontNamingTestData.File("/fonts/example.ttc", Face(AllNames()), Face(InventoryNameRecords.Trim(AllNames())) with { FaceIndex = 1 });

        var trimmed = InventoryNameRecords.Trim(file);

        Assert.Equal(file with { Faces = trimmed.Faces }, trimmed);
        Assert.Equal(InventoryNameRecords.Trim(AllNames()), trimmed.Faces[0].NameRecords);
        Assert.Equal(file.Faces[1], trimmed.Faces[1]);
        Assert.Same(trimmed, InventoryNameRecords.Trim(trimmed));
    }

    [Fact]
    public void TrimmedRecords_ShouldGiveTheSameLookupNamesAsTheFullNameTable()
    {
        var full = Face(AllNames());
        var trimmed = full with { NameRecords = InventoryNameRecords.Trim(full.NameRecords) };
        var identity = FontIdentityResolver.Resolve(new InspectedFontFace
        {
            FaceIndex = 0,
            IsClassifiable = true,
            FamilyName = full.FamilyName,
            StyleName = full.StyleName,
            Names = full.Names,
            NameRecords = full.NameRecords,
            Technology = full.Technology
        });

        var expected = FontIdentityResolver.WithLookupNames(identity, full);
        var actual = FontIdentityResolver.WithLookupNames(identity, trimmed);

        Assert.Equal(Roles(expected), Roles(actual));
        Assert.Equal("MingLiU", actual.TrickyFamily);
        Assert.True(FontIdentityResolver.CoversLookupNames(expected, actual));
        Assert.True(FontIdentityResolver.CoversLookupNames(actual, expected));
    }

    [Fact]
    public void TrimmedRecords_ShouldGiveTheSameNamingFieldsAsTheFullNameTable()
    {
        var full = Face(AllNames());
        var trimmed = full with { NameRecords = InventoryNameRecords.Trim(full.NameRecords) };

        var expected = FontNamingFieldResolver.Resolve(FontNamingTestData.File("/fonts/example.ttf", full));
        var actual = FontNamingFieldResolver.Resolve(FontNamingTestData.File("/fonts/example.ttf", trimmed));

        foreach (var field in FontNamingFieldCatalog.Fields.Select(descriptor => descriptor.Name))
        {
            var before = expected.Get(field);
            var after = actual.Get(field);
            Assert.Equal((field, before.Text, before.MissingReason, before.BlocksWhenReferenced), (field, after.Text, after.MissingReason, after.BlocksWhenReferenced));
            Assert.Equal(before.Evidence, after.Evidence);
        }

        Assert.Equal(expected.Selections, actual.Selections);
        Assert.Equal("N008x en", actual.Get("manufacturer").Text);
    }

    [Fact]
    public void TrimmedRecords_ShouldFindTheSameFacesAtRuntimeAsTheFullNameTable()
    {
        var full = Runtime(AllNames());
        var trimmed = full with { NameRecords = InventoryNameRecords.Trim(full.NameRecords) };
        var decoy = new RuntimeFontFace(2, "/fonts/decoy.ttf", 0, "Decoy", "Regular", ["Decoy"], 400, 5, 0, false, false, "TrueType", 50, false);
        var before = new RuntimeFontIndex([full, decoy]);
        var after = new RuntimeFontIndex([trimmed, decoy]);
        string[] requests = [.. AllNames().Select(record => record.Value).Distinct(StringComparer.Ordinal).SelectMany(value => new[] { value, value + " Extended" })];

        foreach (var request in requests)
        {
            foreach (var italic in new[] { false, true })
            {
                var descriptor = new FontDescriptor(request, 700, false, italic);
                Assert.Equal((request, italic, before.Find(descriptor)?.FaceId), (request, italic, after.Find(descriptor)?.FaceId));
            }
        }

        Assert.Equal(1, after.Find(new FontDescriptor("N021x zh", 400, false, false))?.FaceId);
        Assert.Equal(FreeTypeTrickyFonts.Match(full), FreeTypeTrickyFonts.Match(trimmed));
    }

    private static OpenTypeNameRecord[] AllNames()
        =>
        [
            .. _nameIds.SelectMany(id => _slots.Select(slot => new OpenTypeNameRecord(
                slot.Platform,
                slot.Encoding,
                slot.Language,
                id,
                id == 16 && slot.Suffix == "mac" ? "MingLiU" : $"N{id:D3}x {slot.Suffix}")))
        ];

    private static FontFaceRecord Face(IReadOnlyList<OpenTypeNameRecord> names) => FontNamingTestData.Face(seed: 7) with
    {
        FamilyName = "N016x en",
        StyleName = "N017x en",
        Names = Aliases(names),
        NameRecords = names,
        Version = "Version 1.000",
        Weight = 400,
        Width = 5
    };

    private static RuntimeFontFace Runtime(IReadOnlyList<OpenTypeNameRecord> names)
        => new(1, "/fonts/example.ttf", 0, "N016x en", "N017x en", Aliases(names), 400, 5, 0, false, false, "TrueType", 10, false) { NameRecords = names };

    // The inspector's lookup names, which the inventory stores apart from the name records.
    private static string[] Aliases(IEnumerable<OpenTypeNameRecord> names)
        => [.. names.Where(record => record.NameId is 1 or 4 or 6 or 16).Select(record => record.Value).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];

    private static string[] Roles(FontIdentityEvidence identity)
        =>
        [
            Join(identity.FamilyNames),
            Join(identity.SubfamilyNames),
            Join(identity.FullNames),
            Join(identity.PostScriptNames),
            Join(identity.LookupNames),
            Join(identity.InstanceNames),
            identity.RuntimeStyle ?? string.Empty,
            identity.TrickyFamily ?? string.Empty,
            identity.HasLookupNames.ToString()
        ];

    private static string Join(IEnumerable<string> values) => string.Join('|', values.Order(StringComparer.Ordinal));
}
