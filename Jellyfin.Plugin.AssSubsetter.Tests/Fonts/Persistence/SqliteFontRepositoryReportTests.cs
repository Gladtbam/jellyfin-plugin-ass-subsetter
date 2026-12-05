using System.Runtime.CompilerServices;
using System.Text.Json;
using Jellyfin.Plugin.AssSubsetter.Fonts.Api;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Persistence;

public sealed partial class SqliteFontRepositoryTests
{
    [Fact]
    public async Task Reports_ShouldReadEvidenceOnlyForRowsThatReachThePage()
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var batch = await PublishPairReportAsync(fixture, token);
        var commands = new List<string>();
        using var queries = new EfQueryListener(fixture.Database.DatabasePath, onCommand: command => commands.Add(command.CommandText));
        var query = new FontManagementQuery(fixture.Repository);

        var emptyPage = await query.GetReportsAsync(new FontReportQuery(3, 1, batch.Id, null, null, null, null, null), token);

        Assert.Equal(2, emptyPage.TotalCount);
        Assert.Empty(emptyPage.Items);
        Assert.DoesNotContain(commands, sql => sql.Contains("\"evidence_json\"", StringComparison.Ordinal)
            || sql.Contains("\"summary_json\"", StringComparison.Ordinal)
            || sql.Contains("\"score_json\"", StringComparison.Ordinal)
            || sql.Contains("\"face_name\"", StringComparison.Ordinal)
            || sql.Contains("\"face_name_evidence\"", StringComparison.Ordinal));

        commands.Clear();
        var page = await query.GetReportsAsync(new FontReportQuery(1, 1, batch.Id, null, null, null, null, null), token);

        Assert.Equal(2, page.TotalCount);
        AssertSelectedPair(Assert.Single(page.Items));
        var relationEvidence = Assert.Single(commands, sql => sql.Contains("\"evidence_json\"", StringComparison.Ordinal));
        Assert.Contains("\"id\" =", relationEvidence, StringComparison.Ordinal);
        var names = commands.Where(sql => sql.Contains("\"face_name\"", StringComparison.Ordinal)
            || sql.Contains("\"face_name_evidence\"", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, names.Length);
        Assert.All(names, sql => Assert.Contains("\"face_id\" IN", sql, StringComparison.Ordinal));
        var scores = Assert.Single(commands, sql => sql.Contains("summary_json", StringComparison.Ordinal));
        Assert.Contains("IN (SELECT value FROM json_each(", scores, StringComparison.Ordinal);
        Assert.DoesNotContain(commands, sql => sql.Contains("\"font_path_alias\"", StringComparison.Ordinal)
            || sql.Contains("\"face_coverage\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReportReadSnapshot_ShouldKeepPageEvidenceDuringPublicationAndPruning()
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var batch = await PublishPairReportAsync(fixture, token);
        var newGeneration = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
        await fixture.Repository.WriteInventoryAsync(newGeneration, [CreateFile("new.ttf", "New")], token);
        using var queries = new EfQueryListener(fixture.Database.DatabasePath, () =>
        {
            fixture.Repository.PublishAnalysisAsync(new AnalysisBatch
            {
                GenerationId = newGeneration,
                Status = AnalysisBatchStatus.Complete,
                SummaryJson = "{\"faceScores\":[]}"
            }, token).GetAwaiter().GetResult();
            Assert.Equal(1, fixture.Repository.PruneAnalysisBatchesAsync(1, token).GetAwaiter().GetResult());
            Assert.Equal(1, fixture.Repository.PruneObsoleteGenerationsAsync(1, DateTimeOffset.MaxValue, null, token).GetAwaiter().GetResult());
        });

        var page = await new FontManagementQuery(fixture.Repository)
            .GetReportsAsync(new FontReportQuery(1, 1, null, null, null, null, null, null), token);

        Assert.Equal(batch.Id, Assert.Single(page.Items).AnalysisBatchId);
        AssertSelectedPair(Assert.Single(page.Items));
        Assert.Null(await fixture.Repository.GetAnalysisBatchAsync(batch.Id, token));
    }

    [Fact]
    public async Task ReportMetadata_ShouldBeKeptWhileReadAndReleasedOnceIdle()
    {
        var clock = new ManualClock();
        await using var fixture = await SqliteRepositoryFixture.CreateAsync(timeProvider: clock);
        var token = TestContext.Current.CancellationToken;
        var batch = await PublishPairReportAsync(fixture, token);
        var half = SqliteFontRepository.ReportMetadataIdleLifetime / 2;

        var metadata = await ReadMetadataKeyAsync(fixture, batch.Id, token);
        Assert.True(SameTarget(metadata, await ReadMetadataKeyAsync(fixture, batch.Id, token)));
        clock.Advance(half);
        Assert.True(SameTarget(metadata, await ReadMetadataKeyAsync(fixture, batch.Id, token)));

        clock.Advance(half);
        Assert.True(IsAliveAfterCollection(metadata));
        clock.Advance(half);
        Assert.True(await IsCollectedAsync(metadata));
    }

    [Fact]
    public async Task ReportMetadata_ShouldBelongToTheBatchItWasReadFor()
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var first = await PublishPairReportAsync(fixture, token);
        var second = await PublishSingleFileReportAsync(fixture, token);
        IFontManagementReader reader = fixture.Repository;
        Task<(long BatchId, int Relations, int Files)> ShapeAsync(long? batchId)
            => reader.ReadReportAsync(batchId, snapshot => Task.FromResult((snapshot!.BatchId, snapshot.Relations.Count, snapshot.Files.Count)), token);

        var firstShape = await ShapeAsync(first.Id);
        var secondShape = await ShapeAsync(second.Id);

        Assert.Equal((first.Id, 2, 3), firstShape);
        Assert.Equal((second.Id, 0, 0), secondShape);
        Assert.Equal(firstShape, await ShapeAsync(first.Id));
        Assert.Equal(secondShape, await ShapeAsync(null));
    }

    [Fact]
    public async Task ReportMetadata_ShouldOutliveTheReleaseOfTheReportItReplaced()
    {
        var clock = new ManualClock();
        await using var fixture = await SqliteRepositoryFixture.CreateAsync(timeProvider: clock);
        var token = TestContext.Current.CancellationToken;
        var first = await PublishPairReportAsync(fixture, token);
        var second = await PublishSingleFileReportAsync(fixture, token);
        var half = SqliteFontRepository.ReportMetadataIdleLifetime / 2;

        var replaced = await ReadMetadataKeyAsync(fixture, first.Id, token);
        clock.Advance(half);
        var current = await ReadMetadataKeyAsync(fixture, second.Id, token);
        clock.Advance(half);

        Assert.True(await IsCollectedAsync(replaced));
        Assert.True(SameTarget(current, await ReadMetadataKeyAsync(fixture, second.Id, token)));
    }

    [Fact]
    public async Task Reports_ShouldKeepReportOrderWhenFilteringReusedRows()
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var generation = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
        string[] names = ["small-keep", "small-drop", "large-keep", "large-drop", "unclassified-left", "unclassified-right", "conflict-left", "conflict-right"];
        await fixture.Repository.WriteInventoryAsync(generation,
        [
            .. names.Select(name => CreateFile(name + ".ttf", name)),
            CreateFile("broken.ttf", "Broken") with { Health = FontFileHealth.Unclassifiable, Error = "unreadable", Faces = [] }
        ], token);
        var files = (await fixture.Repository.LoadInventoryAsync(generation, token)).ToDictionary(file => Path.GetFileNameWithoutExtension(file.Path));
        long FaceOf(string name) => files[name].Faces[0].Id;
        DuplicateGroupMemberRecord Member(string name, DuplicateGroupMemberDecision decision)
            => new() { FaceId = FaceOf(name), FileId = files[name].Id, Decision = decision, ScoreJson = "{}", Reason = "reason" };
        DuplicateGroupRecord Group(string keep, string drop, long reclaimableBytes) => new()
        {
            RetainedFaceId = FaceOf(keep),
            ReclaimableBytes = reclaimableBytes,
            EvidenceJson = "{}",
            Members = [Member(keep, DuplicateGroupMemberDecision.Retained), Member(drop, DuplicateGroupMemberDecision.QuarantineCandidate)]
        };
        FontRelationRecord Relation(string left, string right, FontRelationshipKind kind) => new()
        {
            LeftFaceId = Math.Min(FaceOf(left), FaceOf(right)),
            RightFaceId = Math.Max(FaceOf(left), FaceOf(right)),
            RelationshipKind = kind,
            EvidenceJson = "{}"
        };
        var batch = await fixture.Repository.PublishAnalysisAsync(new AnalysisBatch
        {
            GenerationId = generation,
            Status = AnalysisBatchStatus.Complete,
            SummaryJson = "{\"faceScores\":[]}",
            // Written first, the unclassifiable relation has the lower identifier but still sorts after the conflict.
            Relations =
            [
                Relation("unclassified-left", "unclassified-right", FontRelationshipKind.Unclassifiable),
                Relation("conflict-left", "conflict-right", FontRelationshipKind.VersionConflict)
            ],
            Groups = [Group("small-keep", "small-drop", 100), Group("large-keep", "large-drop", 300)]
        }, token);
        var query = new FontManagementQuery(fixture.Repository);
        async Task<string[]> RowsAsync(string? unclassifiable = null, string? action = null)
            => [.. (await query.GetReportsAsync(new FontReportQuery(1, 50, batch.Id, null, unclassifiable, null, null, action), token)).Items
                .Select(row => string.Join('+', row.Paths.Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal)))];

        Assert.Equal(["large-drop+large-keep", "small-drop+small-keep", "conflict-left+conflict-right", "unclassified-left+unclassified-right", "broken"], await RowsAsync());
        Assert.Equal(["large-drop+large-keep", "small-drop+small-keep"], await RowsAsync(action: "quarantineCandidate"));
        Assert.Equal(["conflict-left+conflict-right"], await RowsAsync(action: "conflict"));
        Assert.Equal(["unclassified-left+unclassified-right", "broken"], await RowsAsync(action: "retain"));
        Assert.Equal(["unclassified-left+unclassified-right", "broken"], await RowsAsync(unclassifiable: "only"));
    }

    [Fact]
    public async Task Reports_ShouldReuseRowsOnlyWhileTheirMetadataIsKept()
    {
        var clock = new ManualClock();
        await using var fixture = await SqliteRepositoryFixture.CreateAsync(timeProvider: clock);
        var token = TestContext.Current.CancellationToken;
        var generation = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
        await fixture.Repository.WriteInventoryAsync(generation, [CreateFile("keep.ttf", "Same"), CreateFile("drop.ttf", "Same")], token);
        var inventory = await fixture.Repository.LoadInventoryAsync(generation, token);
        var keep = inventory.Single(file => file.Path == "keep.ttf");
        var drop = inventory.Single(file => file.Path == "drop.ttf");
        var batch = await fixture.Repository.PublishAnalysisAsync(new AnalysisBatch
        {
            GenerationId = generation,
            Status = AnalysisBatchStatus.Complete,
            SummaryJson = "{\"faceScores\":[]}",
            Groups =
            [
                new DuplicateGroupRecord
                {
                    RetainedFaceId = keep.Faces[0].Id,
                    EvidenceJson = "{}",
                    Members =
                    [
                        new DuplicateGroupMemberRecord { FaceId = keep.Faces[0].Id, FileId = keep.Id, Decision = DuplicateGroupMemberDecision.Retained, ScoreJson = "{}", Reason = "retained" },
                        new DuplicateGroupMemberRecord { FaceId = drop.Faces[0].Id, FileId = drop.Id, Decision = DuplicateGroupMemberDecision.QuarantineCandidate, ScoreJson = "{}", Reason = "duplicate" }
                    ]
                }
            ]
        }, token);
        var query = new FontManagementQuery(fixture.Repository);
        var request = new FontReportQuery(1, 10, batch.Id, null, null, null, null, null);
        async Task<FontReportItemDto> ReadRowAsync() => Assert.Single((await query.GetReportsAsync(request, token)).Items);

        // A whole-file replacement row needs no page evidence, so a page returns the row it was built as.
        var row = await ReadRowAsync();
        Assert.NotNull(row.Replacement);
        Assert.Same(row, await ReadRowAsync());

        var metadata = await ReadMetadataKeyAsync(fixture, batch.Id, token);
        clock.Advance(SqliteFontRepository.ReportMetadataIdleLifetime);
        Assert.True(await IsCollectedAsync(metadata));
        var rebuilt = await ReadRowAsync();
        Assert.NotSame(row, rebuilt);
        Assert.Equal(row.FileIds, rebuilt.FileIds);
    }

    private static async Task<AnalysisBatch> PublishPairReportAsync(SqliteRepositoryFixture fixture, CancellationToken token)
    {
        var generation = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
        var collection = CreateFile("collection.ttc", "Shared");
        await fixture.Repository.WriteInventoryAsync(generation,
        [
            collection with
            {
                Faces =
                [
                    collection.Faces[0] with { NameRecords = [new OpenTypeNameRecord(3, 1, 0x409, 6, "Collection-Primary")] },
                    collection.Faces[0] with { FaceIndex = 1 }
                ]
            },
            CreateFile("copy.ttf", "Shared"),
            CreateFile("other.ttf", "Other")
        ], token);
        var inventory = await fixture.Repository.LoadInventoryAsync(generation, token);
        var primary = inventory[0].Faces[0];
        return await fixture.Repository.PublishAnalysisAsync(new AnalysisBatch
        {
            GenerationId = generation,
            Status = AnalysisBatchStatus.Complete,
            SummaryJson = JsonSerializer.Serialize(new
            {
                faceScores = new[]
                {
                    // The persisted summary reader accepts case-insensitive property names and numeric strings.
                    new { FACEID = primary.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), RetentionScore = 56, ScoreJson = "{\"names\":12}", VerificationJson = "{}" }
                }
            }),
            Relations =
            [
                new FontRelationRecord
                {
                    LeftFaceId = primary.Id,
                    RightFaceId = inventory[1].Faces[0].Id,
                    RelationshipKind = FontRelationshipKind.VersionConflict,
                    EvidenceVersion = 3,
                    EvidenceJson = "{\"evidenceKeys\":[\"name-sharing\"],\"leftDiagnostic\":\"incomplete comparison\"}"
                },
                new FontRelationRecord
                {
                    LeftFaceId = inventory[0].Faces[1].Id,
                    RightFaceId = inventory[2].Faces[0].Id,
                    RelationshipKind = FontRelationshipKind.PostScriptNameConflict,
                    EvidenceJson = "{}"
                }
            ]
        }, token);
    }

    private static async Task<AnalysisBatch> PublishSingleFileReportAsync(SqliteRepositoryFixture fixture, CancellationToken token)
    {
        var generation = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
        await fixture.Repository.WriteInventoryAsync(generation, [CreateFile("new.ttf", "New")], token);
        return await fixture.Repository.PublishAnalysisAsync(new AnalysisBatch
        {
            GenerationId = generation,
            Status = AnalysisBatchStatus.Complete,
            SummaryJson = "{\"faceScores\":[]}"
        }, token);
    }

    private static void AssertSelectedPair(FontReportItemDto row)
    {
        Assert.Equal(FontReportAction.Conflict, row.Action);
        var pair = Assert.IsType<PairEvidenceDto>(row.PairEvidence);
        Assert.Equal(FontRelationshipKind.VersionConflict, pair.RelationshipKind);
        Assert.Equal(["name-sharing"], pair.EvidenceKeys);
        Assert.Equal(["Shared"], pair.SharedNames);
        Assert.Equal("Collection-Primary", pair.LeftFace?.PostScriptName);
        Assert.Equal("incomplete comparison", pair.LeftDiagnostic);
        Assert.Contains(pair.CollectionFaceImpact, impact => impact.OtherFaceCount == 1);
        var score = Assert.Single(row.Scores);
        Assert.Equal(56, score.RetentionScore);
        Assert.Equal(12, score.Components.Names);
    }

    private static async Task<WeakReference> ReadMetadataKeyAsync(SqliteRepositoryFixture fixture, long batchId, CancellationToken token)
        => new(await ((IFontManagementReader)fixture.Repository).ReadReportAsync(batchId, snapshot => Task.FromResult(snapshot?.MetadataKey), token));

    // Kept out of line so that no caller frame holds the targets it compares.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool SameTarget(WeakReference expected, WeakReference actual)
        => expected.Target is { } target && ReferenceEquals(target, actual.Target);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsAliveAfterCollection(WeakReference reference)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        return reference.IsAlive;
    }

    // The release runs when the clock fires its timer and may finish on another thread.
    private static async Task<bool> IsCollectedAsync(WeakReference reference)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (!IsAliveAfterCollection(reference))
            {
                return true;
            }

            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        return false;
    }

    /// <summary>A clock that moves only when told to, firing each timer that falls due on the way.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];
        private long _now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _now);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            var target = GetTimestamp() + delta.Ticks;
            while (NextDue(target) is { } timer)
            {
                timer.Fire();
            }

            Interlocked.Exchange(ref _now, target);
        }

        private ManualTimer? NextDue(long target)
        {
            lock (_timers)
            {
                var timer = _timers.Where(candidate => candidate.Due <= target).MinBy(candidate => candidate.Due);
                if (timer is not null)
                {
                    _timers.Remove(timer);
                    Interlocked.Exchange(ref _now, timer.Due);
                }

                return timer;
            }
        }

        private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state) : ITimer
        {
            public long Due { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock._timers)
                {
                    clock._timers.Remove(this);
                    if (dueTime != Timeout.InfiniteTimeSpan)
                    {
                        Due = clock.GetTimestamp() + dueTime.Ticks;
                        clock._timers.Add(this);
                    }
                }

                return true;
            }

            public void Fire() => callback(state);

            public void Dispose() => Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
