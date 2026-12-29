using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Jellyfin.Plugin.AssSubsetter.Fonts.Runtime;
using Jellyfin.Plugin.AssSubsetter.Models;
using Jellyfin.Plugin.AssSubsetter.Native;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Persistence;
using Moq;
using SkiaSharp;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Analysis;

public sealed class PhysicalFontAnalysisEvidenceSourceTests
{
    private static readonly string[] _nativeLoaderNames = ["skia", "harfbuzz", "freetype", "libass"];

    [Fact]
    public void AppendOutline_ShouldTellOutlinesApartExactlyAsTheirSvgTextDoes()
    {
        // The noise of scaling, a step the text shows, other curves through the same points, an outline closed by a line
        // or without one, and long ones that differ only at their start or near their end.
        SKPath[] outlines =
        [
            Outline(path => path.LineTo(172, -1910)),
            Outline(path => path.LineTo(172, -1910.00012f)),
            Outline(path => path.LineTo(172, -1910.01f)),
            Outline(path => path.LineTo(172, 0)),
            Outline(path => path.LineTo(172, -0f)),
            Outline(path => path.LineTo(1234567, -0.00001234567f)),
            Outline(path => path.LineTo(1234568, -0.00001234568f)),
            Outline(path => path.LineTo(0.1234567f, 99999.96f)),
            Outline(path => path.LineTo(0.1234568f, 100000)),
            Outline(path => path.CubicTo(10, 20, 30, 40, 50, 60)),
            Outline(path => { path.LineTo(10, 20); path.LineTo(30, 40); path.LineTo(50, 60); }),
            Outline(path => { path.QuadTo(10, 20, 30, 40); path.LineTo(50, 60); }),
            Outline(path => { path.LineTo(10, 20); path.LineTo(30, 40); path.Close(); }),
            Outline(path => { path.LineTo(10, 20); path.LineTo(30, 40); path.LineTo(0, 0); path.Close(); }),
            Outline(path => { path.LineTo(10, 20); path.LineTo(30, 40); path.LineTo(0, 0); }),
            Outline(path => Zigzag(path, 500, 7)),
            Outline(path => Zigzag(path, 500, 7.000001f)),
            Outline(path => Zigzag(path, 500, 8)),
            Outline(path => Zigzag(path, 501, 7)),
            Outline(path => { path.LineTo(3, 5); Zigzag(path, 500, 7); }),
            Outline(path => { path.LineTo(3, 6); Zigzag(path, 500, 7); })
        ];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var texts = outlines.Select(path => path.ToSvgPathData()).ToArray();
        var hashes = outlines.Select(path =>
        {
            GlyphEvidenceReader.AppendOutline(path, hash);
            return Convert.ToHexString(hash.GetHashAndReset());
        }).ToArray();

        Assert.Equal(texts.Select(text => Array.IndexOf(texts, text)), hashes.Select(value => Array.IndexOf(hashes, value)));
        Assert.True(texts.Distinct().Count() < texts.Length);
        Array.ForEach(outlines, path => path.Dispose());

        static SKPath Outline(Action<SKPath> draw)
        {
            var path = new SKPath();
            path.MoveTo(0, 0);
            draw(path);
            return path;
        }

        static void Zigzag(SKPath path, int lines, float last)
        {
            for (var line = 0; line < lines; line++)
            {
                path.LineTo(line, line % 2);
            }

            path.LineTo(last, 0);
        }
    }

    [Fact]
    public void DeepEvidenceKey_ShouldNotDependOnRuntimeOrHostKernel()
    {
        // A runtime or kernel update would otherwise invalidate every cached result and re-analyse the whole library.
        var parts = PhysicalFontAnalysisEvidenceSource.DeepEvidenceKey.Split('|');

        Assert.DoesNotContain(System.Runtime.InteropServices.RuntimeInformation.OSDescription, PhysicalFontAnalysisEvidenceSource.DeepEvidenceKey, StringComparison.Ordinal);
        Assert.DoesNotContain(Environment.Version.ToString(), parts);
    }

    [Fact]
    public void DeepEvidenceKey_ShouldChangeWithTheInspectionVersion()
    {
        // Cached evidence keeps the names the inspector decoded; a rebind refreshes only the family name sets.
        Assert.Contains("inspection-" + FontFaceInspector.InspectionVersion.ToString(CultureInfo.InvariantCulture), PhysicalFontAnalysisEvidenceSource.DeepEvidenceKey.Split('|'));
    }

    [Fact]
    public void DeepEvidenceKey_ShouldIncludeLoadedVerifierVersions()
    {
        var parts = PhysicalFontAnalysisEvidenceSource.DeepEvidenceKey.Split('|');

        if (FreeTypeNative.IsAvailable)
        {
            Assert.Matches(@"^\d+\.\d+\.\d+$", FreeTypeNative.NativeVersion);
            Assert.Contains(FreeTypeNative.NativeVersion, parts);
        }
        else
        {
            Assert.Null(FreeTypeNative.NativeVersion);
        }

        if (LibassFontVerifier.IsAvailable)
        {
            Assert.Matches("^[0-9a-f]{8}$", LibassFontVerifier.NativeVersion);
            Assert.Contains(LibassFontVerifier.NativeVersion, parts);
        }
        else
        {
            Assert.Null(LibassFontVerifier.NativeVersion);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public async Task LoadFiles_ShouldBoundParallelInspectionAndPersistInFileOrder(int configuredConcurrency)
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Join(Path.GetTempPath(), "ass-parallel-evidence-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var releaseReaders = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var bytes = GeneratedAnalysisFont.Create();
            var first = await WriteDataAsync(root, "left.ttf", bytes);
            var second = await WriteDataAsync(root, "right.ttf", [.. bytes, 1]);
            var third = await WriteDataAsync(root, "third.ttf", [.. bytes, 2]);
            FontFileRecord[] files =
            [
                first with { GenerationId = 1 },
                second with { GenerationId = 1 },
                third with { Id = 3, GenerationId = 1, Faces = [third.Faces[0] with { Id = 3 }] }
            ];
            var repository = new Mock<IFontAnalysisEvidenceRepository>();
            repository.Setup(value => value.LoadInventoryAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(files);
            repository.Setup(value => value.LoadReusableDeepEvidenceAsync(It.IsAny<IReadOnlyList<FontFileRecord>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<long, string>());
            var saved = new List<long>();
            repository.Setup(value => value.SaveDeepEvidenceAsync(It.IsAny<long>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback<long, string, string, CancellationToken>((id, _, _, _) => saved.Add(id))
                .Returns(Task.CompletedTask);

            var concurrency = Math.Min(files.Length, Math.Clamp(configuredConcurrency, 1, Environment.ProcessorCount));
            var activeReaders = 0;
            var capacityExceeded = 0;
            var activeLimitReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new PhysicalFontAnalysisEvidenceSource(repository.Object,
                async (path, cancellation) =>
                {
                    var active = Interlocked.Increment(ref activeReaders);
                    if (active == concurrency)
                    {
                        activeLimitReached.TrySetResult();
                    }
                    else if (active > concurrency)
                    {
                        Interlocked.Increment(ref capacityExceeded);
                    }

                    try
                    {
                        await releaseReaders.Task.WaitAsync(cancellation);
                        return await File.ReadAllBytesAsync(path, cancellation);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref activeReaders);
                    }
                },
                (_, _, _) => FontVerificationStatus.Passed,
                (_, _) => FontVerificationStatus.Passed,
                inspectionConcurrency: () => configuredConcurrency);
            var load = source.LoadFilesAsync(1, [3, 1, 2], token);
            try
            {
                await activeLimitReached.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                Assert.Empty(saved);
            }
            finally
            {
                releaseReaders.TrySetResult();
                await load;
            }

            var result = await load;
            Assert.Equal(0, capacityExceeded);
            Assert.Equal([1L, 2L, 3L], saved);
            Assert.Equal([1L, 2L, 3L], result.Faces.Select(face => face.FileId));
            Assert.All(result.Faces, face => Assert.True(face.IsDeepEvidenceComplete, face.ClassificationError));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LoadFiles_ShouldCheckAFaceWithOnlyALegacyCmapAsTheUnicodeCopyItsSubsetsComeFrom()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Join(Path.GetTempPath(), "ass-legacy-cmap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // The same glyphs, once through a Big5 cmap and once through the Unicode cmap it reads as.
            var legacy = await WriteDataAsync(root, "left.ttf", GeneratedAnalysisFont.Create(CmapTables.Format2Big5((0x20, 1), (0xA4A4, 2), (0xFA40, 3))));
            var unicode = await WriteDataAsync(root, "right.ttf", GeneratedAnalysisFont.Create(CmapTables.Format4(((3, 1), [(0x20, 0x20, 1), (0x4E2D, 0x4E2D, 2), (0xE000, 0xE000, 3)]))));
            var repository = new InMemoryFontRepository();
            var generation = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
            await repository.WriteInventoryAsync(generation, [legacy with { GenerationId = generation }, unicode with { GenerationId = generation }], token);

            var result = await SourceWithPassingExternalNativeChecks(repository).LoadFilesAsync(generation, [legacy.Id, unicode.Id], token);

            Assert.All(result.Faces, face => Assert.True(face.IsDeepEvidenceComplete, face.ClassificationError));
            Assert.Equal([0x20U, 0x4E2DU, 0xE000U], result.Faces[0].CharacterFingerprints.Keys.Order());
            Assert.All(result.Faces[1].CharacterFingerprints, pair => Assert.Equal(pair.Value.ToArray(), result.Faces[0].CharacterFingerprints[pair.Key].ToArray()));
            var quality = result.Files[0].Faces[0].Quality;
            Assert.Equal(FontVerificationStatus.Passed, quality.Verification["harfbuzz"]);
            Assert.Equal(FontVerificationStatus.Passed, quality.Verification["checksums"]);

            // Of two otherwise identical copies, the one with a Unicode cmap scores higher.
            Assert.DoesNotContain(FontQualitySignal.ValidCmap, quality.Signals);
            Assert.Contains(FontQualitySignal.ValidCmap, result.Files[1].Faces[0].Quality.Signals);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LoadFiles_ShouldCheckAFaceWhoseFormat4CmapRunsPastItsLengthAsTheCopyItsSubsetsComeFrom()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Join(Path.GetTempPath(), "ass-short-format4-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // The same glyphs, once through a subtable declaring a length four bytes short of its glyph IDs.
            (ushort, ushort)[] mappings = [(0x20, 1), (0x4E2D, 2), (0xFFE5, 3)];
            var shortLength = await WriteDataAsync(root, "left.ttf", GeneratedAnalysisFont.Create(CmapTables.Format4ThroughGlyphArray((3, 1), 4, mappings)));
            var whole = await WriteDataAsync(root, "right.ttf", GeneratedAnalysisFont.Create(CmapTables.Format4ThroughGlyphArray((3, 1), 0, mappings)));
            var repository = new InMemoryFontRepository();
            var generation = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
            await repository.WriteInventoryAsync(generation, [shortLength with { GenerationId = generation }, whole with { GenerationId = generation }], token);

            // Files are checked in parallel.
            var checkedFonts = new ConcurrentQueue<(byte[] Data, int FaceIndex)>();
            var source = new PhysicalFontAnalysisEvidenceSource(
                repository,
                File.ReadAllBytesAsync,
                (data, faceIndex, _) =>
                {
                    checkedFonts.Enqueue((data, faceIndex));
                    return FontVerificationStatus.Passed;
                },
                (_, _) => FontVerificationStatus.Passed);

            var result = await source.LoadFilesAsync(generation, [shortLength.Id, whole.Id], token);

            // Every check reads a cmap that HarfBuzz and Skia's platform font engines read as FreeType does.
            Assert.Equal(2, checkedFonts.Count);
            Assert.All(checkedFonts, font => Assert.Null(SubsetSource.For(font.Data, font.FaceIndex)));
            Assert.All(result.Faces, face => Assert.True(face.IsDeepEvidenceComplete, face.ClassificationError));
            Assert.Equal([0x20U, 0x4E2DU, 0xFFE5U], result.Faces[0].CharacterFingerprints.Keys.Order());
            Assert.All(result.Faces[1].CharacterFingerprints, pair => Assert.Equal(pair.Value.ToArray(), result.Faces[0].CharacterFingerprints[pair.Key].ToArray()));
            var quality = result.Files[0].Faces[0].Quality;
            Assert.Equal(FontVerificationStatus.Passed, quality.Verification["harfbuzz"]);
            Assert.Equal(FontVerificationStatus.Passed, quality.Verification["checksums"]);
            Assert.Equal(quality.Signals, result.Files[1].Faces[0].Quality.Signals);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(5)] // Every glyph has its own advance height.
    [InlineData(2)] // Glyph 3 keeps the last advance and has only its top side bearing.
    public async Task LoadFiles_ShouldTellGlyphsApartByTheirVerticalMetrics(int longMetrics)
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Join(Path.GetTempPath(), "ass-vertical-metrics-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // Two builds that differ only in the top side bearing of glyph 3, which U+0022 maps to; Skia, which
            // measures the rest of each fingerprint, lays glyphs out horizontally only.
            byte[] WithVerticalMetrics(short glyphThreeBearing) => GeneratedAnalysisFont.Create(modify: tables =>
            {
                var vhea = new byte[36];
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(vhea, 0x00011000);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(vhea.AsSpan(34, 2), (ushort)longMetrics);
                var vmtx = new byte[(longMetrics * 4) + ((GeneratedAnalysisFont.GlyphCount - longMetrics) * 2)];
                for (var glyph = 0; glyph < GeneratedAnalysisFont.GlyphCount; glyph++)
                {
                    var bearing = glyph == 3 ? glyphThreeBearing : (short)100;
                    var offset = glyph < longMetrics ? (glyph * 4) + 2 : (longMetrics * 4) + ((glyph - longMetrics) * 2);
                    if (glyph < longMetrics)
                    {
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(vmtx.AsSpan(glyph * 4, 2), 1000);
                    }

                    System.Buffers.Binary.BinaryPrimitives.WriteInt16BigEndian(vmtx.AsSpan(offset, 2), bearing);
                }

                tables["vhea"] = vhea;
                tables["vmtx"] = vmtx;
            });
            var left = await WriteDataAsync(root, "left.ttf", WithVerticalMetrics(100));
            var right = await WriteDataAsync(root, "right.ttf", WithVerticalMetrics(120));
            var repository = new InMemoryFontRepository();
            var generation = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
            await repository.WriteInventoryAsync(generation, [left with { GenerationId = generation }, right with { GenerationId = generation }], token);

            var result = await SourceWithPassingExternalNativeChecks(repository).LoadFilesAsync(generation, [left.Id, right.Id], token);

            Assert.All(result.Faces, face => Assert.True(face.IsDeepEvidenceComplete, face.ClassificationError));
            var differing = result.Faces[0].CharacterFingerprints
                .Where(pair => !pair.Value.Span.SequenceEqual(result.Faces[1].CharacterFingerprints[pair.Key].Span))
                .Select(pair => pair.Key);
            Assert.Equal([0x22U], differing);
            Assert.False(result.Faces[0].FontMetricsFingerprint.IsEmpty);
            Assert.Equal(result.Faces[0].FontMetricsFingerprint.ToArray(), result.Faces[1].FontMetricsFingerprint.ToArray());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LoadFiles_ShouldVerifyFacesWithMonochromeBitmapsAndStillTellThemApartByTheBitmaps()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Join(Path.GetTempPath(), "ass-embedded-bitmaps-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // The same glyphs with different bitmaps for small sizes, as two builds of Calibri might have.
            static byte[] WithBitmaps(byte strike) => GeneratedAnalysisFont.Create(modify: tables =>
            {
                tables["EBDT"] = [0, 2, 0, 0, strike, 0, 0, 0];
                tables["EBLC"] = [0, 2, 0, 0, 0, 0, 0, 0];
            });
            var left = await WriteDataAsync(root, "left.ttf", WithBitmaps(1));
            var right = await WriteDataAsync(root, "right.ttf", WithBitmaps(2));
            var repository = new InMemoryFontRepository();
            var generation = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
            await repository.WriteInventoryAsync(generation, [left with { GenerationId = generation }, right with { GenerationId = generation }], token);

            var result = await SourceWithPassingExternalNativeChecks(repository).LoadFilesAsync(generation, [left.Id, right.Id], token);

            Assert.All(result.Faces, face => Assert.True(face.IsFunctionallyVerified, face.ClassificationError));
            Assert.All(result.Files, file => Assert.Equal(FontVerificationStatus.NotApplicable, file.Faces[0].Quality.Verification["color"]));

            // The bitmaps are still compared: neither Face stands in for the other.
            var relationship = new FontRelationshipClassifier().Classify(result.Faces[0], result.Faces[1]);
            Assert.Equal(FontRelationshipKind.SameIdentityContentConflict, relationship.Kind);
            Assert.False(relationship.LeftCanReplaceRight || relationship.RightCanReplaceLeft);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LoadFiles_ShouldVerifyTheFaceOfAMacFontSuitcaseWhosePostTableHarfBuzzCannotRead()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Join(Path.GetTempPath(), "ass-suitcase-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // As in DynaFont's TTM fonts: a suitcase whose TrueType font has Apple's version 4.0 post table.
            var post = new byte[32 + (2 * GeneratedAnalysisFont.GlyphCount)];
            BinaryPrimitives.WriteUInt32BigEndian(post, 0x00040000);
            var font = GeneratedAnalysisFont.Create(modify: tables => tables["post"] = post);
            var left = await WriteDataAsync(root, "left.ttm", MacSuitcaseBuilder.Build(("FOND", 1, [0]), ("sfnt", 1, font)));
            var right = await WriteDataAsync(root, "right.ttf", font);
            var repository = new InMemoryFontRepository();
            var generation = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
            await repository.WriteInventoryAsync(generation, [left with { GenerationId = generation }, right with { GenerationId = generation }], token);

            var result = await SourceWithPassingExternalNativeChecks(repository).LoadFilesAsync(generation, [left.Id, right.Id], token);

            Assert.All(result.Faces, face => Assert.True(face.IsFunctionallyVerified, face.ClassificationError));
            Assert.All(result.Files, file => Assert.Equal(FontVerificationStatus.Passed, file.Faces[0].Quality.Verification["harfbuzz"]));
            Assert.All(result.Files, file => Assert.Equal(FontVerificationStatus.Passed, file.Faces[0].Quality.Verification["checksums"]));

            // The suitcase holds the very same Face as the plain font.
            var relationship = new FontRelationshipClassifier().Classify(result.Faces[0], result.Faces[1]);
            Assert.Equal(FontRelationshipKind.StrictFaceDuplicate, relationship.Kind);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LoadFiles_ShouldVerifyAFaceWhoseKernPairsAreOutOfOrderAndTellItApartByItsLayout()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Join(Path.GetTempPath(), "ass-kern-order-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // As in Dutch 801 Bold Italic BT, one face lists a pair after one it should precede.
            static byte[] WithKerning(bool inOrder)
            {
                var kern = new byte[30];
                (ushort Left, ushort Right)[] pairs = inOrder ? [(1, 2), (1, 3)] : [(1, 3), (1, 2)];
                BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(2), 1);
                BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(6), 26);
                BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(8), 0x0001);
                BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(10), 2);
                for (var index = 0; index < pairs.Length; index++)
                {
                    BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(18 + (index * 6)), pairs[index].Left);
                    BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(20 + (index * 6)), pairs[index].Right);
                    BinaryPrimitives.WriteInt16BigEndian(kern.AsSpan(22 + (index * 6)), -50);
                }

                return GeneratedAnalysisFont.Create(modify: tables => tables["kern"] = kern);
            }

            var left = await WriteDataAsync(root, "left.ttf", WithKerning(inOrder: true));
            var right = await WriteDataAsync(root, "right.ttf", WithKerning(inOrder: false));
            var repository = new InMemoryFontRepository();
            var generation = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
            await repository.WriteInventoryAsync(generation, [left with { GenerationId = generation }, right with { GenerationId = generation }], token);

            var result = await SourceWithPassingExternalNativeChecks(repository).LoadFilesAsync(generation, [left.Id, right.Id], token);

            Assert.All(result.Faces, face => Assert.True(face.IsFunctionallyVerified, face.ClassificationError));
            Assert.All(result.Files, file => Assert.Equal(FontVerificationStatus.Passed, file.Faces[0].Quality.Verification["layout"]));

            // HarfBuzz may miss the pair out of order, so the faces still differ in layout.
            var relationship = new FontRelationshipClassifier().Classify(result.Faces[0], result.Faces[1]);
            Assert.Equal(FontRelationshipKind.LayoutOnlyDifference, relationship.Kind);
            Assert.False(relationship.LeftCanReplaceRight || relationship.RightCanReplaceLeft);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadFiles_ShouldShareDeepEvidenceOnlyForVerifiedIdenticalCopies(bool changeSecondCopy)
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Join(Path.GetTempPath(), "ass-identical-copies-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var bytes = GeneratedAnalysisFont.Create(Cmap(true, 3));
            var left = await WriteDataAsync(root, "left.ttf", bytes);
            var right = (await WriteDataAsync(root, "right.ttf", bytes)) with { DirectoryPolicy = FontDirectoryPolicy.Protected };
            var repository = new InMemoryFontRepository();
            var generation = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
            await repository.WriteInventoryAsync(generation, [left with { GenerationId = generation }, right with { GenerationId = generation }], token);

            if (changeSecondCopy)
            {
                bytes[^1] ^= 1;
                await File.WriteAllBytesAsync(right.Path, bytes, token);
                File.SetLastWriteTimeUtc(right.Path, right.ModifiedUtc.UtcDateTime);
            }

            var nativeChecks = 0;
            var reads = new List<string>();
            var source = new PhysicalFontAnalysisEvidenceSource(repository,
                (path, cancellation) =>
                {
                    reads.Add(path);
                    return File.ReadAllBytesAsync(path, cancellation);
                },
                (_, _, _) =>
                {
                    nativeChecks++;
                    return FontVerificationStatus.Passed;
                },
                (_, _) => FontVerificationStatus.Passed);

            var result = await source.LoadFilesAsync(generation, [left.Id, right.Id], token);

            Assert.Equal([left.Path, right.Path], reads);
            Assert.Equal(1, nativeChecks);
            Assert.True(result.Faces[0].IsDeepEvidenceComplete, result.Faces[0].ClassificationError);
            Assert.Equal(right.Id, result.Faces[1].FileId);
            Assert.Equal(right.Faces[0].Id, result.Faces[1].FaceId);
            Assert.Equal(right.PhysicalIdentity, result.Faces[1].PhysicalFileId);
            Assert.Equal(right.Path, result.Files[1].Path);
            Assert.Equal(FontDirectoryPolicy.Protected, result.Files[1].DirectoryPolicy);
            if (changeSecondCopy)
            {
                Assert.False(result.Faces[1].IsDeepEvidenceComplete);
                Assert.Contains("changed after inventory", result.Faces[1].ClassificationError, StringComparison.Ordinal);
            }
            else
            {
                Assert.True(result.Faces[1].IsDeepEvidenceComplete, result.Faces[1].ClassificationError);
                Assert.Same(result.Faces[0].CharacterFingerprints, result.Faces[1].CharacterFingerprints);
                Assert.Same(result.Faces[0].VariationFingerprints, result.Faces[1].VariationFingerprints);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LoadFiles_ShouldRejectIncompleteNativeVerificationFromTheRealVerifier()
    {
        var root = Path.Join(Path.GetTempPath(), "ass-strict-native-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = await WriteDataAsync(root, "left.ttf", GeneratedAnalysisFont.Create());
            var repository = new InMemoryFontRepository();
            var generation = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], TestContext.Current.CancellationToken);
            await repository.WriteInventoryAsync(generation, [file with { GenerationId = generation }], TestContext.Current.CancellationToken);

            var deep = await new PhysicalFontAnalysisEvidenceSource(repository).LoadFilesAsync(generation, [file.Id], TestContext.Current.CancellationToken);

            var face = Assert.Single(deep.Faces);
            Assert.NotEmpty(face.CharacterFingerprints);
            KeyValuePair<string, FontVerificationStatus>[] blocked =
            [
                .. deep.Files[0].Faces[0].Quality.Verification
                    .Where(pair => pair.Key is "skia" or "harfbuzz" or "freetype" or "libass" && pair.Value != FontVerificationStatus.Passed)
            ];
            Assert.NotEmpty(blocked); // The generated fixture has no renderable outlines for libass.
            Assert.True(face.IsClassifiable); // Re-hashed and parsed: enough to be the removed copy of exact content.
            Assert.False(face.IsFunctionallyVerified);
            Assert.False(face.IsDeepEvidenceComplete);
            Assert.True(deep.Files[0].Faces[0].IsClassifiable);
            foreach ((var check, var status) in blocked)
            {
                Assert.Contains(check, face.ClassificationError, StringComparison.Ordinal);
                Assert.Contains(status.ToString(), face.ClassificationError, StringComparison.Ordinal);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // The strict gate (non-identical relationships) needs every native verifier and capability check; the load gate
    // (the kept copy of exact content) needs Skia and HarfBuzz and no Failed check.
    [Theory]
    [InlineData("skia", FontVerificationStatus.Unknown, false, false)]
    [InlineData("harfbuzz", FontVerificationStatus.Failed, false, false)]
    [InlineData("harfbuzz", FontVerificationStatus.Unknown, false, false)]
    [InlineData("freetype", FontVerificationStatus.Unknown, false, true)]
    [InlineData("freetype", FontVerificationStatus.Failed, false, false)]
    [InlineData("libass", FontVerificationStatus.Failed, false, false)]
    [InlineData("libass", FontVerificationStatus.Unknown, false, true)]
    [InlineData("libass", FontVerificationStatus.NotApplicable, false, true)]
    [InlineData("layout", FontVerificationStatus.Unknown, false, true)]
    [InlineData("layout", FontVerificationStatus.Failed, false, false)]
    [InlineData("layout", FontVerificationStatus.NotApplicable, true, true)]
    [InlineData("vertical", FontVerificationStatus.Failed, false, false)]
    [InlineData("color", FontVerificationStatus.Unknown, false, true)]
    [InlineData("axes", FontVerificationStatus.Failed, false, false)]
    [InlineData("checksums", FontVerificationStatus.Failed, true, true)]
    [InlineData("embeddingRights", FontVerificationStatus.Unknown, true, true)]
    public async Task LoadFiles_ShouldEnforceFunctionalVerificationOnCachedEvidence(string check, FontVerificationStatus status, bool functional, bool loads)
    {
        var root = Path.Join(Path.GetTempPath(), "ass-strict-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = await WriteDataAsync(root, "left.ttf", GeneratedAnalysisFont.Create());
            var cached = await CompleteCacheFixtureAsync(file);
            var verification = new Dictionary<string, FontVerificationStatus>(cached.Files[0].Faces[0].Quality.Verification) { [check] = status };
            cached = cached with
            {
                Files = [cached.Files[0] with
                {
                    Faces = [cached.Files[0].Faces[0] with
                    {
                        Quality = cached.Files[0].Faces[0].Quality with { Verification = verification }
                    }]
                }]
            };
            var repository = CachedRepository(file, FontDeepEvidenceJson.Serialize(cached));
            var source = new PhysicalFontAnalysisEvidenceSource(repository.Object);

            var deep = await source.LoadFilesAsync(1, [file.Id], TestContext.Current.CancellationToken);

            var face = Assert.Single(deep.Faces);
            Assert.True(face.IsClassifiable);
            Assert.Equal(functional, face.IsFunctionallyVerified);
            Assert.Equal(loads, face.IsLoadVerified);
            Assert.Equal(functional, face.IsDeepEvidenceComplete);
            Assert.True(deep.Files[0].Faces[0].IsClassifiable);
            if (functional)
            {
                Assert.Null(face.ClassificationError);
            }
            else
            {
                Assert.Contains(check, face.ClassificationError, StringComparison.Ordinal);
                Assert.Contains(status.ToString(), face.ClassificationError, StringComparison.Ordinal);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LoadFiles_ShouldNotTrustCachedEvidenceThatLacksCurrentVerificationChecks()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Join(Path.GetTempPath(), "ass-legacy-deep-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = await WriteDataAsync(root, "left.ttf", GeneratedAnalysisFont.Create());
            var cached = await CompleteCacheFixtureAsync(file);
            // Evidence stored under the current key, but recorded without the FreeType and libass checks.
            var legacyVerification = cached.Files[0].Faces[0].Quality.Verification
                .Where(pair => pair.Key is not ("freetype" or "libass"))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            cached = cached with
            {
                Files = [cached.Files[0] with
                {
                    Faces = [cached.Files[0].Faces[0] with
                    {
                        Quality = cached.Files[0].Faces[0].Quality with { Verification = legacyVerification }
                    }]
                }]
            };
            var repository = CachedRepository(file, FontDeepEvidenceJson.Serialize(cached));
            // Every native check passes, so a fresh inspection of this file would be classifiable.
            var source = SourceWithPassingExternalNativeChecks(repository.Object);

            var deep = await source.LoadFilesAsync(1, [file.Id], token);

            var face = Assert.Single(deep.Faces);
            Assert.False(face.IsFunctionallyVerified);
            Assert.False(face.IsDeepEvidenceComplete);
            Assert.True(face.IsLoadVerified); // Skia and HarfBuzz passed and nothing failed.
            Assert.Contains("freetype", face.ClassificationError, StringComparison.Ordinal);
            Assert.Contains("libass", face.ClassificationError, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LoadFiles_ShouldReuseInventorySnapshotAcrossCandidateBatches()
    {
        var root = Path.Join(Path.GetTempPath(), "ass-inventory-reuse-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var left = await WriteDataAsync(root, "left.ttf", GeneratedAnalysisFont.Create());
            var right = await WriteDataAsync(root, "right.ttf", GeneratedAnalysisFont.Create());
            var repository = new InMemoryFontRepository();
            var generation = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], TestContext.Current.CancellationToken);
            await repository.WriteInventoryAsync(generation,
                [left with { GenerationId = generation }, right with { GenerationId = generation }],
                TestContext.Current.CancellationToken);
            var source = new PhysicalFontAnalysisEvidenceSource(repository);

            await source.LoadAsync(generation, TestContext.Current.CancellationToken);
            await source.LoadFilesAsync(generation, [left.Id], TestContext.Current.CancellationToken);
            await source.LoadFilesAsync(generation, [right.Id], TestContext.Current.CancellationToken);

            Assert.Equal(1, repository.InventoryLoadCallCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
    [Fact]
    public async Task Release_ShouldDropTheInventorySnapshotOfThatGenerationOnly()
    {
        var root = Path.Join(Path.GetTempPath(), "ass-inventory-release-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = await WriteDataAsync(root, "font.ttf", GeneratedAnalysisFont.Create());
            var repository = new InMemoryFontRepository();
            var generation = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], TestContext.Current.CancellationToken);
            await repository.WriteInventoryAsync(generation, [file with { GenerationId = generation }], TestContext.Current.CancellationToken);
            var source = new PhysicalFontAnalysisEvidenceSource(repository);
            IFontAnalysisEvidenceSource analysisSource = source;

            await source.LoadAsync(generation, TestContext.Current.CancellationToken);
            analysisSource.Release(generation + 1);
            await source.LoadFilesAsync(generation, [file.Id], TestContext.Current.CancellationToken);
            Assert.Equal(1, repository.InventoryLoadCallCount);

            analysisSource.Release(generation);
            await source.LoadFilesAsync(generation, [file.Id], TestContext.Current.CancellationToken);
            Assert.Equal(2, repository.InventoryLoadCallCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LoadFiles_ShouldReadCachedEvidenceForEveryFileInOneBatchQuery()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Join(Path.GetTempPath(), "ass-deep-batch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var left = await WriteDataAsync(root, "left.ttf", GeneratedAnalysisFont.Create());
            var right = await WriteFileAsync(root, "right.ttf", extraAlias: true, variationGlyph: 3);
            var cached = FontDeepEvidenceJson.Serialize(await CompleteCacheFixtureAsync(left));
            var repository = new Mock<IFontRepository>();
            repository.Setup(value => value.LoadInventoryAsync(1, It.IsAny<CancellationToken>()))
                .ReturnsAsync([left with { GenerationId = 1 }, right with { GenerationId = 1 }]);
            var batches = new List<long[]>();
            repository.Setup(value => value.LoadReusableDeepEvidenceAsync(It.IsAny<IReadOnlyList<FontFileRecord>>(), PhysicalFontAnalysisEvidenceSource.DeepEvidenceKey, It.IsAny<CancellationToken>()))
                .Callback<IReadOnlyList<FontFileRecord>, string, CancellationToken>((files, _, _) => batches.Add([.. files.Select(file => file.Id).Order()]))
                .ReturnsAsync(new Dictionary<long, string> { [left.Id] = cached });
            var reads = new List<string>();
            var source = SourceWithPassingExternalNativeChecks(repository.Object, async (path, cancellation) =>
            {
                reads.Add(Path.GetFileName(path));
                return await File.ReadAllBytesAsync(path, cancellation);
            });

            var deep = await source.LoadFilesAsync(1, [left.Id, right.Id], token);

            Assert.Equal([1L, 2L], Assert.Single(batches));
            Assert.Equal(["right.ttf"], reads); // The left file's evidence came from the cache.
            Assert.Equal([1L, 2L], deep.Faces.Select(face => face.FileId).Order());
            Assert.All(deep.Faces, face => Assert.True(face.IsClassifiable, face.ClassificationError));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LoadFiles_ShouldReuseCompleteEvidenceAcrossUnchangedStagedGenerations()
    {
        var root = Path.Join(Path.GetTempPath(), "ass-deep-reuse-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = await WriteDataAsync(root, "left.ttf", GeneratedAnalysisFont.Create());
            var repository = new InMemoryFontRepository();
            var reads = 0;
            var source = SourceWithPassingExternalNativeChecks(repository, async (path, token) =>
            {
                reads++;
                return await File.ReadAllBytesAsync(path, token);
            });
            var firstGeneration = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], TestContext.Current.CancellationToken);
            await repository.WriteInventoryAsync(firstGeneration, [file with { GenerationId = firstGeneration }], TestContext.Current.CancellationToken);
            var first = await source.LoadFilesAsync(firstGeneration, [file.Id], TestContext.Current.CancellationToken);
            Assert.True(first.Faces[0].IsDeepEvidenceComplete);

            var secondGeneration = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], TestContext.Current.CancellationToken);
            var reboundFace = file.Faces[0] with
            {
                Id = 3,
                NameRecords = [.. file.Faces[0].NameRecords, new OpenTypeNameRecord(3, 1, 0x0411, 1, "Cached Family Alias")]
            };
            var rebound = file with { Id = 3, GenerationId = secondGeneration, Faces = [reboundFace] };
            await repository.WriteInventoryAsync(secondGeneration, [rebound], TestContext.Current.CancellationToken);
            var second = await source.LoadFilesAsync(secondGeneration, [rebound.Id], TestContext.Current.CancellationToken);

            Assert.Equal(1, reads);
            Assert.Equal(3, Assert.Single(second.Faces).FaceId);
            Assert.Equal(3, Assert.Single(second.Files[0].Faces).FaceId);
            Assert.Equal(first.Faces[0].CharacterFingerprints.Count, second.Faces[0].CharacterFingerprints.Count);
            Assert.Contains("CACHED FAMILY ALIAS", second.Faces[0].Identity.FamilyNames);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadFiles_ShouldReuseDurableSqliteEvidenceAfterSourceRecreation(bool mappingsOnly)
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Join(Path.GetTempPath(), "ass-deep-sqlite-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new FontStoragePaths(root, Path.Join(root, "catalog.db"), Path.Join(root, "quarantine"), Path.Join(root, "manifests"));
            IReadOnlySet<long>? requiredGlyphFaces = mappingsOnly ? new HashSet<long>() : null;
            FontFileRecord firstRecord;
            await using (var database = new FontDatabase(paths))
            {
                var repository = new SqliteFontRepository(database);
                await repository.InitializeAsync(token);
                var file = await WriteDataAsync(root, "left.ttf", GeneratedAnalysisFont.Create());
                var firstGeneration = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
                await repository.WriteInventoryAsync(firstGeneration, [file with { Id = 0, GenerationId = firstGeneration, Faces = [file.Faces[0] with { Id = 0 }] }], token);
                firstRecord = Assert.Single(await repository.LoadInventoryAsync(firstGeneration, token));
                var first = await SourceWithPassingExternalNativeChecks(repository)
                    .LoadFilesAsync(firstGeneration, [firstRecord.Id], requiredGlyphFaces, token);
                Assert.True(Assert.Single(first.Faces).IsClassifiable);
                Assert.Equal(!mappingsOnly, first.Faces[0].IsDeepEvidenceComplete);
            }

            await using var reopenedDatabase = new FontDatabase(paths);
            var reopenedRepository = new SqliteFontRepository(reopenedDatabase);
            await reopenedRepository.InitializeAsync(token);
            var secondGeneration = await reopenedRepository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
            await reopenedRepository.WriteInventoryAsync(secondGeneration, [firstRecord with { Id = 0, GenerationId = secondGeneration, Faces = [firstRecord.Faces[0] with { Id = 0 }] }], token);
            var secondRecord = Assert.Single(await reopenedRepository.LoadInventoryAsync(secondGeneration, token));
            var reads = 0;
            var recreated = SourceWithPassingExternalNativeChecks(reopenedRepository, async (path, cancellation) =>
            {
                reads++;
                return await File.ReadAllBytesAsync(path, cancellation);
            });

            var second = await recreated
                .LoadFilesAsync(secondGeneration, [secondRecord.Id], requiredGlyphFaces, token);

            Assert.Equal(0, reads);
            Assert.Equal(secondRecord.Faces[0].Id, Assert.Single(second.Faces).FaceId);
            Assert.True(second.Faces[0].IsClassifiable);
            Assert.Equal(!mappingsOnly, second.Faces[0].IsDeepEvidenceComplete);

            if (mappingsOnly)
            {
                Assert.Empty(second.Faces[0].CharacterFingerprints);
                var upgraded = await recreated
                    .LoadFilesAsync(secondGeneration, [secondRecord.Id], token);
                Assert.Equal(1, reads);
                Assert.True(Assert.Single(upgraded.Faces).IsDeepEvidenceComplete);
                Assert.NotEmpty(upgraded.Faces[0].CharacterFingerprints);
                var reused = await recreated
                    .LoadFilesAsync(secondGeneration, [secondRecord.Id], token);
                Assert.Equal(1, reads);
                Assert.True(Assert.Single(reused.Faces).IsDeepEvidenceComplete);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LoadFiles_ShouldReadAFileThatCannotBeClassifiedOncePerAnalysisRun()
    {
        // Unclassifiable evidence is never cached durably, so each block-pair load of a large component read it again.
        var token = TestContext.Current.CancellationToken;
        var root = Path.Join(Path.GetTempPath(), "ass-unclassifiable-once-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var data = GeneratedAnalysisFont.Create();
            var file = await WriteDataAsync(root, "left.ttf", data);
            data[^1] ^= 1;
            await File.WriteAllBytesAsync(file.Path, data, token);
            File.SetLastWriteTimeUtc(file.Path, file.ModifiedUtc.UtcDateTime);
            var repository = new InMemoryFontRepository();
            var generation = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
            await repository.WriteInventoryAsync(generation, [file with { GenerationId = generation }], token);
            var reads = 0;
            var source = SourceWithPassingExternalNativeChecks(repository, (path, cancellation) =>
            {
                reads++;
                return File.ReadAllBytesAsync(path, cancellation);
            });

            await source.LoadAsync(generation, token);
            var first = await source.LoadFilesAsync(generation, [file.Id], token);
            var second = await source.LoadFilesAsync(generation, [file.Id], token);
            var readsInFirstRun = reads;
            await source.LoadAsync(generation, token);
            await source.LoadFilesAsync(generation, [file.Id], token);

            Assert.Equal(1, readsInFirstRun);
            Assert.Equal(2, reads);
            Assert.Contains("changed after inventory", Assert.Single(first.Faces).ClassificationError, StringComparison.Ordinal);
            Assert.False(Assert.Single(second.Faces).IsClassifiable);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LoadFiles_ShouldNotVerifyAFaceAgainWhenTheNextLoadAsksForItsRenderedGlyphs()
    {
        // The analyzer loads a batch for glyph IDs first and then again for rendered fingerprints of some pairs.
        var token = TestContext.Current.CancellationToken;
        var root = Path.Join(Path.GetTempPath(), "ass-verify-once-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = await WriteDataAsync(root, "left.ttf", GeneratedAnalysisFont.Create());
            var repository = new InMemoryFontRepository();
            var generation = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
            await repository.WriteInventoryAsync(generation, [file with { GenerationId = generation }], token);
            var reads = 0;
            var nativeChecks = 0;
            var source = new PhysicalFontAnalysisEvidenceSource(
                repository,
                (path, cancellation) =>
                {
                    reads++;
                    return File.ReadAllBytesAsync(path, cancellation);
                },
                (_, _, _) =>
                {
                    nativeChecks++;
                    return FontVerificationStatus.Passed;
                },
                (_, _) => FontVerificationStatus.Passed);

            await source.LoadAsync(generation, token);
            var mappings = await source.LoadFilesAsync(generation, [file.Id], new HashSet<long>(), token);
            var glyphs = await source.LoadFilesAsync(generation, [file.Id], new HashSet<long> { file.Faces[0].Id }, token);

            Assert.True(Assert.Single(mappings.Faces).IsMappingOnlyEvidence, mappings.Faces[0].ClassificationError);
            Assert.True(Assert.Single(glyphs.Faces).IsDeepEvidenceComplete, glyphs.Faces[0].ClassificationError);
            Assert.Equal(2, reads);
            Assert.Equal(1, nativeChecks);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LoadFiles_ShouldAddTheRenderedGlyphsOfEachFaceToWhatIsCachedForItsCollection()
    {
        // A component of more than 64 files is loaded in blocks, which can ask for different Faces of one collection.
        var token = TestContext.Current.CancellationToken;
        var root = Path.Join(Path.GetTempPath(), "ass-collection-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = await WriteDataAsync(root, "left.ttc", TestFontBuilder.Collection(GeneratedAnalysisFont.Create(), GeneratedAnalysisFont.Create()));
            var repository = new InMemoryFontRepository();
            var generation = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
            await repository.WriteInventoryAsync(generation, [file with { GenerationId = generation }], token);
            var reads = 0;
            PhysicalFontAnalysisEvidenceSource Source() => SourceWithPassingExternalNativeChecks(repository, (path, cancellation) =>
            {
                reads++;
                return File.ReadAllBytesAsync(path, cancellation);
            });
            var first = new HashSet<long> { file.Faces[0].Id };
            var second = new HashSet<long> { file.Faces[1].Id };
            await Source().LoadFilesAsync(generation, [file.Id], first, token);

            var both = await Source().LoadFilesAsync(generation, [file.Id], second, token);

            Assert.All(both.Faces, face => Assert.True(face.IsDeepEvidenceComplete, face.ClassificationError));
            reads = 0;
            await Source().LoadFilesAsync(generation, [file.Id], first, token);
            await Source().LoadFilesAsync(generation, [file.Id], second, token);
            Assert.Equal(0, reads);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LoadFiles_ShouldTellWhichCharactersDrawNothingAlsoFromTheCache()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Join(Path.GetTempPath(), "ass-blank-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // Glyph 2 is a triangle; the fixture's other glyphs have no outline. The points run clockwise, as TrueType
            // fills them: (0, 0), (256, 256), (256, 0).
            byte[] triangle = [0, 1, 0, 0, 0, 0, 1, 0, 1, 0, 0, 2, 0, 0, 1, 1, 1, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0xFF, 0, 0, 0, 0];
            var data = GeneratedAnalysisFont.Create(CmapTables.Format4(((3, 1), [(0x20, 0x22, 1)])), tables =>
            {
                tables["glyf"] = triangle;
                for (var glyph = 0; glyph <= GeneratedAnalysisFont.GlyphCount; glyph++)
                {
                    BinaryPrimitives.WriteInt32BigEndian(tables["loca"].AsSpan(glyph * 4), glyph > 2 ? triangle.Length : 0);
                }

                // The fixture declares limits for glyphs without outlines. DirectWrite, which Skia draws with on Windows,
                // does not have to draw a glyph beyond them, while FreeType and CoreText ignore them.
                BinaryPrimitives.WriteUInt16BigEndian(tables["maxp"].AsSpan(6), 3); // maxPoints
                BinaryPrimitives.WriteUInt16BigEndian(tables["maxp"].AsSpan(8), 1); // maxContours
                BinaryPrimitives.WriteUInt16BigEndian(tables["maxp"].AsSpan(14), 2); // maxZones
                BinaryPrimitives.WriteInt16BigEndian(tables["head"].AsSpan(40), 256); // xMax
                BinaryPrimitives.WriteInt16BigEndian(tables["head"].AsSpan(42), 256); // yMax
                BinaryPrimitives.WriteInt16BigEndian(tables["hhea"].AsSpan(4), 256); // ascender
            });
            var file = await WriteDataAsync(root, "left.ttf", data);
            var repository = new InMemoryFontRepository();
            var generation = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
            await repository.WriteInventoryAsync(generation, [file with { GenerationId = generation }], token);

            var inspected = Assert.Single((await SourceWithPassingExternalNativeChecks(repository).LoadFilesAsync(generation, [file.Id], token)).Faces);
            Assert.True(inspected.IsDeepEvidenceComplete, inspected.ClassificationError);
            Assert.Equal([0x20U, 0x22U], inspected.BlankCharacters.Order());

            var cached = Assert.Single((await SourceWithPassingExternalNativeChecks(repository, (_, _) => throw new InvalidOperationException("Read again."))
                .LoadFilesAsync(generation, [file.Id], token)).Faces);
            Assert.Equal([0x20U, 0x22U], cached.BlankCharacters.Order());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LoadFiles_ShouldReparseWhenContentHashChangesEvenIfSizeAndTimestampMatch()
    {
        var root = Path.Join(Path.GetTempPath(), "ass-deep-invalidate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var original = GeneratedAnalysisFont.Create();
            var file = await WriteDataAsync(root, "left.ttf", original);
            var repository = new InMemoryFontRepository();
            var reads = 0;
            var source = SourceWithPassingExternalNativeChecks(repository, async (path, token) =>
            {
                reads++;
                return await File.ReadAllBytesAsync(path, token);
            });
            var firstGeneration = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], TestContext.Current.CancellationToken);
            await repository.WriteInventoryAsync(firstGeneration, [file with { GenerationId = firstGeneration }], TestContext.Current.CancellationToken);
            await source.LoadFilesAsync(firstGeneration, [file.Id], TestContext.Current.CancellationToken);

            var changed = (byte[])original.Clone();
            changed[16] ^= 1;
            await File.WriteAllBytesAsync(file.Path, changed, TestContext.Current.CancellationToken);
            File.SetLastWriteTimeUtc(file.Path, file.ModifiedUtc.UtcDateTime);
            var secondGeneration = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], TestContext.Current.CancellationToken);
            var changedRecord = file with
            {
                Id = 3,
                GenerationId = secondGeneration,
                Sha256 = SHA256.HashData(changed),
                Faces = [file.Faces[0] with { Id = 3 }]
            };
            await repository.WriteInventoryAsync(secondGeneration, [changedRecord], TestContext.Current.CancellationToken);

            var second = await source.LoadFilesAsync(secondGeneration, [changedRecord.Id], TestContext.Current.CancellationToken);

            Assert.Equal(2, reads);
            Assert.Equal(changedRecord.Id, Assert.Single(second.Faces).FileId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Analyze_ShouldPersistRealFaceQualityForRuntimeWithoutPreferringProtectedLowerQuality()
    {
        var root = Path.Join(Path.GetTempPath(), "ass-runtime-quality-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new FontStoragePaths(root, Path.Join(root, "catalog.db"), Path.Join(root, "quarantine"), Path.Join(root, "manifests"));
            await using var database = new FontDatabase(paths);
            var repository = new SqliteFontRepository(database);
            await repository.InitializeAsync(TestContext.Current.CancellationToken);
            var corrupted = GeneratedAnalysisFont.Create();
            corrupted[16] ^= 1;
            var left = await WriteDataAsync(root, "left.ttf", corrupted);
            var right = await WriteDataAsync(root, "right.ttf", GeneratedAnalysisFont.Create());
            var generation = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], TestContext.Current.CancellationToken);
            var modified = left.ModifiedUtc;
            await repository.WriteInventoryAsync(generation,
                [left with { GenerationId = generation, DirectoryPolicy = FontDirectoryPolicy.Custom | FontDirectoryPolicy.Protected }, right with { GenerationId = generation, DirectoryPolicy = FontDirectoryPolicy.Custom, ModifiedUtc = modified }], TestContext.Current.CancellationToken);
            var analyzer = new FontDuplicateAnalyzer(new PhysicalFontAnalysisEvidenceSource(repository), new FontRelationshipClassifier(), new FontRetentionSelector(), TimeProvider.System);

            var analysis = await analyzer.AnalyzeAsync(generation, null, TestContext.Current.CancellationToken);
            analysis = await repository.PublishAnalysisAsync(analysis, TestContext.Current.CancellationToken);
            var faces = await repository.LoadPublishedRuntimeFacesAsync(TestContext.Current.CancellationToken);
            var lower = faces.Single(face => face.Path == left.Path);
            var higher = faces.Single(face => face.Path == right.Path);
            var loaded = (await repository.GetAnalysisBatchAsync(analysis.Id, TestContext.Current.CancellationToken))!;

            Assert.Equal(2, loaded.FaceScores.Count);
            Assert.Contains("\"freetype\":", loaded.FaceScores[0].VerificationJson, StringComparison.Ordinal);
            Assert.True(higher.RetentionScore > lower.RetentionScore); // Only the right copy has verified checksums.
            Assert.False(lower.IsRuntimePreferred);
            Assert.Equal(0, analysis.ReclaimableBytes); // Protected source remains even though quality is lower.
            var request = new FontDescriptor(lower.FamilyName, null, false, false);
            Assert.Equal(right.Path, new RuntimeFontIndex(faces).Find(request)!.Path);
            Assert.Equal(left.Path, new RuntimeFontIndex([lower, higher with { Weight = 700 }]).Find(request)!.Path);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Analyze_ShouldQuarantineAnIdenticalCopyWhenOnlySkiaAndHarfBuzzCanVerifyIt()
    {
        // FreeType and libass are not installed: they report Unknown, which blocks every non-identical relationship.
        var token = TestContext.Current.CancellationToken;
        var root = Path.Join(Path.GetTempPath(), "ass-exact-load-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var repository = new InMemoryFontRepository();
            var left = await WriteDataAsync(root, "left.ttf", GeneratedAnalysisFont.Create());
            var right = await WriteDataAsync(root, "right.ttf", GeneratedAnalysisFont.Create());
            var generation = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
            await repository.WriteInventoryAsync(generation, [left with { GenerationId = generation }, right with { GenerationId = generation }], token);
            var source = new PhysicalFontAnalysisEvidenceSource(
                repository,
                File.ReadAllBytesAsync,
                (_, _, _) => FontVerificationStatus.Unknown,
                (_, _) => FontVerificationStatus.Unknown);
            var analyzer = new FontDuplicateAnalyzer(source, new FontRelationshipClassifier(), new FontRetentionSelector(), TimeProvider.System);

            var analysis = await analyzer.AnalyzeAsync(generation, null, token);

            var relation = Assert.Single(analysis.Relations);
            Assert.Equal(FontRelationshipKind.IdenticalFileHash, relation.RelationshipKind);
            Assert.Equal(FontReplacementDirection.Both, relation.ReplacementDirection);
            Assert.Single(Assert.Single(analysis.Groups).Members, member => member.Decision == DuplicateGroupMemberDecision.QuarantineCandidate);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Analyze_ShouldPreferPreferredDirectoryOverNewerIdenticalCopy()
    {
        var root = Path.Join(Path.GetTempPath(), "ass-runtime-preferred-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var token = TestContext.Current.CancellationToken;
            var paths = new FontStoragePaths(root, Path.Join(root, "catalog.db"), Path.Join(root, "quarantine"), Path.Join(root, "manifests"));
            await using var database = new FontDatabase(paths);
            var repository = new SqliteFontRepository(database);
            await repository.InitializeAsync(token);
            var preferred = await WriteDataAsync(root, "left.ttf", GeneratedAnalysisFont.Create());
            var newer = await WriteDataAsync(root, "right.ttf", GeneratedAnalysisFont.Create());
            var generation = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
            await repository.WriteInventoryAsync(generation,
            [
                preferred with { GenerationId = generation, DirectoryPolicy = FontDirectoryPolicy.Custom | FontDirectoryPolicy.Preferred },
                newer with { GenerationId = generation, DirectoryPolicy = FontDirectoryPolicy.Custom, ModifiedUtc = preferred.ModifiedUtc.AddMinutes(1) }
            ], token);
            var analyzer = new FontDuplicateAnalyzer(SourceWithPassingExternalNativeChecks(repository), new FontRelationshipClassifier(), new FontRetentionSelector(), TimeProvider.System);

            var analysis = await analyzer.AnalyzeAsync(generation, null, token);
            analysis = await repository.PublishAnalysisAsync(analysis, token);
            var faces = await repository.LoadPublishedRuntimeFacesAsync(token);
            var preferredFace = faces.Single(face => face.Path == preferred.Path);
            var newerFace = faces.Single(face => face.Path == newer.Path);

            Assert.True(newerFace.RetentionScore > preferredFace.RetentionScore); // Only the modification-time bonus differs.
            Assert.True(preferredFace.IsRuntimePreferred);
            Assert.False(newerFace.IsRuntimePreferred);
            var candidate = Assert.Single(Assert.Single(analysis.Groups).Members, member => member.Decision == DuplicateGroupMemberDecision.QuarantineCandidate);
            Assert.Equal(newerFace.FaceId, candidate.FaceId);
            Assert.Equal(preferred.Path, new RuntimeFontIndex(faces).Find(new FontDescriptor(preferredFace.FamilyName, null, false, false))!.Path);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("valid", true, true)]
    [InlineData("checksum", false, true)]
    [InlineData("embedding", true, false)]
    [InlineData("capability", true, true)]
    public async Task LoadFiles_ShouldCreditOnlyVerifiedQuality(string mutation, bool checksumCredit, bool embeddingCredit)
    {
        var root = Path.Join(Path.GetTempPath(), "ass-quality-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var data = GeneratedAnalysisFont.Create(modify: tables =>
            {
                if (mutation == "embedding")
                {
                    BinaryPrimitives.WriteUInt16BigEndian(tables["OS/2"].AsSpan(8), 2);
                }
                else if (mutation == "capability")
                {
                    tables["GSUB"] = new byte[10];
                    tables["COLR"] = new byte[14];
                    tables["CPAL"] = new byte[12];
                    tables["vhea"] = new byte[36];
                    tables["vmtx"] = new byte[20];
                }
            });
            if (mutation == "checksum")
            {
                data[16] ^= 1; // First directory checksum only; source table bytes remain valid.
            }

            var file = await WriteDataAsync(root, "left.ttf", data);
            var repository = new InMemoryFontRepository();
            var generation = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], TestContext.Current.CancellationToken);
            await repository.WriteInventoryAsync(generation, [file with { GenerationId = generation }], TestContext.Current.CancellationToken);
            await repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = generation, Status = AnalysisBatchStatus.Complete, SummaryJson = "{\"faceScores\":[]}" }, TestContext.Current.CancellationToken);

            var deep = await new PhysicalFontAnalysisEvidenceSource(repository).LoadFilesAsync(generation, [1], TestContext.Current.CancellationToken);
            var restored = FontDeepEvidenceJson.Deserialize(FontDeepEvidenceJson.Serialize(deep));
            Assert.Equal(deep.Faces[0].CharacterFingerprints.Count, restored.Faces[0].CharacterFingerprints.Count);
            Assert.Equal(deep.Files[0].Faces[0].Quality.Verification.Count, restored.Files[0].Faces[0].Quality.Verification.Count);
            var signals = deep.Files[0].Faces[0].Quality.Signals;

            // Skia's platform backends differ in whether they reject malformed optional
            // tables. Verify the observed loader result, not Windows-specific rejection;
            // the independent capability assertions below must still deny quality credit.
            using var nativeData = SKData.CreateCopy(data);
            using var nativeFace = SKTypeface.FromData(nativeData);
            Assert.Equal(nativeFace is null ? FontVerificationStatus.Failed : FontVerificationStatus.Passed, deep.Files[0].Faces[0].Quality.Verification["skia"]);
            if (mutation == "valid")
            {
                Assert.Equal(FontVerificationStatus.Passed, deep.Files[0].Faces[0].Quality.Verification["harfbuzz"]);
            }

            Assert.Equal(checksumCredit, signals.Contains(FontQualitySignal.ValidChecksums));
            Assert.Equal(embeddingCredit, signals.Contains(FontQualitySignal.EmbeddingRights));
            var allNativeLoadersPassed = _nativeLoaderNames.All(name => deep.Files[0].Faces[0].Quality.Verification[name] == FontVerificationStatus.Passed);
            Assert.Equal(allNativeLoadersPassed, signals.Contains(FontQualitySignal.StableNativeLoaders));
            Assert.DoesNotContain(FontQualitySignal.LayoutComplete, signals);
            Assert.DoesNotContain(FontQualitySignal.ColorGlyphsComplete, signals);
            Assert.DoesNotContain(FontQualitySignal.VerticalMetricsComplete, signals);
            Assert.DoesNotContain(FontQualitySignal.VariationAxesComplete, signals);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("head", 18, 1024)]
    [InlineData("head", 36, 1)]
    [InlineData("OS/2", 62, 1)]
    [InlineData("OS/2", 8, 2)]
    [InlineData("OS/2", 4, 500)]
    [InlineData("OS/2", 6, 6)]
    public async Task Classify_ShouldNotTreatFunctionalFieldsAsMetadata(string table, int offset, ushort value)
    {
        var root = Path.Join(Path.GetTempPath(), "ass-functional-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var left = await WriteDataAsync(root, "left.ttf", GeneratedAnalysisFont.Create());
            var right = await WriteDataAsync(root, "right.ttf", GeneratedAnalysisFont.Create(modify: tables => BinaryPrimitives.WriteUInt16BigEndian(tables[table].AsSpan(offset), value)));
            var repository = new InMemoryFontRepository();
            var generation = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], TestContext.Current.CancellationToken);
            await repository.WriteInventoryAsync(generation, [left with { GenerationId = generation }, right with { GenerationId = generation }], TestContext.Current.CancellationToken);
            await repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = generation, Status = AnalysisBatchStatus.Complete, SummaryJson = "{\"faceScores\":[]}" }, TestContext.Current.CancellationToken);
            var deep = await SourceWithPassingExternalNativeChecks(repository).LoadFilesAsync(generation, [1, 2], TestContext.Current.CancellationToken);

            var result = new FontRelationshipClassifier().Classify(deep.Faces[0], deep.Faces[1]);

            Assert.NotEqual(FontRelationshipKind.MetadataOnlyDifference, result.Kind);
            Assert.False(result.LeftCanReplaceRight);
            Assert.False(result.RightCanReplaceLeft);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(2, false)] // U+0021 maps to glyph 2, and is reported by it.
    [InlineData(4, true)] // No character maps to glyph 4.
    public async Task LoadFiles_ShouldTellApartTheGlyphsNoCharacterMapsTo(int changedGlyph, bool unencoded)
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Join(Path.GetTempPath(), "ass-unencoded-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var cmap = CmapTables.Format4(((3, 1), [(0x20, 0x22, 1)]));
            var left = await WriteDataAsync(root, "left.ttf", GeneratedAnalysisFont.Create(cmap));
            var right = await WriteDataAsync(root, "right.ttf", GeneratedAnalysisFont.Create(cmap, tables => BinaryPrimitives.WriteUInt16BigEndian(tables["hmtx"].AsSpan(changedGlyph * 4), 900)));
            var repository = new InMemoryFontRepository();
            var generation = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
            await repository.WriteInventoryAsync(generation, [left with { GenerationId = generation }, right with { GenerationId = generation }], token);

            var faces = (await SourceWithPassingExternalNativeChecks(repository).LoadFilesAsync(generation, [left.Id, right.Id], token)).Faces;

            Assert.All(faces, face => Assert.True(face.IsDeepEvidenceComplete, face.ClassificationError));
            Assert.Equal(unencoded, !faces[0].UnencodedGlyphsFingerprint.Span.SequenceEqual(faces[1].UnencodedGlyphsFingerprint.Span));
            Assert.Equal(unencoded, faces[0].CharacterFingerprints.All(pair => pair.Value.Span.SequenceEqual(faces[1].CharacterFingerprints[pair.Key].Span)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("metadata", FontRelationshipKind.MetadataOnlyDifference)]
    [InlineData("hinting", FontRelationshipKind.HintingOnlyDifference)]
    [InlineData("mapping", FontRelationshipKind.RenderingAndLayoutEquivalent)]
    public async Task Classify_ShouldCanonicalizeRealFieldLevelSemantics(string difference, FontRelationshipKind expected)
    {
        var root = Path.Join(Path.GetTempPath(), "ass-semantic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var original = GeneratedAnalysisFont.Create();
            var changed = GeneratedAnalysisFont.Create(modify: tables =>
            {
                if (difference == "metadata")
                {
                    tables["head"][20] = 1;
                    "TEST"u8.CopyTo(tables["OS/2"].AsSpan(58, 4));
                }
                else if (difference == "hinting")
                {
                    var glyphs = new byte[70];
                    var offsets = new byte[24];
                    for (var glyph = 0; glyph < 5; glyph++)
                    {
                        BinaryPrimitives.WriteUInt32BigEndian(offsets.AsSpan(glyph * 4), (uint)(glyph * 14));
                        BinaryPrimitives.WriteUInt16BigEndian(glyphs.AsSpan((glyph * 14) + 10), glyph == 2 ? (ushort)1 : (ushort)0);
                    }

                    BinaryPrimitives.WriteUInt32BigEndian(offsets.AsSpan(20), 70);
                    tables["glyf"] = glyphs;
                    tables["loca"] = offsets;
                    BinaryPrimitives.WriteUInt16BigEndian(tables["maxp"].AsSpan(26), 1);
                }
                else
                {
                    var cmap = OpenTypeFontReader.Read(TestFontBuilder.Sfnt().WithCmapFormat4(32, 35).Build()).Faces[0].Tables[OpenTypeTag.FromString("cmap")].Data.ToArray();
                    BinaryPrimitives.WriteInt16BigEndian(cmap.AsSpan(36), -31); // 32=>1 ... 35=>4.
                    tables["cmap"] = cmap;
                }
            });
            var left = await WriteDataAsync(root, "left.ttf", original);
            var right = await WriteDataAsync(root, "right.ttf", changed);
            var repository = new InMemoryFontRepository();
            var generation = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], TestContext.Current.CancellationToken);
            await repository.WriteInventoryAsync(generation, [left with { GenerationId = generation }, right with { GenerationId = generation }], TestContext.Current.CancellationToken);
            await repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = generation, Status = AnalysisBatchStatus.Complete, SummaryJson = "{\"faceScores\":[]}" }, TestContext.Current.CancellationToken);
            var deep = await SourceWithPassingExternalNativeChecks(repository).LoadFilesAsync(generation, [1, 2], TestContext.Current.CancellationToken);
            Assert.All(deep.Faces, face => Assert.True(face.IsDeepEvidenceComplete, face.ClassificationError));

            var result = new FontRelationshipClassifier().Classify(deep.Faces[0], deep.Faces[1]);

            Assert.Equal(expected, result.Kind);
            if (difference != "hinting")
            {
                Assert.True(result.LeftCanReplaceRight);
                Assert.True(result.RightCanReplaceLeft);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(3, false)]
    [InlineData(2, true)]
    public async Task CoverageSuperset_ShouldPreserveActualVariationGlyphBehavior(ushort replacementGlyph, bool mayReplace)
    {
        var root = Path.Join(Path.GetTempPath(), "ass-uvs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var repository = new InMemoryFontRepository();
            var generation = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], TestContext.Current.CancellationToken);
            var left = await WriteFileAsync(root, "left.ttf", true, replacementGlyph);
            var right = await WriteFileAsync(root, "right.ttf", false, 2);
            await repository.WriteInventoryAsync(generation, [left with { GenerationId = generation }, right with { GenerationId = generation }], TestContext.Current.CancellationToken);
            await repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = generation, Status = AnalysisBatchStatus.Complete, SummaryJson = "{\"faceScores\":[]}" }, TestContext.Current.CancellationToken);
            var source = SourceWithPassingExternalNativeChecks(repository);
            var deep = await source.LoadFilesAsync(generation, [.. repository.PublishedFiles.Select(file => file.Id)], TestContext.Current.CancellationToken);
            var replacement = deep.Faces.Single(face => face.FileId == repository.PublishedFiles.Single(file => file.Path == left.Path).Id);
            var removed = deep.Faces.Single(face => face.FileId == repository.PublishedFiles.Single(file => file.Path == right.Path).Id);

            Assert.True(replacement.IsDeepEvidenceComplete, replacement.ClassificationError);
            Assert.True(removed.IsDeepEvidenceComplete, removed.ClassificationError);
            var result = new FontRelationshipClassifier().Classify(replacement, removed);

            if (mayReplace)
            {
                Assert.Equal(FontRelationshipKind.CoverageSuperset, result.Kind);
            }

            Assert.Equal(mayReplace, result.LeftCanReplaceRight);
            Assert.False(result.RightCanReplaceLeft);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CollectionFacePastTheFirst_ShouldYieldTheEvidenceOfTheSameFaceOnItsOwn()
    {
        // Skia's macOS backend opens no collection index above 0 by itself, yet the glyph fingerprints come from Skia.
        var token = TestContext.Current.CancellationToken;
        var root = Path.Join(Path.GetTempPath(), "ass-collection-evidence-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            byte[] alone;
            using (var stream = SKTypeface.Default.OpenStream())
            using (var native = SKData.Create(stream))
            {
                alone = native.ToArray();
            }

            var collection = TestFontBuilder.Collection(GeneratedAnalysisFont.Create(), alone);
            var pair = await WriteDataAsync(root, "left.ttc", collection);
            var single = await WriteDataAsync(root, "right.ttf", alone);
            var repository = new InMemoryFontRepository();
            var generation = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
            await repository.WriteInventoryAsync(generation, [pair with { GenerationId = generation }, single with { GenerationId = generation }], token);

            var deep = await SourceWithPassingExternalNativeChecks(repository).LoadFilesAsync(generation, [pair.Id, single.Id], token);

            var fromCollection = Assert.Single(deep.Faces, face => face.FileId == pair.Id && face.FaceIndex == 1);
            var onItsOwn = Assert.Single(deep.Faces, face => face.FileId == single.Id);
            var verification = Assert.Single(Assert.Single(deep.Files, file => file.FileId == pair.Id).Faces, face => face.FaceId == fromCollection.FaceId).Quality.Verification;
            var aloneVerification = Assert.Single(Assert.Single(deep.Files, file => file.FileId == single.Id).Faces).Quality.Verification;
            Assert.Equal(FontVerificationStatus.Passed, verification["skia"]);

            // The default font need not pass every check (on macOS HarfBuzz drops its Macintosh-only family names), but
            // the Face must be judged the same in the collection as on its own.
            Assert.Equal(aloneVerification.OrderBy(entry => entry.Key, StringComparer.Ordinal), verification.OrderBy(entry => entry.Key, StringComparer.Ordinal));
            Assert.Equal((onItsOwn.IsLoadVerified, onItsOwn.IsFunctionallyVerified, onItsOwn.IsDeepEvidenceComplete, onItsOwn.ClassificationError), (fromCollection.IsLoadVerified, fromCollection.IsFunctionallyVerified, fromCollection.IsDeepEvidenceComplete, fromCollection.ClassificationError));
            Assert.Equal(onItsOwn.StrictFingerprint.ToArray(), fromCollection.StrictFingerprint.ToArray());
            Assert.Equal(onItsOwn.UnicodeCoverage, fromCollection.UnicodeCoverage);
            Assert.NotEmpty(fromCollection.GlyphMap.ToArray());
            Assert.Equal(onItsOwn.GlyphMap.ToArray(), fromCollection.GlyphMap.ToArray());
            Assert.NotEmpty(fromCollection.CharacterFingerprints);
            Assert.Equal(onItsOwn.CharacterFingerprints.Keys.Order(), fromCollection.CharacterFingerprints.Keys.Order());
            Assert.All(onItsOwn.CharacterFingerprints, entry => Assert.Equal(entry.Value.ToArray(), fromCollection.CharacterFingerprints[entry.Key].ToArray()));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<FontDeepAnalysisEvidence> CompleteCacheFixtureAsync(FontFileRecord file)
    {
        var repository = new InMemoryFontRepository();
        var generation = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], TestContext.Current.CancellationToken);
        await repository.WriteInventoryAsync(generation, [file with { GenerationId = generation }], TestContext.Current.CancellationToken);
        var deep = await new PhysicalFontAnalysisEvidenceSource(repository).LoadFilesAsync(generation, [file.Id], TestContext.Current.CancellationToken);
        // Emulate durable complete evidence whose verification can be independently inconsistent.
        var verification = new Dictionary<string, FontVerificationStatus>(StringComparer.Ordinal)
        {
            ["checksums"] = FontVerificationStatus.Passed,
            ["embeddingRights"] = FontVerificationStatus.Passed,
            ["skia"] = FontVerificationStatus.Passed,
            ["harfbuzz"] = FontVerificationStatus.Passed,
            ["freetype"] = FontVerificationStatus.Passed,
            ["libass"] = FontVerificationStatus.Passed,
            ["layout"] = FontVerificationStatus.Passed,
            ["vertical"] = FontVerificationStatus.Passed,
            ["color"] = FontVerificationStatus.Passed,
            ["axes"] = FontVerificationStatus.Passed
        };
        return deep with
        {
            Faces = [deep.Faces[0] with { IsClassifiable = true, IsDeepEvidenceComplete = true, ClassificationError = null }],
            Files = [deep.Files[0] with
            {
                Faces = [deep.Files[0].Faces[0] with
                {
                    IsClassifiable = true,
                    Quality = deep.Files[0].Faces[0].Quality with { Verification = verification }
                }]
            }]
        };
    }

    private static Mock<IFontRepository> CachedRepository(FontFileRecord file, string? payload)
    {
        var repository = new Mock<IFontRepository>();
        repository.Setup(value => value.LoadInventoryAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync([file with { GenerationId = 1 }]);
        repository.Setup(value => value.LoadReusableDeepEvidenceAsync(It.IsAny<IReadOnlyList<FontFileRecord>>(), PhysicalFontAnalysisEvidenceSource.DeepEvidenceKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<FontFileRecord> files, string _, CancellationToken _) => files.Where(_ => payload is not null).ToDictionary(found => found.Id, _ => payload!));
        return repository;
    }

    private static PhysicalFontAnalysisEvidenceSource SourceWithPassingExternalNativeChecks(
        IFontRepository repository,
        Func<string, CancellationToken, Task<byte[]>>? readFile = null)
        => new(repository, readFile ?? File.ReadAllBytesAsync,
            (_, _, _) => FontVerificationStatus.Passed,
            (_, _) => FontVerificationStatus.Passed);

    private static async Task<FontFileRecord> WriteFileAsync(string root, string name, bool extraAlias, ushort variationGlyph)
    {
        var data = GeneratedAnalysisFont.Create(Cmap(extraAlias, variationGlyph));
        return await WriteDataAsync(root, name, data);
    }

    private static async Task<FontFileRecord> WriteDataAsync(string root, string name, byte[] data)
    {
        var path = Path.Join(root, name);
        await File.WriteAllBytesAsync(path, data, TestContext.Current.CancellationToken);
        var fileId = name.StartsWith("left.", StringComparison.Ordinal) ? 1 : 2;
        return new FontFileRecord
        {
            Id = fileId,
            Path = path,
            NormalizedPath = path.ToUpperInvariant(),
            PhysicalIdentity = name,
            Size = data.Length,
            ModifiedUtc = File.GetLastWriteTimeUtc(path),
            Sha256 = SHA256.HashData(data),
            Health = FontFileHealth.Healthy,
            Faces = [.. OpenTypeFontReader.Read(MacFontSuitcase.Standardize(data)).Faces.Select(face =>
            {
                var inspected = FontFaceInspector.Inspect(face);
                return new FontFaceRecord
                {
                    // The first Face keeps the file's identifier, as the single-Face fixtures expect.
                    Id = face.FaceIndex == 0 ? fileId : (fileId * 100) + face.FaceIndex,
                    FaceIndex = face.FaceIndex,
                    StrictFingerprint = FontFingerprintBuilder.BuildFace(face).StrictFingerprint,
                    FamilyName = inspected.FamilyName,
                    StyleName = inspected.StyleName,
                    Names = inspected.Names,
                    NameRecords = inspected.NameRecords,
                    Technology = inspected.Technology,
                    UnitsPerEm = inspected.UnitsPerEm,
                    Weight = inspected.Weight,
                    Width = inspected.Width
                };
            })]
        };
    }

    private static byte[] Cmap(bool extraAlias, ushort variationGlyph)
    {
        // Literal format 12 ordinary A=>2 (and optional B=>3), then format 14 A+FE0F=>glyph.
        var data = new byte[78];
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(2), 2);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(4), 3);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(6), 10);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8), 20);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(14), 5);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(16), 48);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(20), 12);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(24), 28);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(32), 1);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(36), 0x41);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(40), extraAlias ? 0x42U : 0x41U);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(44), 2);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(48), 14);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(50), 30);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(54), 1);
        data[59] = 0xfe;
        data[60] = 0x0f;
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(65), 21);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(69), 1);
        data[75] = 0x41;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(76), variationGlyph);
        return data;
    }
}

internal static class PhysicalFontAnalysisEvidenceSourceExtensions
{
    // Loads the files with the rendered glyphs of every Face.
    internal static Task<FontDeepAnalysisEvidence> LoadFilesAsync(this PhysicalFontAnalysisEvidenceSource source, long generationId, IReadOnlyList<long> fileIds, CancellationToken cancellationToken)
        => source.LoadFilesAsync(generationId, fileIds, null, cancellationToken);
}
