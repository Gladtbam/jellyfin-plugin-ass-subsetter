using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.ScheduledTasks;
using Jellyfin.Plugin.AssSubsetter.Services;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Persistence;
using Jellyfin.Plugin.AssSubsetter.Tests.Middleware;
using Jellyfin.Plugin.AssSubsetter.Tests.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;

namespace Jellyfin.Plugin.AssSubsetter.Tests.ScheduledTasks;

/// <summary>Analyses that take the Jellyfin process down must not be queued again on every start.</summary>
public sealed class FontAnalysisCrashLoopTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "analysis-crash-" + Guid.NewGuid().ToString("N"));

    private string JournalPath => Path.Combine(_root, FontAnalysisRunJournal.FileName);

    [Fact]
    public async Task AnalysisThatKillsTheProcess_ShouldBeQueuedAgainOnceThenStopTheRestartLoop()
    {
        var token = TestContext.Current.CancellationToken;
        var repository = new InMemoryFontRepository();
        await new FontOperationRequestStore(repository, TimeProvider.System).CreateTaskAsync(FontOperationKind.Analyze, "user-analysis", token);

        // A dead process runs nothing more; its analysis is left hanging until the test ends.
        using var deadProcesses = CancellationTokenSource.CreateLinkedTokenSource(token);
        var hung = new List<Task>();
        try
        {
            for (var start = 1; ; start++)
            {
                var logger = await StartJellyfinAsync(repository, token);
                var pending = repository.OperationRequests.Where(request => request.Kind == FontOperationKind.Analyze && request.Status == OperationRequestStatus.Pending).ToList();
                if (start == 1)
                {
                    Assert.Equal("user-analysis", Assert.Single(pending).IdempotencyKey);
                }
                else if (start == 2)
                {
                    // One crash may have had another cause, so the analysis gets one more chance.
                    Assert.StartsWith("interrupted-recovery:", Assert.Single(pending).IdempotencyKey, StringComparison.Ordinal);
                    Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("(1 of 2 in a row)", StringComparison.Ordinal));
                }
                else
                {
                    Assert.Empty(pending);
                    var error = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Error);
                    Assert.Contains("2 analyses in a row", error.Message, StringComparison.Ordinal);
                    Assert.Contains("no longer queues a font analysis", error.Message, StringComparison.Ordinal);
                    Assert.Contains("duplicate-analysis", error.Message, StringComparison.Ordinal);
                    break;
                }

                var crashed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var executor = CreateExecutor(repository, async (_, _, cancellation) =>
                {
                    crashed.TrySetResult();
                    await Task.Delay(Timeout.Infinite, cancellation);
                    throw new InvalidOperationException("A dead process does not return.");
                });
                hung.Add(executor.ExecutePendingOperationAsync(FontOperationKind.Analyze, new InlineProgress(_ => { }), deadProcesses.Token));
                await crashed.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            }

            var analyses = repository.OperationRequests.Where(request => request.Kind == FontOperationKind.Analyze).ToList();
            Assert.Equal(2, analyses.Count);
            Assert.All(analyses, request =>
            {
                Assert.Equal(OperationRequestStatus.Failed, request.Status);
                Assert.Equal(FontRuntimeSnapshotStartupService.AbnormalExitError("duplicate-analysis"), request.Error);
            });
        }
        finally
        {
            await deadProcesses.CancelAsync();
            await Task.WhenAll(hung.Select(task => task.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default)));
        }
    }

    [Fact]
    public async Task AnalysisThatACleanShutdownCutShort_ShouldStillBeCaughtUpEvenAfterCrashesStoppedAutomaticAnalysis()
    {
        var token = TestContext.Current.CancellationToken;
        for (var crash = 1; crash <= FontAnalysisRunJournal.AbnormalExitLimit; crash++)
        {
            new FontAnalysisRunJournal(JournalPath).Begin(new OperationRequest { Id = crash, Kind = FontOperationKind.Analyze, IdempotencyKey = "crash-" + crash, RequestJson = "{}" });
            Assert.Equal(crash, new FontAnalysisRunJournal(JournalPath).Recover()!.ConsecutiveAbnormalExits);
        }

        var repository = new InMemoryFontRepository();
        var journal = new FontAnalysisRunJournal(JournalPath);
        using var stopping = new CancellationTokenSource();
        var readiness = new FontCatalogReadiness();
        using (var libraryFixture = new RuntimeFontLibraryFixture(repository))
        using (var previous = RuntimeFontLibraryFixture.CreateStartupService(
            libraryFixture.Library,
            repository,
            new FileRenameManifestStore(Path.Combine(_root, "rename")),
            new InMemoryQuarantineManifestStore(),
            new FontMaintenanceCoordinator(),
            readiness,
            analysisRuns: journal,
            lifetime: Mock.Of<IHostApplicationLifetime>(lifetime => lifetime.ApplicationStopping == stopping.Token)))
        {
            await previous.StartAsync(token);
            Assert.True(await readiness.WaitAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token));
            await new FontOperationRequestStore(repository, TimeProvider.System).CreateTaskAsync(FontOperationKind.Analyze, "user-analysis", token);
            var running = await repository.ClaimNextOperationAsync(FontOperationKind.Analyze, token);
            journal.Begin(running!);
            journal.SetStage(running!.Id, "inventory-scan");

            // Jellyfin begins a clean shutdown, which exits before the analysis notices it was cancelled.
            await stopping.CancelAsync();
            await previous.StopAsync(token);
        }

        var logger = await StartJellyfinAsync(repository, token);

        var interrupted = Assert.Single(repository.OperationRequests, request => request.IdempotencyKey == "user-analysis");
        Assert.Equal(OperationRequestStatus.Failed, interrupted.Status);
        Assert.Equal(FontRuntimeSnapshotStartupService.InterruptedRequestError, interrupted.Error);
        var catchUp = Assert.Single(repository.OperationRequests, request => request.Status == OperationRequestStatus.Pending);
        Assert.Equal(FontOperationKind.Analyze, catchUp.Kind);
        Assert.StartsWith("interrupted-recovery:", catchUp.IdempotencyKey, StringComparison.Ordinal);
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Information && entry.Message.Contains("Jellyfin stopped while font analysis request", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Theory]
    [InlineData("complete", 0)]
    [InlineData("fail", 0)]
    [InlineData("cancel", 1)]
    public async Task Analysis_ShouldLeaveNoRunBehindAndResetTheCountOnlyWhenItRanToItsEnd(string outcome, int exitsLeft)
    {
        var token = TestContext.Current.CancellationToken;
        new FontAnalysisRunJournal(JournalPath).Begin(new OperationRequest { Id = 1, Kind = FontOperationKind.Analyze, IdempotencyKey = "earlier", RequestJson = "{}" });
        Assert.Equal(1, new FontAnalysisRunJournal(JournalPath).Recover()!.ConsecutiveAbnormalExits);
        var repository = new InMemoryFontRepository();
        await new FontOperationRequestStore(repository, TimeProvider.System).CreateTaskAsync(FontOperationKind.Analyze, "analysis", token);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        string? stageDuringAnalysis = null;
        using var executor = CreateExecutor(repository, async (generationId, _, _) =>
        {
            stageDuringAnalysis = ReadStage();
            switch (outcome)
            {
                case "fail":
                    throw new InvalidOperationException("The analysis failed.");
                case "cancel":
                    await cancellation.CancelAsync();
                    cancellation.Token.ThrowIfCancellationRequested();
                    break;
            }

            return Batch(generationId);
        });

        var run = executor.ExecutePendingOperationAsync(FontOperationKind.Analyze, new InlineProgress(_ => { }), cancellation.Token);
        if (outcome == "complete")
        {
            Assert.Equal(FontTaskOutcome.Analyzed, (await run).Outcome);
        }
        else
        {
            await Assert.ThrowsAnyAsync<Exception>(() => run);
        }

        Assert.Equal("duplicate-analysis", stageDuringAnalysis);
        Assert.Null(new FontAnalysisRunJournal(JournalPath).Recover());
        new FontAnalysisRunJournal(JournalPath).Begin(new OperationRequest { Id = 99, Kind = FontOperationKind.Analyze, IdempotencyKey = "later", RequestJson = "{}" });
        Assert.Equal(exitsLeft + 1, new FontAnalysisRunJournal(JournalPath).Recover()!.ConsecutiveAbnormalExits);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    private static AnalysisBatch Batch(long generationId) => new()
    {
        GenerationId = generationId,
        Status = AnalysisBatchStatus.Complete,
        EvidenceVersion = 1,
        StartedUtc = DateTimeOffset.UtcNow,
        CompletedUtc = DateTimeOffset.UtcNow,
        SummaryJson = "{}"
    };

    /// <summary>Reads the stage the journal file names, as a new process would see it.</summary>
    private string? ReadStage()
    {
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(JournalPath));
        return document.RootElement.GetProperty("running").GetProperty("stage").GetString();
    }

    /// <summary>Starts the catalog recovery of a new Jellyfin process and waits until it has closed interrupted requests.</summary>
    private async Task<SubtitleInterceptorMiddlewareTests.RecordingLogger<FontRuntimeSnapshotStartupService>> StartJellyfinAsync(InMemoryFontRepository repository, CancellationToken token)
    {
        var logger = new SubtitleInterceptorMiddlewareTests.RecordingLogger<FontRuntimeSnapshotStartupService>();
        var readiness = new FontCatalogReadiness();
        using var libraryFixture = new RuntimeFontLibraryFixture(repository);
        using var startup = RuntimeFontLibraryFixture.CreateStartupService(
            libraryFixture.Library,
            repository,
            new FileRenameManifestStore(Path.Combine(_root, "rename")),
            new InMemoryQuarantineManifestStore(),
            new FontMaintenanceCoordinator(),
            readiness,
            analysisRuns: new FontAnalysisRunJournal(JournalPath),
            logger: logger);
        await startup.StartAsync(token);
        Assert.True(await readiness.WaitAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token));
        await startup.StopAsync(token);
        return logger;
    }

    private FontMaintenanceTaskExecutor CreateExecutor(
        InMemoryFontRepository repository,
        Func<long, IProgress<double>?, CancellationToken, Task<AnalysisBatch>> analyze)
        => new(
            repository,
            new FontOperationRequestStore(repository, TimeProvider.System),
            TimeProvider.System,
            new RecordingFilenameNormalizer(),
            (_, _, _) => Task.FromResult(new FontInventoryScanResult(1L, true, FontAnalysisInputSnapshot.Empty, [])),
            analyze,
            (_, _, _) => throw new InvalidOperationException("Must not quarantine."),
            (_, _) => throw new InvalidOperationException("Must not restore."),
            (_, _) => throw new InvalidOperationException("Must not purge."),
            (batch, _, _) => Task.FromResult(batch with { Id = 1 }),
            analysisRuns: new FontAnalysisRunJournal(JournalPath));
}
