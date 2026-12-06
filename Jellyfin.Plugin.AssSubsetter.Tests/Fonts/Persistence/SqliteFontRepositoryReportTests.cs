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
        var reads = new List<(string Sql, int Rows)>();
        using var queries = new EfQueryListener(fixture.Database.DatabasePath,
            onCommand: command => commands.Add(command.CommandText),
            onRowsRead: (command, rows) => reads.Add((command.CommandText, rows)));
        var query = new FontManagementQuery(fixture.Repository);

        var emptyPage = await query.GetReportsAsync(new FontReportQuery(3, 1, batch.Id, null, null, null, null, null), token);

        Assert.Equal(2, emptyPage.TotalCount);
        Assert.Empty(emptyPage.Items);
        Assert.DoesNotContain(commands, sql => sql.Contains("\"evidence_json\"", StringComparison.Ordinal)
            || sql.Contains("\"summary_json\"", StringComparison.Ordinal)
            || sql.Contains("\"score_json\"", StringComparison.Ordinal)
            || sql.Contains("\"face_name\"", StringComparison.Ordinal)
            || sql.Contains("\"face_name_evidence\"", StringComparison.Ordinal));

        // The empty page kept the report metadata, so each later read costs only the evidence of its own rows.
        async Task<(IReadOnlyList<FontReportItemDto> Items, int Queries, int Rows, int ScoreRows)> ReadPageAsync(int pageSize)
        {
            commands.Clear();
            reads.Clear();
            var before = queries.Count;
            var page = await query.GetReportsAsync(new FontReportQuery(1, pageSize, batch.Id, null, null, null, null, null), token);
            Assert.Equal(2, page.TotalCount);
            Assert.InRange(commands.Count(sql => sql.Contains("face_name", StringComparison.Ordinal)), 1, 2);
            Assert.DoesNotContain(commands, sql => sql.Contains("\"font_path_alias\"", StringComparison.Ordinal)
                || sql.Contains("\"face_coverage\"", StringComparison.Ordinal));
            return (page.Items, queries.Count - before, reads.Sum(read => read.Rows),
                reads.Where(read => read.Sql.Contains("summary_json", StringComparison.Ordinal)).Sum(read => read.Rows));
        }

        var onePair = await ReadPageAsync(1);
        AssertSelectedPair(Assert.Single(onePair.Items));
        var bothPairs = await ReadPageAsync(2);
        Assert.Equal(2, bothPairs.Items.Count);

        // More rows on a page read more evidence rows, but not with more queries. The first page that shows a score
        // parses the report's score summary once; later pages of the same report take their scores from it.
        Assert.InRange(bothPairs.Queries, 1, onePair.Queries - 1);
        Assert.InRange(onePair.Rows - onePair.ScoreRows, 1, bothPairs.Rows - bothPairs.ScoreRows - 1);
        // Both score objects of the summary, plus the read that finds the end of the result.
        Assert.Equal(3, onePair.ScoreRows);
        Assert.Equal(0, bothPairs.ScoreRows);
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
    public async Task ReportMetadata_ShouldBeKeptWhileReadAndReloadedOnceIdle()
    {
        var clock = new ManualClock();
        await using var fixture = await SqliteRepositoryFixture.CreateAsync(timeProvider: clock);
        var token = TestContext.Current.CancellationToken;
        var batch = await PublishPairReportAsync(fixture, token);
        var half = SqliteFontRepository.ReportMetadataIdleLifetime / 2;
        var query = new FontManagementQuery(fixture.Repository);
        Task<(int Queries, string Json)> ReadAsync() => ReadReportCountingQueriesAsync(fixture, query, batch.Id, token);

        var cold = await ReadAsync();
        var warm = await ReadAsync();
        Assert.InRange(warm.Queries, 1, cold.Queries - 1);
        Assert.Equal(cold.Json, warm.Json);
        clock.Advance(half);
        Assert.InRange((await ReadAsync()).Queries, 1, warm.Queries);

        // The read halfway through keeps the metadata past the lifetime that began with the first read.
        clock.Advance(half);
        Assert.InRange((await ReadAsync()).Queries, 1, warm.Queries);

        // Once idle for a whole lifetime the metadata is read again, and the page it builds is the same.
        clock.Advance(SqliteFontRepository.ReportMetadataIdleLifetime);
        var reloaded = await ReadAsync();
        Assert.InRange(reloaded.Queries, warm.Queries + 1, cold.Queries);
        Assert.Equal(cold.Json, reloaded.Json);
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

        var query = new FontManagementQuery(fixture.Repository);

        await ReadReportCountingQueriesAsync(fixture, query, first.Id, token);
        clock.Advance(half);
        var current = await ReadReportCountingQueriesAsync(fixture, query, second.Id, token);

        // The first report's idle lifetime ends here; letting it go must not drop the report that replaced it.
        clock.Advance(half);
        var again = await ReadReportCountingQueriesAsync(fixture, query, second.Id, token);

        Assert.InRange(again.Queries, 1, current.Queries - 1);
        Assert.Equal(current.Json, again.Json);
    }

    [Fact]
    public async Task ReportMetadata_ShouldKeepSeveralRecentReportsAndReleaseTheLeastRecentlyRead()
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var first = await PublishPairReportAsync(fixture, token);
        var others = new List<long>();
        for (var index = 0; index < SqliteFontRepository.ReportMetadataCapacity; index++)
        {
            others.Add((await PublishSingleFileReportAsync(fixture, token)).Id);
        }

        var query = new FontManagementQuery(fixture.Repository);
        Task<(int Queries, string Json)> ReadAsync(long batchId) => ReadReportCountingQueriesAsync(fixture, query, batchId, token);

        var cold = await ReadAsync(first.Id);
        await ReadAsync(others[0]);
        // Looking at another report and back keeps both, including the scores the first one already parsed.
        var back = await ReadAsync(first.Id);
        Assert.InRange(back.Queries, 1, cold.Queries - 2);
        Assert.Equal(cold.Json, back.Json);

        // Once more reports were read than are kept, the least recently read one is read again in full.
        foreach (var other in others)
        {
            await ReadAsync(other);
        }

        var reloaded = await ReadAsync(first.Id);
        Assert.Equal(cold.Queries, reloaded.Queries);
        Assert.Equal(cold.Json, reloaded.Json);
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
                faceScores = new object[]
                {
                    // The persisted summary reader accepts case-insensitive property names and numeric strings.
                    new { FACEID = primary.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), RetentionScore = 56, ScoreJson = "{\"names\":12}", VerificationJson = "{}" },
                    // A face of the other pair only.
                    new { FaceId = inventory[2].Faces[0].Id, RetentionScore = 7, ScoreJson = "{}", VerificationJson = "{}" }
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

    // A read that reuses the kept report metadata issues fewer queries than one that has to load it again.
    private static async Task<(int Queries, string Json)> ReadReportCountingQueriesAsync(
        SqliteRepositoryFixture fixture, FontManagementQuery query, long batchId, CancellationToken token)
    {
        using var queries = new EfQueryListener(fixture.Database.DatabasePath);
        var page = await query.GetReportsAsync(new FontReportQuery(1, 10, batchId, null, null, null, null, null), token);
        return (queries.Count, JsonSerializer.Serialize(page));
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
