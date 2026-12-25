using Jellyfin.Plugin.AssSubsetter.Configuration;
using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Jellyfin.Plugin.AssSubsetter.ScheduledTasks;
using Jellyfin.Plugin.AssSubsetter.Services;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Persistence;
using Jellyfin.Plugin.AssSubsetter.Tests.Services;
using MediaBrowser.Controller;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Jellyfin.Plugin.AssSubsetter.Tests.ScheduledTasks;

public sealed partial class FontMaintenanceTaskTests
{
    private static readonly string[] _publicationSteps = ["prepare", "validate", "publish"];

    [Fact]
    public async Task CancellationDuringPreparationKeepsOldSet()
    {
        var repository = new InMemoryFontRepository();
        var old = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], CancellationToken.None);
        var previous = await repository.PublishAnalysisAsync(Analysis(old), CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        using var executor = CreateExecutor(repository,
            prepare: async (_, token) =>
            {
                await cancellation.CancelAsync();
                return await Task.FromCanceled<FontRenameCandidatePreparation>(token);
            },
            validate: (_, _) => throw new InvalidOperationException("Validation must follow candidate preparation."),
            publish: (_, _) => throw new InvalidOperationException("Cancelled preparation must not publish."));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executor.RunScheduledMaintenanceAsync(FontMaintenanceStages.Analyze, 0, new InlineProgress(_ => { }), cancellation.Token));
        Assert.Equal(previous.Id, (await repository.GetLatestCompleteAnalysisAsync(CancellationToken.None))!.Id);
        Assert.Equal(old, (await repository.GetDatabaseHealthAsync(CancellationToken.None)).PublishedGenerationId);
        Assert.Equal(OperationRequestStatus.Cancelled, Assert.Single(repository.OperationRequests).Status);
    }

    [Fact]
    public async Task UnchangedScanKeepsIdsAndRepairsMissingCandidates()
    {
        var repository = new InMemoryFontRepository();
        var generation = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], CancellationToken.None);
        var current = await repository.PublishAnalysisAsync(Analysis(generation) with { EvidenceVersion = FontDuplicateAnalyzer.CurrentEvidenceVersion }, CancellationToken.None);
        var rules = new FontNamingRules(FontNamingRules.DefaultFileNameTemplate, "", false);
        var requirements = new FontRenameCandidateReadRequirements(rules.GetFingerprint(), "", "", FontDuplicateAnalyzer.CurrentEvidenceVersion, FontRenamePlanner.CurrentCandidateVersion);
        var repairs = 0;
        using var executor = CreateExecutor(repository,
            refresh: (_, _, _) => Task.FromResult(new FontInventoryScanResult(generation, false, FontAnalysisInputSnapshot.Empty, [])),
            analyze: (_, _) => throw new InvalidOperationException("No new analysis expected."),
            publish: (_, _) => throw new InvalidOperationException("No publication expected."),
            repairCandidates: async (id, token) =>
            {
                if ((await repository.GetRenameCandidateContextAsync(requirements, token)).IsCurrent) return;
                repairs++;
                var state = new FontRenameCandidateState(generation, current.Id, rules, rules.GetFingerprint(), FontRenamePlanner.CurrentCandidateVersion, FontRenameCandidateGenerationStatus.Pending, null, id, null);
                await repository.SetRenameCandidateStateAsync(state, requirements, token);
                await repository.SaveRenameCandidatesAsync(new(state with { Status = FontRenameCandidateGenerationStatus.Ready }, []), requirements, id, token);
            });
        for (var i = 0; i < 2; i++)
        {
            var result = await executor.RunScheduledMaintenanceAsync(FontMaintenanceStages.Analyze, 0, new InlineProgress(_ => { }), CancellationToken.None);
            Assert.Equal(current.Id, result.BatchId);
            Assert.Equal(FontTaskOutcome.NoChanges, result.Outcome);
        }

        Assert.Equal(1, repairs);
        Assert.True((await repository.GetRenameCandidateContextAsync(requirements, CancellationToken.None)).IsCurrent);
        Assert.Equal(generation, (await repository.GetDatabaseHealthAsync(CancellationToken.None)).PublishedGenerationId);
        Assert.Equal(current.Id, (await repository.GetLatestCompleteAnalysisAsync(CancellationToken.None))!.Id);
    }

    [Fact]
    public async Task CandidatePreparationMustPrecedeFinalInputValidation()
    {
        var repository = new InMemoryFontRepository();
        var calls = new List<string>();
        var rules = new FontNamingRules(FontNamingRules.DefaultFileNameTemplate, "", false);
        var prepared = new FontRenameCandidatePreparation(new(1, 0, rules, rules.GetFingerprint(), FontRenamePlanner.CurrentCandidateVersion, FontRenameCandidateGenerationStatus.Ready, DateTimeOffset.UtcNow, null, null), []);
        using var executor = CreateExecutor(repository,
            prepare: (_, _) => { calls.Add("prepare"); return Task.FromResult(prepared); },
            validate: (_, _) => { calls.Add("validate"); return Task.CompletedTask; },
            publishPrepared: (batch, received, _) =>
            {
                Assert.Same(prepared, received);
                calls.Add("publish");
                return Task.FromResult(batch);
            });
        await executor.RunScheduledMaintenanceAsync(FontMaintenanceStages.Analyze, 0, new InlineProgress(_ => { }), CancellationToken.None);
        Assert.Equal(_publicationSteps, calls);
    }

    [Theory]
    [InlineData(FontOperationKind.Analyze)]
    [InlineData(FontOperationKind.RebuildDerivedData)]
    [InlineData(FontOperationKind.Quarantine)]
    [InlineData(FontOperationKind.Purge)]
    [InlineData(FontOperationKind.NormalizeNames)]
    [InlineData(FontOperationKind.RollbackNames)]
    public async Task LatePendingReplayMustNotSynthesizeWorkWhenAuthorizationWasAlreadyConsumed(FontOperationKind kind)
    {
        var repository = new InMemoryFontRepository();
        var normalizer = new RecordingFilenameNormalizer();
        using var executor = CreateExecutor(repository, filenameNormalizer: normalizer);
        var result = await executor.ExecutePendingOperationAsync(kind, new InlineProgress(_ => { }), CancellationToken.None);
        Assert.Equal(FontTaskOutcome.RequestMissing, result.Outcome);
        Assert.Empty(repository.OperationRequests);
        Assert.Equal(0, normalizer.LatestPlanRequestCalls);
        Assert.Equal(0, normalizer.ExecuteCalls);
    }

    [Fact]
    public async Task AnalysisRequest_ShouldRunInTheNewCatalogWhenADamagedOneIsReplaced()
    {
        var repository = new InMemoryFontRepository { CatalogIsDamaged = true };
        await repository.CreateOperationRequestAsync(new OperationRequest { Kind = FontOperationKind.Analyze, Status = OperationRequestStatus.Pending, IdempotencyKey = "button", RequestJson = "{}" }, CancellationToken.None);
        using var executor = CreateExecutor(repository);

        var result = await executor.ExecutePendingOperationAsync(FontOperationKind.Analyze, new InlineProgress(_ => { }), CancellationToken.None);

        Assert.NotEqual(FontTaskOutcome.RequestMissing, result.Outcome);
        var request = Assert.Single(repository.OperationRequests);
        Assert.Equal((result.OperationRequestId, OperationRequestStatus.Complete), (request.Id, request.Status));
    }

    [Fact]
    public async Task UnchangedAnalysisRequest_ShouldReuseBatchWithoutAnalysisOrPublication()
    {
        var repository = new InMemoryFontRepository { ThrowOnFullAnalysisReads = true };
        var generation = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], CancellationToken.None);
        var current = await repository.PublishAnalysisAsync(Analysis(generation) with { EvidenceVersion = FontDuplicateAnalyzer.CurrentEvidenceVersion }, CancellationToken.None);

        using var executor = CreateExecutor(repository,
            refresh: (_, _, _) => Task.FromResult(new FontInventoryScanResult(generation, false, FontAnalysisInputSnapshot.Empty, [])),
            analyze: (_, _) => throw new InvalidOperationException("Unchanged scan must not analyze"),
            publish: (_, _) => throw new InvalidOperationException("Unchanged scan must not publish"));
        var result = await executor.RunScheduledMaintenanceAsync(FontMaintenanceStages.Analyze, 0, new InlineProgress(_ => { }), CancellationToken.None);
        Assert.Equal(FontTaskOutcome.NoChanges, result.Outcome);
        Assert.Equal(current.Id, result.BatchId);
        Assert.Equal(OperationRequestStatus.Complete, Assert.Single(repository.OperationRequests).Status);
    }

    [Theory]
    [InlineData("policy")]
    [InlineData("content")]
    [InlineData("cancel")]
    [InlineData("superseded")]
    public async Task UnchangedAnalysisRequestRejectsDriftBeforeReportingReuse(string drift)
    {
        var root = Path.Join(Path.GetTempPath(), "reuse-drift-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Join(root, "font.ttf");
            await System.IO.File.WriteAllBytesAsync(path, [1, 2, 3, 4], TestContext.Current.CancellationToken);
            var repository = new InMemoryFontRepository();
            string? protectedRoot = null;
            using var cancellation = new CancellationTokenSource();
            using var scanner = new FontInventoryScanner(repository, () => new FontDirectoryPolicyResolver(root, protectedRoot, null, false), new PathPhysicalFileIdentityProvider(), NullLogger<FontInventoryScanner>.Instance);
            var initial = await scanner.StageAsync(cancellationToken: CancellationToken.None);
            await repository.PublishAnalysisAsync(Analysis(initial.GenerationId) with { EvidenceVersion = FontDuplicateAnalyzer.CurrentEvidenceVersion }, CancellationToken.None);
            var expectedGeneration = initial.GenerationId;
            using var executor = CreateExecutor(repository,
                refresh: async (progress, force, token) =>
                {
                    var scan = await scanner.StageAsync(progress, force, token);
                    Assert.False(scan.HasChanges);
                    if (drift == "policy") protectedRoot = root;
                    if (drift == "content")
                    {
                        // Validation compares metadata, so the rewrite must move the modification time as a writer does.
                        var modified = System.IO.File.GetLastWriteTimeUtc(path);
                        await System.IO.File.WriteAllBytesAsync(path, [4, 3, 2, 1], CancellationToken.None);
                        System.IO.File.SetLastWriteTimeUtc(path, modified.AddSeconds(2));
                    }
                    if (drift == "cancel") await cancellation.CancelAsync();
                    if (drift == "superseded")
                    {
                        expectedGeneration = await repository.BeginGenerationAsync(scan.Input, [], CancellationToken.None);
                        await repository.WriteInventoryAsync(expectedGeneration, [.. repository.PublishedFiles.Select(file => file with { GenerationId = expectedGeneration })], CancellationToken.None);
                        await repository.PublishAnalysisAsync(Analysis(expectedGeneration) with { EvidenceVersion = FontDuplicateAnalyzer.CurrentEvidenceVersion }, CancellationToken.None);
                    }
                    return scan;
                },
                analyze: (_, _) => throw new NotSupportedException("Unchanged input must not analyze"),
                publish: (_, _) => throw new NotSupportedException("Unchanged input must not publish"),
                validate: (scan, token) => scanner.ValidatePublicationInputsAsync(scan, token));
            if (drift == "cancel")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executor.RunScheduledMaintenanceAsync(FontMaintenanceStages.Analyze, 0, new InlineProgress(_ => { }), cancellation.Token));
            else
                await Assert.ThrowsAsync<InvalidOperationException>(() => executor.RunScheduledMaintenanceAsync(FontMaintenanceStages.Analyze, 0, new InlineProgress(_ => { }), cancellation.Token));
            Assert.Equal(expectedGeneration, (await repository.GetDatabaseHealthAsync(CancellationToken.None)).PublishedGenerationId);
            var request = Assert.Single(repository.OperationRequests);
            Assert.Equal(drift == "cancel" ? OperationRequestStatus.Cancelled : OperationRequestStatus.Failed, request.Status);
            Assert.Null(request.ResultJson);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void RegisterServices_ShouldResolveTheSharedMaintenanceAndOperationSchedulingGraph()
    {
        var services = new ServiceCollection();
        new PluginServiceRegistrator().RegisterServices(services, Mock.Of<IServerApplicationHost>());
        services.AddSingleton<IFontRepository>(new InMemoryFontRepository());
        services.AddSingleton(FontStoragePaths.Create(Path.GetTempPath()));
        services.AddSingleton<Func<PluginConfiguration>>(() => new());
        services.AddSingleton(Mock.Of<ITaskManager>());
        services.AddLogging();
        using var provider = services.BuildServiceProvider();

        var executor = provider.GetRequiredService<IFontMaintenanceTaskExecutor>();
        var scheduler = provider.GetRequiredService<FontOperationRequestScheduler>();
        Assert.Same(executor, provider.GetRequiredService<IFontMaintenanceTaskExecutor>());
        Assert.Same(scheduler, provider.GetRequiredService<IFontOperationRequestDispatcher>());
        Assert.NotNull(ActivatorUtilities.CreateInstance<Jellyfin.Plugin.AssSubsetter.Fonts.Api.FontManagementController>(provider));
    }

    [Fact]
    public async Task RegisterServices_ShouldResolveProductionCacheManagerWithoutConstructorAmbiguity()
    {
        var services = new ServiceCollection();
        new PluginServiceRegistrator().RegisterServices(services, Mock.Of<IServerApplicationHost>());
        var repository = new InMemoryFontRepository();
        services.AddSingleton<IFontRepository>(repository);
        services.AddSingleton<Func<Jellyfin.Plugin.AssSubsetter.Configuration.PluginConfiguration>>(() => new());
        services.AddLogging();
        using var provider = services.BuildServiceProvider();

        var library = provider.GetRequiredService<RuntimeFontLibrary>();

        Assert.Same(library, provider.GetRequiredService<RuntimeFontLibrary>());
        Assert.Null(await RuntimeFontLibraryFixture.LookupAsync(library, new Jellyfin.Plugin.AssSubsetter.Models.FontDescriptor("Cold Font", null, false, false)));
        Assert.Equal(0, repository.InitializeCallCount);
    }

    [Fact]
    public void RegisterServices_ShouldResolveStartupServiceWithoutConstructorAmbiguity()
    {
        var services = new ServiceCollection();
        new PluginServiceRegistrator().RegisterServices(services, Mock.Of<IServerApplicationHost>());
        services.AddSingleton<IFontRepository>(new InMemoryFontRepository());
        services.AddSingleton(Mock.Of<IServerApplicationHost>());
        services.AddSingleton(FontStoragePaths.Create(Path.GetTempPath()));
        services.AddSingleton<Func<Jellyfin.Plugin.AssSubsetter.Configuration.PluginConfiguration>>(() => new());
        services.AddLogging();
        using var provider = services.BuildServiceProvider();

        using var startup = ActivatorUtilities.CreateInstance<FontRuntimeSnapshotStartupService>(provider);

        Assert.NotNull(startup);
    }

    [Fact]
    public void PluginServiceRegistrator_ShouldRegisterOneSingletonMaintenanceGraph()
    {
        var services = new ServiceCollection();
        new PluginServiceRegistrator().RegisterServices(services, Mock.Of<IServerApplicationHost>());

        AssertSingleton<FontDatabase>(services);
        AssertSingleton<IFontRepository>(services);
        AssertSingleton<IFontAnalysisEvidenceSource>(services);
        AssertSingleton<FontDuplicateAnalyzer>(services);
        AssertSingleton<FontOperationRequestStore>(services);
        AssertSingleton<FontQuarantineManager>(services);
        AssertSingleton<IFontFilenameNormalizationExecutor>(services);
        AssertSingleton<IFontMaintenanceTaskExecutor>(services);
        AssertSingleton<FontRestoreRequestWorker>(services);
        AssertSingleton<IFontRestoreRequestDispatcher>(services);
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IHostedService) && descriptor.ImplementationFactory is not null);
        Assert.Contains(
            services,
            descriptor => descriptor.ServiceType == typeof(IHostedService)
                && descriptor.ImplementationType == typeof(FontRuntimeSnapshotStartupService));
    }

    [Fact]
    public async Task ScheduledAnalysis_StageAnalyzeThenPublishInOrder()
    {
        var calls = new List<string>();
        var repository = new InMemoryFontRepository();
        using var executor = CreateExecutor(
            repository,
            refresh: (_, _, _) =>
            {
                calls.Add("refresh");
                return Task.FromResult(new FontInventoryScanResult(7, true, FontAnalysisInputSnapshot.Empty, []));
            },
            analyze: (generationId, _) =>
            {
                calls.Add("analyze:" + generationId);
                return Task.FromResult(Analysis(generationId, 91));
            },
            publish: (generationId, _) =>
            {
                calls.Add("publish:" + generationId.GenerationId);
                return Task.FromResult(generationId with { Id = generationId.Id == 0 ? 1 : generationId.Id });
            });

        var result = await executor.RunScheduledMaintenanceAsync(
            FontMaintenanceStages.Analyze,
            0,
            new InlineProgress(_ => { }),
            CancellationToken.None);

        Assert.Equal(["refresh", "analyze:7", "publish:7"], calls);
        Assert.Equal(91, result.BatchId);
    }

    [Fact]
    public async Task ScheduledAnalysis_ScaleAnalysisProgressAfterInventory()
    {
        var repository = new InMemoryFontRepository();
        var values = new List<double>();
        double? inventoryComplete = null;
        double? analysisHalfway = null;
        using var executor = CreateExecutor(
            repository,
            refresh: (progress, _, _) =>
            {
                progress?.Report(100);
                inventoryComplete = values[^1];
                return Task.FromResult(new FontInventoryScanResult(7, true, FontAnalysisInputSnapshot.Empty, []));
            },
            analyzeWithProgress: (generationId, progress, _) =>
            {
                progress?.Report(50);
                analysisHalfway = values[^1];
                return Task.FromResult(Analysis(generationId, 91));
            });

        await executor.RunScheduledMaintenanceAsync(FontMaintenanceStages.Analyze, 0, new InlineProgress(values.Add), CancellationToken.None);

        // A finished inventory is not the end of the run: analysis continues above it, and both stay
        // within the analysis stage's share, which ends no later than halfway because database optimization follows.
        Assert.True(
            0 < inventoryComplete && inventoryComplete < analysisHalfway && analysisHalfway <= 50,
            $"Inventory finished at {inventoryComplete}, analysis was halfway at {analysisHalfway}.");
        Assert.Equal(values.Order(), values);
        Assert.Equal(100, values[^1]);
    }
    [Fact]
    public async Task DisposeDuringAnalysis_ShouldNotReplaceTaskCompletionWithGateDisposalFailure()
    {
        var repository = new InMemoryFontRepository();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Disposed again at the end if the run throws before the test disposes it on purpose.
        using var executor = CreateExecutor(
            repository,
            refresh: (_, _, _) => Task.FromResult(new FontInventoryScanResult(7, true, FontAnalysisInputSnapshot.Empty, [])),
            analyze: async (generationId, _) =>
            {
                entered.SetResult();
                await release.Task;
                return Analysis(generationId, 91);
            });

        var operation = executor.RunScheduledMaintenanceAsync(FontMaintenanceStages.Analyze, 0, new InlineProgress(_ => { }), CancellationToken.None);
        await entered.Task;
        executor.Dispose();
        release.SetResult();

        var result = await operation;
        Assert.Equal(91, result.BatchId);
    }

    [Fact]
    public async Task ScheduledAnalysis_RecoverHistoricalIdsBeforeAllocatingTaskRequest()
    {
        var repository = new InMemoryFontRepository();
        var recovered = false;
        var normalizer = new RecordingFilenameNormalizer
        {
            Recovery = () =>
            {
                Assert.Empty(repository.OperationRequests);
                recovered = true;
            }
        };
        using var executor = CreateExecutor(repository, filenameNormalizer: normalizer, refresh: (_, _, _) =>
        {
            Assert.True(recovered);
            return Task.FromResult(new FontInventoryScanResult(1L, true, FontAnalysisInputSnapshot.Empty, []));
        });
        await executor.RunScheduledMaintenanceAsync(FontMaintenanceStages.Analyze, 0, new InlineProgress(_ => { }), CancellationToken.None);
        Assert.Single(repository.OperationRequests);
    }

    [Fact]
    public async Task PendingAnalysisClaimsAndCompletesAnExplicitRequest()
    {
        var repository = new InMemoryFontRepository();
        var request = await CreateTaskRequestAsync(repository, FontOperationKind.Analyze, "explicit-analyze");
        using var executor = CreateExecutor(
            repository,
            refresh: (_, _, _) => Task.FromResult(new FontInventoryScanResult(7, true, FontAnalysisInputSnapshot.Empty, [])),
            analyze: (generationId, _) => Task.FromResult(Analysis(generationId, 91)));

        var result = await executor.ExecutePendingOperationAsync(FontOperationKind.Analyze, new InlineProgress(_ => { }),
            CancellationToken.None);

        var persisted = Assert.Single(repository.OperationRequests);
        Assert.Equal(request.Id, result.OperationRequestId);
        Assert.Equal(91, result.BatchId);
        Assert.Equal(OperationRequestStatus.Complete, persisted.Status);
        Assert.NotNull(persisted.ClaimedUtc);
        Assert.NotNull(persisted.CompletedUtc);
    }

    [Fact]
    public async Task PendingAnalysisProcessesRebuildDerivedDataRequests()
    {
        var repository = new InMemoryFontRepository();
        var request = await CreateTaskRequestAsync(repository, FontOperationKind.RebuildDerivedData, "rebuild-request");
        using var executor = CreateExecutor(repository, refresh: (_, _, _) => Task.FromResult(new FontInventoryScanResult(1L, true, FontAnalysisInputSnapshot.Empty, [])));

        var result = await executor.ExecutePendingOperationAsync(FontOperationKind.RebuildDerivedData, new InlineProgress(_ => { }), CancellationToken.None);

        var persisted = Assert.Single(repository.OperationRequests);
        Assert.Equal(request.Id, result.OperationRequestId);
        Assert.Equal(OperationRequestStatus.Complete, persisted.Status);
    }

    [Fact]
    public async Task ScheduledAnalysis_SynthesizeClaimAndCompleteOneAnalyzeRequest()
    {
        var repository = new InMemoryFontRepository();
        using var executor = CreateExecutor(
            repository,
            refresh: (_, _, _) => Task.FromResult(new FontInventoryScanResult(7, true, FontAnalysisInputSnapshot.Empty, [])),
            analyze: (generationId, _) => Task.FromResult(Analysis(generationId, 91)));

        var result = await executor.RunScheduledMaintenanceAsync(
            FontMaintenanceStages.Analyze,
            0,
            new InlineProgress(_ => { }),
            CancellationToken.None);

        var persisted = Assert.Single(repository.OperationRequests);
        Assert.Equal(FontOperationKind.Analyze, persisted.Kind);
        Assert.Equal(persisted.Id, result.OperationRequestId);
        Assert.Equal(OperationRequestStatus.Complete, persisted.Status);
    }

    [Theory]
    [InlineData(FontOperationKind.Analyze, false)]
    [InlineData(FontOperationKind.Analyze, true)]
    [InlineData(FontOperationKind.Purge, false)]
    [InlineData(FontOperationKind.Purge, true)]
    public async Task PendingOperationRecordsWhyTheClaimedRequestStoppedAndRetainsItsIdentifier(FontOperationKind kind, bool cancelled)
    {
        var repository = new InMemoryFontRepository();
        var request = await CreateTaskRequestAsync(repository, kind, cancelled ? "cancelled" : "failing");
        using var cancellation = new CancellationTokenSource();
        async Task<T> Interrupt<T>()
        {
            if (!cancelled)
            {
                throw new InvalidOperationException("operation failure");
            }

            await cancellation.CancelAsync();
            return await Task.FromCanceled<T>(cancellation.Token);
        }

        using var executor = kind == FontOperationKind.Purge
            ? CreateExecutor(repository, purge: _ => Interrupt<int>())
            : CreateExecutor(
                repository,
                refresh: (_, _, _) => Task.FromResult(new FontInventoryScanResult(7, true, FontAnalysisInputSnapshot.Empty, [])),
                analyze: (_, _) => Interrupt<AnalysisBatch>());

        var exception = await Assert.ThrowsAnyAsync<Exception>(
            () => executor.ExecutePendingOperationAsync(kind, new InlineProgress(_ => { }), cancellation.Token));

        var persisted = Assert.Single(repository.OperationRequests);
        Assert.Equal(request.Id, Assert.IsType<long>(exception.Data[FontScheduledTaskExecution.OperationRequestIdDataKey]));
        if (cancelled)
        {
            Assert.IsAssignableFrom<OperationCanceledException>(exception);
            Assert.Equal(OperationRequestStatus.Cancelled, persisted.Status);
        }
        else
        {
            Assert.IsType<InvalidOperationException>(exception);
            Assert.Equal(OperationRequestStatus.Failed, persisted.Status);
            Assert.Equal("operation failure", persisted.Error);
        }
    }

    [Fact]
    public async Task PendingAnalysisFailsWhenTheAnalysisBatchIsIncomplete()
    {
        var repository = new InMemoryFontRepository();
        await CreateTaskRequestAsync(repository, FontOperationKind.Analyze, "stale-analyze");
        using var executor = CreateExecutor(
            repository,
            refresh: (_, _, _) => Task.FromResult(new FontInventoryScanResult(7, true, FontAnalysisInputSnapshot.Empty, [])),
            analyze: (generationId, _) => Task.FromResult(Analysis(generationId, 91) with { Status = AnalysisBatchStatus.Stale }));

        var result = await executor.ExecutePendingOperationAsync(FontOperationKind.Analyze, new InlineProgress(_ => { }),
            CancellationToken.None);

        Assert.Equal(FontTaskOutcome.Stale, result.Outcome);
        Assert.Equal(OperationRequestStatus.Failed, Assert.Single(repository.OperationRequests).Status);
    }

    [Fact]
    public async Task ScheduledQuarantine_SkipWhenAnalysisIsMissingOrStale()
    {
        var repository = new InMemoryFontRepository();
        var quarantineCalls = 0;
        var purgeCalls = 0;
        using var executor = CreateExecutor(
            repository,
            quarantine: (_, _, _) =>
            {
                quarantineCalls++;
                return Task.FromResult(Maintenance(1));
            },
            purge: _ =>
            {
                purgeCalls++;
                return Task.FromResult(0);
            });

        var missing = await executor.RunScheduledMaintenanceAsync(FontMaintenanceStages.Quarantine, 0, new InlineProgress(_ => { }), CancellationToken.None);

        var generationId = await repository.BeginGenerationAsync(Jellyfin.Plugin.AssSubsetter.Fonts.Inventory.FontAnalysisInputSnapshot.Empty, [], CancellationToken.None);
        await repository.WriteInventoryAsync(generationId, [File(10, generationId)], CancellationToken.None);

        await repository.PublishAnalysisAsync(Analysis(generationId), CancellationToken.None);
        await repository.MarkAnalysisStaleAsync(generationId, CancellationToken.None);
        var stale = await executor.RunScheduledMaintenanceAsync(FontMaintenanceStages.Quarantine, 0, new InlineProgress(_ => { }), CancellationToken.None);

        Assert.Equal(FontTaskOutcome.AnalysisMissing, missing.Outcome);
        Assert.Equal(FontTaskOutcome.AnalysisMissing, stale.Outcome);
        Assert.Equal(0, quarantineCalls);
        Assert.Equal(0, purgeCalls);
    }

    [Fact]
    public async Task ScheduledQuarantine_SynthesizeAndExecuteOneCurrentRequest()
    {
        var repository = new InMemoryFontRepository();
        var generationId = await repository.BeginGenerationAsync(Jellyfin.Plugin.AssSubsetter.Fonts.Inventory.FontAnalysisInputSnapshot.Empty, [], CancellationToken.None);
        await repository.WriteInventoryAsync(generationId, [File(10, generationId)], CancellationToken.None);
        var analysis = await repository.PublishAnalysisAsync(
            Analysis(generationId) with
            {
                Groups =
                [
                    new DuplicateGroupRecord
                    {
                        RetainedFaceId = 100,
                        ReclaimableBytes = 20,
                        EvidenceJson = "{}",
                        Members =
                        [
                            new DuplicateGroupMemberRecord
                            {
                                FaceId = 100,
                                FileId = 1,
                                Decision = DuplicateGroupMemberDecision.Retained,
                                ScoreJson = "{}",
                                Reason = "retained"
                            },
                            new DuplicateGroupMemberRecord
                            {
                                FaceId = 101,
                                FileId = 10,
                                Decision = DuplicateGroupMemberDecision.QuarantineCandidate,
                                ScoreJson = "{}",
                                Reason = "duplicate"
                            }
                        ]
                    }
                ]
            },
            CancellationToken.None);
        OperationRequest? observed = null;
        repository.ThrowOnFullAnalysisReads = true;
        using var executor = CreateExecutor(
            repository,
            quarantine: (request, _, _) =>
            {
                observed = request;
                return Task.FromResult(Maintenance(44, request.Id));
            });

        var result = await executor.RunScheduledMaintenanceAsync(FontMaintenanceStages.Quarantine, 0, new InlineProgress(_ => { }), CancellationToken.None);

        Assert.NotNull(observed);
        Assert.Equal(analysis.Id, observed.AnalysisBatchId);
        Assert.Equal(FontOperationKind.Quarantine, observed.Kind);
        Assert.Equal(44, result.BatchId);
        Assert.Null(await repository.ClaimNextOperationAsync(FontOperationKind.Quarantine, CancellationToken.None));
    }

    [Fact]
    public async Task Quarantine_ShouldQueueOneAnalysisAfterMovingFonts()
    {
        var repository = new InMemoryFontRepository();
        var analysis = await PublishOneQuarantineCandidateAsync(repository);
        using var executor = CreateExecutor(
            repository,
            quarantine: (request, _, _) => Task.FromResult(Maintenance(44, request.Id) with { Items = [MovedItem(10, QuarantineItemStatus.Quarantined)] }));

        await executor.RunScheduledMaintenanceAsync(FontMaintenanceStages.Quarantine, 0, new InlineProgress(_ => { }), CancellationToken.None);

        var quarantine = (await repository.GetOperationRequestByIdempotencyKeyAsync("scheduled-quarantine:" + analysis.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), CancellationToken.None))!;
        var refresh = await repository.GetOperationRequestByIdempotencyKeyAsync("maintenance-refresh:" + quarantine.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), CancellationToken.None);
        Assert.Equal(FontOperationKind.Analyze, refresh?.Kind);
        Assert.Equal(OperationRequestStatus.Pending, refresh?.Status);
    }

    [Theory]
    [InlineData(true, QuarantineItemStatus.Restored, false)]
    [InlineData(false, QuarantineItemStatus.Restored, true)]
    [InlineData(false, QuarantineItemStatus.DestinationOccupied, false)]
    public async Task Restore_ShouldQueueAnalysisOnlyWhenItRestoredAFontAndNoneIsWaiting(bool analysisPending, QuarantineItemStatus resultStatus, bool expectQueued)
    {
        var repository = new InMemoryFontRepository();
        var requestStore = new FontOperationRequestStore(repository, TimeProvider.System);
        if (analysisPending)
        {
            await requestStore.CreateTaskAsync(FontOperationKind.Analyze, "already-waiting", CancellationToken.None);
        }

        var restore = await requestStore.CreateAsync(FontOperationKind.Restore, 5, [10], "restore-1", CancellationToken.None);
        using var executor = CreateExecutor(
            repository,
            requestStore,
            restore: (request, _) => Task.FromResult(Maintenance(51, request.Id, FontOperationKind.Restore) with { Items = [MovedItem(10, resultStatus), MovedItem(11, QuarantineItemStatus.Restored)] }));

        await executor.RestoreQuarantinedFontsAsync(CancellationToken.None);

        var refresh = await repository.GetOperationRequestByIdempotencyKeyAsync("maintenance-refresh:" + restore.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), CancellationToken.None);
        Assert.Equal(expectQueued, refresh is not null);
    }

    [Theory]
    [InlineData(QuarantineItemStatus.FailedIo, false)]
    [InlineData(QuarantineItemStatus.Restored, true)]
    public async Task Restore_ShouldNotCountAFontAnEarlierRequestAlreadyRestored(QuarantineItemStatus retriedStatus, bool expectQueued)
    {
        var repository = new InMemoryFontRepository();
        var requestStore = new FontOperationRequestStore(repository, TimeProvider.System);
        var quarantined = await repository.SaveMaintenanceBatchAsync(
            Maintenance(0, 1) with { Status = MaintenanceBatchStatus.Partial, Items = [MovedItem(10, QuarantineItemStatus.Restored), MovedItem(11, QuarantineItemStatus.FailedIo)] },
            CancellationToken.None);
        var restore = await requestStore.CreateAsync(FontOperationKind.Restore, quarantined.Id, [10, 11], "restore-retry", CancellationToken.None);
        using var executor = CreateExecutor(
            repository,
            requestStore,
            restore: (request, _) => Task.FromResult(quarantined with { Items = [MovedItem(10, QuarantineItemStatus.Restored), MovedItem(11, retriedStatus)] }));

        await executor.RestoreQuarantinedFontsAsync(CancellationToken.None);

        var refresh = await repository.GetOperationRequestByIdempotencyKeyAsync("maintenance-refresh:" + restore.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), CancellationToken.None);
        Assert.Equal(expectQueued, refresh is not null);
    }

    [Theory]
    [InlineData(FontOperationKind.Quarantine, true, true)]
    [InlineData(FontOperationKind.Quarantine, false, true)]
    [InlineData(FontOperationKind.Restore, true, true)]
    [InlineData(FontOperationKind.Restore, false, true)]
    [InlineData(FontOperationKind.Restore, false, false)]
    public async Task InterruptedMaintenance_ShouldQueueAnalysisForFontsItAlreadyMoved(FontOperationKind kind, bool cancelled, bool moved)
    {
        var repository = new InMemoryFontRepository();
        var requestStore = new FontOperationRequestStore(repository, TimeProvider.System);
        var analysis = await PublishOneQuarantineCandidateAsync(repository);
        var batch = kind == FontOperationKind.Restore
            ? await repository.SaveMaintenanceBatchAsync(Maintenance(0, 1) with { Items = [MovedItem(10, QuarantineItemStatus.Quarantined), MovedItem(11, QuarantineItemStatus.Quarantined)] }, CancellationToken.None)
            : null;
        var request = await requestStore.CreateAsync(kind, batch?.Id ?? analysis.Id, [10, 11], "interrupted", CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        async Task<MaintenanceBatch> StopHalfway(OperationRequest running)
        {
            var status = kind == FontOperationKind.Restore ? QuarantineItemStatus.Restored : QuarantineItemStatus.Quarantined;
            if (moved)
            {
                await (batch is null
                    ? repository.SaveMaintenanceBatchAsync(Maintenance(0, running.Id) with { Items = [MovedItem(10, status)] }, CancellationToken.None)
                    : repository.UpdateMaintenanceBatchAsync(batch with { Items = [MovedItem(10, status)] }, CancellationToken.None));
            }

            if (cancelled)
            {
                await cancellation.CancelAsync();
                cancellation.Token.ThrowIfCancellationRequested();
            }

            throw new InvalidDataException("damaged");
        }

        using var executor = CreateExecutor(repository, requestStore, quarantine: (running, _, _) => StopHalfway(running), restore: (running, _) => StopHalfway(running));

        var thrown = await Record.ExceptionAsync(() => kind == FontOperationKind.Restore
            ? executor.RestoreQuarantinedFontsAsync(cancellation.Token)
            : executor.ExecutePendingOperationAsync(FontOperationKind.Quarantine, new InlineProgress(_ => { }), cancellation.Token));

        Assert.True(cancelled ? thrown is OperationCanceledException : thrown is InvalidDataException);
        Assert.Equal(cancelled ? OperationRequestStatus.Cancelled : OperationRequestStatus.Failed, (await repository.GetOperationRequestAsync(request.Id, CancellationToken.None))!.Status);
        Assert.Equal(moved ? 1 : 0, repository.OperationRequests.Count(item => item.Kind == FontOperationKind.Analyze && item.Status == OperationRequestStatus.Pending));
    }

    [Fact]
    public async Task ScheduledQuarantine_ShouldNotMistakeARequestImportedFromAnEarlierCatalogForItsOwn()
    {
        var repository = new InMemoryFontRepository();
        var analysis = await PublishOneQuarantineCandidateAsync(repository);
        var key = "scheduled-quarantine:" + analysis.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        // Recovery imports a request without its analysis, which the recreated catalog no longer has.
        var imported = await repository.CreateOperationRequestAsync(
            new OperationRequest
            {
                Kind = FontOperationKind.Quarantine,
                Status = OperationRequestStatus.Complete,
                IdempotencyKey = key,
                RequestJson = FontOperationRequestPayloadCodec.CreateSelectionJson(analysis.Id, [77])
            },
            CancellationToken.None);
        var executed = new List<OperationRequest>();
        using var executor = CreateExecutor(
            repository,
            quarantine: (request, _, _) =>
            {
                executed.Add(request);
                return Task.FromResult(Maintenance(44, request.Id));
            });

        await executor.RunScheduledMaintenanceAsync(FontMaintenanceStages.Quarantine, 0, new InlineProgress(_ => { }), CancellationToken.None);
        await executor.RunScheduledMaintenanceAsync(FontMaintenanceStages.Quarantine, 0, new InlineProgress(_ => { }), CancellationToken.None);

        var own = Assert.Single(executed);
        Assert.Equal(analysis.Id, own.AnalysisBatchId);
        Assert.Equal(key + ":attempt:" + imported.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), own.IdempotencyKey);
    }

    private static QuarantineItemRecord MovedItem(long fileId, QuarantineItemStatus status)
        => new() { FileId = fileId, SourcePath = "font.ttf", StagingPath = "staging", QuarantinePath = "quarantine", Sha256 = new byte[32], Status = status };

    private static async Task<AnalysisBatch> PublishOneQuarantineCandidateAsync(InMemoryFontRepository repository)
    {
        var generationId = await repository.BeginGenerationAsync(Jellyfin.Plugin.AssSubsetter.Fonts.Inventory.FontAnalysisInputSnapshot.Empty, [], CancellationToken.None);
        await repository.WriteInventoryAsync(generationId, [File(10, generationId)], CancellationToken.None);
        return await repository.PublishAnalysisAsync(
            Analysis(generationId) with
            {
                Groups =
                [
                    new DuplicateGroupRecord
                    {
                        RetainedFaceId = 100,
                        ReclaimableBytes = 20,
                        EvidenceJson = "{}",
                        Members =
                        [
                            new DuplicateGroupMemberRecord { FaceId = 100, FileId = 1, Decision = DuplicateGroupMemberDecision.Retained, ScoreJson = "{}", Reason = "retained" },
                            new DuplicateGroupMemberRecord { FaceId = 101, FileId = 10, Decision = DuplicateGroupMemberDecision.QuarantineCandidate, ScoreJson = "{}", Reason = "duplicate" }
                        ]
                    }
                ]
            },
            CancellationToken.None);
    }

    [Fact]
    public async Task RestoreAndNormalize_ShouldConsumeOnlyExplicitRequests()
    {
        var repository = new InMemoryFontRepository();
        var requestStore = new FontOperationRequestStore(repository, TimeProvider.System);
        var restoreCalls = 0;
        var normalizeCalls = 0;
        var normalizer = new RecordingFilenameNormalizer(request =>
        {
            normalizeCalls++;
            return Maintenance(52, request.Id, FontOperationKind.NormalizeNames);
        });
        using var executor = CreateExecutor(
            repository,
            requestStore,
            restore: (request, _) =>
            {
                restoreCalls++;
                return Task.FromResult(Maintenance(51, request.Id, FontOperationKind.Restore));
            },
            filenameNormalizer: normalizer);

        Assert.Equal(FontTaskOutcome.RequestMissing, (await executor.RestoreQuarantinedFontsAsync(CancellationToken.None)).Outcome);
        Assert.Equal(FontTaskOutcome.RequestMissing, (await executor.ExecutePendingOperationAsync(FontOperationKind.NormalizeNames, new InlineProgress(_ => { }), CancellationToken.None)).Outcome);
        Assert.Equal(0, restoreCalls);
        Assert.Equal(0, normalizeCalls);

        await requestStore.CreateAsync(FontOperationKind.Restore, 5, [10], "restore-1", CancellationToken.None);
        await repository.CreateOperationRequestAsync(new OperationRequest { Kind = FontOperationKind.NormalizeNames, IdempotencyKey = "rename-1", RequestJson = "{}" }, CancellationToken.None);

        Assert.Equal(51, (await executor.RestoreQuarantinedFontsAsync(CancellationToken.None)).BatchId);
        Assert.Equal(52, (await executor.ExecutePendingOperationAsync(FontOperationKind.NormalizeNames, new InlineProgress(_ => { }), CancellationToken.None)).BatchId);
        Assert.Equal(1, restoreCalls);
        Assert.Equal(1, normalizeCalls);
        Assert.Null(await repository.ClaimNextOperationAsync(FontOperationKind.Restore, CancellationToken.None));
        Assert.Null(await repository.ClaimNextOperationAsync(FontOperationKind.NormalizeNames, CancellationToken.None));
    }

    [Fact]
    public async Task PendingPurgeClaimsAndCompletesAnExplicitRequest()
    {
        var repository = new InMemoryFontRepository();
        var request = await CreateTaskRequestAsync(repository, FontOperationKind.Purge, "explicit-purge");
        var calls = 0;
        using var executor = CreateExecutor(repository, purge: _ =>
        {
            calls++;
            return Task.FromResult(3);
        });

        var result = await executor.ExecutePendingOperationAsync(FontOperationKind.Purge, new InlineProgress(_ => { }), CancellationToken.None);

        var persisted = Assert.Single(repository.OperationRequests);
        Assert.Equal(1, calls);
        Assert.Equal(request.Id, result.OperationRequestId);
        Assert.Null(result.BatchId);
        Assert.Equal(OperationRequestStatus.Complete, persisted.Status);
    }

    [Fact]
    public async Task ScheduledQuarantineStageCreatesAndCompletesAPurgeRequest()
    {
        var repository = new InMemoryFontRepository();
        var generation = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], CancellationToken.None);
        await repository.WriteInventoryAsync(generation, [File(1, generation)], CancellationToken.None);
        await repository.PublishAnalysisAsync(Analysis(generation), CancellationToken.None);
        var calls = 0;
        var busyDuringPurge = false;
        FontMaintenanceTaskExecutor? executor = null;
        executor = CreateExecutor(repository, purge: _ =>
        {
            calls++;
            busyDuringPurge = executor!.IsBusy;
            return Task.FromResult(3);
        });
        using var disposeExecutor = executor;

        var result = await executor.RunScheduledMaintenanceAsync(FontMaintenanceStages.Quarantine, 0, new InlineProgress(_ => { }), CancellationToken.None);

        var persisted = Assert.Single(repository.OperationRequests);
        Assert.Equal(1, calls);
        Assert.True(busyDuringPurge, "The purge must run while the task holds the maintenance slot.");
        Assert.Equal(FontOperationKind.Purge, persisted.Kind);
        Assert.Equal(FontTaskOutcome.NoCandidates, result.Outcome);
        Assert.Equal(OperationRequestStatus.Complete, persisted.Status);
    }

    [Fact]
    public async Task PendingQuarantineFailsTheClaimedRequestWhenItsAnalysisIsNotCurrent()
    {
        var repository = new InMemoryFontRepository();
        var request = await CreateQuarantineRequestAsync(repository, "stale-quarantine", analysisBatchId: 999);
        var quarantined = false;
        using var executor = CreateExecutor(repository, quarantine: (claimed, _, _) =>
        {
            quarantined = true;
            return Task.FromResult(Maintenance(1, claimed.Id));
        });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => executor.ExecutePendingOperationAsync(FontOperationKind.Quarantine, new InlineProgress(_ => { }), CancellationToken.None));

        var persisted = Assert.Single(repository.OperationRequests);
        Assert.False(quarantined);
        Assert.Equal(request.Id, Assert.IsType<long>(exception.Data[FontScheduledTaskExecution.OperationRequestIdDataKey]));
        Assert.Equal(999, Assert.IsType<long>(exception.Data[FontScheduledTaskExecution.BatchIdDataKey]));
        Assert.Equal(OperationRequestStatus.Failed, persisted.Status);
        Assert.Equal("The request analysis is missing, stale, or no longer matches the published inventory.", persisted.Error);
    }

    [Theory]
    [InlineData("superseded")]
    [InlineData("stale")]
    [InlineData("emptied")]
    public async Task PendingQuarantineFailsTheClaimedRequestWhenItsAnalysisNoLongerDescribesThePublishedInventory(string change)
    {
        var repository = new InMemoryFontRepository();
        var generationId = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], CancellationToken.None);
        await repository.WriteInventoryAsync(generationId, change == "emptied" ? [] : [File(10, generationId)], CancellationToken.None);
        var analysis = await repository.PublishAnalysisAsync(Analysis(generationId), CancellationToken.None);
        if (change == "superseded")
        {
            var next = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], CancellationToken.None);
            await repository.WriteInventoryAsync(next, [File(11, next)], CancellationToken.None);
            await repository.PublishAnalysisAsync(Analysis(next), CancellationToken.None);
        }
        else if (change == "stale")
        {
            await repository.MarkAnalysisStaleAsync(generationId, CancellationToken.None);
        }

        await CreateQuarantineRequestAsync(repository, "quarantine-" + change, analysis.Id);
        var quarantined = false;
        using var executor = CreateExecutor(repository, quarantine: (claimed, _, _) =>
        {
            quarantined = true;
            return Task.FromResult(Maintenance(1, claimed.Id));
        });

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => executor.ExecutePendingOperationAsync(FontOperationKind.Quarantine, new InlineProgress(_ => { }), CancellationToken.None));

        var persisted = Assert.Single(repository.OperationRequests);
        Assert.False(quarantined);
        Assert.Equal(OperationRequestStatus.Failed, persisted.Status);
        Assert.Equal("The request analysis is missing, stale, or no longer matches the published inventory.", persisted.Error);
    }

    [Fact]
    public async Task PendingQuarantineFailsTheClaimedRequestWhenItsAnalysisCannotBeRead()
    {
        var repository = new InMemoryFontRepository();
        await CreateQuarantineRequestAsync(repository, "unreadable-quarantine", analysisBatchId: 5);
        repository.SummaryReadFailure = new InvalidOperationException("The analysis cannot be read.");
        using var executor = CreateExecutor(repository);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => executor.ExecutePendingOperationAsync(FontOperationKind.Quarantine, new InlineProgress(_ => { }), CancellationToken.None));

        var persisted = Assert.Single(repository.OperationRequests);
        Assert.Equal(OperationRequestStatus.Failed, persisted.Status);
        Assert.Equal("The analysis cannot be read.", persisted.Error);
    }

    [Fact]
    public async Task ScheduledRename_CreateClaimAndExecuteTheLatestValidPlanRequest()
    {
        var repository = new InMemoryFontRepository();
        var normalizeCalls = 0;
        var normalizer = new RecordingFilenameNormalizer(
            execute: request =>
            {
                normalizeCalls++;
                return Maintenance(52, request.Id, FontOperationKind.NormalizeNames);
            },
            createLatestPlanRequest: async Task<OperationRequest?> (cancellationToken) =>
                await repository.CreateOperationRequestAsync(
                    new OperationRequest
                    {
                        Kind = FontOperationKind.NormalizeNames,
                        Status = OperationRequestStatus.Pending,
                        IdempotencyKey = "latest-rename-plan",
                        RequestJson = "{}",
                        CreatedUtc = DateTimeOffset.UtcNow
                    },
                    cancellationToken));
        using var executor = CreateExecutor(repository, filenameNormalizer: normalizer);

        var result = await executor.RunScheduledMaintenanceAsync(FontMaintenanceStages.Rename, 0, new InlineProgress(_ => { }), CancellationToken.None);

        var persisted = Assert.Single(repository.OperationRequests);
        Assert.Equal(1, normalizer.LatestPlanRequestCalls);
        Assert.Equal(1, normalizeCalls);
        Assert.Equal(persisted.Id, result.OperationRequestId);
        Assert.Equal(52, result.BatchId);
        Assert.Equal(OperationRequestStatus.Complete, persisted.Status);
    }

    [Fact]
    public async Task ScheduledRename_ReturnNoPlanWhenTheLatestPlanSeamFindsNone()
    {
        var repository = new InMemoryFontRepository();
        var normalizer = new RecordingFilenameNormalizer(createLatestPlanRequest: _ => Task.FromResult<OperationRequest?>(null));
        using var executor = CreateExecutor(repository, filenameNormalizer: normalizer);

        var result = await executor.RunScheduledMaintenanceAsync(FontMaintenanceStages.Rename, 0, new InlineProgress(_ => { }), CancellationToken.None);

        Assert.Equal(FontTaskOutcome.RenameCandidatesEmpty, result.Outcome);
        Assert.Equal(1, normalizer.LatestPlanRequestCalls);
        Assert.Empty(repository.OperationRequests);
    }

    [Fact]
    public async Task ScheduledRename_ConsumeRollbackBeforeSynthesizingAPlan()
    {
        var repository = new InMemoryFontRepository();
        var request = await CreateTaskRequestAsync(repository, FontOperationKind.RollbackNames, "rollback-pending");
        var normalizer = new RecordingFilenameNormalizer();
        using var executor = CreateExecutor(repository, filenameNormalizer: normalizer);
        await executor.RunScheduledMaintenanceAsync(FontMaintenanceStages.Rename, 0, new InlineProgress(_ => { }), CancellationToken.None);
        Assert.Equal(OperationRequestStatus.Complete, (await repository.GetOperationRequestAsync(request.Id, CancellationToken.None))!.Status);
        Assert.Equal(0, normalizer.LatestPlanRequestCalls);
    }

    [Fact]
    public async Task PendingRenameSignalsOnlyAfterTaskRelease()
    {
        var repository = new InMemoryFontRepository();
        await CreateTaskRequestAsync(repository, FontOperationKind.NormalizeNames, "rename-with-followup");
        var signals = 0;
        FontMaintenanceTaskExecutor? executor = null;
        executor = CreateExecutor(repository, signalPendingRequests: () =>
        {
            Assert.False(executor!.IsBusy);
            signals++;
        });
        using (executor)
        {
            await executor.ExecutePendingOperationAsync(FontOperationKind.NormalizeNames, new InlineProgress(_ => { }), CancellationToken.None);
            Assert.Equal(1, signals);
        }
    }

    private static FontMaintenanceTaskExecutor CreateExecutor(
        InMemoryFontRepository repository,
        FontOperationRequestStore? requestStore = null,
        Func<IProgress<double>?, bool, CancellationToken, Task<FontInventoryScanResult>>? refresh = null,
        Func<long, CancellationToken, Task<AnalysisBatch>>? analyze = null,
        Func<long, IProgress<double>?, CancellationToken, Task<AnalysisBatch>>? analyzeWithProgress = null,
        Func<OperationRequest, IProgress<double>?, CancellationToken, Task<MaintenanceBatch>>? quarantine = null,
        Func<OperationRequest, CancellationToken, Task<MaintenanceBatch>>? restore = null,
        Func<CancellationToken, Task<int>>? purge = null,
        IFontFilenameNormalizationExecutor? filenameNormalizer = null,
        Action? signalPendingRequests = null,
        Func<AnalysisBatch, CancellationToken, Task<AnalysisBatch>>? publish = null,
        Func<FontInventoryScanResult, CancellationToken, Task>? validate = null,
        Func<AnalysisBatch, CancellationToken, Task<FontRenameCandidatePreparation>>? prepare = null,
        Func<long, CancellationToken, Task>? repairCandidates = null,
        Func<AnalysisBatch, FontRenameCandidatePreparation?, CancellationToken, Task<AnalysisBatch>>? publishPrepared = null)
    {
        return new FontMaintenanceTaskExecutor(
            repository,
            requestStore ?? new FontOperationRequestStore(repository, TimeProvider.System),
            TimeProvider.System,
            filenameNormalizer ?? new RecordingFilenameNormalizer(),
            refresh ?? ((_, _, _) => Task.FromResult(new FontInventoryScanResult(1L, true, FontAnalysisInputSnapshot.Empty, []))),
            analyzeWithProgress ?? ((generationId, _, token) => (analyze ?? ((id, _) => Task.FromResult(Analysis(id, 1))))(generationId, token)),
            quarantine ?? ((request, _, _) => Task.FromResult(Maintenance(1, request.Id))),
            restore ?? ((request, _) => Task.FromResult(Maintenance(1, request.Id, FontOperationKind.Restore))),
            (_, token) => (purge ?? (_ => Task.FromResult(0)))(token),
            publishPrepared ?? ((batch, _, token) => (publish ?? ((b, _) => Task.FromResult(b with { Id = b.Id == 0 ? 1 : b.Id })))(batch, token)),
            signalPendingRequests, validate is null ? null : (scan, _, token) => validate(scan, token), prepare, repairCandidates);
    }

    private static AnalysisBatch Analysis(long generationId, long id = 0)
    {
        return new AnalysisBatch
        {
            Id = id,
            GenerationId = generationId,
            Status = AnalysisBatchStatus.Complete,
            EvidenceVersion = 1,
            StartedUtc = DateTimeOffset.UtcNow,
            CompletedUtc = DateTimeOffset.UtcNow,
            SummaryJson = "{}"
        };
    }

    private static FontFileRecord File(long fileId, long generationId)
    {
        return new FontFileRecord
        {
            Id = fileId,
            GenerationId = generationId,
            Path = $"font-{fileId}.ttf",
            NormalizedPath = $"FONT-{fileId}.TTF",
            PhysicalIdentity = $"file-{fileId}",
            Sha256 = new byte[] { 1, 2, 3 },
            Health = FontFileHealth.Healthy,
            Faces =
            [
                new FontFaceRecord
                {
                    Id = fileId * 10,
                    FaceIndex = 0,
                    StrictFingerprint = new byte[] { 4, 5, 6 },
                    FamilyName = "Example",
                    StyleName = "Regular",
                    Names = ["Example"],
                    Technology = "TrueType"
                }
            ]
        };
    }

    private static MaintenanceBatch Maintenance(
        long id,
        long requestId = 1,
        FontOperationKind kind = FontOperationKind.Quarantine)
    {
        return new MaintenanceBatch
        {
            Id = id,
            OperationRequestId = requestId,
            Kind = kind,
            Status = MaintenanceBatchStatus.Complete,
            StartedUtc = DateTimeOffset.UtcNow,
            CompletedUtc = DateTimeOffset.UtcNow,
            SummaryJson = "{}"
        };
    }

    private static Task<OperationRequest> CreateQuarantineRequestAsync(
        InMemoryFontRepository repository,
        string idempotencyKey,
        long analysisBatchId)
    {
        return repository.CreateOperationRequestAsync(
            new OperationRequest
            {
                Kind = FontOperationKind.Quarantine,
                Status = OperationRequestStatus.Pending,
                IdempotencyKey = idempotencyKey,
                AnalysisBatchId = analysisBatchId,
                RequestJson = "{}",
                CreatedUtc = DateTimeOffset.UtcNow
            },
            CancellationToken.None);
    }

    private static Task<OperationRequest> CreateTaskRequestAsync(
        InMemoryFontRepository repository,
        FontOperationKind kind,
        string idempotencyKey)
    {
        return repository.CreateOperationRequestAsync(
            new OperationRequest
            {
                Kind = kind,
                Status = OperationRequestStatus.Pending,
                IdempotencyKey = idempotencyKey,
                RequestJson = "{}",
                CreatedUtc = DateTimeOffset.UtcNow
            },
            CancellationToken.None);
    }

    private static void AssertSingleton<TService>(IEnumerable<ServiceDescriptor> services)
    {
        var descriptor = Assert.Single(services, item => item.ServiceType == typeof(TService));
        Assert.Equal(ServiceLifetime.Singleton, descriptor.Lifetime);
    }
}

internal sealed class RecordingFilenameNormalizer : IFontFilenameNormalizationExecutor
{
    public Action? Recovery { get; set; }

    public Task ReconcileAsync(CancellationToken cancellationToken)
    {
        Recovery?.Invoke();
        return Task.CompletedTask;
    }

    public Task<MaintenanceBatch> RollbackAsync(OperationRequest request, CancellationToken cancellationToken, IProgress<double>? progress = null) => ExecuteAsync(request, cancellationToken);

    private readonly Func<OperationRequest, MaintenanceBatch>? _execute;
    private readonly Func<CancellationToken, Task<OperationRequest?>>? _createLatestPlanRequest;

    public RecordingFilenameNormalizer(
        Func<OperationRequest, MaintenanceBatch>? execute = null,
        Func<CancellationToken, Task<OperationRequest?>>? createLatestPlanRequest = null)
    {
        _execute = execute;
        _createLatestPlanRequest = createLatestPlanRequest;
    }

    public int ExecuteCalls { get; private set; }

    public int LatestPlanRequestCalls { get; private set; }

    public Task<OperationRequest?> CreateCurrentRequestAsync(CancellationToken cancellationToken)
    {
        LatestPlanRequestCalls++;
        return _createLatestPlanRequest?.Invoke(cancellationToken) ?? Task.FromResult<OperationRequest?>(null);
    }

    public Func<OperationRequest, Task<MaintenanceBatch>>? Execute { get; set; }

    public Task<MaintenanceBatch> ExecuteAsync(OperationRequest request, CancellationToken cancellationToken, IProgress<double>? progress = null)
    {
        if (Execute is not null) return Execute(request);
        cancellationToken.ThrowIfCancellationRequested();
        ExecuteCalls++;
        return Task.FromResult(_execute?.Invoke(request) ?? FontMaintenanceTaskTestsAccessor.Maintenance(request.Id));
    }
}

internal static class FontMaintenanceTaskTestsAccessor
{
    public static MaintenanceBatch Maintenance(long requestId)
    {
        return new MaintenanceBatch
        {
            Id = requestId,
            OperationRequestId = requestId,
            Kind = FontOperationKind.NormalizeNames,
            Status = MaintenanceBatchStatus.Complete,
            StartedUtc = DateTimeOffset.UtcNow,
            CompletedUtc = DateTimeOffset.UtcNow,
            SummaryJson = "{}"
        };
    }
}

internal sealed class InlineProgress(Action<double> report) : IProgress<double>
{
    public void Report(double value) => report(value);
}
