using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Maintenance;

public sealed class FontAnalysisRunJournalTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "analysis-run-" + Guid.NewGuid().ToString("N"));

    private string JournalPath => Path.Combine(_root, FontAnalysisRunJournal.FileName);

    [Fact]
    public void Recover_ShouldReportNothingWhenNoAnalysisWasRunning()
    {
        var journal = new FontAnalysisRunJournal(JournalPath);

        Assert.Null(journal.Recover());
        Assert.False(File.Exists(JournalPath));
    }

    [Fact]
    public void Recover_ShouldCountAnAnalysisThatTheProcessDiedInAndNameItsStage()
    {
        var previous = new FontAnalysisRunJournal(JournalPath);
        previous.Begin(Request(7, FontOperationKind.RebuildDerivedData));
        previous.SetStage(7, "inventory-scan");
        previous.SetStage(7, "duplicate-analysis");

        // A new process opens the journal; the old one never returned.
        var next = new FontAnalysisRunJournal(JournalPath);
        var interrupted = next.Recover();

        Assert.NotNull(interrupted);
        Assert.Equal(7, interrupted.RequestId);
        Assert.Equal(FontOperationKind.RebuildDerivedData, interrupted.Kind);
        Assert.Equal("duplicate-analysis", interrupted.Stage);
        Assert.True(interrupted.Abnormal);
        Assert.Equal(1, interrupted.ConsecutiveAbnormalExits);
        Assert.False(interrupted.StopsAutomaticAnalysis);

        // The run is taken over once; a second start in a row does not count it again.
        Assert.Null(new FontAnalysisRunJournal(JournalPath).Recover());
    }

    [Fact]
    public void Recover_ShouldStopAutomaticAnalysisAfterTheLimitOfAbnormalExitsInARow()
    {
        FontAnalysisInterruption? interrupted = null;
        for (var start = 1; start <= FontAnalysisRunJournal.AbnormalExitLimit; start++)
        {
            new FontAnalysisRunJournal(JournalPath).Begin(Request(start));
            interrupted = new FontAnalysisRunJournal(JournalPath).Recover();
            Assert.NotNull(interrupted);
            Assert.Equal(start, interrupted.ConsecutiveAbnormalExits);
            Assert.Equal(start >= FontAnalysisRunJournal.AbnormalExitLimit, interrupted.StopsAutomaticAnalysis);
        }

        // A third crash keeps the stop in place.
        new FontAnalysisRunJournal(JournalPath).Begin(Request(10));
        interrupted = new FontAnalysisRunJournal(JournalPath).Recover();
        Assert.Equal(FontAnalysisRunJournal.AbnormalExitLimit + 1, interrupted!.ConsecutiveAbnormalExits);
        Assert.True(interrupted.StopsAutomaticAnalysis);
    }

    [Fact]
    public void Recover_ShouldNotCountAnAnalysisThatACleanShutdownCutShort()
    {
        CrashOnce();
        var previous = new FontAnalysisRunJournal(JournalPath);
        previous.Begin(Request(8));
        previous.SetStage(8, "inventory-scan");
        previous.MarkStopping();

        var interrupted = new FontAnalysisRunJournal(JournalPath).Recover();

        Assert.NotNull(interrupted);
        Assert.Equal("inventory-scan", interrupted.Stage);
        Assert.False(interrupted.Abnormal);
        Assert.Equal(1, interrupted.ConsecutiveAbnormalExits);
        Assert.False(interrupted.StopsAutomaticAnalysis);
    }

    [Fact]
    public void Begin_ShouldMarkAnAnalysisThatStartsAfterShutdownBeganAsStopping()
    {
        var previous = new FontAnalysisRunJournal(JournalPath);
        previous.MarkStopping();
        previous.Begin(Request(9));

        Assert.False(new FontAnalysisRunJournal(JournalPath).Recover()!.Abnormal);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public void End_ShouldResetTheCountOnlyWhenTheAnalysisRanToItsEnd(bool finished, int expectedExits)
    {
        CrashOnce();
        var journal = new FontAnalysisRunJournal(JournalPath);
        journal.Begin(Request(11));
        journal.End(11, finished);
        Assert.Null(new FontAnalysisRunJournal(JournalPath).Recover());

        new FontAnalysisRunJournal(JournalPath).Begin(Request(12));
        Assert.Equal(expectedExits + 1, new FontAnalysisRunJournal(JournalPath).Recover()!.ConsecutiveAbnormalExits);
    }

    [Fact]
    public void StageAndEnd_ShouldIgnoreAnotherRequest()
    {
        var journal = new FontAnalysisRunJournal(JournalPath);
        journal.Begin(Request(13));
        journal.SetStage(13, "duplicate-analysis");
        journal.SetStage(99, "publish-analysis");
        journal.End(99, finished: false);

        var interrupted = new FontAnalysisRunJournal(JournalPath).Recover();
        Assert.Equal(13, interrupted!.RequestId);
        Assert.Equal("duplicate-analysis", interrupted.Stage);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"version":99,"running":null,"abnormalExits":0}""")]
    public void Recover_ShouldStartOverFromAnUnreadableJournal(string content)
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(JournalPath, content);
        var journal = new FontAnalysisRunJournal(JournalPath);

        Assert.Null(journal.Recover());
        journal.Begin(Request(14));
        Assert.Equal(1, new FontAnalysisRunJournal(JournalPath).Recover()!.ConsecutiveAbnormalExits);
    }

    [Fact]
    public void Writes_ShouldNeverThrowWhenTheJournalCannotBeWritten()
    {
        // A directory where the file should be makes every write fail.
        Directory.CreateDirectory(JournalPath);
        var journal = new FontAnalysisRunJournal(JournalPath);

        journal.Begin(Request(15));
        journal.SetStage(15, "inventory-scan");
        journal.MarkStopping();
        journal.End(15, finished: true);
        Assert.Null(journal.Recover());
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    private static OperationRequest Request(long id, FontOperationKind kind = FontOperationKind.Analyze) => new()
    {
        Id = id,
        Kind = kind,
        Status = OperationRequestStatus.Running,
        IdempotencyKey = "analysis-" + id,
        RequestJson = "{}",
        CreatedUtc = DateTimeOffset.UtcNow,
        ClaimedUtc = DateTimeOffset.UtcNow
    };

    private void CrashOnce()
    {
        new FontAnalysisRunJournal(JournalPath).Begin(Request(1));
        Assert.True(new FontAnalysisRunJournal(JournalPath).Recover()!.Abnormal);
    }
}
