using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.ScheduledTasks;

namespace Jellyfin.Plugin.AssSubsetter.Tests.ScheduledTasks;

public sealed class FontTaskExecutionResultTests
{
    [Fact]
    public void FromBatch_ShouldMapEveryBatchStatusToTheSameNamedOutcome()
    {
        foreach (var status in Enum.GetValues<MaintenanceBatchStatus>())
        {
            Assert.Equal(status.ToString(), FontTaskExecutionResult.FromBatch(status).ToString());
        }

        foreach (var status in Enum.GetValues<AnalysisBatchStatus>())
        {
            Assert.Equal(status.ToString(), FontTaskExecutionResult.FromBatch(status).ToString());
        }
    }

    // One row for each answer: a stale analysis stopped early, while partial work still finished.
    [Theory]
    [InlineData(FontTaskOutcome.Stale, true)]
    [InlineData(FontTaskOutcome.Partial, false)]
    public void IsIncomplete_ShouldOnlyFlagClaimedWorkThatStoppedEarly(FontTaskOutcome outcome, bool expected)
        => Assert.Equal(expected, new FontTaskExecutionResult(1, outcome).IsIncomplete);
}
