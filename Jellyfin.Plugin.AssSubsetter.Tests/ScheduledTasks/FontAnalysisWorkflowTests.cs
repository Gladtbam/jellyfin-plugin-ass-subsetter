using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Scanning;
using Jellyfin.Plugin.AssSubsetter.ScheduledTasks;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Persistence;

namespace Jellyfin.Plugin.AssSubsetter.Tests.ScheduledTasks;

public sealed class FontAnalysisWorkflowTests
{
    private static readonly string[] _stepsThroughValidation = ["scan", "analyze", "prepare", "validate"];
    private static readonly string[] _stepsThroughPublication = ["scan", "analyze", "prepare", "validate", "publish"];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicationFollowsPreparationAndFinalValidation(bool failValidation)
    {
        var calls = new List<string>();
        var batch = new AnalysisBatch { GenerationId = 1, Status = AnalysisBatchStatus.Complete, SummaryJson = "{}" };
        var workflow = new FontAnalysisWorkflow(new InMemoryFontRepository(),
            (_, _, _) => { calls.Add("scan"); return Task.FromResult(new FontInventoryScanResult(1, true, FontAnalysisInputSnapshot.Empty, [])); },
            (_, _, _) => { calls.Add("analyze"); return Task.FromResult(batch); },
            (value, _, _) => { calls.Add("publish"); return Task.FromResult(value with { Id = 3 }); },
            (_, _, _) => { calls.Add("validate"); return failValidation ? Task.FromException(new InvalidOperationException("drift")) : Task.CompletedTask; },
            (_, _) => { calls.Add("prepare"); return Task.FromResult(new FontRenameCandidatePreparation(new FontRenameCandidateState(1, 0, new FontNamingRules("{family}", "", false), "rules", 1, FontRenameCandidateGenerationStatus.Ready, null, null, null), [])); });
        if (failValidation)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => workflow.RunAsync(7, false, new Progress<double>(), CancellationToken.None));
            Assert.Equal(_stepsThroughValidation, calls);
        }
        else
        {
            var result = await workflow.RunAsync(7, false, new Progress<double>(), CancellationToken.None);
            Assert.Equal(3, result.BatchId);
            Assert.Equal(_stepsThroughPublication, calls);
        }
    }
    [Fact]
    public async Task ReusedAnalysisLoadsTheRuntimeSnapshotOnlyOnceItIsKnownToMatchTheFolders()
    {
        var token = TestContext.Current.CancellationToken;
        var calls = new List<string>();
        var repository = new InMemoryFontRepository();
        var generation = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
        var published = await repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = generation, Status = AnalysisBatchStatus.Complete, EvidenceVersion = FontDuplicateAnalyzer.CurrentEvidenceVersion, SummaryJson = "{}" }, token);
        var workflow = new FontAnalysisWorkflow(
            repository,
            (_, _, _) => Task.FromResult(new FontInventoryScanResult(generation, false, FontAnalysisInputSnapshot.Empty, [])),
            (_, _, _) => throw new InvalidOperationException("analyzed"),
            (_, _, _) => throw new InvalidOperationException("published"),
            (_, _, _) => { calls.Add("validate"); return Task.CompletedTask; },
            repairCandidates: (_, _) => { calls.Add("repair"); return Task.CompletedTask; },
            ensureRuntimeSnapshot: _ => { calls.Add("load"); return Task.FromResult(true); });

        var result = await workflow.RunAsync(7, false, new Progress<double>(), token);

        Assert.Equal(published.Id, result.BatchId);
        Assert.Equal(["validate", "load", "repair"], calls);
    }
}
