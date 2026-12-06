using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Persistence;

public sealed partial class SqliteFontRepositoryTests
{
    [Fact]
    public async Task WriteInventoryAsync_ShouldStoreEachDistinctContentOnceAcrossFacesAndGenerations()
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        FontFileRecord[] files = [DetailedFile("a.ttf"), DetailedFile("copy-of-a.ttf"), CreateFile("b.ttf", "Other")];
        foreach (var _ in Enumerable.Range(0, 2))
        {
            var generation = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
            await fixture.Repository.WriteInventoryAsync(generation, files, token);
        }

        await using var connection = await fixture.Database.OpenConnectionAsync(token);
        Assert.Equal(2L, await ExecuteScalarAsync<long>(connection, "SELECT COUNT(*) FROM face_detail;"));
        Assert.Equal(6L, await ExecuteScalarAsync<long>(connection, "SELECT COUNT(*) FROM font_face_detail;"));
    }

    [Fact]
    public async Task InventoryReads_ShouldReturnFaceDetailsAsWritten()
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var generation = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
        await fixture.Repository.WriteInventoryAsync(generation, [DetailedFile("a.ttf"), DetailedFile("copy-of-a.ttf"), CreateFile("b.ttf", "Other")], token);
        await fixture.Repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = generation, Status = AnalysisBatchStatus.Complete, SummaryJson = "{\"faceScores\":[]}" }, token);
        var expected = DetailedFile("a.ttf").Faces[0];

        var reused = await fixture.Repository.LoadPublishedInventoryForReuseAsync(token);
        var copies = reused.Where(file => file.Path != "b.ttf").Select(file => Assert.Single(file.Faces)).ToArray();
        Assert.Equal(2, copies.Length);
        Assert.All(copies, face => AssertDetails(expected, face, expected.UnicodeCoverage));
        var other = Assert.Single(reused.Single(file => file.Path == "b.ttf").Faces);
        Assert.Equal(["Other"], other.Names);
        Assert.Empty(other.NameRecords);
        Assert.Empty(other.UnicodeCoverage);
        Assert.Empty(other.VariationAxes);
        Assert.Empty(other.NamedInstances);

        // Reads that leave out coverage return everything else.
        var published = await fixture.Repository.LoadInventoryAsync(generation, token);
        AssertDetails(expected, Assert.Single(published.Single(file => file.Path == "a.ttf").Faces), []);
        var runtime = (await fixture.Repository.LoadRuntimeFacesAsync(generation, token)).Single(face => face.Path == "a.ttf");
        Assert.Equal(expected.Names, runtime.Names);
        Assert.Equal(expected.NameRecords, runtime.NameRecords);
        Assert.Equal(expected.UnicodeCoverage, runtime.UnicodeCoverage);
        Assert.Equal(expected.VariationAxes, runtime.VariationAxes);
        Assert.Equal(expected.NamedInstances[0].Coordinates, Assert.Single(runtime.NamedInstances).Coordinates);
    }

    [Fact]
    public async Task PruneObsoleteGenerationsAsync_ShouldDeleteOnlyFaceDetailsNoRemainingFaceHas()
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var oldGeneration = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
        await fixture.Repository.WriteInventoryAsync(oldGeneration, [CreateFile("kept.ttf", "Kept"), CreateFile("gone.ttf", "Gone"), CreateFile("building.ttf", "Building")], token);
        await fixture.Repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = oldGeneration, Status = AnalysisBatchStatus.Complete, StartedUtc = DateTimeOffset.UnixEpoch, CompletedUtc = DateTimeOffset.UnixEpoch, SummaryJson = "{\"faceScores\":[]}" }, token);
        var currentGeneration = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
        await fixture.Repository.WriteInventoryAsync(currentGeneration, [CreateFile("kept.ttf", "Kept"), CreateFile("new.ttf", "New")], token);
        await fixture.Repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = currentGeneration, Status = AnalysisBatchStatus.Complete, StartedUtc = DateTimeOffset.UnixEpoch.AddDays(1), CompletedUtc = DateTimeOffset.UnixEpoch.AddDays(1), SummaryJson = "{\"faceScores\":[]}" }, token);
        var buildingGeneration = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
        await fixture.Repository.WriteInventoryAsync(buildingGeneration, [CreateFile("building.ttf", "Building")], token);

        Assert.Equal(1, await fixture.Repository.PruneAnalysisBatchesAsync(1, token));
        Assert.Equal(1, await fixture.Repository.PruneObsoleteGenerationsAsync(1, DateTimeOffset.UtcNow.AddDays(-1), null, token));

        // The details only the pruned generation had are gone; those another generation still has, building or not, stay.
        await using var connection = await fixture.Database.OpenConnectionAsync(token);
        Assert.Equal(3L, await ExecuteScalarAsync<long>(connection, "SELECT COUNT(*) FROM face_detail;"));
        Assert.Equal(0L, await ExecuteScalarAsync<long>(connection, "SELECT COUNT(*) FROM face_detail WHERE names_json LIKE '%Gone%';"));
        Assert.Equal(0L, await ExecuteScalarAsync<long>(connection, "SELECT COUNT(*) FROM pragma_foreign_key_check;"));
        Assert.Equal(["Building"], Assert.Single(Assert.Single(await fixture.Repository.LoadInventoryAsync(buildingGeneration, token)).Faces).Names);
        Assert.Equal(
            ["Kept", "New"],
            (await fixture.Repository.LoadPublishedInventoryAsync(token)).Select(file => Assert.Single(file.Faces).Names[0]).Order(StringComparer.Ordinal));
    }

    private static FontFileRecord DetailedFile(string path) => CreateFile(path, "Example") with
    {
        Faces =
        [
            CreateFile(path, "Example").Faces[0] with
            {
                Names = ["Example", "Example Bold", "示例"],
                NameRecords = [new OpenTypeNameRecord(3, 1, 1033, 1, "Example"), new OpenTypeNameRecord(3, 1, 2052, 1, "示例")],
                UnicodeCoverage = [new UnicodeRange(0x20, 0x7E), new UnicodeRange(0x4E00, 0x9FFF)],
                VariationAxes = [new FontVariationAxis(0x77676874, 100, 400, 900.5f, 0, 256), new FontVariationAxis(0x77647468, 75, 100, 100, 1, 257)],
                NamedInstances =
                [
                    new FontNamedInstance
                    {
                        Index = 0,
                        SubfamilyName = "Bold",
                        FullName = "Example Bold",
                        Coordinates = [new FontAxisLocation(0x77676874, 700), new FontAxisLocation(0x77647468, 87.5f)],
                        Weight = 700,
                        Width = 4
                    }
                ]
            }
        ]
    };

    private static void AssertDetails(FontFaceRecord expected, FontFaceRecord actual, IReadOnlyList<UnicodeRange> coverage)
    {
        Assert.Equal(expected.Names, actual.Names);
        Assert.Equal(expected.NameRecords, actual.NameRecords);
        Assert.Equal(coverage, actual.UnicodeCoverage);
        Assert.Equal(expected.VariationAxes, actual.VariationAxes);
        var instance = Assert.Single(actual.NamedInstances);
        Assert.Equal(expected.NamedInstances[0] with { Coordinates = instance.Coordinates }, instance);
        Assert.Equal(expected.NamedInstances[0].Coordinates, instance.Coordinates);
    }
}
