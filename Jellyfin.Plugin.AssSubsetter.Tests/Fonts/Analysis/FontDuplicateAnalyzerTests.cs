using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Persistence;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Analysis;

public sealed class FontDuplicateAnalyzerTests
{
    [Fact]
    public async Task AnalyzeAsync_ShouldSummarizeAnIdenticalFilePair()
    {
        var source = new StubEvidenceSource(Snapshot());
        var analyzer = new FontDuplicateAnalyzer(
            source,
            new FontRelationshipClassifier(),
            new FontRetentionSelector(),
            new FixedTimeProvider(DateTimeOffset.Parse("2026-08-02T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture)));

        var result = await analyzer.AnalyzeAsync(42, null, TestContext.Current.CancellationToken);

        Assert.Equal(AnalysisBatchStatus.Complete, result.Status);
        Assert.Equal(42, result.GenerationId);
        Assert.True(result.CandidateCount > 0);
        Assert.Equal(1, result.ComparisonCount);
        var relation = Assert.Single(result.Relations);
        Assert.Equal(FontRelationshipKind.IdenticalFileHash, relation.RelationshipKind);
        Assert.Equal(FontReplacementDirection.Both, relation.ReplacementDirection);
        var group = Assert.Single(result.Groups);
        Assert.Equal(200, group.ReclaimableBytes);
        Assert.Contains(group.Members, member => member.Decision == DuplicateGroupMemberDecision.QuarantineCandidate);
        Assert.Equal(200, result.ReclaimableBytes);

        using var summary = JsonDocument.Parse(result.SummaryJson);
        Assert.Equal(1, summary.RootElement.GetProperty("comparisonCount").GetInt64());
        Assert.Equal(1, summary.RootElement.GetProperty("classCounts").GetProperty("IdenticalFileHash").GetInt32());
    }

    [Fact]
    public async Task AnalyzeAsync_ShouldPersistSmallGlyphDifferenceTypesAndAffectedCodePoints()
    {
        var characters = Enumerable.Range(0x41, 100).ToDictionary(value => (uint)value, _ => Bytes("glyph"));
        var left = Evidence(1, 10, "left.ttf", 100) with
        {
            FileHash = Bytes("left-file"),
            StrictFingerprint = Bytes("left-face"),
            UnicodeCoverage = [new UnicodeRange(0x41, 0xa4)],
            GlyphMap = GlyphMap(0x41, 0xa4),
            CharacterFingerprints = characters,
            SemanticFingerprints = new Dictionary<FontSemanticGroup, ReadOnlyMemory<byte>>
            {
                [FontSemanticGroup.OutlinesAndMetrics] = Bytes("left-outlines")
            }
        };
        var changedCharacters = new Dictionary<uint, ReadOnlyMemory<byte>>(characters) { [0x42] = Bytes("changed-glyph") };
        var right = left with
        {
            FaceId = 2,
            FileId = 20,
            PhysicalFileId = "right.ttf",
            FileHash = Bytes("right-file"),
            StrictFingerprint = Bytes("right-face"),
            CharacterFingerprints = changedCharacters,
            SemanticFingerprints = new Dictionary<FontSemanticGroup, ReadOnlyMemory<byte>>
            {
                [FontSemanticGroup.OutlinesAndMetrics] = Bytes("right-outlines")
            }
        };
        var source = new StubEvidenceSource(new FontAnalysisSnapshot(
            [left, right],
            new DirectoryPolicySnapshot([
                RetentionFile(10, "left.ttf", 100, 1),
                RetentionFile(20, "right.ttf", 100, 2)
            ])));
        var analyzer = new FontDuplicateAnalyzer(
            source, new FontRelationshipClassifier(), new FontRetentionSelector(), TimeProvider.System);

        var result = await analyzer.AnalyzeAsync(42, null, TestContext.Current.CancellationToken);
        var persisted = result;

        var relation = Assert.Single(persisted.Relations);
        Assert.Equal(FontRelationshipKind.SmallGlyphDifference, relation.RelationshipKind);
        Assert.Equal(FontReplacementDirection.None, relation.ReplacementDirection);
        using var evidence = JsonDocument.Parse(relation.EvidenceJson);
        Assert.Equal([0x42U], evidence.RootElement.GetProperty("differingCodePoints").EnumerateArray().Select(value => value.GetUInt32()));
        Assert.Equal(["OutlinesAndMetrics"], evidence.RootElement.GetProperty("differenceTypes").EnumerateArray().Select(value => value.GetString()));
        Assert.DoesNotContain(persisted.Groups.SelectMany(group => group.Members), member => member.Decision == DuplicateGroupMemberDecision.QuarantineCandidate);
    }

    [Fact]
    public async Task AnalyzeAsync_ShouldLetANewerReleaseThatRedrawsAGlyphReplaceTheOlderOne()
    {
        var characters = Enumerable.Range(0x41, 100).ToDictionary(value => (uint)value, _ => Bytes("glyph"));
        var older = Evidence(1, 10, "older.otf", 100) with
        {
            FileHash = Bytes("older-file"),
            StrictFingerprint = Bytes("older-face"),
            UnicodeCoverage = [new UnicodeRange(0x41, 0xa4)],
            GlyphMap = GlyphMap(0x41, 0xa4),
            CharacterFingerprints = characters,
            FontMetricsFingerprint = Bytes("font-metrics"),
            SemanticFingerprints = new Dictionary<FontSemanticGroup, ReadOnlyMemory<byte>>
            {
                [FontSemanticGroup.OutlinesAndMetrics] = Bytes("older-outlines")
            }
        };
        var newer = older with
        {
            FaceId = 2,
            FileId = 20,
            PhysicalFileId = "newer.otf",
            FileHash = Bytes("newer-file"),
            StrictFingerprint = Bytes("newer-face"),
            CharacterFingerprints = new Dictionary<uint, ReadOnlyMemory<byte>>(characters) { [0x42] = Bytes("redrawn-glyph") },
            SemanticFingerprints = new Dictionary<FontSemanticGroup, ReadOnlyMemory<byte>>
            {
                [FontSemanticGroup.OutlinesAndMetrics] = Bytes("newer-outlines")
            },
            Identity = older.Identity with { Version = new FontVersionEvidence(1.1m, true, ["head.fontRevision", "name.5"]) }
        };
        var source = new StubEvidenceSource(new FontAnalysisSnapshot(
            [older, newer],
            new DirectoryPolicySnapshot([
                RetentionFile(10, "older.otf", 100, 1),
                RetentionFile(20, "newer.otf", 100, 2)
            ])));
        var analyzer = new FontDuplicateAnalyzer(
            source, new FontRelationshipClassifier(), new FontRetentionSelector(), TimeProvider.System);

        var result = await analyzer.AnalyzeAsync(42, null, TestContext.Current.CancellationToken);

        var relation = Assert.Single(result.Relations);
        Assert.Equal(FontRelationshipKind.SmallGlyphDifference, relation.RelationshipKind);
        Assert.Equal(FontReplacementDirection.RightReplacesLeft, relation.ReplacementDirection);
        var group = Assert.Single(result.Groups);
        Assert.Equal(2, group.RetainedFaceId);
        Assert.Equal(DuplicateGroupMemberDecision.QuarantineCandidate, Assert.Single(group.Members, member => member.FaceId == 1).Decision);
    }

    [Fact]
    public async Task AnalyzeAsync_ShouldPersistSpecificIncompleteEvidenceReasons()
    {
        var left = Evidence(1, 10, "left.ttf", 100) with
        {
            IsClassifiable = false,
            IsDeepEvidenceComplete = false,
            ClassificationError = "Glyph 98: unsupported component flag"
        };
        var right = Evidence(2, 20, "right.ttf", 100) with
        {
            FileHash = Bytes("different-file"),
            StrictFingerprint = Bytes("different-face")
        };
        var source = new StubEvidenceSource(new FontAnalysisSnapshot(
            [left, right],
            new DirectoryPolicySnapshot([
                RetentionFile(10, "left.ttf", 100, 1),
                RetentionFile(20, "right.ttf", 100, 2)
            ])));
        var analyzer = new FontDuplicateAnalyzer(
            source, new FontRelationshipClassifier(),
            new FontRetentionSelector(), TimeProvider.System);

        var result = await analyzer.AnalyzeAsync(42, null, TestContext.Current.CancellationToken);

        var relation = Assert.Single(result.Relations);
        Assert.Equal(FontRelationshipKind.Unclassifiable, relation.RelationshipKind);
        using var evidence = JsonDocument.Parse(relation.EvidenceJson);
        Assert.Contains("Glyph 98", evidence.RootElement.GetProperty("leftDiagnostic").GetString(), StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, evidence.RootElement.GetProperty("rightDiagnostic").ValueKind);
    }

    // The analyzer only returns an unpersisted batch; FontAnalysisWorkflow publishes it, and only after AnalyzeAsync returns.
    [Fact]
    public async Task AnalyzeAsync_ShouldStopWithoutAResultWhenCancelledDuringClassification()
    {
        // Three Faces of one file content give three candidate pairs, classified one at a time.
        var snapshot = new FontAnalysisSnapshot(
            [Evidence(1, 10, "first.ttf", 100), Evidence(2, 20, "second.ttf", 100), Evidence(3, 30, "third.ttf", 100)],
            new DirectoryPolicySnapshot(
            [
                RetentionFile(10, "first.ttf", 100, 1),
                RetentionFile(20, "second.ttf", 100, 2),
                RetentionFile(30, "third.ttf", 100, 3)
            ]));
        var analyzer = new FontDuplicateAnalyzer(
            new StubEvidenceSource(snapshot),
            new FontRelationshipClassifier(),
            new FontRetentionSelector(),
            TimeProvider.System);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var classified = 0;
        var progress = new InlineProgress(value =>
        {
            // Classification reports progress above the 5 % candidate stage after each pair.
            if (value > 5)
            {
                classified++;
                cancellation.Cancel();
            }
        });

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => analyzer.AnalyzeAsync(42, progress, cancellation.Token));

        Assert.Equal(1, classified);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnalyzeAsync_ShouldLoadGlyphFingerprintsOnlyForReportOnlyComparisons(bool includeReportOnly)
    {
        var deepLeft = Evidence(1, 10, "left.ttf", 100);
        var deepRight = Evidence(2, 20, "right.ttf", 200) with
        {
            FileHash = Bytes("right-file")
        };
        var deepFaces = new List<FontFaceEvidence> { deepLeft, deepRight };
        var retentionFiles = new List<FontRetentionFile>
        {
            RetentionFile(10, "left.ttf", 100, 1),
            RetentionFile(20, "right.ttf", 200, 2)
        };
        if (includeReportOnly)
        {
            // Only the layout differs, so the pair can reach LayoutOnlyDifference, which compares rendered glyphs.
            deepFaces.Add(Evidence(3, 30, "third.ttf", 300) with
            {
                FileHash = Bytes("third-file"),
                StrictFingerprint = Bytes("third-face"),
                SemanticFingerprints = new Dictionary<FontSemanticGroup, ReadOnlyMemory<byte>>
                {
                    [FontSemanticGroup.Layout] = Bytes("third-layout")
                }
            });
            retentionFiles.Add(RetentionFile(30, "third.ttf", 300, 3));
        }

        FontAnalysisSnapshot deepSnapshot = new(
            deepFaces,
            new DirectoryPolicySnapshot(retentionFiles));
        var lightweight = deepSnapshot with
        {
            Faces =
            [
                .. deepSnapshot.Faces.Select(face => face with { IsDeepEvidenceComplete = false, UnicodeCoverage = [], CharacterFingerprints = new Dictionary<uint, ReadOnlyMemory<byte>>() })
            ]
        };
        var source = new LazyEvidenceSource(lightweight, deepSnapshot);
        var analyzer = new FontDuplicateAnalyzer(
            source,
            new FontRelationshipClassifier(),
            new FontRetentionSelector(),
            TimeProvider.System);

        var result = await analyzer.AnalyzeAsync(42, null, TestContext.Current.CancellationToken);

        Assert.Equal(includeReportOnly ? [10L, 20L, 30L] : new long[] { 10, 20 }, source.LoadedFileIds);
        Assert.Equal(includeReportOnly ? [1L, 2L, 3L] : Array.Empty<long>(), source.RequiredGlyphFaceIds.Order());
        Assert.Equal(includeReportOnly ? 3 : 1, result.Relations.Count);
        Assert.Equal(FontRelationshipKind.StrictFaceDuplicate, result.Relations[0].RelationshipKind);
        Assert.All(result.Relations.Skip(1), relation => Assert.Equal(FontRelationshipKind.LayoutOnlyDifference, relation.RelationshipKind));
        Assert.Contains(result.FaceScores, face => face.IsRuntimePreferred);
    }

    [Fact]
    public async Task AnalyzeAsync_ShouldKeepScannedRuntimeValuesForFacesItNeverInspected()
    {
        // A lone font in a preferred directory has no candidate pair, so analysis learns nothing new about it.
        var first = Evidence(1, 10, "first.ttf", 100);
        var second = Evidence(2, 20, "second.ttf", 100);
        var lone = Renamed(Evidence(3, 30, "lone.ttf", 100), "LONE") with { ScannedRuntimePreferred = true, ScannedRetentionScore = 37 };
        FontAnalysisSnapshot deep = new(
            [first, second, lone],
            new DirectoryPolicySnapshot(
            [
                RetentionFile(10, "first.ttf", 100, 1),
                RetentionFile(20, "second.ttf", 100, 2),
                RetentionFile(30, "lone.ttf", 100, 3) with { DirectoryPolicy = FontDirectoryPolicy.Preferred }
            ]));
        var source = new LazyEvidenceSource(Lightweight(deep), deep);
        var analyzer = new FontDuplicateAnalyzer(source, new FontRelationshipClassifier(), new FontRetentionSelector(), TimeProvider.System);

        var result = await analyzer.AnalyzeAsync(42, null, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(30L, source.LoadCalls.SelectMany(call => call));
        var loneScore = Assert.Single(result.FaceScores, face => face.FaceId == 3);
        Assert.True(loneScore.IsRuntimePreferred);
        Assert.Equal(37, loneScore.RetentionScore);
        Assert.Contains(result.FaceScores, face => face.FaceId is 1 or 2 && face.IsRuntimePreferred);
    }

    [Fact]
    public async Task AnalyzeAsync_ShouldReleaseTheSourceWhenTheAnalysisEndsOrFails()
    {
        var first = Evidence(1, 10, "first.ttf", 100);
        var second = Evidence(2, 20, "second.ttf", 100);
        FontAnalysisSnapshot deep = new(
            [first, second],
            new DirectoryPolicySnapshot([RetentionFile(10, "first.ttf", 100, 1), RetentionFile(20, "second.ttf", 100, 2)]));
        var source = new LazyEvidenceSource(Lightweight(deep), deep);
        var analyzer = new FontDuplicateAnalyzer(source, new FontRelationshipClassifier(), new FontRetentionSelector(), TimeProvider.System);

        await analyzer.AnalyzeAsync(42, null, TestContext.Current.CancellationToken);
        Assert.Equal([42L], source.Released);

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => analyzer.AnalyzeAsync(43, null, cancelled.Token));
        Assert.Equal([42L, 43L], source.Released);
    }

    [Fact]
    public async Task AnalyzeAsync_ShouldLoadSmallDisconnectedCandidateGroupsTogether()
    {
        var first = Evidence(1, 10, "first.ttf", 100);
        var second = Evidence(2, 20, "second.ttf", 100);
        var third = OtherFamily(Evidence(3, 30, "third.ttf", 100));
        var fourth = OtherFamily(Evidence(4, 40, "fourth.ttf", 100));
        FontAnalysisSnapshot deep = new(
            [first, second, third, fourth],
            new DirectoryPolicySnapshot(
            [
                RetentionFile(10, "first.ttf", 100, 1),
                RetentionFile(20, "second.ttf", 100, 2),
                RetentionFile(30, "third.ttf", 100, 3),
                RetentionFile(40, "fourth.ttf", 100, 4)
            ]));
        var source = new LazyEvidenceSource(Lightweight(deep), deep);
        var analyzer = new FontDuplicateAnalyzer(
            source,
            new FontRelationshipClassifier(),
            new FontRetentionSelector(),
            TimeProvider.System);

        var result = await analyzer.AnalyzeAsync(42, null, TestContext.Current.CancellationToken);

        const int CandidateGroups = 2;
        Assert.Equal(CandidateGroups, result.Relations.Count);
        Assert.Equal([10L, 20L, 30L, 40L], source.LoadCalls.SelectMany(call => call).Order());
        Assert.True(source.LoadCalls.Count < CandidateGroups, $"{source.LoadCalls.Count} deep loads for {CandidateGroups} small candidate groups.");
    }

    [Fact]
    public async Task AnalyzeAsync_ShouldBoundHowManyFilesOneDeepLoadHolds()
    {
        const int Groups = 200;
        var deepFaces = new List<FontFaceEvidence>();
        var retentionFiles = new List<FontRetentionFile>();
        for (var group = 0; group < Groups; group++)
        {
            var family = "GROUP" + group.ToString(System.Globalization.CultureInfo.InvariantCulture);
            for (var member = 0; member < 2; member++)
            {
                long id = (group * 2) + member + 1;
                var path = family + member.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".ttf";
                deepFaces.Add(GroupFace(Evidence(id, id, path, 100), family));
                retentionFiles.Add(RetentionFile(id, path, 100, id));
            }
        }

        FontAnalysisSnapshot deep = new(deepFaces, new DirectoryPolicySnapshot(retentionFiles));
        var source = new LazyEvidenceSource(Lightweight(deep), deep);
        var analyzer = new FontDuplicateAnalyzer(
            source,
            new FontRelationshipClassifier(),
            new FontRetentionSelector(),
            TimeProvider.System);
        var progress = new InlineProgress();

        var result = await analyzer.AnalyzeAsync(42, progress, TestContext.Current.CancellationToken);

        Assert.Contains(progress.Values, value => value is > 0 and < 100);
        Assert.Equal(100, progress.Values[^1]);
        Assert.Equal(Groups, result.Relations.Count);
        Assert.Equal(retentionFiles.Select(file => file.FileId), source.LoadCalls.SelectMany(call => call).Order());
        Assert.All(source.LoadCalls, call => Assert.True(call.Count < retentionFiles.Count, $"One deep load held {call.Count} of {retentionFiles.Count} files."));

        // Glyph evidence is dropped after each load, so both files of a pair must arrive together.
        // Face and file identifiers coincide in this fixture.
        Assert.All(result.Relations, relation => Assert.Contains(
            source.LoadCalls,
            call => call.Contains(relation.LeftFaceId) && call.Contains(relation.RightFaceId)));
    }

    [Fact]
    public async Task AnalyzeAsync_ShouldBoundDeepLoadsInsideOneLargeCandidateGroup()
    {
        // Eighty copies of one family form one connected candidate group, larger than one deep load may hold.
        const int Files = 80;
        var deepFaces = new List<FontFaceEvidence>();
        var retentionFiles = new List<FontRetentionFile>();
        for (long id = 1; id <= Files; id++)
        {
            var path = "copy" + id.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".ttf";
            deepFaces.Add(Evidence(id, id, path, 100) with { FileHash = Bytes(path) });
            retentionFiles.Add(RetentionFile(id, path, 100, id));
        }

        FontAnalysisSnapshot deep = new(deepFaces, new DirectoryPolicySnapshot(retentionFiles));
        var source = new LazyEvidenceSource(Lightweight(deep), deep);
        var analyzer = new FontDuplicateAnalyzer(source, new FontRelationshipClassifier(), new FontRetentionSelector(), TimeProvider.System);

        var result = await analyzer.AnalyzeAsync(42, null, TestContext.Current.CancellationToken);

        Assert.NotEmpty(result.Relations);
        Assert.All(result.Relations, relation => Assert.Equal(FontRelationshipKind.StrictFaceDuplicate, relation.RelationshipKind));
        Assert.All(source.LoadCalls, call => Assert.True(call.Count <= 64, $"One deep load held {call.Count} files."));
        Assert.All(result.Relations, relation => Assert.Contains(
            source.LoadCalls,
            call => call.Contains(relation.LeftFaceId) && call.Contains(relation.RightFaceId)));
        Assert.Equal(Files - 1, Assert.Single(result.Groups).Members.Count(member => member.Decision == DuplicateGroupMemberDecision.QuarantineCandidate));
    }

    private static FontAnalysisSnapshot Lightweight(FontAnalysisSnapshot deep)
        => deep with
        {
            Faces =
            [
                .. deep.Faces.Select(face => face with { IsDeepEvidenceComplete = false, UnicodeCoverage = [], CharacterFingerprints = new Dictionary<uint, ReadOnlyMemory<byte>>() })
            ]
        };

    private static FontFaceEvidence GroupFace(FontFaceEvidence face, string family)
        => Renamed(face, family);

    private static FontFaceEvidence OtherFamily(FontFaceEvidence face)
        => Renamed(face, "OTHER");

    private static FontFaceEvidence Renamed(FontFaceEvidence face, string family)
    {
        var identity = face.Identity with
        {
            PostScriptName = family + "-REGULAR",
            FamilyName = family,
            FullName = family + " REGULAR",
            UniqueId = "TEST:" + family,
            PrimaryIdentity = family + "-REGULAR",
            AllNames = new HashSet<string> { family, family + " REGULAR", family + "-REGULAR" }
        };
        return face with
        {
            FileHash = Bytes(family + "-file"),
            StrictFingerprint = Bytes(family + "-face"),
            Identity = Names(identity, family)
        };
    }

    private static FontAnalysisSnapshot Snapshot()
    {
        var left = Evidence(1, 10, "left.ttf", 100);
        var right = Evidence(2, 20, "right.ttf", 200);
        return new FontAnalysisSnapshot(
            [left, right],
            new DirectoryPolicySnapshot(
            [
                RetentionFile(10, "left.ttf", 100, 1),
                RetentionFile(20, "right.ttf", 200, 2)
            ]));
    }

    private static FontFaceEvidence Evidence(long faceId, long fileId, string path, long size)
    {
        var glyph = Bytes("glyph");
        var face = new FontFaceEvidence
        {
            FaceId = faceId,
            FileId = fileId,
            IsClassifiable = true,
            IsLoadVerified = true,
            IsFunctionallyVerified = true,
            IsDeepEvidenceComplete = true,
            PhysicalFileId = path,
            FaceIndex = 0,
            FileHash = Bytes("identical-file"),
            StrictFingerprint = Bytes("identical-face"),
            SemanticFingerprints = new Dictionary<FontSemanticGroup, ReadOnlyMemory<byte>>(),
            Identity = new FontIdentityEvidence(
                "EXAMPLE-REGULAR",
                "EXAMPLE",
                "REGULAR",
                16,
                17,
                "EXAMPLE REGULAR",
                "TEST:EXAMPLE",
                "EXAMPLE-REGULAR",
                new HashSet<string> { "EXAMPLE", "EXAMPLE REGULAR", "EXAMPLE-REGULAR" },
                "TEST",
                400,
                5,
                0,
                new FontVersionEvidence(1m, true, ["head.fontRevision", "name.5"])),
            Technology = "TrueType",
            UnitsPerEm = 1000,
            UnicodeCoverage = [new UnicodeRange(0x41, 0x41)],
            GlyphMap = GlyphMap(0x41, 0x41),
            CharacterFingerprints = new Dictionary<uint, ReadOnlyMemory<byte>> { [0x41] = glyph }
        };
        return face with { Identity = Names(face.Identity, "EXAMPLE") };
    }

    // The role-aware names runtime lookup indexes, matching what FontIdentityResolver.WithLookupNames records.
    private static FontIdentityEvidence Names(FontIdentityEvidence identity, string family)
        => identity with
        {
            FamilyNames = new HashSet<string> { family },
            FullNames = new HashSet<string> { family + " REGULAR" },
            PostScriptNames = new HashSet<string> { family + "-REGULAR" },
            LookupNames = new HashSet<string>(identity.AllNames),
            RuntimeStyle = family + "|REGULAR",
            HasLookupNames = true
        };

    // One glyph ID per scalar of the inclusive range, in coverage order.
    private static ReadOnlyMemory<byte> GlyphMap(uint start, uint end)
    {
        var map = new byte[checked((int)(end - start + 1) * 2)];
        for (var value = start; value <= end; value++)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(map.AsSpan((int)(value - start) * 2), (ushort)(value - start + 1));
        }

        return map;
    }

    private static FontRetentionFile RetentionFile(long fileId, string path, long size, long faceId)
    {
        return new FontRetentionFile
        {
            FileId = fileId,
            Path = path,
            NormalizedPath = path.ToUpperInvariant(),
            Size = size,
            ModifiedUtc = DateTimeOffset.UnixEpoch,
            DirectoryPolicy = FontDirectoryPolicy.None,
            LinkKind = FontLinkKind.None,
            Health = FontFileHealth.Healthy,
            Faces =
            [
                new FontRetentionFace(
                    faceId,
                    "TrueType",
                    true,
                    new FontRetentionQualityEvidence(Enum.GetValues<FontQualitySignal>().ToHashSet(), 1m))
            ]
        };
    }

    private static ReadOnlyMemory<byte> Bytes(string value) => Encoding.UTF8.GetBytes(value);

    private sealed class StubEvidenceSource(FontAnalysisSnapshot snapshot) : IFontAnalysisEvidenceSource
    {
        public Task<FontAnalysisSnapshot> LoadAsync(long generationId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(snapshot);
        }
    }

    private sealed class LazyEvidenceSource(
        FontAnalysisSnapshot lightweight,
        FontAnalysisSnapshot deep) : IFontAnalysisEvidenceSource, IFontDeepAnalysisEvidenceSource
    {
        public IReadOnlyList<long> LoadedFileIds { get; private set; } = [];

        public List<IReadOnlyList<long>> LoadCalls { get; } = [];

        public IReadOnlySet<long> RequiredGlyphFaceIds { get; private set; } = new HashSet<long>();

        public List<long> Released { get; } = [];

        void IFontAnalysisEvidenceSource.Release(long generationId) => Released.Add(generationId);

        public Task<FontAnalysisSnapshot> LoadAsync(long generationId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(lightweight);
        }

        public Task<FontDeepAnalysisEvidence> LoadFilesAsync(
            long generationId,
            IReadOnlyList<long> fileIds,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LoadedFileIds = [.. fileIds];
            LoadCalls.Add(LoadedFileIds);
            HashSet<long> requested = [.. fileIds];
            return Task.FromResult(new FontDeepAnalysisEvidence(
                [.. deep.Faces.Where(face => requested.Contains(face.FileId))],
                [.. deep.Policy.Files.Where(file => requested.Contains(file.FileId))]));
        }

        async Task<FontDeepAnalysisEvidence> IFontDeepAnalysisEvidenceSource.LoadFilesAsync(
            long generationId,
            IReadOnlyList<long> fileIds,
            IReadOnlySet<long> glyphFaceIds,
            CancellationToken cancellationToken)
        {
            RequiredGlyphFaceIds = glyphFaceIds;
            var evidence = await LoadFilesAsync(generationId, fileIds, cancellationToken);
            return evidence with
            {
                Faces =
                [
                    .. evidence.Faces.Select(face => glyphFaceIds.Contains(face.FaceId)
                        ? face
                        : face with
                        {
                            IsDeepEvidenceComplete = false,
                            IsMappingOnlyEvidence = true,
                            CharacterFingerprints = new Dictionary<uint, ReadOnlyMemory<byte>>()
                        })
                ]
            };
        }
    }

    private sealed class InlineProgress(Action<double>? onReport = null) : IProgress<double>
    {
        public List<double> Values { get; } = [];

        public void Report(double value)
        {
            Values.Add(value);
            onReport?.Invoke(value);
        }
    }
    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
