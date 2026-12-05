using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Persistence;

public sealed partial class SqliteFontRepositoryTests
{
    [Fact]
    public async Task VariationEvidence_ShouldRoundTripThroughTheReuseAndRuntimeLoads()
    {
        await using var fixture = await SqliteRepositoryFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var weight = OpenTypeTag.FromString("wght");
        var width = OpenTypeTag.FromString("wdth");
        FontVariationAxis[] axes = [new(weight, 100, 400, 900, 0, 256), new(width, 75, 100, 100, 1, 257)];
        FontNamedInstance[] instances =
        [
            new() { Index = 0, SubfamilyName = "Light", FullName = "Example Light", PostScriptName = "Example-Light", Coordinates = [new(weight, 300), new(width, 100)], Weight = 300, Width = 5 },
            new() { Index = 2, SubfamilyName = "Condensed Italic", FullName = "Example Condensed Italic", Coordinates = [new(weight, 456.789f), new(width, 75.5f)], Weight = 457, Width = 3, IsItalic = true }
        ];
        var variable = CreateFile("variable.ttf", "Example") with { Faces = [CreateFile("", "Example").Faces[0] with { VariationAxes = axes, NamedInstances = instances }] };
        var generation = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
        await fixture.Repository.WriteInventoryAsync(generation, [variable, CreateFile("static.ttf", "Static")], token);
        await fixture.Repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = generation, Status = AnalysisBatchStatus.Complete, SummaryJson = "{\"faceScores\":[]}" }, token);

        // A reused record is written again as loaded, so the reuse load must carry the instances forward.
        var inventory = await fixture.Repository.LoadPublishedInventoryForReuseAsync(token);
        var reused = Assert.Single(inventory, file => file.Path == "variable.ttf").Faces[0];
        var runtime = await fixture.Repository.LoadPublishedRuntimeFacesAsync(token);
        var published = Assert.Single(runtime, face => face.Path == "variable.ttf");

        Assert.Equal(axes, reused.VariationAxes);
        Assert.Equal(axes, published.VariationAxes);
        Assert.Equal(instances.Select(Describe), reused.NamedInstances.Select(Describe));
        Assert.Equal(instances.Select(Describe), published.NamedInstances.Select(Describe));
        Assert.Empty(Assert.Single(inventory, file => file.Path == "static.ttf").Faces[0].NamedInstances);
        Assert.Empty(Assert.Single(runtime, face => face.Path == "static.ttf").VariationAxes);

        static string Describe(FontNamedInstance instance)
            => $"{instance with { Coordinates = [] }} {string.Join(',', instance.Coordinates)}";
    }
}
