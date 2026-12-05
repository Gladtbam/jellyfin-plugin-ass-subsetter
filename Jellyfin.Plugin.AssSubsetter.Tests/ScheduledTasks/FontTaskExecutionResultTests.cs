using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.ScheduledTasks;

namespace Jellyfin.Plugin.AssSubsetter.Tests.ScheduledTasks;

public sealed class FontTaskExecutionResultTests
{
    [Fact]
    public void FromBatch_ShouldMapEveryBatchStatusToTheSameNamedOutcome()
    {
        foreach (MaintenanceBatchStatus status in Enum.GetValues<MaintenanceBatchStatus>())
        {
            Assert.Equal(status.ToString(), FontTaskExecutionResult.FromBatch(status).ToString());
        }

        foreach (AnalysisBatchStatus status in Enum.GetValues<AnalysisBatchStatus>())
        {
            Assert.Equal(status.ToString(), FontTaskExecutionResult.FromBatch(status).ToString());
        }
    }

    [Theory]
    [InlineData(FontTaskOutcome.Running, true)]
    [InlineData(FontTaskOutcome.Failed, true)]
    [InlineData(FontTaskOutcome.Cancelled, true)]
    [InlineData(FontTaskOutcome.Stale, true)]
    [InlineData(FontTaskOutcome.Complete, false)]
    [InlineData(FontTaskOutcome.Partial, false)]
    [InlineData(FontTaskOutcome.TaskActive, false)]
    [InlineData(FontTaskOutcome.NoChanges, false)]
    public void IsIncomplete_ShouldOnlyFlagClaimedWorkThatStoppedEarly(FontTaskOutcome outcome, bool expected)
        => Assert.Equal(expected, new FontTaskExecutionResult(1, outcome).IsIncomplete);
}
