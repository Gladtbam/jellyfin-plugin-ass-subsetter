using Jellyfin.Plugin.AssSubsetter.Configuration;
using Jellyfin.Plugin.AssSubsetter.Core;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Jellyfin.Plugin.AssSubsetter.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Services;

public sealed class SelectiveSubtitleCacheTests
{
    [Theory]
    [InlineData(SubtitleProcessingMode.Subsetting, false)]
    [InlineData(SubtitleProcessingMode.Subsetting, true)]
    [InlineData(SubtitleProcessingMode.GenerateMks, false)]
    [InlineData(SubtitleProcessingMode.GenerateMks, true)]
    [InlineData(SubtitleProcessingMode.ConvertToSup, false)]
    [InlineData(SubtitleProcessingMode.ConvertToSup, true)]
    public async Task UnreadableDependenciesRespectFallbackPolicy(SubtitleProcessingMode mode, bool fallback)
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "locked.ass");
            await File.WriteAllTextAsync(source, "locked", TestContext.Current.CancellationToken);
            using var exclusive = new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using var libraryFixture = new RuntimeFontLibraryFixture();
            var library = libraryFixture.Library;
            var config = new PluginConfiguration { SubtitleMode = mode, FallbackToOriginalOnError = fallback };
            var processor = new AssProcessor(() => config, library, new AssDocumentParser(), NullLogger<AssProcessor>.Instance);
            using var service = new SubtitleCacheService(() => config, processor, null, null, Path.Combine(root, "cache"), NullLogger<SubtitleCacheService>.Instance, library);
            var result = await service.GetOrGenerateSubtitleAsync(Guid.NewGuid(), source, cancellationToken: TestContext.Current.CancellationToken);
            Assert.False(result.IsReady);
            Assert.Equal(fallback ? source : string.Empty, result.Path);
            Assert.Empty(Directory.GetFiles(service.CacheFolderPath));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData(SubtitleProcessingMode.Subsetting)]
    [InlineData(SubtitleProcessingMode.GenerateMks)]
    [InlineData(SubtitleProcessingMode.ConvertToSup)]
    public async Task PublishedChangesInvalidateOnlyDependentCacheEntries(SubtitleProcessingMode mode)
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "source.ass");
            await File.WriteAllTextAsync(source, "[V4+ Styles]\nFormat: Name, Fontname, Fontsize, Bold, Italic\nStyle: Default,Example,20,0,0\n[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\nDialogue: 0,0:00:00.00,0:00:01.00,Default,,0,0,0,,A", TestContext.Current.CancellationToken);
            IReadOnlyList<RuntimeFontFace> faces = [];
            var repository = new Mock<IFontRepository>();
            repository.Setup(r => r.LoadPublishedRuntimeFacesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => faces);
            using var libraryFixture = new RuntimeFontLibraryFixture(repository.Object);
            var library = libraryFixture.Library;
            var config = new PluginConfiguration { SubtitleMode = mode };
            var processor = new AssProcessor(() => config, library, new AssDocumentParser(), NullLogger<AssProcessor>.Instance);
            using var service = new SubtitleCacheService(() => config, processor, null, null, Path.Combine(root, "cache"), NullLogger<SubtitleCacheService>.Instance, library);
            var item = Guid.NewGuid();
            async Task<string> Seed()
            {
                await library.LoadPublishedSnapshotAsync(null, TestContext.Current.CancellationToken);
                var fingerprint = Jellyfin.Plugin.AssSubsetter.Helpers.SubtitleCacheFingerprint.Create(source, mode,
                    1920, 1080, Math.Clamp(config.AssToSupFrameRate, 10, 60), library.GetSubtitleDependencies(source, mode == SubtitleProcessingMode.ConvertToSup).Fingerprint);
                var extension = mode == SubtitleProcessingMode.Subsetting ? "ass" : mode == SubtitleProcessingMode.GenerateMks ? "mks" : "sup";
                var path = Path.Combine(service.CacheFolderPath, $"{item:N}_{fingerprint}.{extension}");
                await File.WriteAllTextAsync(path, "cached", TestContext.Current.CancellationToken);
                return path;
            }

            async Task AssertHit(string expected)
            {
                var result = await service.GetOrGenerateSubtitleAsync(item, source, cancellationToken: TestContext.Current.CancellationToken);
                Assert.True(result.IsReady);
                Assert.Equal(expected, result.Path);
                Assert.Equal(0, service.ActiveBackgroundConversionCount);
            }

            var missing = await Seed();
            await AssertHit(missing);
            var selected = new RuntimeFontFace(1, "old.ttf", 0, "Example", "Regular", ["Example"], 400, 5, 0, false, false, "TrueType", 0, true)
            { ContentHash = "ABCD", UnicodeCoverage = [new Jellyfin.Plugin.AssSubsetter.Fonts.Inventory.UnicodeRange(65, 65)] };
            // It covers none of the text, so not even a SUP's fallback draws with it.
            var unrelated = selected with { FaceId = 2, FamilyName = "Unrelated", Names = ["Unrelated"], ContentHash = "FFFF", UnicodeCoverage = [new Jellyfin.Plugin.AssSubsetter.Fonts.Inventory.UnicodeRange(90, 90)] };
            faces = [unrelated];
            await library.LoadPublishedSnapshotAsync(null, TestContext.Current.CancellationToken);
            await AssertHit(missing);
            faces = [selected, unrelated];
            var present = await Seed();
            Assert.NotEqual(missing, present);
            await AssertHit(present);
            faces = [selected with { Path = "moved.ttf", FaceId = 3 }, unrelated with { ContentHash = "EEEE" }];
            await library.LoadPublishedSnapshotAsync(null, TestContext.Current.CancellationToken);
            await AssertHit(present);
            faces = [selected with { ContentHash = "1234" }];
            var changed = await Seed();
            Assert.NotEqual(present, changed);
            await AssertHit(changed);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task SupEntriesFollowTheFallbackFaceThatDrawsWhatNoRequestedFontCovers()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "source.ass");
            await File.WriteAllTextAsync(source, "[V4+ Styles]\nFormat: Name, Fontname, Fontsize, Bold, Italic\nStyle: Default,Example,20,0,0\n[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\nDialogue: 0,0:00:00.00,0:00:01.00,Default,,0,0,0,,A", TestContext.Current.CancellationToken);
            IReadOnlyList<RuntimeFontFace> faces = [];
            var repository = new Mock<IFontRepository>();
            repository.Setup(r => r.LoadPublishedRuntimeFacesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => faces);
            using var libraryFixture = new RuntimeFontLibraryFixture(repository.Object);
            var library = libraryFixture.Library;
            var config = new PluginConfiguration { SubtitleMode = SubtitleProcessingMode.ConvertToSup };
            var processor = new AssProcessor(() => config, library, new AssDocumentParser(), NullLogger<AssProcessor>.Instance);
            using var service = new SubtitleCacheService(() => config, processor, null, null, Path.Combine(root, "cache"), NullLogger<SubtitleCacheService>.Instance, library);
            var item = Guid.NewGuid();
            string? subsetIdentity = null;
            async Task<string> Publish(params RuntimeFontFace[] published)
            {
                faces = published;
                await library.LoadPublishedSnapshotAsync(null, TestContext.Current.CancellationToken);

                // ASS and MKS outputs are never drawn with a fallback, so their identity ignores it.
                subsetIdentity ??= library.GetSubtitleDependencies(source).Fingerprint;
                Assert.Equal(subsetIdentity, library.GetSubtitleDependencies(source).Fingerprint);
                var fingerprint = Jellyfin.Plugin.AssSubsetter.Helpers.SubtitleCacheFingerprint.Create(source, SubtitleProcessingMode.ConvertToSup,
                    1920, 1080, Math.Clamp(config.AssToSupFrameRate, 10, 60), library.GetSubtitleDependencies(source, includeFallback: true).Fingerprint);
                return Path.Combine(service.CacheFolderPath, $"{item:N}_{fingerprint}.sup");
            }

            async Task<bool> Hits(string path)
            {
                await File.WriteAllTextAsync(path, "cached", TestContext.Current.CancellationToken);
                var result = await service.GetOrGenerateSubtitleAsync(item, source, cancellationToken: TestContext.Current.CancellationToken);
                return result.IsReady && result.Path == path;
            }

            var none = await Publish();
            Assert.True(await Hits(none));
            var fallback = new RuntimeFontFace(1, "fallback.ttf", 0, "Fallback", "Regular", ["Fallback"], 400, 5, 0, false, false, "TrueType", 0, false)
            { ContentHash = "ABCD", UnicodeCoverage = [new Jellyfin.Plugin.AssSubsetter.Fonts.Inventory.UnicodeRange(65, 65)] };
            var unrelated = fallback with { FaceId = 2, Path = "unrelated.ttf", ContentHash = "FFFF", UnicodeCoverage = [new Jellyfin.Plugin.AssSubsetter.Fonts.Inventory.UnicodeRange(90, 90)] };

            // A Face of another family that covers the text is what the SUP now draws it with: a new entry.
            var drawn = await Publish(fallback, unrelated);
            Assert.NotEqual(none, drawn);
            Assert.True(await Hits(drawn));

            // Moving it or changing a Face that draws nothing keeps the entry; changing its bytes does not.
            Assert.Equal(drawn, await Publish(fallback with { FaceId = 3, Path = "moved.ttf" }, unrelated with { ContentHash = "EEEE" }));
            var changed = await Publish(fallback with { ContentHash = "1234" }, unrelated);
            Assert.NotEqual(drawn, changed);

            // So does a better fallback appearing, which takes over drawing the text.
            Assert.NotEqual(drawn, await Publish(fallback, unrelated, fallback with { FaceId = 4, Path = "preferred.ttf", ContentHash = "5678", IsRuntimePreferred = true }));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData(SubtitleProcessingMode.Subsetting)]
    [InlineData(SubtitleProcessingMode.GenerateMks)]
    public async Task CacheRebuildsOnlyWhenSelectedFontChanges(SubtitleProcessingMode mode)
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "source.ass");
            const string Document = "[V4+ Styles]\nFormat: Name, Fontname, Fontsize, Bold, Italic\nStyle: Default,Example,20,0,0\n[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\nDialogue: 0,0:00:00.00,0:00:01.00,Default,,0,0,0,,A";
            await File.WriteAllTextAsync(source, Document, TestContext.Current.CancellationToken);
            var fontPath = Path.Combine(root, "font.ttf");
            byte[] bytes = [1, 2, 3];
            await File.WriteAllBytesAsync(fontPath, bytes, TestContext.Current.CancellationToken);
            IReadOnlyList<RuntimeFontFace> faces = [];
            var repository = new Mock<IFontRepository>();
            repository.Setup(r => r.LoadPublishedRuntimeFacesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => faces);
            using var libraryFixture = new RuntimeFontLibraryFixture(repository.Object);
            var library = libraryFixture.Library;
            var config = new PluginConfiguration { SubtitleMode = mode };
            var processor = new Mock<AssProcessor>((Func<PluginConfiguration>)(() => config), library, new AssDocumentParser(), NullLogger<AssProcessor>.Instance) { CallBase = true };
            var generated = 0;
            var muxed = 0;
            processor.Setup(p => p.GenerateSubsetArtifactAsync(source, It.IsAny<CancellationToken>()))
                .Returns(async (string path, CancellationToken token) =>
                {
                    generated++;
                    FontRequest[] requests = [.. new AssDocumentParser().ExtractUsedCharacters(path).Select(request => new FontRequest(request.Key, request.Value))];
                    await using var acquisition = await library.AcquireFontsAsync(requests, token);
                    IFontDependencyObserver observer = library;
                    foreach (var fontPath in acquisition.Selections.SelectMany(selection => selection?.Parts ?? []).Select(part => part.Face.Path).Distinct())
                    {
                        observer.ObserveFile(fontPath, await File.ReadAllBytesAsync(fontPath, token));
                    }

                    for (var index = 0; index < requests.Length; index++)
                    {
                        observer.ObserveRequest(requests[index], acquisition.Selections[index]);
                    }

                    return new Jellyfin.Plugin.AssSubsetter.Models.SubsetArtifact(Document, []);
                });
            var muxer = new MksMuxer(NullLogger<MksMuxer>.Instance, () => "ffmpeg", async (info, token) =>
            {
                muxed++;
                await File.WriteAllTextAsync(info.ArgumentList[^1], "mks", token);
                return 0;
            });
            using var service = new SubtitleCacheService(() => config, processor.Object, null, muxer, Path.Combine(root, "cache"), NullLogger<SubtitleCacheService>.Instance, library);
            var item = Guid.NewGuid();
            async Task<string> Request(int expectedGenerations)
            {
                await library.LoadPublishedSnapshotAsync(null, TestContext.Current.CancellationToken);
                var result = await service.GetOrGenerateSubtitleAsync(item, source, cancellationToken: TestContext.Current.CancellationToken);
                Assert.True(result.IsReady);
                Assert.True(File.Exists(result.Path));
                Assert.Equal(expectedGenerations, generated);
                Assert.Equal(mode == SubtitleProcessingMode.GenerateMks ? expectedGenerations : 0, muxed);
                return result.Path;
            }

            var missing = await Request(1);
            Assert.Equal(missing, await Request(1));
            var selected = new RuntimeFontFace(1, fontPath, 0, "Example", "Regular", ["Example"], 400, 5, 0, false, false, "TrueType", 0, true)
            {
                ContentHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),
                UnicodeCoverage = [new Jellyfin.Plugin.AssSubsetter.Fonts.Inventory.UnicodeRange(65, 65)]
            };
            var unrelated = selected with { FaceId = 2, FamilyName = "Unrelated", Names = ["Unrelated"] };
            faces = [unrelated];
            Assert.Equal(missing, await Request(1));
            faces = [selected, unrelated];
            var resolved = await Request(2);
            Assert.NotEqual(missing, resolved);
            faces = [selected, unrelated with { ContentHash = "FFFF" }];
            Assert.Equal(resolved, await Request(2));
            var moved = Path.Combine(root, "moved.ttf");
            File.Move(fontPath, moved);
            selected = selected with { Path = moved, FaceId = 3 };
            faces = [selected];
            Assert.Equal(resolved, await Request(2));
            bytes = [4, 5, 6];
            await File.WriteAllBytesAsync(moved, bytes, TestContext.Current.CancellationToken);
            selected = selected with { ContentHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)) };
            faces = [selected];
            var changed = await Request(3);
            Assert.NotEqual(resolved, changed);
            Assert.Equal(changed, await Request(3));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task RealSelectionTracksOnlySelectedContentAndFace()
    {
        var source = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(source, "[V4+ Styles]\nFormat: Name, Fontname, Fontsize, Bold, Italic\nStyle: Default,Example,20,0,0\n[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\nDialogue: 0,0:00:00.00,0:00:01.00,Default,,0,0,0,,A", TestContext.Current.CancellationToken);
            IReadOnlyList<RuntimeFontFace> faces = [];
            var repository = new Mock<IFontRepository>();
            repository.Setup(r => r.LoadPublishedRuntimeFacesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => faces);
            using var libraryFixture = new RuntimeFontLibraryFixture(repository.Object);
            var library = libraryFixture.Library;
            string? cachedRequestKey = null;
            async Task<string> Identity()
            {
                await library.LoadPublishedSnapshotAsync(null, TestContext.Current.CancellationToken);
                var dependencies = library.GetSubtitleDependencies(source);
                var requestKey = Assert.Single(dependencies.Selections).Key;
                cachedRequestKey ??= requestKey;
                Assert.Same(cachedRequestKey, requestKey);
                return dependencies.Fingerprint;
            }

            var missing = await Identity();
            var selected = new RuntimeFontFace(1, "old.ttf", 0, "Example", "Regular", ["Example"], 400, 5, 0, false, false, "TrueType", 0, true) { ContentHash = "ABCD", UnicodeCoverage = [new Jellyfin.Plugin.AssSubsetter.Fonts.Inventory.UnicodeRange(65, 65)] };
            faces = [selected];
            var present = await Identity();
            Assert.NotEqual(missing, present);
            faces = [selected, selected with { FaceId = 2, FamilyName = "Unrelated", Names = ["Unrelated"], ContentHash = "FFFF" }];
            Assert.Equal(present, await Identity());
            faces = [selected with { Path = "moved.ttf", FaceId = 3 }];
            Assert.Equal(present, await Identity());
            faces = [selected with { ContentHash = "EEEE" }];
            Assert.NotEqual(present, await Identity());
            faces = [selected with { FaceIndex = 1 }];
            Assert.NotEqual(present, await Identity());
        }
        finally
        {
            File.Delete(source);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InputChangeDuringMuxDoesNotPublishOutput(bool fontChange)
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "source.ass");
            await File.WriteAllTextAsync(source, "[V4+ Styles]\nFormat: Name, Fontname, Fontsize, Bold, Italic\nStyle: Default,Example,20,0,0\n[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\nDialogue: 0,0:00:00.00,0:00:01.00,Default,,0,0,0,,A", TestContext.Current.CancellationToken);
            var config = new PluginConfiguration { SubtitleMode = SubtitleProcessingMode.GenerateMks, FallbackToOriginalOnError = true };
            IReadOnlyList<RuntimeFontFace> faces = [];
            var repository = new Mock<IFontRepository>();
            repository.Setup(r => r.LoadPublishedRuntimeFacesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => faces);
            using var libraryFixture = new RuntimeFontLibraryFixture(repository.Object);
            var library = libraryFixture.Library;
            var processor = new AssProcessor(() => config, library, new AssDocumentParser(), NullLogger<AssProcessor>.Instance);
            var muxer = new MksMuxer(NullLogger<MksMuxer>.Instance, () => "ffmpeg", async (info, token) =>
            {
                await File.WriteAllTextAsync(info.ArgumentList[^1], "output", token);
                if (fontChange)
                {
                    faces = [new RuntimeFontFace(1, "resolved.ttf", 0, "Example", "Regular", ["Example"], 400, 5, 0, false, false, "TrueType", 0, true) { ContentHash = "ABCD", UnicodeCoverage = [new Jellyfin.Plugin.AssSubsetter.Fonts.Inventory.UnicodeRange(65, 65)] }];
                    await library.LoadPublishedSnapshotAsync(null, token);
                }
                else
                {
                    await File.AppendAllTextAsync(source, "changed", token);
                }
                return 0;
            });
            using var service = new SubtitleCacheService(() => config, processor, null, muxer, Path.Combine(root, "cache"), NullLogger<SubtitleCacheService>.Instance, library);
            var result = await service.GetOrGenerateSubtitleAsync(Guid.NewGuid(), source, cancellationToken: TestContext.Current.CancellationToken);
            Assert.False(result.IsReady);
            Assert.Empty(Directory.GetFiles(service.CacheFolderPath));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
