using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Jellyfin.Plugin.AssSubsetter.Models;
using Jellyfin.Plugin.AssSubsetter.Services;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Persistence;
using MediaBrowser.Controller;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Services;

public sealed class RuntimeFontLibraryTests
{
    [Fact]
    public async Task CandidateWriteFailureKeepsOldRuntimeAndPublication()
    {
        await using var fixture = await SqliteRenameCandidateTests.Fixture.CreateAsync();
        var root = Path.GetDirectoryName(fixture.Items[0].File.Path)!;
        var oldGeneration = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], CancellationToken.None);
        await fixture.Repository.WriteInventoryAsync(oldGeneration, [RuntimeFile("OldFont", Path.Join(root, "old.ttf")) with { GenerationId = oldGeneration }], CancellationToken.None);
        var oldFile = Assert.Single(await fixture.Repository.LoadInventoryAsync(oldGeneration, CancellationToken.None));
        var oldPrepared = new FontRenameCandidatePreparation(fixture.State with { GenerationId = oldGeneration, AnalysisBatchId = 0 }, [new FontRenameCandidate { File = oldFile, SourceRoot = root, NewPath = Path.Join(root, "OldFont.ttf") }]);
        var oldAnalysis = await fixture.Repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = oldGeneration, Status = AnalysisBatchStatus.Complete, EvidenceVersion = 1, SummaryJson = "{\"faceScores\":[]}" }, CancellationToken.None, oldPrepared);
        using var libraryFixture = new RuntimeFontLibraryFixture(fixture.Repository);
        var library = libraryFixture.Library;
        await library.LoadPublishedSnapshotAsync(restoreFencesAsync: null, CancellationToken.None);
        Assert.Equal(oldFile.Path, (await RuntimeFontLibraryFixture.LookupAsync(library, new FontDescriptor("OldFont", null, false, false)))?.Path);
        var next = await fixture.Repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], CancellationToken.None);
        await fixture.Repository.WriteInventoryAsync(next, [RuntimeFile("NewFont", Path.Join(root, "new.ttf")) with { GenerationId = next }], CancellationToken.None);
        var nextFile = Assert.Single(await fixture.Repository.LoadInventoryAsync(next, CancellationToken.None));
        var nextPrepared = new FontRenameCandidatePreparation(fixture.State with { GenerationId = next, AnalysisBatchId = 0 }, [new FontRenameCandidate { File = nextFile, SourceRoot = root, NewPath = Path.Join(root, "NewFont.ttf") }]);
        await fixture.ExecuteAsync("CREATE TRIGGER fail_publication_candidate BEFORE INSERT ON rename_candidate BEGIN SELECT RAISE(ABORT, 'test candidate publication failure'); END;");
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => library.PublishAnalyzedGenerationAsync(new AnalysisBatch { GenerationId = next, Status = AnalysisBatchStatus.Complete, EvidenceVersion = 1, SummaryJson = "{\"faceScores\":[]}" }, CancellationToken.None, nextPrepared));
        var current = await fixture.Repository.LoadRenameCandidatesAsync(null, fixture.Requirements, CancellationToken.None);
        Assert.Equal(oldGeneration, current.Context.Publication!.GenerationId);
        Assert.Equal(oldAnalysis.Id, current.Context.Publication.AnalysisBatchId);
        Assert.Equal(oldPrepared.Items[0].NewPath, Assert.Single(current.Items).NewPath);
        Assert.Equal(oldFile.Path, (await RuntimeFontLibraryFixture.LookupAsync(library, new FontDescriptor("OldFont", null, false, false)))?.Path);
        Assert.Null(await RuntimeFontLibraryFixture.LookupAsync(library, new FontDescriptor("NewFont", null, false, false)));
    }

    [Fact]
    public async Task StagedGeneration_ShouldNotReplaceDelayedStartupSnapshotUntilPublication()
    {
        var repository = new InMemoryFontRepository();
        await PublishAsync(repository, RuntimeFile("FakeFont", "/fonts/old.ttf"));
        using var libraryFixture = new RuntimeFontLibraryFixture(repository);
        var library = libraryFixture.Library;
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        repository.RuntimeSnapshotReadDelay = token =>
        {
            repository.RuntimeSnapshotReadDelay = null;
            readStarted.SetResult();
            return releaseRead.Task.WaitAsync(token);
        };
        var startup = library.LoadPublishedSnapshotAsync(restoreFencesAsync: null, TestContext.Current.CancellationToken);
        await readStarted.Task;
        var scan = library.StageInventoryAsync(cancellationToken: TestContext.Current.CancellationToken);

        var stagedGeneration = (await scan).GenerationId;
        Assert.Single(repository.PublishedFiles);
        releaseRead.SetResult();
        await startup;
        Assert.Equal("/fonts/old.ttf", (await RuntimeFontLibraryFixture.LookupAsync(library, new FontDescriptor("FakeFont", null, false, false)))?.Path);
        var analysis = new AnalysisBatch { GenerationId = stagedGeneration, Status = AnalysisBatchStatus.Complete, SummaryJson = "{}" };
        await library.PublishAnalyzedGenerationAsync(analysis, TestContext.Current.CancellationToken);
        Assert.Empty(repository.PublishedFiles);
        await using var lease = await library.AcquireFontAsync(
            new FontDescriptor("FakeFont", null, false, false), [], TestContext.Current.CancellationToken);
        Assert.Null(lease);
    }

    [Fact]
    public async Task PublicationWithoutCompletedAnalysis_ShouldPreserveOldRuntimeAndDatabaseGeneration()
    {
        var repository = new InMemoryFontRepository();
        await PublishAsync(repository, RuntimeFile("FakeFont", "/fonts/old.ttf"));
        using var libraryFixture = new RuntimeFontLibraryFixture(repository);
        var library = libraryFixture.Library;
        await library.LoadPublishedSnapshotAsync(restoreFencesAsync: null, TestContext.Current.CancellationToken);
        var staged = (await library.StageInventoryAsync(cancellationToken: TestContext.Current.CancellationToken)).GenerationId;

        await Assert.ThrowsAsync<InvalidOperationException>(() => library.PublishAnalyzedGenerationAsync(new AnalysisBatch { GenerationId = staged, Status = AnalysisBatchStatus.Running, SummaryJson = "{}" }, TestContext.Current.CancellationToken));

        Assert.Equal("/fonts/old.ttf", Assert.Single(repository.PublishedFiles).Path);
        Assert.Equal("/fonts/old.ttf", (await RuntimeFontLibraryFixture.LookupAsync(library, new FontDescriptor("FakeFont", null, false, false)))?.Path);
    }

    [Fact]
    public async Task AnalyzedPublication_ShouldClearRenameFencesButPreserveQuarantineFences()
    {
        var repository = new InMemoryFontRepository();
        await PublishAsync(repository, RuntimeFile("FakeFont", "/fonts/old.ttf"));
        var coordinator = new FontMaintenanceCoordinator();
        using var libraryFixture = new RuntimeFontLibraryFixture(repository, coordinator);
        var library = libraryFixture.Library;
        await library.LoadPublishedSnapshotAsync(restoreFencesAsync: null, TestContext.Current.CancellationToken);
        coordinator.SetRenamePathAvailable("/fonts/old.ttf", false);
        coordinator.SetPathAvailable("/fonts/quarantined.ttf", false);
        Assert.Null(await RuntimeFontLibraryFixture.LookupAsync(library, new FontDescriptor("FakeFont", null, false, false)));

        var generation = await repository.BeginGenerationAsync(Jellyfin.Plugin.AssSubsetter.Fonts.Inventory.FontAnalysisInputSnapshot.Empty, [], TestContext.Current.CancellationToken);
        await repository.WriteInventoryAsync(generation, [RuntimeFile("FakeFont", "/fonts/new.ttf") with { GenerationId = generation }], TestContext.Current.CancellationToken);
        var analysis = new AnalysisBatch { GenerationId = generation, Status = AnalysisBatchStatus.Complete, SummaryJson = "{}" };
        await library.PublishAnalyzedGenerationAsync(analysis, TestContext.Current.CancellationToken);

        Assert.True(coordinator.IsPathAvailable("/fonts/old.ttf"));
        Assert.False(coordinator.IsPathAvailable("/fonts/quarantined.ttf"));
        Assert.Equal("/fonts/new.ttf", (await RuntimeFontLibraryFixture.LookupAsync(library, new FontDescriptor("FakeFont", null, false, false)))?.Path);
    }

    [Fact]
    public async Task ReusedAnalysis_ShouldLoadTheSnapshotThatStartupCouldNot()
    {
        var token = TestContext.Current.CancellationToken;
        var repository = new InMemoryFontRepository();
        await PublishAsync(repository, RuntimeFile("FakeFont", "/fonts/old.ttf"), RuntimeFile("Moved", "/fonts/quarantined.ttf"));
        var coordinator = new FontMaintenanceCoordinator();
        using var libraryFixture = new RuntimeFontLibraryFixture(repository, coordinator, _ => Task.FromResult<IReadOnlyCollection<string>?>(["/fonts/quarantined.ttf"]));
        var library = libraryFixture.Library;
        await Assert.ThrowsAsync<IOException>(() => library.LoadPublishedSnapshotAsync(_ => Task.FromException(new IOException("startup")), token));
        Assert.Null(await RuntimeFontLibraryFixture.LookupAsync(library, new FontDescriptor("FakeFont", null, false, false)));

        Assert.True(await library.EnsurePublishedSnapshotLoadedAsync(token));

        Assert.Equal("/fonts/old.ttf", (await RuntimeFontLibraryFixture.LookupAsync(library, new FontDescriptor("FakeFont", null, false, false)))?.Path);
        Assert.Null(await RuntimeFontLibraryFixture.LookupAsync(library, new FontDescriptor("Moved", null, false, false)));
        Assert.False(await library.EnsurePublishedSnapshotLoadedAsync(token));
    }

    [Fact]
    public async Task AnalyzedPublication_ShouldRecomputeQuarantineFencesAgainstTheNewInventory()
    {
        var token = TestContext.Current.CancellationToken;
        var repository = new InMemoryFontRepository();
        await PublishAsync(repository, RuntimeFile("FakeFont", "/fonts/old.ttf"));
        var coordinator = new FontMaintenanceCoordinator();
        IReadOnlyCollection<string>? computed = ["/fonts/still-listed.ttf"];
        using var libraryFixture = new RuntimeFontLibraryFixture(repository, coordinator, _ => Task.FromResult<IReadOnlyCollection<string>?>(computed));
        var library = libraryFixture.Library;
        await library.LoadPublishedSnapshotAsync(restoreFencesAsync: null, token);
        coordinator.SetPathAvailable("/fonts/quarantined.ttf", false);

        await PublishNextAsync();

        // A new file at a once-quarantined path is usable after the rescan that found it.
        Assert.True(coordinator.IsPathAvailable("/fonts/quarantined.ttf"));
        Assert.False(coordinator.IsPathAvailable("/fonts/still-listed.ttf"));

        computed = null;
        await PublishNextAsync();

        // Fences that could not be recomputed stay in place.
        Assert.False(coordinator.IsPathAvailable("/fonts/still-listed.ttf"));

        async Task PublishNextAsync()
        {
            var generation = await repository.BeginGenerationAsync(Jellyfin.Plugin.AssSubsetter.Fonts.Inventory.FontAnalysisInputSnapshot.Empty, [], token);
            await repository.WriteInventoryAsync(generation, [RuntimeFile("FakeFont", "/fonts/new.ttf") with { GenerationId = generation }], token);
            await library.PublishAnalyzedGenerationAsync(new AnalysisBatch { GenerationId = generation, Status = AnalysisBatchStatus.Complete, SummaryJson = "{}" }, token);
        }
    }

    [Fact]
    public async Task StartupFenceRecovery_ShouldSharePublicationBoundaryWithAnalyzedGeneration()
    {
        var repository = new InMemoryFontRepository();
        await PublishAsync(repository, RuntimeFile("FakeFont", "/fonts/old.ttf"));
        var generation = await repository.BeginGenerationAsync(Jellyfin.Plugin.AssSubsetter.Fonts.Inventory.FontAnalysisInputSnapshot.Empty, [], TestContext.Current.CancellationToken);
        await repository.WriteInventoryAsync(generation, [RuntimeFile("FakeFont", "/fonts/new.ttf") with { GenerationId = generation }], TestContext.Current.CancellationToken);
        var analysis = new AnalysisBatch { GenerationId = generation, Status = AnalysisBatchStatus.Complete, SummaryJson = "{}" };
        var coordinator = new FontMaintenanceCoordinator();
        using var libraryFixture = new RuntimeFontLibraryFixture(repository, coordinator);
        var library = libraryFixture.Library;
        var recoveryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRecovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startup = library.LoadPublishedSnapshotAsync(async token =>
        {
            recoveryStarted.SetResult();
            await releaseRecovery.Task.WaitAsync(token);
            coordinator.SetRenamePathAvailable("/fonts/old.ttf", false);
        }, TestContext.Current.CancellationToken);
        await recoveryStarted.Task;
        Task publish = library.PublishAnalyzedGenerationAsync(analysis, TestContext.Current.CancellationToken);
        Assert.False(publish.IsCompleted);

        releaseRecovery.SetResult();
        await Task.WhenAll(startup, publish);

        Assert.True(coordinator.IsPathAvailable("/fonts/old.ttf"));
        Assert.Equal("/fonts/new.ttf", (await RuntimeFontLibraryFixture.LookupAsync(library, new FontDescriptor("FakeFont", null, false, false)))?.Path);
    }

    [Fact]
    public async Task CanceledPublicationWait_ShouldRetainOldSnapshotAndAllowRetry()
    {
        var repository = new InMemoryFontRepository();
        await PublishAsync(repository, RuntimeFile("FakeFont", "/fonts/previous.ttf"));
        using var libraryFixture = new RuntimeFontLibraryFixture(repository);
        var library = libraryFixture.Library;
        await library.LoadPublishedSnapshotAsync(restoreFencesAsync: null, TestContext.Current.CancellationToken);
        var generationId = (await library.StageInventoryAsync(cancellationToken: TestContext.Current.CancellationToken)).GenerationId;
        var analysis = new AnalysisBatch { GenerationId = generationId, Status = AnalysisBatchStatus.Complete, SummaryJson = "{}" };
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        repository.RuntimeSnapshotReadDelay = token =>
        {
            repository.RuntimeSnapshotReadDelay = null;
            readStarted.SetResult();
            return releaseRead.Task.WaitAsync(token);
        };
        var owner = library.LoadPublishedSnapshotAsync(restoreFencesAsync: null, TestContext.Current.CancellationToken);
        await readStarted.Task;
        using var cancellation = new CancellationTokenSource();
        Task waiter = library.PublishAnalyzedGenerationAsync(analysis, cancellation.Token);
        Task? subsequentPublication = null;
        try
        {
            await AssertPreviousMemoryLookupAsync(library, repository);
            Assert.False(waiter.IsCompleted);
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
            subsequentPublication = library.PublishAnalyzedGenerationAsync(analysis, TestContext.Current.CancellationToken);
            Assert.False(subsequentPublication.IsCompleted);
            Assert.False(owner.IsCompleted);
            await AssertPreviousMemoryLookupAsync(library, repository);
        }
        finally
        {
            releaseRead.TrySetResult();
            await owner;
            if (subsequentPublication is not null)
            {
                await subsequentPublication;
            }
        }

        Assert.Null(await RuntimeFontLibraryFixture.LookupAsync(library, new FontDescriptor("FakeFont", null, false, false)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedStagedRead_ShouldRetainPreviousMemoryAndAllowRetry(bool cancel)
    {
        var repository = new InMemoryFontRepository();
        await PublishAsync(repository, RuntimeFile("FakeFont", "/fonts/previous.ttf"));
        using var libraryFixture = new RuntimeFontLibraryFixture(repository);
        var library = libraryFixture.Library;
        await library.LoadPublishedSnapshotAsync(restoreFencesAsync: null, TestContext.Current.CancellationToken);
        var generationId = (await library.StageInventoryAsync(cancellationToken: TestContext.Current.CancellationToken)).GenerationId;
        var analysis = new AnalysisBatch { GenerationId = generationId, Status = AnalysisBatchStatus.Complete, SummaryJson = "{}" };
        using var cancellation = new CancellationTokenSource();
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        repository.RuntimeSnapshotReadDelay = token =>
        {
            readStarted.SetResult();
            return cancel ? releaseRead.Task.WaitAsync(token) : Task.FromException(new IOException("Controlled snapshot read failure."));
        };
        Task interrupted = library.PublishAnalyzedGenerationAsync(analysis, cancellation.Token);
        await readStarted.Task;
        await AssertPreviousMemoryLookupAsync(library, repository);
        if (cancel)
        {
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => interrupted);
        }
        else
        {
            await Assert.ThrowsAsync<IOException>(() => interrupted);
        }

        await AssertPreviousMemoryLookupAsync(library, repository);
        repository.RuntimeSnapshotReadDelay = null;
        await library.PublishAnalyzedGenerationAsync(analysis, TestContext.Current.CancellationToken);
        Assert.Null(await RuntimeFontLibraryFixture.LookupAsync(library, new FontDescriptor("FakeFont", null, false, false)));
    }

    [Fact]
    public async Task FailedScanRefresh_ShouldReleasePublicationBoundaryAndRetainPreviousSnapshot()
    {
        var repository = new InMemoryFontRepository();
        await PublishAsync(repository, RuntimeFile("FakeFont", "/fonts/previous.ttf"));
        using var libraryFixture = new RuntimeFontLibraryFixture(repository);
        var library = libraryFixture.Library;
        await library.LoadPublishedSnapshotAsync(restoreFencesAsync: null, TestContext.Current.CancellationToken);
        repository.ReuseReadFailure = new IOException("Controlled scan failure.");

        await Assert.ThrowsAsync<IOException>(() => library.StageInventoryAsync(cancellationToken: TestContext.Current.CancellationToken));
        await AssertPreviousMemoryLookupAsync(library, repository);
        repository.ReuseReadFailure = null;
        var recovered = library.LoadPublishedSnapshotAsync(restoreFencesAsync: null, TestContext.Current.CancellationToken);
        Assert.True(recovered.IsCompletedSuccessfully);
        await recovered;
        await AssertPreviousMemoryLookupAsync(library, repository);
    }

    [Fact]
    public async Task ColdLookups_ShouldReturnNoMatchWithoutAccessingRepository()
    {
        var repository = new InMemoryFontRepository();
        await PublishAsync(repository, RuntimeFile("FakeFont", "/fonts/published.ttf"));
        using var libraryFixture = new RuntimeFontLibraryFixture(repository);
        var library = libraryFixture.Library;
        var descriptor = new FontDescriptor("FakeFont", null, false, false);

        await using var lease = await library.AcquireFontAsync(descriptor, [], TestContext.Current.CancellationToken);
        Assert.Null(lease);
        Assert.Equal(0, repository.InitializeCallCount);
        Assert.Equal(0, repository.RuntimeSnapshotLoadCallCount);
    }

    [Fact]
    public async Task StartupService_ShouldLoadPublishedSnapshotBeforeRuntimeLookup()
    {
        var repository = new InMemoryFontRepository();
        await PublishAsync(repository, RuntimeFile("FakeFont", "/fonts/published.ttf"));
        var coordinator = new FontMaintenanceCoordinator();
        using var libraryFixture = new RuntimeFontLibraryFixture(repository, coordinator);
        var library = libraryFixture.Library;
        var readiness = new FontCatalogReadiness();
        using var startup = RuntimeFontLibraryFixture.CreateStartupService(library, repository,
            new FileRenameManifestStore(Path.Join(Path.GetTempPath(), "ass-startup-" + Guid.NewGuid().ToString("N"))),
            new InMemoryQuarantineManifestStore(), coordinator, readiness);

        await startup.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await readiness.WaitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        var path = await RuntimeFontLibraryFixture.LookupAsync(library, new FontDescriptor("FakeFont", null, false, false));

        Assert.NotNull(path);
        Assert.Equal("/fonts/published.ttf", path.Value.Path);
        Assert.Equal(1, repository.InitializeCallCount);
        Assert.Equal(1, repository.RuntimeSnapshotLoadCallCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task StartupService_ShouldQueueOneAnalysisAfterClosingInterruptedRequests(bool analysisWaiting, bool nothingInterrupted)
    {
        var token = TestContext.Current.CancellationToken;
        var repository = new InMemoryFontRepository();
        var requests = new FontOperationRequestStore(repository, TimeProvider.System);
        if (!nothingInterrupted)
        {
            await requests.CreateAsync(FontOperationKind.Restore, 5, [10], "restore-interrupted", token);
            Assert.NotNull(await repository.ClaimNextOperationAsync(FontOperationKind.Restore, token));
        }

        if (analysisWaiting)
        {
            await requests.CreateTaskAsync(FontOperationKind.Analyze, "analysis-waiting", token);
        }

        var coordinator = new FontMaintenanceCoordinator();
        using var libraryFixture = new RuntimeFontLibraryFixture(repository, coordinator);
        var readiness = new FontCatalogReadiness();
        using var startup = RuntimeFontLibraryFixture.CreateStartupService(libraryFixture.Library, repository,
            new FileRenameManifestStore(Path.Join(Path.GetTempPath(), "ass-startup-" + Guid.NewGuid().ToString("N"))),
            new InMemoryQuarantineManifestStore(), coordinator, readiness);

        await startup.StartAsync(token);
        Assert.True(await readiness.WaitAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token));

        var analyses = repository.OperationRequests.Where(request => request.Kind == FontOperationKind.Analyze).ToList();
        Assert.Equal(nothingInterrupted || analysisWaiting ? 0 : 1, analyses.Count(request => request.IdempotencyKey.StartsWith("interrupted-recovery:", StringComparison.Ordinal)));
        Assert.All(analyses, request => Assert.Equal(OperationRequestStatus.Pending, request.Status));
        Assert.Equal(nothingInterrupted && !analysisWaiting ? 0 : 1, analyses.Count);
    }

    [Fact]
    public async Task StartupService_ShouldRecheckManifestsWhenAPathAppearsDuringLeaseAcquisition()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Join(Path.GetTempPath(), "ass-startup-" + Guid.NewGuid().ToString("N"));
        var first = RuntimeFile("First", Path.Join(root, "first.ttf"));
        var second = RuntimeFile("Second", Path.Join(root, "second.ttf"));
        var repository = new InMemoryFontRepository();
        await PublishAsync(repository, first, second);
        QuarantineManifest manifest = new()
        {
            Version = 2,
            EvidenceVersion = FontDuplicateAnalyzer.CurrentEvidenceVersion,
            OperationIdempotencyKey = "startup-paths",
            OperationRequestJson = "{}",
            Items = [ToItem(first)]
        };
        var updated = manifest with { Items = [ToItem(first), ToItem(second)] };
        var newPathDiscovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manifests = new Mock<IQuarantineManifestStore> { CallBase = true };
        var reads = 0;
        manifests.Setup(store => store.LoadAllAsync(It.IsAny<CancellationToken>())).Returns(() =>
        {
            var read = Interlocked.Increment(ref reads);
            if (read == 2)
            {
                newPathDiscovered.TrySetResult();
            }

            return Task.FromResult<IReadOnlyList<QuarantineManifest>>(read == 1 ? [manifest] : [updated]);
        });

        var coordinator = new FontMaintenanceCoordinator();
        using var libraryFixture = new RuntimeFontLibraryFixture(repository, coordinator);
        var readiness = new FontCatalogReadiness();
        using var startup = RuntimeFontLibraryFixture.CreateStartupService(libraryFixture.Library, repository,
            new FileRenameManifestStore(root), manifests.Object, coordinator, readiness);
        await using (await coordinator.AcquireExclusiveAsync([second.Path], token))
        {
            await startup.StartAsync(token);
            await newPathDiscovered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        }

        Assert.True(await readiness.WaitAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token));
        Assert.Equal(3, Volatile.Read(ref reads));
        Assert.False(coordinator.IsPathAvailable(first.Path));
        Assert.False(coordinator.IsPathAvailable(second.Path));

        static QuarantineManifestItem ToItem(FontFileRecord file) => new()
        {
            FileId = file.Id,
            SourcePath = file.Path,
            SourcePhysicalIdentity = file.PhysicalIdentity,
            StagingPath = file.Path + ".staged",
            QuarantinePath = file.Path + ".quarantined",
            Sha256 = file.Sha256,
            Replacements = [],
            FaceReplacementProofs = [],
            Status = QuarantineItemStatus.Quarantined
        };
    }

    [Fact]
    public async Task ColdLookups_ShouldNotWaitForAnInProgressStartupLoad()
    {
        var checkedStartup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var initializing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hostStarted = false;
        var host = new Mock<IServerApplicationHost>();
        host.SetupGet(item => item.CoreStartupHasCompleted).Returns(() =>
        {
            var started = Volatile.Read(ref hostStarted);
            checkedStartup.TrySetResult();
            return started;
        });
        var repository = new InMemoryFontRepository
        {
            InitializationDelay = token =>
            {
                initializing.TrySetResult();
                return loading.Task.WaitAsync(token);
            }
        };
        var coordinator = new FontMaintenanceCoordinator();
        using var libraryFixture = new RuntimeFontLibraryFixture(repository, coordinator);
        var library = libraryFixture.Library;
        var readiness = new FontCatalogReadiness();
        using var startup = RuntimeFontLibraryFixture.CreateStartupService(library, repository,
            new FileRenameManifestStore(Path.Join(Path.GetTempPath(), "ass-startup-" + Guid.NewGuid().ToString("N"))),
            new InMemoryQuarantineManifestStore(), coordinator, readiness, host.Object);
        var startupTask = startup.StartAsync(TestContext.Current.CancellationToken);

        try
        {
            Assert.True(startupTask.IsCompletedSuccessfully);
            await checkedStartup.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(0, repository.InitializeCallCount);

            Volatile.Write(ref hostStarted, true);
            await initializing.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var descriptor = new FontDescriptor("FakeFont", null, false, false);
            var lookup = library.AcquireFontAsync(descriptor, [], TestContext.Current.CancellationToken);

            Assert.True(lookup.IsCompletedSuccessfully);
            Assert.Null(await lookup);
            Assert.False(readiness.WaitAsync(TestContext.Current.CancellationToken).IsCompleted);
            Assert.Equal(1, repository.InitializeCallCount);
            Assert.Equal(0, repository.RuntimeSnapshotLoadCallCount);

            loading.TrySetResult();
            Assert.True(await readiness.WaitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        }
        finally
        {
            await startup.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task StartupService_ShouldCancelWithoutOpeningCatalog_WhenJellyfinNeverBecomesReady()
    {
        var checkedStartup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new Mock<IServerApplicationHost>();
        host.SetupGet(item => item.CoreStartupHasCompleted).Returns(() =>
        {
            checkedStartup.TrySetResult();
            return false;
        });
        var repository = new InMemoryFontRepository();
        var coordinator = new FontMaintenanceCoordinator();
        using var libraryFixture = new RuntimeFontLibraryFixture(repository, coordinator);
        var library = libraryFixture.Library;
        var readiness = new FontCatalogReadiness();
        using var startup = RuntimeFontLibraryFixture.CreateStartupService(library, repository,
            new FileRenameManifestStore(Path.Join(Path.GetTempPath(), "ass-startup-" + Guid.NewGuid().ToString("N"))),
            new InMemoryQuarantineManifestStore(), coordinator, readiness, host.Object);
        var token = TestContext.Current.CancellationToken;

        await startup.StartAsync(token);
        await checkedStartup.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        await startup.StopAsync(token);

        Assert.False(await readiness.WaitAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token));
        Assert.Equal(0, repository.InitializeCallCount);
    }

    [Fact]
    public async Task StartupService_ShouldLeaveSnapshotCold_WhenCatalogRecoveryFails()
    {
        var repository = new InMemoryFontRepository();
        var normalizer = new Mock<IFontFilenameNormalizationExecutor>();
        normalizer.Setup(item => item.ReconcileAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("Maintenance journal unavailable."));
        var coordinator = new FontMaintenanceCoordinator();
        using var libraryFixture = new RuntimeFontLibraryFixture(repository, coordinator);
        var library = libraryFixture.Library;
        var readiness = new FontCatalogReadiness();
        using var startup = RuntimeFontLibraryFixture.CreateStartupService(library, repository,
            new FileRenameManifestStore(Path.Join(Path.GetTempPath(), "ass-startup-" + Guid.NewGuid().ToString("N"))),
            new InMemoryQuarantineManifestStore(), coordinator, readiness, normalizer: normalizer.Object);
        var token = TestContext.Current.CancellationToken;

        await startup.StartAsync(token);

        Assert.False(await readiness.WaitAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token));
        Assert.Equal(1, repository.InitializeCallCount);
        Assert.Equal(0, repository.RuntimeSnapshotLoadCallCount);
    }

    [Fact]
    public async Task AcquireFontAsync_ShouldUseLoadedMemoryIndex_WhenRepositoryGenerationChanges()
    {
        var repository = new InMemoryFontRepository();
        await PublishAsync(repository, RuntimeFile("FakeFont", "/fonts/first.ttf"));
        using var libraryFixture = new RuntimeFontLibraryFixture(repository);
        var library = libraryFixture.Library;
        await library.LoadPublishedSnapshotAsync(restoreFencesAsync: null, TestContext.Current.CancellationToken);
        await PublishAsync(repository, RuntimeFile("FakeFont", "/fonts/second.ttf"));

        await using var lease = await library.AcquireFontAsync(
            new FontDescriptor("FakeFont", null, false, false),
            [],
            TestContext.Current.CancellationToken);

        Assert.NotNull(lease);
        Assert.Equal("/fonts/first.ttf", lease.Path);
        Assert.Equal(1, repository.InitializeCallCount);
        Assert.Equal(1, repository.RuntimeSnapshotLoadCallCount);
    }

    [Fact]
    public async Task AcquireFontAsync_ShouldChoosePublishedFaceWithRequiredCharacterCoverage()
    {
        var repository = new InMemoryFontRepository();
        var partial = RuntimeFile("Example", "/fonts/partial.ttf");
        var complete = RuntimeFile("Example", "/fonts/complete.ttf");
        await PublishAsync(
            repository,
            partial with { Faces = [.. partial.Faces.Select(face => face with { UnicodeCoverage = [new UnicodeRange('A', 'A')], RetentionScore = 90 })] },
            complete with { Faces = [.. complete.Faces.Select(face => face with { UnicodeCoverage = [new UnicodeRange('A', 'B')], RetentionScore = 10 })] });
        using var libraryFixture = new RuntimeFontLibraryFixture(repository);
        var library = libraryFixture.Library;
        await library.LoadPublishedSnapshotAsync(restoreFencesAsync: null, TestContext.Current.CancellationToken);

        await using var lease = await library.AcquireFontAsync(
            new FontDescriptor("Example", 400, false, false),
            ['A', 'B'],
            TestContext.Current.CancellationToken);

        Assert.NotNull(lease);
        Assert.Equal("/fonts/complete.ttf", lease.Path);
        Assert.Equal(1, repository.RuntimeSnapshotLoadCallCount);
    }

    [Fact]
    public async Task AcquireFontsAsync_ShouldLeaseASharedFileOnceAndDescribeSupplementsInTheCacheIdentity()
    {
        var token = TestContext.Current.CancellationToken;
        var repository = new InMemoryFontRepository();
        var file = RuntimeFile("Example", "/fonts/family.ttc");
        var regular = file.Faces[0] with { UnicodeCoverage = [new UnicodeRange('A', 'A')] };
        await PublishAsync(repository, file with
        {
            Faces = [regular, regular with { FaceIndex = 1, StyleName = "Bold", Weight = 700, UnicodeCoverage = [new UnicodeRange('A', 'B')] }]
        });
        var coordinator = new FontMaintenanceCoordinator();
        using var libraryFixture = new RuntimeFontLibraryFixture(repository, coordinator);
        var library = libraryFixture.Library;
        await library.LoadPublishedSnapshotAsync(restoreFencesAsync: null, token);
        FontRequest[] requests = [new(new FontDescriptor("Example", 400, false, false), ['A', 'B']), new(new FontDescriptor("Example", 700, true, false), ['B'])];

        await using (var acquisition = await library.AcquireFontsAsync(requests, token))
        {
            Assert.Equal([(0, "A"), (1, "B")], acquisition.Selections[0]!.Parts.Select(part => (part.Face.FaceIndex, string.Concat(part.Characters.Select(character => (char)character)))));
            Assert.Equal(1, Assert.Single(acquisition.Selections[1]!.Parts).Face.FaceIndex);
            Assert.True(coordinator.IsInUse("/fonts/family.ttc"));
            await acquisition.ReleaseAsync("/fonts/family.ttc");
            Assert.False(coordinator.IsInUse("/fonts/family.ttc"));
        }

        var source = Path.Join(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".ass");
        await File.WriteAllTextAsync(source, "[V4+ Styles]\nFormat: Name, Fontname, Fontsize, Bold, Italic\nStyle: Default,Example,20,0,0\n[Events]\nFormat: Layer, Start, End, Style, Text\nDialogue: 0,0:00:00.00,0:00:01.00,Default,AB", token);
        try
        {
            // The in-memory catalog projects no content hash; SQLite snapshots put the file's SHA-256 here.
            Assert.Equal("UNPUBLISHED:0+UNPUBLISHED:1[66]", Assert.Single(library.GetSubtitleDependencies(source).Selections).Value);
        }
        finally
        {
            File.Delete(source);
        }
    }

    [Fact]
    public async Task AcquireFontsAsync_ShouldLeaseTheFallbackFaceOnlyForOutputThatDrawsWithIt()
    {
        var token = TestContext.Current.CancellationToken;
        var repository = new InMemoryFontRepository();
        var example = RuntimeFile("Example", "/fonts/example.ttf");
        var fallback = RuntimeFile("Fallback", "/fonts/fallback.ttf");
        await PublishAsync(
            repository,
            example with { Faces = [example.Faces[0] with { UnicodeCoverage = [new UnicodeRange('A', 'A')] }] },
            fallback with { Faces = [fallback.Faces[0] with { UnicodeCoverage = [new UnicodeRange('A', 'Z')] }] });
        var coordinator = new FontMaintenanceCoordinator();
        using var libraryFixture = new RuntimeFontLibraryFixture(repository, coordinator);
        var library = libraryFixture.Library;
        await library.LoadPublishedSnapshotAsync(restoreFencesAsync: null, token);
        FontRequest[] requests = [new(new FontDescriptor("Example", 400, false, false), ['A', 'B']), new(new FontDescriptor("Missing", 400, false, false), ['C'])];

        await using (var subset = await library.AcquireFontsAsync(requests, token))
        {
            Assert.True(subset.Fallback.IsEmpty);
            Assert.False(coordinator.IsInUse("/fonts/fallback.ttf"));
        }

        // The character Example lacks and the missing font's character both come from the one fallback Face, which
        // is leased with the selections so it cannot be replaced before it is read.
        await using (var sup = await library.AcquireFontsAsync(requests, includeFallback: true, token))
        {
            var part = Assert.Single(sup.Fallback.Parts);
            Assert.Equal("/fonts/fallback.ttf", part.Face.Path);
            Assert.Equal<uint>(['B', 'C'], part.Characters);
            Assert.True(coordinator.IsInUse("/fonts/fallback.ttf"));
        }

        Assert.False(coordinator.IsInUse("/fonts/fallback.ttf"));
    }

    [Fact]
    public async Task AcquireFontAsync_ShouldUseBoundedLooseAliasMatch()
    {
        var repository = new InMemoryFontRepository();
        await PublishAsync(repository, RuntimeFile("Comic Sans MS", "/fonts/comic.ttf"));
        using var libraryFixture = new RuntimeFontLibraryFixture(repository);
        var library = libraryFixture.Library;
        await library.LoadPublishedSnapshotAsync(restoreFencesAsync: null, TestContext.Current.CancellationToken);

        var result = await RuntimeFontLibraryFixture.LookupAsync(library, new FontDescriptor("Comic Sans", null, false, false));

        Assert.NotNull(result);
        Assert.Equal("/fonts/comic.ttf", result.Value.Path);
    }

    private static async Task AssertPreviousMemoryLookupAsync(RuntimeFontLibrary library, InMemoryFontRepository repository)
    {
        var initialized = repository.InitializeCallCount;
        var loaded = repository.RuntimeSnapshotLoadCallCount;
        var descriptor = new FontDescriptor("FakeFont", null, false, false);
        var lookup = library.AcquireFontAsync(descriptor, [], TestContext.Current.CancellationToken);
        Assert.True(lookup.IsCompletedSuccessfully);
        await using var lease = await lookup;
        Assert.NotNull(lease);
        Assert.Equal("/fonts/previous.ttf", lease.Path);
        Assert.Equal(initialized, repository.InitializeCallCount);
        Assert.Equal(loaded, repository.RuntimeSnapshotLoadCallCount);
    }

    private static async Task PublishAsync(InMemoryFontRepository repository, params FontFileRecord[] files)
    {
        var generationId = await repository.BeginGenerationAsync(Jellyfin.Plugin.AssSubsetter.Fonts.Inventory.FontAnalysisInputSnapshot.Empty, [], TestContext.Current.CancellationToken);
        await repository.WriteInventoryAsync(generationId, [.. files.Select(file => file with { GenerationId = generationId })], TestContext.Current.CancellationToken);
        await repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = generationId, Status = AnalysisBatchStatus.Complete, SummaryJson = "{\"faceScores\":[]}" }, TestContext.Current.CancellationToken);
    }

    private static FontFileRecord RuntimeFile(string familyName, string path)
    {
        return new FontFileRecord
        {
            Path = path,
            NormalizedPath = path,
            PhysicalIdentity = path,
            Sha256 = new byte[32],
            Health = FontFileHealth.Healthy,
            Faces =
            [
                new FontFaceRecord
                {
                    FaceIndex = 0,
                    StrictFingerprint = new byte[32],
                    FamilyName = familyName,
                    StyleName = "Regular",
                    Names = [familyName],
                    Weight = 400,
                    Width = 5,
                    Technology = "TrueType"
                }
            ]
        };
    }
}
