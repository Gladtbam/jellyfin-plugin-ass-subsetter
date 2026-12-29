using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Api;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Jellyfin.Plugin.AssSubsetter.Fonts.Scanning;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Persistence;

public sealed partial class SqliteFontRepositoryTests
{
    [Fact]
    public async Task PublishedAnalysisReuse_ShouldReadOneProjectionAndRebuildInvalidFaceScores()
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var fontRoot = Path.Join(fixture.RootPath, "fonts");
        Directory.CreateDirectory(fontRoot);
        using var scanner = new FontInventoryScanner(fixture.Repository,
            () => new FontDirectoryPolicyResolver(fontRoot, null, null, false),
            new PathPhysicalFileIdentityProvider(), NullLogger<FontInventoryScanner>.Instance);
        var initial = await scanner.StageAsync(cancellationToken: token);
        var published = await fixture.Repository.PublishAnalysisAsync(new AnalysisBatch
        {
            GenerationId = initial.GenerationId,
            Status = AnalysisBatchStatus.Complete,
            EvidenceVersion = FontDuplicateAnalyzer.CurrentEvidenceVersion,
            SummaryJson = "{\"faceScores\":[]}"
        }, token);

        (long? GenerationId, long? BatchId, int? EvidenceVersion, FontAnalysisInputSnapshot? Input) validated;
        using (var queries = new EfQueryListener(fixture.Database.DatabasePath))
        {
            validated = await fixture.Repository.GetPublishedAnalysisForReuseAsync(validateFaceScores: true, token);
            Assert.InRange(queries.Count, 1, 2);
        }

        Assert.Equal((initial.GenerationId, published.Id, published.EvidenceVersion, initial.Input), validated);
        List<string> commands = [];
        using (var queries = new EfQueryListener(fixture.Database.DatabasePath, onCommand: command => commands.Add(command.CommandText)))
        {
            Assert.Equal(validated, await fixture.Repository.GetPublishedAnalysisForReuseAsync(validateFaceScores: false, token));
            Assert.InRange(queries.Count, 1, 2);
        }

        // Only the validating read needs the summary document, which can be large.
        Assert.DoesNotContain(commands, sql => sql.Contains("summary_json", StringComparison.Ordinal));

        await using (var connection = await fixture.Database.OpenConnectionAsync(token))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE analysis_batch SET summary_json = '{\"faceScores\":[null]}' WHERE id = $id;";
            command.Parameters.AddWithValue("$id", published.Id);
            await command.ExecuteNonQueryAsync(token);
        }

        var repair = await scanner.StageAsync(cancellationToken: token);
        Assert.True(repair.HasChanges);
        Assert.NotEqual(initial.GenerationId, repair.GenerationId);
        Assert.Equal("analysis-missing", Assert.Single(repair.ChangeReasons));
    }

    [Theory]
    [InlineData("existing-key")]
    [InlineData(" existing-key ")]
    [InlineData("\t existing-key \r\n")]
    public async Task OperationLookup_ShouldNormalizeIdempotencyKey(string key)
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var saved = await fixture.Repository.CreateOperationRequestAsync(new OperationRequest
        {
            Kind = FontOperationKind.Analyze,
            Status = OperationRequestStatus.Pending,
            IdempotencyKey = "existing-key",
            RequestJson = "{}",
            CreatedUtc = DateTimeOffset.UnixEpoch
        }, CancellationToken.None);

        var loaded = await fixture.Repository.GetOperationRequestByIdempotencyKeyAsync(key, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Equal(saved.Id, loaded.Id);
        Assert.Equal("existing-key", loaded.IdempotencyKey);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(40)]
    public async Task InventoryQueries_ShouldRemainBoundedAndPreserveAllFaceEvidence(int fileCount)
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var generation = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], CancellationToken.None);
        FontFileRecord[] files =
        [
            .. Enumerable.Range(0, fileCount).Select(index => CreateFile($"file-{index:D3}.ttf", $"Family {index}") with { PathAliases = [$"alias-{index}.ttf"], Faces = [CreateFile("", $"Family {index}").Faces[0] with { UnicodeCoverage = [new UnicodeRange(0x20, 0x7e)] }, CreateFile("", $"Other {index}").Faces[0] with { FaceIndex = 1 }] })
        ];
        await fixture.Repository.WriteInventoryAsync(generation, files, CancellationToken.None);
        await fixture.Repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = generation, Status = AnalysisBatchStatus.Complete, SummaryJson = "{\"faceScores\":[]}" }, CancellationToken.None);

        // Only the reuse load reads coverage; the metadata load leaves it out.
        Assert.All(await fixture.Repository.LoadPublishedInventoryAsync(CancellationToken.None), file => Assert.All(file.Faces, face => Assert.Empty(face.UnicodeCoverage)));
        using var queries = new EfQueryListener(fixture.Database.DatabasePath);
        var actual = await fixture.Repository.LoadPublishedInventoryForReuseAsync(CancellationToken.None);
        Assert.Equal(fileCount, actual.Count);
        Assert.Equal(fileCount * 2, actual.Sum(file => file.Faces.Count));
        Assert.All(actual, file =>
        {
            Assert.Single(file.PathAliases);
            Assert.Equal([0, 1], file.Faces.Select(face => face.FaceIndex));
            Assert.Equal(new UnicodeRange(0x20, 0x7e), Assert.Single(file.Faces[0].UnicodeCoverage));
            Assert.Single(file.Faces[0].Names);
        });
        // Variation axes and named instances add one query each, however many Faces there are.
        Assert.InRange(queries.Count, 1, 9);
    }

    [Fact]
    public async Task PublishedFileEvidenceQuery_ShouldSeekRequestedPathsInThePublishedGeneration()
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var exactPath = Path.GetFullPath("exact.ttf");
        var mixedCasePath = Path.GetFullPath("Épreuve.ttf");
        var aliasPath = Path.GetFullPath("alias.ttf");
        var stagedOnlyPath = Path.GetFullPath("staged-only.ttf");
        var published = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
        await fixture.Repository.WriteInventoryAsync(published,
        [
            FileAt(exactPath, "published") with { PathAliases = [aliasPath] },
            FileAt(mixedCasePath, "mixed-case"),
            FileAt(Path.GetFullPath("unrelated.ttf"), "unrelated")
        ], token);
        await fixture.Repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = published, Status = AnalysisBatchStatus.Complete, SummaryJson = "{\"faceScores\":[]}" }, token);
        var staged = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
        await fixture.Repository.WriteInventoryAsync(staged, [FileAt(exactPath, "staged"), FileAt(stagedOnlyPath, "staged-only")], token);

        string? sql = null;
        (string Name, object Value)[] parameters = [];
        using var queries = new EfQueryListener(fixture.Database.DatabasePath, onCommand: command =>
        {
            sql = command.CommandText;
            parameters = [.. command.Parameters.Cast<DbParameter>().Select(parameter => (parameter.ParameterName, parameter.Value!))];
        });
        var actual = await fixture.Repository.LoadPublishedFileEvidenceByPathAsync(
            [exactPath, mixedCasePath.ToLowerInvariant(), aliasPath, stagedOnlyPath], token);

        Assert.Contains((exactPath, "published", published), actual);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(2, actual.Count);
            Assert.Contains((mixedCasePath, "mixed-case", published), actual);
        }
        else
        {
            Assert.Single(actual);
        }

        Assert.Equal(1, queries.Count);
        Assert.NotNull(sql);
        Assert.DoesNotContain("font_face", sql, StringComparison.OrdinalIgnoreCase);
        var plans = await ExplainAsync(fixture, sql, parameters, token);
        Assert.Contains(plans, plan => plan.Contains("generation_id=? AND normalized_path=?", StringComparison.OrdinalIgnoreCase));

        static FontFileRecord FileAt(string path, string identity) => CreateFile(path, identity) with
        {
            NormalizedPath = OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path,
            PhysicalIdentity = identity
        };
    }


    [Theory]
    [InlineData(1)]
    [InlineData(40)]
    public async Task RuntimeQueries_ShouldJoinFaceEvidenceAndRemainBounded(int fileCount)
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var generation = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], CancellationToken.None);
        FontFileRecord[] files =
        [
            .. Enumerable.Range(0, fileCount).Select(index => CreateFile($"file-{index:D3}.ttf", $"Family {index}") with { Faces = [CreateFile("", $"Family {index}").Faces[0] with { NameRecords = [new OpenTypeNameRecord(3, 1, 0x409, 1, $"Family {index}")], UnicodeCoverage = [new UnicodeRange(0x20, 0x7e)] }, CreateFile("", $"Other {index}").Faces[0] with { FaceIndex = 1 }] })
        ];
        await fixture.Repository.WriteInventoryAsync(generation, files, CancellationToken.None);
        await fixture.Repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = generation, Status = AnalysisBatchStatus.Complete, SummaryJson = "{\"faceScores\":[]}" }, CancellationToken.None);
        using var queries = new EfQueryListener(fixture.Database.DatabasePath);

        var faces = await fixture.Repository.LoadPublishedRuntimeFacesAsync(CancellationToken.None);

        Assert.Equal(fileCount * 2, faces.Count);
        for (var index = 0; index < fileCount; index++)
        {
            Assert.Equal($"Family {index}", Assert.Single(faces[index * 2].Names));
            Assert.Equal($"Family {index}", Assert.Single(faces[index * 2].NameRecords).Value);
            Assert.Equal(new UnicodeRange(0x20, 0x7e), Assert.Single(faces[index * 2].UnicodeCoverage));
            Assert.Equal($"Other {index}", Assert.Single(faces[(index * 2) + 1].Names));
            Assert.Empty(faces[(index * 2) + 1].NameRecords);
            Assert.Empty(faces[(index * 2) + 1].UnicodeCoverage);
        }

        // Variation axes and named instances add one query each, however many Faces there are.
        Assert.InRange(queries.Count, 1, 5);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InventoryReadSnapshot_ShouldSurviveConcurrentPublicationAndPruning(bool runtime)
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var oldGeneration = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], CancellationToken.None);
        var original = CreateFile("old.ttf", "Old") with
        {
            PathAliases = ["old-alias.ttf"],
            Faces = [CreateFile("", "Old").Faces[0] with
            {
                NameRecords = [new OpenTypeNameRecord(3, 1, 0x409, 1, "Old")],
                UnicodeCoverage = [new UnicodeRange(0x20, 0x7e)]
            }]
        };
        await fixture.Repository.WriteInventoryAsync(oldGeneration, [original], CancellationToken.None);
        await fixture.Repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = oldGeneration, Status = AnalysisBatchStatus.Complete, SummaryJson = "{\"faceScores\":[]}" }, CancellationToken.None);
        var newGeneration = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], CancellationToken.None);
        await fixture.Repository.WriteInventoryAsync(newGeneration, [CreateFile("new.ttf", "New")], CancellationToken.None);
        using var queries = new EfQueryListener(fixture.Database.DatabasePath, () =>
        {
            fixture.Repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = newGeneration, Status = AnalysisBatchStatus.Complete, SummaryJson = "{\"faceScores\":[]}" }, CancellationToken.None).GetAwaiter().GetResult();
            Assert.Equal(1, fixture.Repository.PruneAnalysisBatchesAsync(1, CancellationToken.None).GetAwaiter().GetResult());
            Assert.Equal(1, fixture.Repository.PruneObsoleteGenerationsAsync(1, DateTimeOffset.MaxValue, null, CancellationToken.None).GetAwaiter().GetResult());
        });
        if (runtime)
        {
            var face = Assert.Single(await fixture.Repository.LoadPublishedRuntimeFacesAsync(CancellationToken.None));
            Assert.Equal("old.ttf", face.Path);
            Assert.Equal(Convert.ToHexString(original.Sha256.Span), face.ContentHash);
            Assert.Equal((original.Size, original.ModifiedUtc), (face.FileSize, face.FileModifiedUtc));
            Assert.Equal("Old", Assert.Single(face.Names));
            Assert.Equal("Old", Assert.Single(face.NameRecords).Value);
            Assert.Single(face.UnicodeCoverage);
        }
        else
        {
            var file = Assert.Single(await fixture.Repository.LoadPublishedInventoryForReuseAsync(CancellationToken.None));
            Assert.Equal(oldGeneration, file.GenerationId);
            Assert.Equal("old-alias.ttf", Assert.Single(file.PathAliases));
            var face = Assert.Single(file.Faces);
            Assert.Equal("Old", Assert.Single(face.Names));
            Assert.Equal("Old", Assert.Single(face.NameRecords).Value);
            Assert.Single(face.UnicodeCoverage);
        }

        Assert.Equal(newGeneration, (await fixture.Repository.GetDatabaseHealthAsync(CancellationToken.None)).PublishedGenerationId);
        Assert.Empty(await fixture.Repository.LoadInventoryAsync(oldGeneration, CancellationToken.None));
    }

    [Fact]
    public async Task HistoryPages_ShouldAcceptOffsetsBeyondInt32WithoutWrapping()
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var generation = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], CancellationToken.None);
        await fixture.Repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = generation, Status = AnalysisBatchStatus.Complete, SummaryJson = "{\"faceScores\":[]}" }, CancellationToken.None);
        var summaries = await fixture.Repository.LoadAnalysisSummaryPageAsync((long)int.MaxValue + 1, 10, CancellationToken.None);
        Assert.Equal(1, summaries.TotalCount);
        Assert.Empty(summaries.Items);
        Assert.Empty((await fixture.Repository.LoadQuarantineItemPageAsync(long.MaxValue, 10, new HashSet<QuarantineItemStatus> { QuarantineItemStatus.Quarantined }, false, CancellationToken.None)).Items);
    }


    [Fact]
    public async Task Overview_ShouldCountPublishedInventoryAndDistinctCandidatesWithoutLoadingEvidence()
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var query = new FontManagementQuery(fixture.Repository);
        var empty = await query.GetOverviewAsync(token);
        Assert.Equal(0, empty.PublishedFileCount);
        Assert.Equal(0, empty.PublishedFaceCount);

        var published = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
        var collection = CreateFile("collection.ttc", "Collection");
        var copy = CreateFile("copy.ttc", "Collection");
        await fixture.Repository.WriteInventoryAsync(published,
        [
            collection with { Faces = [collection.Faces[0], collection.Faces[0] with { FaceIndex = 1 }] },
            copy with { Faces = [copy.Faces[0], copy.Faces[0] with { FaceIndex = 1 }] },
            CreateFile("unreadable.ttf", "Unreadable") with { Faces = [] }
        ], token);
        var files = await fixture.Repository.LoadInventoryAsync(published, token);
        var retained = files.Single(file => file.Path == collection.Path);
        var candidate = files.Single(file => file.Path == copy.Path);
        await fixture.Repository.PublishAnalysisAsync(new AnalysisBatch
        {
            GenerationId = published,
            Status = AnalysisBatchStatus.Complete,
            SummaryJson = "{\"faceScores\":[]}",
            ReclaimableBytes = candidate.Size,
            Groups =
            [
                .. Enumerable.Range(0, 2).Select(index => new DuplicateGroupRecord
                {
                    RetainedFaceId = retained.Faces[index].Id,
                    EvidenceJson = "{}",
                    Members =
                    [
                        new DuplicateGroupMemberRecord { FileId = retained.Id, FaceId = retained.Faces[index].Id, Decision = DuplicateGroupMemberDecision.Retained, ScoreJson = "{}", Reason = "retained" },
                        new DuplicateGroupMemberRecord { FileId = candidate.Id, FaceId = candidate.Faces[index].Id, Decision = DuplicateGroupMemberDecision.QuarantineCandidate, ScoreJson = "{}", Reason = "candidate" }
                    ]
                })
            ]
        }, token);
        var staged = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
        await fixture.Repository.WriteInventoryAsync(staged, [CreateFile("staged.ttf", "Staged")], token);

        var commands = new List<string>();
        using var queries = new EfQueryListener(fixture.Database.DatabasePath, onCommand: command => commands.Add(command.CommandText));

        var overview = await query.GetOverviewAsync(token);

        Assert.Equal(published, overview.PublishedGenerationId);
        Assert.Equal(3, overview.PublishedFileCount);
        Assert.Equal(4, overview.PublishedFaceCount);
        Assert.Equal(2, overview.LatestAnalysis!.GroupCount);
        Assert.Equal(1, overview.EligibleQuarantineCount);
        Assert.Equal(candidate.Size, overview.ReclaimableBytes);
        var history = await query.GetAnalysisBatchesAsync(1, 1, token);
        Assert.Equal(2, Assert.Single(history.Items).GroupCount);
        Assert.DoesNotContain(commands, sql => sql.Contains("face_detail", StringComparison.Ordinal));
        Assert.DoesNotContain(commands, sql => sql.Contains("\"summary_json\"", StringComparison.Ordinal)
            || sql.Contains("\"evidence_json\"", StringComparison.Ordinal) || sql.Contains("\"score_json\"", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnalysisHistory_ShouldReadCurrentStateOnceWithoutReloadingLatestReport(bool checkPolicy)
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var policy = new FontDirectoryPolicyResolver(fixture.RootPath, null, null, false);
        var input = FontInventoryInputComparer.Capture([], policy, PhysicalFontAnalysisEvidenceSource.AnalysisCompatibilityKey);
        for (var index = 0; index < 3; index++)
        {
            var generation = await fixture.Repository.BeginGenerationAsync(input, [], token);
            await fixture.Repository.PublishAnalysisAsync(new AnalysisBatch
            {
                GenerationId = generation,
                Status = AnalysisBatchStatus.Complete,
                EvidenceVersion = FontDuplicateAnalyzer.CurrentEvidenceVersion,
                CompletedUtc = DateTimeOffset.UnixEpoch.AddDays(index),
                SummaryJson = "{\"faceScores\":[]}"
            }, token);
        }

        var query = new FontManagementQuery(fixture.Repository, checkPolicy ? () => policy : null);
        int oneItemQueries;
        using (var queries = new EfQueryListener(fixture.Database.DatabasePath))
        {
            Assert.Single((await query.GetAnalysisBatchesAsync(1, 1, token)).Items);
            oneItemQueries = queries.Count;
        }

        var commands = new List<string>();
        using var threeItems = new EfQueryListener(fixture.Database.DatabasePath, onCommand: command => commands.Add(command.CommandText));
        var page = await query.GetAnalysisBatchesAsync(1, 3, token);

        Assert.Equal(3, page.TotalCount);
        Assert.True(page.Items[0].IsCurrent);
        Assert.All(page.Items.Skip(1), item =>
        {
            Assert.False(item.IsCurrent);
            Assert.Equal(["generation-superseded", "analysis-superseded"], item.StaleReasons);
        });
        Assert.DoesNotContain(commands, sql => sql.Contains("FROM \"font_relation\"", StringComparison.Ordinal)
            || sql.Contains("FROM \"group_member\"", StringComparison.Ordinal));
        // The published state is read once per page, so a longer page costs no extra queries.
        Assert.InRange(threeItems.Count, 1, oneItemQueries);
    }

    [Fact]
    public async Task DuplicateGroupDetail_ShouldScopeDetailToItsOwnGroup()
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var generation = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
        var collection = CreateFile("collection.ttc", "Collection");
        await fixture.Repository.WriteInventoryAsync(generation,
        [
            collection with { Faces = [collection.Faces[0], collection.Faces[0] with { FaceIndex = 1 }] },
            CreateFile("copy.ttf", "Collection"),
            CreateFile("other.ttf", "Other")
        ], token);
        var inventory = await fixture.Repository.LoadInventoryAsync(generation, token);
        var retained = inventory[0];
        var duplicate = inventory[1];
        var unrelated = inventory[2];
        var report = await fixture.Repository.PublishAnalysisAsync(new AnalysisBatch
        {
            GenerationId = generation,
            Status = AnalysisBatchStatus.Complete,
            SummaryJson = "{\"faceScores\":[]}",
            Groups =
            [
                new DuplicateGroupRecord
                {
                    RetainedFaceId = unrelated.Faces[0].Id,
                    EvidenceJson = "{}",
                    ReclaimableBytes = 100,
                    Members = [GroupMember(unrelated, DuplicateGroupMemberDecision.Retained)]
                },
                new DuplicateGroupRecord
                {
                    RetainedFaceId = retained.Faces[0].Id,
                    EvidenceJson = "{}",
                    ReclaimableBytes = 20,
                    Members = [GroupMember(retained, DuplicateGroupMemberDecision.Retained), GroupMember(duplicate, DuplicateGroupMemberDecision.QuarantineCandidate)]
                }
            ],
            Relations =
            [
                new FontRelationRecord { LeftFaceId = retained.Faces[0].Id, RightFaceId = duplicate.Faces[0].Id, EvidenceJson = "{}" },
                new FontRelationRecord { LeftFaceId = duplicate.Faces[0].Id, RightFaceId = unrelated.Faces[0].Id, EvidenceJson = "{}" }
            ]
        }, token);

        var commands = new List<string>();
        using var queries = new EfQueryListener(fixture.Database.DatabasePath, onCommand: command => commands.Add(command.CommandText));
        var query = new FontManagementQuery(fixture.Repository);
        var selected = Assert.Single((await fixture.Repository.GetAnalysisBatchAsync(report.Id, token))!.Groups, group => group.ReclaimableBytes == 20);

        commands.Clear();
        var detail = await query.GetGroupDetailAsync(report.Id, selected.Id, token);

        Assert.NotNull(detail);
        var pair = Assert.Single(detail.Pairs);
        Assert.Equal(retained.Faces[0].Id, pair.LeftFaceId);
        Assert.Equal(duplicate.Faces[0].Id, pair.RightFaceId);
        Assert.Contains(pair.CollectionFaceImpact, impact => impact.OtherFaceCount == 1);
        Assert.Contains(commands, sql => sql.Contains("\"font_relation\"", StringComparison.Ordinal)
            && sql.Contains("\"group_member\"", StringComparison.Ordinal));
        Assert.Contains(commands, sql => sql.Contains("\"font_file\"", StringComparison.Ordinal)
            && sql.Contains("\"group_member\"", StringComparison.Ordinal));
        Assert.Null(await query.GetGroupDetailAsync(report.Id + 1, selected.Id, token));
    }

    private static DuplicateGroupMemberRecord GroupMember(FontFileRecord file, DuplicateGroupMemberDecision decision)
        => new() { FaceId = file.Faces[0].Id, FileId = file.Id, Decision = decision, ScoreJson = "{}", Reason = decision.ToString() };

    [Fact]
    public async Task AnalysisPage_ShouldFindGroupMembersByIndexWithoutScanningHistory()
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var publishedBatches = new List<long>();
        for (var index = 0; index < 2; index++)
        {
            var generation = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
            await fixture.Repository.WriteInventoryAsync(generation,
                [CreateFile($"font-{index}-a.ttf", "Family A"), CreateFile($"font-{index}-b.ttf", "Family B")], token);
            var files = await fixture.Repository.LoadInventoryAsync(generation, token);
            var batch = await fixture.Repository.PublishAnalysisAsync(new AnalysisBatch
            {
                GenerationId = generation,
                Status = AnalysisBatchStatus.Complete,
                CompletedUtc = DateTimeOffset.UnixEpoch.AddDays(index),
                SummaryJson = "{\"faceScores\":[]}",
                Groups =
                [
                    .. files.Select(file => new DuplicateGroupRecord
                    {
                        RetainedFaceId = file.Faces[0].Id,
                        EvidenceJson = "{}",
                        Members = [new DuplicateGroupMemberRecord { FaceId = file.Faces[0].Id, FileId = file.Id, ScoreJson = "{}", Reason = file.Path }]
                    })
                ]
            }, token);
            publishedBatches.Add(batch.Id);
        }

        string? memberSql = null;
        (string Name, object Value)[] parameters = [];
        using var queries = new EfQueryListener(fixture.Database.DatabasePath, onCommand: command =>
        {
            if (command.CommandText.Contains("FROM \"group_member\"", StringComparison.Ordinal))
            {
                memberSql = command.CommandText;
                parameters = [.. command.Parameters.Cast<DbParameter>().Select(parameter => (parameter.ParameterName, parameter.Value!))];
            }
        });

        var newest = await fixture.Repository.GetAnalysisBatchAsync(publishedBatches[1], token);
        Assert.NotNull(newest);
        Assert.Collection(newest.Groups,
            group => Assert.Equal("font-1-a.ttf", Assert.Single(group.Members).Reason),
            group => Assert.Equal("font-1-b.ttf", Assert.Single(group.Members).Reason));
        Assert.NotNull(memberSql);
        var plans = await ExplainAsync(fixture, memberSql, parameters, token);
        Assert.DoesNotContain(plans, plan => plan.Contains("CORRELATED", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(plans, plan => plan.StartsWith("SEARCH ", StringComparison.Ordinal)
            && plan.Contains("(duplicate_group_id=?)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task QuarantinePageCount_ShouldRankHistoryWithoutCorrelatedScans()
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var request = await fixture.Repository.CreateOperationRequestAsync(new OperationRequest
        {
            Kind = FontOperationKind.Quarantine, Status = OperationRequestStatus.Complete,
            IdempotencyKey = "quarantine-count-plan", RequestJson = "{}", CreatedUtc = DateTimeOffset.UnixEpoch
        }, CancellationToken.None);
        var batch = await fixture.Repository.SaveMaintenanceBatchAsync(new MaintenanceBatch
        {
            OperationRequestId = request.Id, Kind = FontOperationKind.Quarantine,
            Status = MaintenanceBatchStatus.Complete, StartedUtc = DateTimeOffset.UnixEpoch, SummaryJson = "{}"
        }, CancellationToken.None);
        await fixture.Repository.UpdateMaintenanceBatchAsync(batch with
        {
            Items =
            [
                .. Enumerable.Range(1, 40).Select(index => new QuarantineItemRecord
                {
                    FileId = index,
                    SourcePath = $"source-{index}.ttf",
                    StagingPath = $"staging-{index}.ttf",
                    QuarantinePath = $"quarantine-{index}.ttf",
                    Sha256 = new byte[] { 1 },
                    Status = QuarantineItemStatus.Quarantined
                })
            ]
        }, CancellationToken.None);
        string? countSql = null;
        (string Name, object Value)[] parameters = [];
        using var queries = new EfQueryListener(fixture.Database.DatabasePath, onCommand: command =>
        {
            if (command.CommandText.Contains("COUNT(", StringComparison.OrdinalIgnoreCase))
            {
                countSql = command.CommandText;
                parameters = [.. command.Parameters.Cast<DbParameter>().Select(parameter => (parameter.ParameterName, parameter.Value!))];
            }
        });
        var page = await fixture.Repository.LoadQuarantineItemPageAsync(0, 10,
            new HashSet<QuarantineItemStatus> { QuarantineItemStatus.Quarantined }, false, CancellationToken.None);
        Assert.Equal(40, page.TotalCount);
        Assert.Equal(10, page.Items.Count);
        Assert.NotNull(countSql);
        var plans = await ExplainAsync(fixture, countSql, parameters, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(plans, plan => plan.Contains("CORRELATED", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task QuarantinePage_ShouldKeepOlderRowsThatStillHoldACopyAndReadPageAndTotalInOneQuery()
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var held = DateTimeOffset.UnixEpoch.AddDays(1);
        // Older rows first: a later failure or no-op for the same path must not hide a copy only the older row can restore.
        var olderCopy = await AddQuarantineItemAsync(fixture, "older", 1, "a.ttf", QuarantineItemStatus.Quarantined, held, token);
        var olderFailure = await AddQuarantineItemAsync(fixture, "older-failure", 3, "c.ttf", QuarantineItemStatus.FailedIo, null, token);
        var failedRestore = await AddQuarantineItemAsync(fixture, "failed-restore", 4, "d.ttf", QuarantineItemStatus.DestinationOccupied, held, token);
        var laterDrift = await AddQuarantineItemAsync(fixture, "later-drift", 1, "a.ttf", QuarantineItemStatus.EvidenceDrift, null, token);
        var laterCopy = await AddQuarantineItemAsync(fixture, "later-copy", 3, "c.ttf", QuarantineItemStatus.Quarantined, held, token);
        var laterFailure = await AddQuarantineItemAsync(fixture, "later-failure", 4, "d.ttf", QuarantineItemStatus.FailedVerification, null, token);
        var commands = new List<string>();
        using var queries = new EfQueryListener(fixture.Database.DatabasePath, onCommand: command => commands.Add(command.CommandText));
        var query = new FontManagementQuery(fixture.Repository);

        var quarantined = await query.GetQuarantineItemsPageAsync(1, 50, "quarantined", token);
        var pageQueries = commands.Count(sql => sql.Contains("quarantine_item", StringComparison.Ordinal));
        var failed = await query.GetQuarantineItemsPageAsync(1, 50, "failed", token);
        var pastEnd = await query.GetQuarantineItemsPageAsync(3, 1, "quarantined", token);

        Assert.Equal([laterCopy, olderCopy], quarantined.Items.Select(item => item.MaintenanceBatchId));
        Assert.Equal(2, quarantined.TotalCount);
        Assert.All(quarantined.Items, item => Assert.True(item.CanRestore));
        Assert.Equal(1, pageQueries);
        Assert.Equal([laterFailure, laterDrift, failedRestore], failed.Items.Select(item => item.MaintenanceBatchId));
        Assert.DoesNotContain(olderFailure, failed.Items.Select(item => item.MaintenanceBatchId));
        Assert.All(failed.Items, item => Assert.False(item.CanRestore));
        Assert.Empty(pastEnd.Items);
        Assert.Equal(2, pastEnd.TotalCount);
    }

    [Fact]
    public async Task ActiveQuarantineFiles_ShouldIncludeHeldCopiesWorkInProgressAndQueuedSelections()
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var held = DateTimeOffset.UnixEpoch.AddDays(1);
        await AddQuarantineItemAsync(fixture, "quarantined", 1, "1.ttf", QuarantineItemStatus.Quarantined, held, token);
        await AddQuarantineItemAsync(fixture, "restored", 2, "2.ttf", QuarantineItemStatus.Restored, held, token);
        await AddQuarantineItemAsync(fixture, "failed", 3, "3.ttf", QuarantineItemStatus.FailedIo, null, token);
        await AddQuarantineItemAsync(fixture, "failed-restore", 4, "4.ttf", QuarantineItemStatus.DestinationOccupied, held, token);
        await AddQuarantineItemAsync(fixture, "pending", 5, "5.ttf", QuarantineItemStatus.Pending, null, token, OperationRequestStatus.Running);
        await AddQuarantineItemAsync(fixture, "purged", 10, "10.ttf", QuarantineItemStatus.Purged, held, token);
        await AddRequestAsync("queued", FontOperationKind.Quarantine, OperationRequestStatus.Pending, "{\"batchId\":1,\"selectedFileIds\":[6]}");
        await AddRequestAsync("finished", FontOperationKind.Quarantine, OperationRequestStatus.Complete, "{\"batchId\":1,\"selectedFileIds\":[7]}");
        await AddRequestAsync("restore", FontOperationKind.Restore, OperationRequestStatus.Pending, "{\"batchId\":1,\"selectedFileIds\":[8]}");
        await AddRequestAsync("running", FontOperationKind.Quarantine, OperationRequestStatus.Running, "{\"batchId\":1,\"selectedFileIds\":[9]}");
        await AddRequestAsync("unreadable", FontOperationKind.Quarantine, OperationRequestStatus.Pending, "not json");

        var active = await fixture.Repository.LoadActiveQuarantineFileIdsAsync([10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 1], token);

        Assert.Equal([1L, 4L, 5L, 6L, 9L], active);
        Assert.Empty(await fixture.Repository.LoadActiveQuarantineFileIdsAsync([], token));

        Task AddRequestAsync(string key, FontOperationKind kind, OperationRequestStatus status, string json)
            => fixture.Repository.CreateOperationRequestAsync(new OperationRequest
            {
                Kind = kind, Status = status, IdempotencyKey = key, RequestJson = json, CreatedUtc = DateTimeOffset.UnixEpoch
            }, token);
    }

    [Fact]
    public async Task ActiveQuarantineFiles_ShouldNotHoldAnotherFileThatTookAnImportedIdentifier()
    {
        // A rebuilt catalog numbers its files from 1 again, while items imported from manifests keep their old identifiers.
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var generation = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
        await fixture.Repository.WriteInventoryAsync(generation, [CreateFile("unrelated.ttf", "Unrelated"), CreateFile("quarantined.ttf", "Quarantined")], token);
        var held = DateTimeOffset.UnixEpoch.AddDays(1);
        await AddQuarantineItemAsync(fixture, "imported", 1, "from-the-old-catalog.ttf", QuarantineItemStatus.Quarantined, held, token);
        await AddQuarantineItemAsync(fixture, "current", 2, "quarantined.ttf", QuarantineItemStatus.Quarantined, held, token);

        Assert.Equal([2L], await fixture.Repository.LoadActiveQuarantineFileIdsAsync([1, 2], token));
    }

    [Fact]
    public async Task CandidateReads_ShouldAcceptMoreFilesThanSqliteAcceptsParameters()
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        const int Count = 33_000;
        var generation = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
        await fixture.Repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = generation, Status = AnalysisBatchStatus.Complete, SummaryJson = "{\"faceScores\":[]}" }, token);
        long[] many = [.. Enumerable.Range(1, Count).Select(id => (long)id)];
        await fixture.Repository.CreateOperationRequestAsync(new OperationRequest
        {
            Kind = FontOperationKind.Quarantine,
            Status = OperationRequestStatus.Pending,
            IdempotencyKey = "large-selection",
            RequestJson = System.Text.Json.JsonSerializer.Serialize(new { batchId = 1, selectedFileIds = many }),
            CreatedUtc = DateTimeOffset.UnixEpoch
        }, token);

        Assert.Equal(0, (await fixture.Repository.GetLatestCompleteAnalysisSummaryAsync(token))!.Value.EligibleQuarantineCount);
        Assert.Empty(await fixture.Repository.LoadQuarantineCandidateFileIdsAsync(1, many, token));
    }

    [Theory]
    [InlineData(OperationRequestStatus.Cancelled)]
    [InlineData(OperationRequestStatus.Failed)]
    [InlineData(OperationRequestStatus.Complete)]
    public async Task ActiveQuarantineFiles_ShouldReleaseFilesLeftInProgressByARequestThatEnded(OperationRequestStatus ended)
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var held = DateTimeOffset.UnixEpoch.AddDays(1);
        // A cancelled quarantine, or one failed as interrupted at startup, leaves its items as they were; nothing resumes them.
        await AddQuarantineItemAsync(fixture, "ended-pending", 1, "1.ttf", QuarantineItemStatus.Pending, null, token, ended);
        await AddQuarantineItemAsync(fixture, "ended-staged", 2, "2.ttf", QuarantineItemStatus.Staged, null, token, ended);
        await AddQuarantineItemAsync(fixture, "ended-promoted", 3, "3.ttf", QuarantineItemStatus.Promoted, null, token, ended);
        await AddQuarantineItemAsync(fixture, "ended-cancelled", 4, "4.ttf", QuarantineItemStatus.Cancelled, null, token, ended);
        await AddQuarantineItemAsync(fixture, "ended-quarantined", 5, "5.ttf", QuarantineItemStatus.Quarantined, held, token, ended);
        await AddQuarantineItemAsync(fixture, "ended-restoring", 6, "6.ttf", QuarantineItemStatus.Restoring, held, token, ended);
        await AddQuarantineItemAsync(fixture, "running-pending", 7, "7.ttf", QuarantineItemStatus.Pending, null, token, OperationRequestStatus.Running);
        await AddQuarantineItemAsync(fixture, "queued-cancelled", 8, "8.ttf", QuarantineItemStatus.Cancelled, null, token, OperationRequestStatus.Pending);

        var active = await fixture.Repository.LoadActiveQuarantineFileIdsAsync([1, 2, 3, 4, 5, 6, 7, 8], token);

        Assert.Equal([5L, 6L, 7L, 8L], active);
    }

    [Fact]
    public async Task QuarantinePage_ShouldListItemsOfAnEndedRequestAsStoppedWithTheFailuresUntilANewerRowReplacesThem()
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var held = DateTimeOffset.UnixEpoch.AddDays(1);
        var waiting = await AddQuarantineItemAsync(fixture, "waiting", 1, "a.ttf", QuarantineItemStatus.Pending, null, token, OperationRequestStatus.Running);
        var cancelled = await AddQuarantineItemAsync(fixture, "cancelled", 2, "b.ttf", QuarantineItemStatus.Cancelled, null, token, OperationRequestStatus.Cancelled);
        await AddQuarantineItemAsync(fixture, "interrupted", 3, "c.ttf", QuarantineItemStatus.Pending, null, token, OperationRequestStatus.Failed);
        var failure = await AddQuarantineItemAsync(fixture, "failure", 4, "d.ttf", QuarantineItemStatus.FailedIo, null, token);
        // The file of the interrupted request was selected again and quarantined, so its stopped row is history.
        var requarantined = await AddQuarantineItemAsync(fixture, "requarantined", 3, "c.ttf", QuarantineItemStatus.Quarantined, held, token);
        var query = new FontManagementQuery(fixture.Repository);

        var pending = await query.GetQuarantineItemsPageAsync(1, 50, "pending", token);
        var failed = await query.GetQuarantineItemsPageAsync(1, 50, "failed", token);
        var quarantined = await query.GetQuarantineItemsPageAsync(1, 50, "quarantined", token);
        var pastEnd = await query.GetQuarantineItemsPageAsync(3, 1, "failed", token);

        Assert.Equal([waiting], pending.Items.Select(item => item.MaintenanceBatchId));
        Assert.False(Assert.Single(pending.Items).Stopped);
        Assert.Equal([failure, cancelled], failed.Items.Select(item => item.MaintenanceBatchId));
        Assert.Equal([false, true], failed.Items.Select(item => item.Stopped));
        Assert.Equal(2, failed.TotalCount);
        Assert.Equal([requarantined], quarantined.Items.Select(item => item.MaintenanceBatchId));
        Assert.Empty(pastEnd.Items);
        Assert.Equal(2, pastEnd.TotalCount);
    }

    [Fact]
    public async Task AnalysisSelectionReads_ShouldReadOnlyCandidatesAndCountOnlyFilesThatCanStillBeSelected()
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var generation = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
        await fixture.Repository.WriteInventoryAsync(generation, [CreateFile("keep.ttf", "Same"), CreateFile("copy.ttf", "Same"), CreateFile("other.ttf", "Same")], token);
        var inventory = await fixture.Repository.LoadInventoryAsync(generation, token);
        var report = await fixture.Repository.PublishAnalysisAsync(new AnalysisBatch
        {
            GenerationId = generation,
            Status = AnalysisBatchStatus.Complete,
            SummaryJson = "{\"faceScores\":[]}",
            Groups =
            [
                new DuplicateGroupRecord
                {
                    RetainedFaceId = inventory[0].Faces[0].Id,
                    EvidenceJson = "{}",
                    Members =
                    [
                        GroupMember(inventory[0], DuplicateGroupMemberDecision.Retained),
                        GroupMember(inventory[1], DuplicateGroupMemberDecision.QuarantineCandidate),
                        GroupMember(inventory[2], DuplicateGroupMemberDecision.QuarantineCandidate)
                    ]
                }
            ]
        }, token);
        long[] candidates = [inventory[1].Id, inventory[2].Id];

        Assert.Equal(candidates, await fixture.Repository.LoadQuarantineCandidateFileIdsAsync(report.Id, null, token));
        Assert.Equal([inventory[2].Id], await fixture.Repository.LoadQuarantineCandidateFileIdsAsync(report.Id, [inventory[0].Id, inventory[2].Id, 999], token));
        Assert.Empty(await fixture.Repository.LoadQuarantineCandidateFileIdsAsync(0, null, token));
        var summary = await fixture.Repository.GetAnalysisSummaryAsync(report.Id, token);
        Assert.Equal((report.Id, generation, 1), (summary!.Id, summary.GenerationId, summary.GroupCount));
        Assert.Null(await fixture.Repository.GetAnalysisSummaryAsync(0, token));
        Assert.Null(await fixture.Repository.GetAnalysisSummaryAsync(report.Id + 1, token));
        Assert.Equal(2, (await fixture.Repository.GetLatestCompleteAnalysisSummaryAsync(token))!.Value.EligibleQuarantineCount);

        await AddQuarantineItemAsync(fixture, "taken", inventory[1].Id, inventory[1].Path, QuarantineItemStatus.Quarantined, DateTimeOffset.UnixEpoch, token);

        Assert.Equal(1, (await fixture.Repository.GetLatestCompleteAnalysisSummaryAsync(token))!.Value.EligibleQuarantineCount);
    }

    [Fact]
    public async Task ActiveOperations_ShouldListBoundedNewestPendingAndRunningRequestsWithoutPayloads()
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var ids = new List<long>();
        foreach (var (kind, status) in new[]
        {
            (FontOperationKind.Analyze, OperationRequestStatus.Running),
            (FontOperationKind.Quarantine, OperationRequestStatus.Pending),
            (FontOperationKind.Purge, OperationRequestStatus.Complete),
            (FontOperationKind.Analyze, OperationRequestStatus.Pending),
            (FontOperationKind.Restore, OperationRequestStatus.Failed)
        })
        {
            ids.Add((await fixture.Repository.CreateOperationRequestAsync(new OperationRequest
            {
                Kind = kind, Status = status, IdempotencyKey = "active-" + ids.Count, RequestJson = "{\"selectedFileIds\":[1]}", CreatedUtc = DateTimeOffset.UnixEpoch
            }, token)).Id);
        }

        var all = await fixture.Repository.LoadActiveOperationRequestsAsync(null, 10, token);
        var analyze = await fixture.Repository.LoadActiveOperationRequestsAsync(new HashSet<FontOperationKind> { FontOperationKind.Analyze }, 1, token);

        Assert.Equal([ids[3], ids[1], ids[0]], all.Select(request => request.Id));
        Assert.All(all, request => Assert.Empty(request.RequestJson));
        Assert.Equal([ids[3]], analyze.Select(request => request.Id));
        Assert.Empty(await fixture.Repository.LoadActiveOperationRequestsAsync(new HashSet<FontOperationKind>(), 10, token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => fixture.Repository.LoadActiveOperationRequestsAsync(null, 0, token));
    }

    private static async Task<long> AddQuarantineItemAsync(
        SqliteRepositoryFixture fixture, string key, long fileId, string path, QuarantineItemStatus status, DateTimeOffset? quarantinedUtc, CancellationToken token,
        OperationRequestStatus requestStatus = OperationRequestStatus.Complete)
    {
        var request = await fixture.Repository.CreateOperationRequestAsync(new OperationRequest
        {
            Kind = FontOperationKind.Quarantine, Status = requestStatus,
            IdempotencyKey = "quarantine-item-" + key, RequestJson = "{}", CreatedUtc = DateTimeOffset.UnixEpoch
        }, token);
        var batch = await fixture.Repository.SaveMaintenanceBatchAsync(new MaintenanceBatch
        {
            OperationRequestId = request.Id, Kind = FontOperationKind.Quarantine,
            Status = MaintenanceBatchStatus.Complete, StartedUtc = DateTimeOffset.UnixEpoch, SummaryJson = "{}"
        }, token);
        await fixture.Repository.UpdateMaintenanceBatchAsync(batch with
        {
            Items =
            [
                new QuarantineItemRecord
                {
                    FileId = fileId, SourcePath = path, StagingPath = "staging-" + key, QuarantinePath = "quarantine-" + key,
                    Sha256 = new byte[] { 1 }, Status = status, QuarantinedUtc = quarantinedUtc
                }
            ]
        }, token);
        return batch.Id;
    }

    private static async Task<IReadOnlyList<string>> ExplainAsync(
        SqliteRepositoryFixture fixture,
        string sql,
        (string Name, object Value)[] parameters,
        CancellationToken token)
    {
        await using var connection = await fixture.Database.OpenConnectionAsync(token);
        await using var explain = connection.CreateCommand();
        explain.CommandText = "EXPLAIN QUERY PLAN " + sql;
        foreach (var parameter in parameters)
        {
            explain.Parameters.AddWithValue(parameter.Name, parameter.Value);
        }

        var plans = new List<string>();
        await using var reader = await explain.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            plans.Add(reader.GetString(3));
        }

        return plans;
    }

    [Fact]
    public async Task RuntimeScoreUpdate_ShouldScoreOnlyNamedFacesOfItsGenerationWithoutMaterializingIt()
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var otherGeneration = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
        await fixture.Repository.WriteInventoryAsync(otherGeneration, [CreateFile("other.ttf", "Other")], token);
        var foreign = Assert.Single(await fixture.Repository.LoadInventoryAsync(otherGeneration, token));
        var generation = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], CancellationToken.None);
        await fixture.Repository.WriteInventoryAsync(generation, [CreateFile("one.ttf", "One"), CreateFile("two.ttf", "Two")], CancellationToken.None);
        var file = (await fixture.Repository.LoadInventoryAsync(generation, CancellationToken.None))[0];
        var unscored = Assert.Single((await fixture.Repository.LoadInventoryAsync(generation, token))[1].Faces);
        static FontFaceAnalysisRecord Score(FontFileRecord scored)
            => new() { FaceId = scored.Faces[0].Id, FileId = scored.Id, RetentionScore = 200, IsRuntimePreferred = true, ScoreJson = "{}", VerificationJson = "{}" };
        AnalysisBatch Batch(params FontFaceAnalysisRecord[] scores) => new()
        {
            GenerationId = generation, Status = AnalysisBatchStatus.Complete, FaceScores = scores,
            SummaryJson = System.Text.Json.JsonSerializer.Serialize(new { faceScores = scores }, System.Text.Json.JsonSerializerOptions.Web)
        };

        // A face that exists, named with its own file, still belongs to another generation.
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Repository.PublishAnalysisAsync(Batch(Score(file), Score(foreign)), token));
        await fixture.Repository.PublishAnalysisAsync(Batch(Score(file)), token);

        var faces = await fixture.Repository.LoadPublishedRuntimeFacesAsync(token);
        var scoredFace = Assert.Single(faces, face => face.Path == file.Path);
        Assert.Equal((200, true), (scoredFace.RetentionScore, scoredFace.IsRuntimePreferred));
        var unscoredFace = Assert.Single(faces, face => face.FaceId == unscored.Id);
        Assert.Equal((unscored.RetentionScore, unscored.IsRuntimePreferred), (unscoredFace.RetentionScore, unscoredFace.IsRuntimePreferred));
        var foreignFace = Assert.Single(Assert.Single(await fixture.Repository.LoadInventoryAsync(otherGeneration, token)).Faces);
        Assert.Equal((foreign.Faces[0].RetentionScore, foreign.Faces[0].IsRuntimePreferred), (foreignFace.RetentionScore, foreignFace.IsRuntimePreferred));

        // Each score checks its one file by primary key rather than listing the generation's files.
        await using var connection = await fixture.Database.OpenConnectionAsync(CancellationToken.None);
        await using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + Jellyfin.Plugin.AssSubsetter.Fonts.Persistence.SqliteFontRepository.RuntimeScoreUpdateSql;
        command.Parameters.AddWithValue("$score", 100);
        command.Parameters.AddWithValue("$preferred", 1);
        command.Parameters.AddWithValue("$faceId", file.Faces[0].Id);
        command.Parameters.AddWithValue("$fileId", file.Id);
        command.Parameters.AddWithValue("$generationId", generation);
        var plans = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            plans.Add(reader.GetString(3));
        }

        Assert.DoesNotContain(plans, plan => plan.Contains("LIST SUBQUERY", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(plans, plan => plan.Contains("INTEGER PRIMARY KEY", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class EfQueryListener : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly string _databasePath;
        private readonly ConcurrentBag<IDisposable> _subscriptions = [];
        private int _count;
        private readonly Action? _onFirstQuery;
        private readonly Action<DbCommand>? _onCommand;
        private readonly Action<DbCommand, int>? _onRowsRead;

        internal EfQueryListener(string databasePath, Action? onFirstQuery = null, Action<DbCommand>? onCommand = null, Action<DbCommand, int>? onRowsRead = null)
        {
            _databasePath = databasePath;
            _onFirstQuery = onFirstQuery;
            _onCommand = onCommand;
            _onRowsRead = onRowsRead;
            _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
        }

        internal int Count => Volatile.Read(ref _count);

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == "Microsoft.EntityFrameworkCore")
            {
                _subscriptions.Add(value.Subscribe(this));
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Key.EndsWith(".CommandExecuted", StringComparison.Ordinal)
                && value.Value?.GetType().GetProperty("Command")?.GetValue(value.Value) is DbCommand command
                && command.Connection?.DataSource == _databasePath)
            {
                _onCommand?.Invoke(command);
                if (command.CommandText.StartsWith("SELECT", StringComparison.Ordinal) && Interlocked.Increment(ref _count) == 1)
                {
                    _onFirstQuery?.Invoke();
                }
            }
            else if (value.Key.EndsWith(".DataReaderDisposing", StringComparison.Ordinal)
                && value.Value?.GetType().GetProperty("Command")?.GetValue(value.Value) is DbCommand read
                && read.Connection?.DataSource == _databasePath
                && value.Value.GetType().GetProperty("ReadCount")?.GetValue(value.Value) is int rows)
            {
                _onRowsRead?.Invoke(read, rows);
            }
        }

        public void OnError(Exception error) { }

        public void OnCompleted() { }

        public void Dispose()
        {
            foreach (var subscription in _subscriptions)
            {
                subscription.Dispose();
            }
        }
    }
}
