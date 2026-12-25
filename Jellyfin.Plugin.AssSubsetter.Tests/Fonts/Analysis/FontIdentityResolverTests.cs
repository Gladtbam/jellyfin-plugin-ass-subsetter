using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Analysis;

public sealed class FontIdentityResolverTests
{
    [Fact]
    public void Resolve_ShouldNormalizeNamesWithoutRemovingHyphensOrStyleWords()
    {
        var face = Face(
            Name(6, "  Foo\u00a0-Bar   Italic  "),
            Name(16, "ＦＯＯ  Family"),
            Name(17, "Semi-Bold"));

        var result = FontIdentityResolver.Resolve(face);

        Assert.Equal("FOO -BAR ITALIC", result.PostScriptName);
        Assert.Equal("FOO FAMILY", result.FamilyName);
        Assert.Equal("SEMI-BOLD", result.SubfamilyName);
    }

    [Theory]
    [InlineData(16, 17, "TYPOGRAPHIC FAMILY", "TYPOGRAPHIC STYLE")]
    [InlineData(21, 22, "WWS FAMILY", "WWS STYLE")]
    [InlineData(1, 2, "LEGACY FAMILY", "LEGACY STYLE")]
    public void Resolve_ShouldChooseFirstCompleteFamilyPair(
        ushort expectedFamilyId,
        ushort expectedStyleId,
        string expectedFamily,
        string expectedStyle)
    {
        var records = new List<OpenTypeNameRecord>
        {
            Name(1, "Legacy Family"),
            Name(2, "Legacy Style")
        };
        if (expectedFamilyId is 16 or 21)
        {
            records.Add(Name(21, "WWS Family"));
            records.Add(Name(22, "WWS Style"));
        }

        if (expectedFamilyId == 16)
        {
            records.Add(Name(16, "Typographic Family"));
            records.Add(Name(17, "Typographic Style"));
        }

        var result = FontIdentityResolver.Resolve(Face([.. records]));

        Assert.Equal(expectedFamily, result.FamilyName);
        Assert.Equal(expectedStyle, result.SubfamilyName);
        Assert.Equal(expectedFamilyId, result.FamilyNameId);
        Assert.Equal(expectedStyleId, result.SubfamilyNameId);
    }

    [Fact]
    public void Resolve_ShouldUseFullNameThenUniqueIdOnlyAsFallbackEvidence()
    {
        var result = FontIdentityResolver.Resolve(Face(
            Name(4, "Example Full Regular"),
            Name(3, "Vendor:Example:2.0")));

        Assert.Equal("EXAMPLE FULL REGULAR", result.FullName);
        Assert.Equal("VENDOR:EXAMPLE:2.0", result.UniqueId);
        Assert.Equal("EXAMPLE FULL REGULAR", result.PrimaryIdentity);
    }

    [Fact]
    public void Resolve_ShouldExcludeVersionAndDescriptiveMetadataFromIdentityNames()
    {
        var result = FontIdentityResolver.Resolve(Face(
            Name(0, "Shared Copyright"),
            Name(1, "Example Family"),
            Name(2, "Regular"),
            Name(5, "Version 1.0"),
            Name(13, "Shared License")));

        Assert.Contains("EXAMPLE FAMILY", result.AllNames);
        Assert.DoesNotContain("SHARED COPYRIGHT", result.AllNames);
        Assert.DoesNotContain("VERSION 1.0", result.AllNames);
        Assert.DoesNotContain("SHARED LICENSE", result.AllNames);
    }

    [Fact]
    public void Resolve_ShouldMakeVersionOrderableWhenHeadAndNameVersionAgree()
    {
        var face = Face(Name(5, "Version 2.010"), Name(3, "Vendor:Example:2.010")) with
        {
            HeadRevision = "2.01",
            VendorId = "TEST"
        };

        var version = FontIdentityResolver.Resolve(face).Version;

        Assert.True(version.IsReliable);
        Assert.Equal(2.01m, version.Value);
        Assert.Contains("head.fontRevision", version.Sources);
        Assert.Contains("name.5", version.Sources);
        Assert.Contains("name.3", version.Sources);
        Assert.Contains("vendor", version.Sources);
    }

    [Theory]
    [InlineData("Version 1.10", "1.10")] // head.fontRevision stores 1.10 and 1.1 alike; only the name tells them apart.
    [InlineData("Version 1.1", "1.1")]
    [InlineData("Version 1.10.0", null)]
    [InlineData("Release", null)]
    public void Resolve_ShouldTakeTheVersionDigitsFromTheVersionName(string name, string? expected)
    {
        var version = FontIdentityResolver.Resolve(Face(Name(5, name)) with { HeadRevision = "1.1" }).Version;

        Assert.Equal(expected, version.Value?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(expected is not null, version.IsReliable);
    }

    [Theory]
    [InlineData("2.9", null)]
    [InlineData("2.1", "Vendor:Example:2.1")]
    public void Resolve_ShouldNotOrderReleasesWithoutAVersionName(string headRevision, string? uniqueId)
    {
        // head.fontRevision alone puts 2.9 after 2.10, which it stores as 2.1.
        var face = uniqueId is null ? Face() : Face(Name(3, uniqueId));

        var version = FontIdentityResolver.Resolve(face with { HeadRevision = headRevision }).Version;

        Assert.False(version.IsReliable);
        Assert.Null(version.Value);
        Assert.Contains("head.fontRevision", version.Sources);
    }

    [Fact]
    public void Resolve_ShouldRejectContradictoryVersionEvidence()
    {
        var face = Face(Name(5, "Version 3.0"), Name(3, "Vendor:Example:2.0")) with
        {
            HeadRevision = "2.0",
            VendorId = "TEST"
        };

        var version = FontIdentityResolver.Resolve(face).Version;

        Assert.False(version.IsReliable);
        Assert.Null(version.Value);
    }

    [Fact]
    public void CoversLookupNames_ShouldCompareNamesRoleByRole()
    {
        // The kept Face carries "Foo Bar" only as a family name; runtime lookup finds the removed Face by that full name.
        var removed = LookupIdentity(Record("Foo", Name(1, "Foo"), Name(16, "Foo"), Name(4, "Foo Bar")));
        var kept = LookupIdentity(Record("Foo", Name(1, "Foo Bar"), Name(16, "Foo"), Name(4, "Foo Regular")));

        Assert.True(kept.AllNames.IsSupersetOf(removed.AllNames)); // A single case-folded set cannot tell them apart.
        Assert.False(FontIdentityResolver.CoversLookupNames(kept, removed));
    }

    [Fact]
    public void CoversLookupNames_ShouldTreatFullAndPostScriptNamesAsOneExactNameRole()
    {
        // A P-OTF KizaKinryou Std 1.003 also lists its PostScript name as a full name; 1.004 keeps it as the
        // PostScript name only. An exact request for that name finds either release.
        var older = LookupIdentity(Record("Foo", Name(1, "Foo"), Name(4, "Foo Regular"), Name(4, "Foo-Regular"), Name(6, "Foo-Regular")));
        var newer = LookupIdentity(Record("Foo", Name(1, "Foo"), Name(4, "Foo Regular"), Name(6, "Foo-Regular")));
        var renamed = LookupIdentity(Record("Foo", Name(1, "Foo"), Name(4, "Foo Regular"), Name(6, "Foo-Std")));

        Assert.True(FontIdentityResolver.CoversLookupNames(newer, older));
        Assert.True(FontIdentityResolver.CoversLookupNames(older, newer));
        Assert.False(FontIdentityResolver.CoversLookupNames(renamed, older));
    }

    [Fact]
    public void CoversLookupNames_ShouldRequireEveryFamilyRecordOfTheRemovedFace()
    {
        // FamilyName prefers ID 16, but a family request also matches every Name ID 1 record.
        var removed = LookupIdentity(Record("Foo", Name(1, "Foo Legacy"), Name(16, "Foo"), Name(4, "Foo Regular")));
        var kept = LookupIdentity(Record("Foo", Name(1, "Foo Std"), Name(16, "Foo"), Name(4, "Foo Regular")));
        var both = LookupIdentity(Record("Foo", Name(1, "Foo Legacy"), Name(1, "Foo Std"), Name(16, "Foo"), Name(4, "Foo Regular")));

        Assert.False(FontIdentityResolver.CoversLookupNames(kept, removed));
        Assert.False(FontIdentityResolver.CoversLookupNames(removed, kept));
        Assert.True(FontIdentityResolver.CoversLookupNames(both, removed));
        Assert.True(FontIdentityResolver.CoversLookupNames(both, kept));
    }

    [Fact]
    public void CoversLookupNames_ShouldCompareNamedInstances()
    {
        // Identical variable Faces whose 600-weight instance is named differently resolve "Example Demibold" differently.
        var demibold = LookupIdentity(Record("Example", Name(1, "Example")) with { NamedInstances = [Instance("Demibold")] });
        var semibold = LookupIdentity(Record("Example", Name(1, "Example")) with { NamedInstances = [Instance("SemiBold Condensed")] });
        var both = LookupIdentity(Record("Example", Name(1, "Example")) with { NamedInstances = [Instance("Demibold"), Instance("SemiBold Condensed")] });

        Assert.Equal(demibold.AllNames, semibold.AllNames);
        Assert.False(FontIdentityResolver.CoversLookupNames(demibold, semibold));
        Assert.False(FontIdentityResolver.CoversLookupNames(semibold, demibold));
        Assert.True(FontIdentityResolver.CoversLookupNames(both, demibold));
    }

    [Fact]
    public void CoversLookupNames_ShouldRequireTheSameCaseSensitiveTrickyFontMatch()
    {
        // Normalization folds case, but FreeType's tricky-font match does not: only "MingLiU" gets forced hinting.
        var tricky = LookupIdentity(Record("MingLiU", Name(1, "MingLiU")));
        var plain = LookupIdentity(Record("MINGLIU", Name(1, "MINGLIU")));

        Assert.Equal(tricky.FamilyNames, plain.FamilyNames);
        Assert.False(FontIdentityResolver.CoversLookupNames(tricky, plain));
        Assert.False(FontIdentityResolver.CoversLookupNames(plain, tricky));
        Assert.True(FontIdentityResolver.CoversLookupNames(tricky, LookupIdentity(Record("MingLiU", Name(1, "MingLiU")))));
    }

    [Fact]
    public void CoversLookupNames_ShouldTellAFaceDrawnThroughALegacyCmapFromItsUnicodeCopy()
    {
        // The legacy Face's subsets borrow a tricky name, so FreeType runs its hinting programs; the copy's do not.
        var record = Record("Example", Name(1, "Example"));
        var legacy = FontIdentityResolver.WithLookupNames(FontIdentityResolver.Resolve(Face(Name(1, "Example")) with { MapsThroughLegacyCmap = true }), record);
        var unicode = LookupIdentity(record);

        Assert.Equal(FreeTypeTrickyFonts.BorrowedName, legacy.TrickyFamily);
        Assert.Null(unicode.TrickyFamily);
        Assert.False(FontIdentityResolver.CoversLookupNames(unicode, legacy));
        Assert.False(FontIdentityResolver.CoversLookupNames(legacy, unicode));
        Assert.True(FontIdentityResolver.CoversLookupNames(legacy, FontIdentityResolver.WithLookupNames(legacy, record)));
    }

    [Fact]
    public void CoversLookupNames_ShouldRejectIdentitiesWithoutLookupNames()
    {
        var resolved = FontIdentityResolver.Resolve(Face(Name(1, "Foo")));

        Assert.False(FontIdentityResolver.CoversLookupNames(resolved, resolved));
    }

    private static FontIdentityEvidence LookupIdentity(Jellyfin.Plugin.AssSubsetter.Fonts.Domain.FontFaceRecord record)
        => FontIdentityResolver.WithLookupNames(FontIdentityResolver.Resolve(Face([.. record.NameRecords])), record);

    private static Jellyfin.Plugin.AssSubsetter.Fonts.Domain.FontFaceRecord Record(string family, params OpenTypeNameRecord[] names)
        => new()
        {
            FaceIndex = 0,
            StrictFingerprint = new byte[] { 1 },
            FamilyName = family,
            StyleName = "Regular",
            Names = [.. names.Where(name => name.NameId is 1 or 4 or 6 or 16).Select(name => name.Value).Distinct(StringComparer.Ordinal)],
            NameRecords = names,
            Weight = 400,
            Width = 5,
            Technology = "TrueType"
        };

    private static FontNamedInstance Instance(string style)
        => new()
        {
            Index = 0,
            SubfamilyName = style,
            FullName = "Example " + style,
            PostScriptName = "Example-" + style.Replace(" ", string.Empty, StringComparison.Ordinal),
            Coordinates = [new FontAxisLocation(0x77676874, 600)],
            Weight = 600,
            Width = 5
        };

    private static InspectedFontFace Face(params OpenTypeNameRecord[] names)
    {
        return new InspectedFontFace
        {
            FaceIndex = 0,
            IsClassifiable = true,
            FamilyName = "Fallback Family",
            StyleName = "Regular",
            Technology = "TrueType",
            NameRecords = names
        };
    }

    private static OpenTypeNameRecord Name(ushort nameId, string value)
        => new(3, 1, 0x0409, nameId, value);
}
