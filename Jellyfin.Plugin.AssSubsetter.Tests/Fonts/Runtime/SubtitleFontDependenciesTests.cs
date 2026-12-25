using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Runtime;
using Jellyfin.Plugin.AssSubsetter.Models;
using Xunit;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Runtime;

public sealed class SubtitleFontDependenciesTests
{
    [Fact]
    public void IdentityDependsOnSelectedContentAndFace()
    {
        var first = SubtitleFontDependencies.FaceIdentity("abcd", 0);
        Assert.Equal(first, SubtitleFontDependencies.FaceIdentity("ABCD", 0));
        Assert.NotEqual(first, SubtitleFontDependencies.FaceIdentity("ffff", 0));
        Assert.NotEqual(first, SubtitleFontDependencies.FaceIdentity("abcd", 1));
    }

    [Fact]
    public void SelectionIdentitySeparatesInstancesOfOneFace()
    {
        var face = new RuntimeFontFace(0, "font.ttf", 0, "Example", string.Empty, [], 400, 5, 0, false, false, string.Empty, 0, false);
        string Identity(RuntimeFontFace selected) => SubtitleFontDependencies.SelectionIdentity(new FontSelection([new FontSelectionPart(selected, [65])]), _ => "abcd");
        static FontNamedInstance Instance(float wght, int weight, bool italic = false) => new()
        {
            Index = 0,
            SubfamilyName = "Style",
            FullName = "Example Style",
            Coordinates = [new FontAxisLocation(OpenTypeTag.FromString("wght"), wght)],
            Weight = weight,
            IsItalic = italic
        };

        // A static Face keeps the identity caches were built with.
        Assert.Equal(SubtitleFontDependencies.FaceIdentity("abcd", 0), Identity(face));
        var semibold = Identity(face with { Instance = Instance(600, 600) });
        Assert.NotEqual(Identity(face), semibold);
        Assert.Equal(semibold, Identity(face with { Instance = Instance(600, 600) }));
        Assert.NotEqual(semibold, Identity(face with { Instance = Instance(700, 700) }));
        Assert.NotEqual(semibold, Identity(face with { Instance = Instance(600, 600, italic: true) }));
    }

    [Fact]
    public void SelectionOrderDoesNotChangeFingerprint()
    {
        var first = new SubtitleFontDependencies(new Dictionary<string, string> { ["a"] = "hash:0", ["b"] = "missing" });
        var reordered = new SubtitleFontDependencies(new Dictionary<string, string> { ["b"] = "missing", ["a"] = "hash:0" });
        var resolved = new SubtitleFontDependencies(new Dictionary<string, string> { ["a"] = "hash:0", ["b"] = "other:0" });
        Assert.Equal(first.Fingerprint, reordered.Fingerprint);
        Assert.NotEqual(first.Fingerprint, resolved.Fingerprint);
    }

    [Fact]
    public async Task CachedRequestKeyPreservesCanonicalCodePointsAndRefreshesAfterEdit()
    {
        const string Header = """
            [V4+ Styles]
            Format: Name, Fontname
            Style: Default,Example
            [Events]
            Format: Style, Text
            """;
        var source = Path.GetTempFileName();
        var token = TestContext.Current.CancellationToken;
        try
        {
            await File.WriteAllTextAsync(source, Header + "\nDialogue: Default,Z\U0001F600A", token);
            var cache = new SubtitleFontRequestCache();
            var request = Assert.Single(cache.Get(source));
            Assert.Equal<uint>([65, 90, 128512], request.Characters);

            // The key feeds the cache file names already on disk, so its exact form must not drift.
            Assert.Equal("RVhBTVBMRQ==::False:False:65,90,128512", request.CanonicalKey);
            Assert.Same(request.CanonicalKey, Assert.Single(cache.Get(source)).CanonicalKey);

            await File.AppendAllTextAsync(source, "B", token);

            var updated = Assert.Single(cache.Get(source));
            Assert.Equal<uint>([65, 66, 90, 128512], updated.Characters);
            Assert.NotEqual(request.CanonicalKey, updated.CanonicalKey);
            Assert.Equal(SubtitleFontDependencies.RequestKey(updated.Descriptor, updated.Characters), updated.CanonicalKey);
        }
        finally
        {
            File.Delete(source);
        }
    }

    [Fact]
    public async Task CachedRequestsDecodeLegacyCharsets()
    {
        const string Content = "[V4+ Styles]\nFormat: Name, Fontname\nStyle: Default,方正准圆_GBK\n[Events]\nFormat: Style, Text\n"
            + "Dialogue: Default,我们今天去公园散步，天气非常好。\nDialogue: Default,你好世界，这是一个测试字幕。\n";
        var source = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(source, CodePagesEncodingProvider.Instance.GetEncoding("gb18030")!.GetBytes(Content), TestContext.Current.CancellationToken);

            var request = Assert.Single(new SubtitleFontRequestCache().Get(source));

            Assert.Equal("方正准圆_GBK", request.Descriptor.FontName);
            Assert.Equal<uint>([.. "我们今天去公园散步，天气非常好。你好世界，这是一个测试字幕。".Distinct().Select(character => (uint)character).Order()], request.Characters);
        }
        finally
        {
            File.Delete(source);
        }
    }

    [Fact]
    public void ValidationRequiresEveryRequestAndRejectsChangedSelection()
    {
        var descriptor = new FontDescriptor("Example", null, false, false);
        uint[] characters = [65];
        var key = SubtitleFontDependencies.RequestKey(descriptor, characters);
        using var missing = new SubtitleFontDependencyValidation(new SubtitleFontDependencies(new Dictionary<string, string> { [key] = "missing" }), () => { });
        Assert.False(missing.IsComplete);
        missing.ObserveRequest(new FontRequest(descriptor, characters), null);
        Assert.True(missing.IsComplete);
        using var selected = new SubtitleFontDependencyValidation(new SubtitleFontDependencies(new Dictionary<string, string> { [key] = "hash:0" }), () => { });
        Assert.Throws<IOException>(() => selected.ObserveRequest(new FontRequest(descriptor, characters), null));
        Assert.False(selected.IsComplete);
    }

    [Fact]
    public void FallbackChangesTheFingerprintOnlyWhenOneIsNeeded()
    {
        var selections = new Dictionary<string, string> { ["a"] = "missing" };
        var plain = new SubtitleFontDependencies(selections).Fingerprint;

        Assert.Equal(plain, new SubtitleFontDependencies(selections, string.Empty).Fingerprint);
        Assert.NotEqual(plain, new SubtitleFontDependencies(selections, "ABCD:0[65]").Fingerprint);
        Assert.NotEqual(
            new SubtitleFontDependencies(selections, "ABCD:0[65]").Fingerprint,
            new SubtitleFontDependencies(selections, "FFFF:0[65]").Fingerprint);
    }

    [Fact]
    public void ValidationRequiresTheFallbackTheIdentityNamesAndRejectsAnother()
    {
        var descriptor = new FontDescriptor("Example", null, false, false);
        uint[] characters = [65];
        var key = SubtitleFontDependencies.RequestKey(descriptor, characters);
        byte[] bytes = [1, 2, 3];
        var face = new RuntimeFontFace(1, "fallback.ttf", 0, "Fallback", "Regular", ["Fallback"], 400, 5, 0, false, false, "TrueType", 0, true);
        var plan = new FontFallbackPlan([new FontSelectionPart(face, characters)], []);
        var named = SubtitleFontDependencies.FaceIdentity(Convert.ToHexString(SHA256.HashData(bytes)), 0) + "[65]";

        using var expected = new SubtitleFontDependencyValidation(new SubtitleFontDependencies(new Dictionary<string, string> { [key] = "missing" }, named), () => { });
        expected.ObserveRequest(new FontRequest(descriptor, characters), null);
        Assert.False(expected.IsComplete);
        expected.ObserveFile("fallback.ttf", bytes);
        expected.ObserveFallback(plan);
        Assert.True(expected.IsComplete);

        using var changed = new SubtitleFontDependencyValidation(new SubtitleFontDependencies(new Dictionary<string, string> { [key] = "missing" }, named), () => { });
        changed.ObserveRequest(new FontRequest(descriptor, characters), null);
        changed.ObserveFile("fallback.ttf", [4, 5, 6]);
        Assert.Throws<IOException>(() => changed.ObserveFallback(plan));
        Assert.False(changed.IsComplete);

        using var unexpected = new SubtitleFontDependencyValidation(new SubtitleFontDependencies(new Dictionary<string, string> { [key] = "missing" }), () => { });
        unexpected.ObserveRequest(new FontRequest(descriptor, characters), null);
        unexpected.ObserveFile("fallback.ttf", bytes);
        Assert.Throws<IOException>(() => unexpected.ObserveFallback(plan));
        Assert.False(unexpected.IsComplete);
    }
}
