using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Persistence;
using Jellyfin.Plugin.AssSubsetter.Services;
using System.Text.Json;
using System.Security.Cryptography;
using System.Runtime.InteropServices;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Maintenance;

public class FontFilenameNormalizerTests
{
    [Fact]
    public async Task ExecuteAsyncReplaysAnUncommittedItemBeforeResumingLaterMoves()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await RenameFixture.CreateAsync();
        await fixture.PublishAsync([await fixture.AddAsync(1, "a.ttf"), await fixture.AddAsync(2, "b.ttf")]);
        await fixture.SaveAnalysisAsync();
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(cancellationToken))!;
        fixture.FileSystem.BeforeMove = () =>
        {
            if (fixture.FileSystem.MoveCount == 1)
            {
                throw new SimulatedCrashException();
            }
        };
        await Assert.ThrowsAsync<SimulatedCrashException>(() => fixture.Normalizer.ExecuteAsync(request, cancellationToken));
        fixture.FileSystem.BeforeMove = null;
        var manifest = Assert.Single(await fixture.Manifests.LoadAllAsync(cancellationToken));
        var first = manifest.Batch.RenameItems[0];
        var second = manifest.Batch.RenameItems[1];
        Assert.Equal(RenameItemStatus.Renamed, first.Status);
        Assert.Equal(RenameItemStatus.Moving, second.Status);

        await using var database = new FontDatabase(FontStoragePaths.Create(fixture.Root));
        var repository = new SqliteFontRepository(database);
        await repository.InitializeAsync(cancellationToken);
        await repository.ImportMaintenanceBatchAsync(
            manifest.Batch with { RenameItems = [first with { Status = RenameItemStatus.Moving }, second] },
            FontOperationRequestPayloadCodec.ParseRenameExecution(request.RequestJson).AnalysisBatchId,
            request.IdempotencyKey,
            request.RequestJson,
            cancellationToken);
        using var normalizer = new FontFilenameNormalizer(
            repository,
            fixture.Coordinator,
            fixture.FileSystem,
            fixture.Manifests,
            () => new FontDirectoryPolicyResolver(fixture.Root, null, null, false),
            new PlatformPhysicalFileIdentityProvider(),
            fixture.Candidates,
            fixture.Directories);

        var result = await normalizer.ExecuteAsync(request, cancellationToken);

        var persisted = (await repository.GetMaintenanceBatchAsync(result.Id, cancellationToken))!;
        Assert.Equal(MaintenanceBatchStatus.Complete, persisted.Status);
        Assert.All(persisted.RenameItems, item => Assert.Equal(RenameItemStatus.Renamed, item.Status));
        Assert.Equal(2, fixture.FileSystem.MoveCount);
    }

    [Fact]
    public async Task ExecuteAsyncReportsOccupiedAndRenamedFilesBeforeFinalization()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        await fixture.PublishAsync([await fixture.AddAsync(1, "a.ttf"), await fixture.AddAsync(2, "b.ttf")]);
        await fixture.SaveAnalysisAsync();
        await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;
        var selected = FontOperationRequestPayloadCodec.ParseRenameExecution(request.RequestJson).Items;
        await System.IO.File.WriteAllTextAsync(selected[0].NewPath, "occupied", TestContext.Current.CancellationToken);
        var reports = new List<double>();

        var batch = await fixture.Normalizer.ExecuteAsync(request, CancellationToken.None, new Jellyfin.Plugin.AssSubsetter.Tests.ScheduledTasks.InlineProgress(reports.Add));

        Assert.Equal(MaintenanceBatchStatus.Partial, batch.Status);
        Assert.Single(batch.RenameItems, item => item.Status == RenameItemStatus.DestinationOccupied);
        Assert.Single(batch.RenameItems, item => item.Status == RenameItemStatus.Renamed);
        // The occupied first file still advances progress inside the per-file band (5-90) before finalization.
        Assert.Contains(reports, value => value > 5 && value < 90);
        Assert.All(reports, value => Assert.InRange(value, 0, 100));
        Assert.Equal(100d, reports[^1]);
        Assert.Equal(reports.OrderBy(value => value), reports);
    }

    [Fact]
    public void ResolveCollisions_ShouldExcludeOnlyFingerprintThatCannotFitAfterVersion()
    {
        var parent = LongParent(218);
        FontFileRecord[] files =
        [
            File(1, "a.ttf", Face("Example", "Regular")) with { Path = Path.Join(parent, "a.ttf") },
            File(2, "b.ttf", Face("Example", "Regular") with { StrictFingerprint = Convert.FromHexString("a1b2c3d4".PadRight(64, '0')) }) with { Path = Path.Join(parent, "b.ttf") },
            File(3, Path.Join("short", "other.ttf"), Face("Other", "Regular"))
        ];

        var names = Resolve(files);

        Assert.Equal("Ex-Regular-v2.003.ttf", names[1]);
        Assert.Null(names[2]);
        Assert.Equal("Other-Regular-v2.003.ttf", names[3]);
    }

    [Fact]
    public void ResolveCollisions_ShouldExcludeOnlyFinalFingerprintThatCannotFit()
    {
        var parent = LongParent(219);
        FontFileRecord[] files =
        [
            File(1, "a.ttf", Face("ExampleA", "Regular")) with { Path = Path.Join(parent, "a.ttf") },
            File(2, "b.ttf", Face("ExampleB", "Regular") with { StrictFingerprint = Convert.FromHexString("a1b2c3d4".PadRight(64, '0')) }) with { Path = Path.Join(parent, "b.ttf") },
            File(3, Path.Join("short", "other.ttf"), Face("Other", "Regular"))
        ];

        var names = Resolve(files);

        Assert.NotNull(names[1]);
        Assert.Null(names[2]);
        Assert.Equal("Other-Regular-v2.003.ttf", names[3]);
    }

    [Theory]
    [InlineData(210, "a-Regular-v2.003-22222222.ttf", "2.003", "22222222")]
    [InlineData(211, null, null, null)]
    public void ResolveCollisionState_ShouldKeepCompleteFinalSuffixOrExcludeOnlyItem(int parentLength, string? expectedName, string? expectedVersion, string? expectedFingerprint)
    {
        var parent = LongParent(parentLength);
        FontFileRecord[] files =
        [
            File(1, "a1.ttf", Face("abcdefghij-A", "Regular")) with { Path = Path.Join(parent, "a1.ttf") },
            File(2, "a2.ttf", Face("abcdefghij-A", "Regular") with { StrictFingerprint = Convert.FromHexString("11111111".PadRight(64, '0')) }) with { Path = Path.Join(parent, "a2.ttf") },
            File(3, "b1.ttf", Face("abcdefghij-B", "Regular") with { StrictFingerprint = Convert.FromHexString("22222222".PadRight(64, '0')) }) with { Path = Path.Join(parent, "b1.ttf") },
            File(4, "b2.ttf", Face("abcdefghij-B", "Regular") with { StrictFingerprint = Convert.FromHexString("33333333".PadRight(64, '0')) }) with { Path = Path.Join(parent, "b2.ttf") },
            File(5, "peer.ttf", Face("Peer", "Regular"))
        ];

        var resolution = ResolveState(files);

        Assert.Equal(expectedName, resolution.Names[3]);
        Assert.Equal((expectedVersion, expectedFingerprint), resolution.Provenance[3]);
        Assert.Equal("Peer-Regular-v2.003.ttf", resolution.Names[5]);
    }

    [Fact]
    public void ResolveCollisions_ShouldDisambiguateAfterPortableTruncation()
    {
        FontFileRecord[] files = [File(1, "a.ttf", Face(new string('a', 250) + "b", "Regular")), File(2, "b.ttf", Face(new string('a', 250) + "c", "Regular"))];
        var names = Resolve(files);
        Assert.NotEqual(names[1], names[2]);
        Assert.EndsWith("-Regular-v2.003-00112233.ttf", names[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReconcileAsync_ShouldRecoverCaseOnlyTemporaryHopAfterCrash()
    {
        CaseOnlyRenameSupport.SkipWhereUnsupported();
        await using var fixture = await RenameFixture.CreateAsync();
        var source = await fixture.AddAsync(1, "example-regular-v2.003.TTF");
        await fixture.PublishAsync([source]);
        await fixture.SaveAnalysisAsync();
        await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;
        fixture.FileSystem.AfterMove = () => throw new SimulatedCrashException();
        await Assert.ThrowsAsync<SimulatedCrashException>(() => fixture.Normalizer.ExecuteAsync(request, CancellationToken.None));
        fixture.FileSystem.AfterMove = null;
        await fixture.Normalizer.ReconcileAsync(CancellationToken.None);
        var recovered = (await fixture.Repository.GetMaintenanceBatchByOperationRequestAsync(request.Id, CancellationToken.None))!;
        Assert.Equal(RenameItemStatus.Renamed, Assert.Single(recovered.RenameItems).Status);
        Assert.True(System.IO.File.Exists(Path.Join(fixture.Root, "Example-Regular-v2.003.ttf")));
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.tmp"));
        Assert.Single(fixture.Repository.OperationRequests, operation => operation.Kind == FontOperationKind.Analyze);
    }

    [Fact]
    public async Task AuthorizeAndExecute_ShouldHashEachFileOnce()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        var files = new[] { await fixture.AddAsync(1, "a.ttf"), await fixture.AddAsync(2, "b.ttf") };
        await fixture.PublishAsync(files);
        await fixture.SaveAnalysisAsync();
        await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;
        // An occupied target leaves its source in place, where the item is checked once more after the attempt.
        await System.IO.File.WriteAllTextAsync(FontOperationRequestPayloadCodec.ParseRenameExecution(request.RequestJson).Items[0].NewPath, "occupied", TestContext.Current.CancellationToken);

        var batch = await fixture.Normalizer.ExecuteAsync(request, CancellationToken.None);

        Assert.Single(batch.RenameItems, item => item.Status == RenameItemStatus.Renamed);
        Assert.Single(batch.RenameItems, item => item.Status == RenameItemStatus.DestinationOccupied);
        Assert.DoesNotContain(fixture.FileSystem.HashedPaths.CountBy(path => path, StringComparer.Ordinal), hashes => hashes.Value > 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_ShouldReportAFileChangedAfterAuthorizationAsDrift(bool rewriteInPlace)
    {
        await using var fixture = await RenameFixture.CreateAsync();
        var source = await fixture.AddAsync(1, "a.ttf");
        await fixture.PublishAsync([source]);
        await fixture.SaveAnalysisAsync();
        await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;
        if (rewriteInPlace)
        {
            // Same length and modification time: only the content hash under the rename lease can tell.
            await System.IO.File.WriteAllBytesAsync(source.Path, [1, 9, 9, 9], TestContext.Current.CancellationToken);
            System.IO.File.SetLastWriteTimeUtc(source.Path, source.ModifiedUtc.UtcDateTime);
        }
        else
        {
            System.IO.File.SetLastWriteTimeUtc(source.Path, source.ModifiedUtc.UtcDateTime.AddMinutes(1));
        }

        var batch = await fixture.Normalizer.ExecuteAsync(request, CancellationToken.None);

        Assert.Equal(RenameItemStatus.EvidenceDrift, Assert.Single(batch.RenameItems).Status);
        Assert.True(System.IO.File.Exists(source.Path));
    }

    [Fact]
    public async Task ExecuteAsync_ShouldNotMoveAFileTouchedWhileItsTargetDirectoryIsCreated()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        fixture.Rules = new("{family}-{style}", "organized", false);
        var source = await fixture.AddAsync(1, "old.ttf");
        await fixture.PublishAsync([source]);
        await fixture.SaveAnalysisAsync();
        await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;
        fixture.Directories.AfterCreate = () => System.IO.File.SetLastWriteTimeUtc(source.Path, source.ModifiedUtc.UtcDateTime.AddMinutes(1));

        var batch = await fixture.Normalizer.ExecuteAsync(request, CancellationToken.None);

        Assert.NotEqual(RenameItemStatus.Renamed, Assert.Single(batch.RenameItems).Status);
        Assert.True(System.IO.File.Exists(source.Path));
        Assert.Equal(0, fixture.FileSystem.MoveCount);
    }

    [Fact]
    public async Task CreateCurrentRequestAsync_ShouldLeaveOutAFileTouchedAfterCandidateCalculation()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        var touched = await fixture.AddAsync(1, "a.ttf");
        var unchanged = await fixture.AddAsync(2, "b.ttf");
        await fixture.PublishAsync([touched, unchanged]);
        await fixture.SaveAnalysisAsync();
        await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        System.IO.File.SetLastWriteTimeUtc(touched.Path, touched.ModifiedUtc.UtcDateTime.AddMinutes(1));

        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;

        Assert.Equal(unchanged.Id, Assert.Single(FontOperationRequestPayloadCodec.ParseRenameExecution(request.RequestJson).Items).FileId);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldStabilizePartialCancellationAndRetainLaterFiles()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        await fixture.PublishAsync([await fixture.AddAsync(1, "a.ttf"), await fixture.AddAsync(2, "b.ttf")]);
        await fixture.SaveAnalysisAsync();
        await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;
        using var cancellation = new CancellationTokenSource();
        fixture.FileSystem.AfterMove = cancellation.Cancel;
        var reports = new List<double>();
        var batch = await fixture.Normalizer.ExecuteAsync(request, cancellation.Token, new Jellyfin.Plugin.AssSubsetter.Tests.ScheduledTasks.InlineProgress(reports.Add));
        // The moved first file advances progress, but the run stops inside the per-file band (5-90).
        Assert.Contains(reports, value => value > 5 && value < 90);
        Assert.DoesNotContain(reports, value => value >= 90);
        Assert.Equal(MaintenanceBatchStatus.Cancelled, batch.Status);
        Assert.Single(batch.RenameItems, item => item.Status == RenameItemStatus.Renamed);
        Assert.Single(batch.RenameItems, item => item.Status == RenameItemStatus.Pending);
        Assert.True(System.IO.File.Exists(Path.Join(fixture.Root, "b.ttf")));
        Assert.Single(fixture.Repository.OperationRequests, operation => operation.Kind == FontOperationKind.Analyze);
    }

    [Fact]
    public async Task CreatePlanAndExecute_ShouldCarryAppliedCollisionProvenance()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        await fixture.PublishAsync([await fixture.AddAsync(1, "a.ttf"), await fixture.AddAsync(2, "b.ttf")]);
        await fixture.SaveAnalysisAsync();

        var plan = await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        Assert.All(plan.Items, item => Assert.Contains(item.NamingEvidence.Fields, field => field.Name == "version" && field.Value == "2.003"));
        Assert.Single(plan.Items, item => item.CollisionFingerprint is null);
        Assert.Equal("00112233", Assert.Single(plan.Items, item => item.CollisionFingerprint is not null).CollisionFingerprint);

        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;
        var batch = await fixture.Normalizer.ExecuteAsync(request, CancellationToken.None);
        Assert.Equal(plan.Items.Select(item => (item.SkipReason is null ? item.NamingEvidence.Fields.First(field => field.Name == "version").Value : null, item.CollisionFingerprint)), batch.RenameItems.Select(item => (item.NamingEvidence.Fields.First(field => field.Name == "version").Value, item.CollisionFingerprint)));
    }

    [Fact]
    public async Task RollbackAsync_ShouldNeverOverwriteAnOccupiedOriginalPath()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        var source = await fixture.AddAsync(1, "old.ttf");
        await fixture.PublishAsync([source]);
        await fixture.SaveAnalysisAsync();
        await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;
        var batch = await fixture.Normalizer.ExecuteAsync(request, CancellationToken.None);
        await System.IO.File.WriteAllTextAsync(source.Path, "keep me", TestContext.Current.CancellationToken);
        var rollback = await new FontOperationRequestStore(fixture.Repository, TimeProvider.System).CreateAsync(FontOperationKind.RollbackNames, batch.Id, [1], "rollback-collision", CancellationToken.None);
        var result = await fixture.Normalizer.RollbackAsync(rollback, CancellationToken.None);
        Assert.Equal(RenameItemStatus.DestinationOccupied, Assert.Single(result.RenameItems).Status);
        Assert.Equal("keep me", await System.IO.File.ReadAllTextAsync(source.Path, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReconcileAsync_ShouldRetryAnalysisRequestPersistenceAfterPathChanged()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        await fixture.PublishAsync([await fixture.AddAsync(1, "old.ttf")]);
        await fixture.SaveAnalysisAsync();
        await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;
        fixture.FailAnalysisRequestPersistence = true;
        await Assert.ThrowsAsync<SimulatedCrashException>(() => fixture.Normalizer.ExecuteAsync(request, CancellationToken.None));
        Assert.True(System.IO.File.Exists(Path.Join(fixture.Root, "Example-Regular-v2.003.ttf")));
        var interrupted = Assert.Single(await fixture.Manifests.LoadAllAsync(CancellationToken.None));
        Assert.True(interrupted.RefreshRequired);
        Assert.Equal(RenameItemStatus.Renamed, Assert.Single(interrupted.Batch.RenameItems).Status);
        Assert.DoesNotContain(fixture.Repository.OperationRequests, operation => operation.Kind == FontOperationKind.Analyze);
        fixture.FailAnalysisRequestPersistence = false;
        await fixture.Normalizer.ReconcileAsync(CancellationToken.None);
        await fixture.Normalizer.ReconcileAsync(CancellationToken.None);
        var analysis = Assert.Single(fixture.Repository.OperationRequests, operation => operation.Kind == FontOperationKind.Analyze);
        Assert.Equal("rename-refresh:" + interrupted.Batch.Id, analysis.IdempotencyKey);
        Assert.False(Assert.Single(await fixture.Manifests.LoadAllAsync(CancellationToken.None)).RefreshRequired);
        Assert.Equal(1, fixture.FileSystem.MoveCount);
    }

    [Fact]
    public async Task CreatePlanAsync_ShouldExcludeHardLinkOutsideTheScanRoots()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        var source = await fixture.AddAsync(1, "old.ttf");
        var alias = fixture.Root + "-external.ttf";
        try
        {
            CreateHardLink(alias, source.Path);
            await fixture.PublishAsync([source]);
            await fixture.SaveAnalysisAsync();
            var plan = await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
            Assert.Equal("hard-link-or-unknown-link-count", Assert.Single(plan.Items).SkipReason);
        }
        finally
        {
            System.IO.File.Delete(alias);
        }
    }

    [Fact]
    public async Task ExecuteAsync_ShouldRefuseHardLinkCreatedAfterPlanning()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        var source = await fixture.AddAsync(1, "old.ttf");
        await fixture.PublishAsync([source]);
        await fixture.SaveAnalysisAsync();
        await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;
        CreateHardLink(Path.Join(fixture.Root, "new-alias.ttf"), source.Path);
        var batch = await fixture.Normalizer.ExecuteAsync(request, CancellationToken.None);
        Assert.Equal(RenameItemStatus.Skipped, Assert.Single(batch.RenameItems).Status);
        Assert.True(System.IO.File.Exists(source.Path));
    }

    private static void CreateHardLink(string path, string existing)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.True(CreateHardLinkWindows(path, existing, IntPtr.Zero));
        }
        else
        {
            Assert.Equal(0, LinkUnix(existing, path));
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkWindows(string path, string existing, IntPtr securityAttributes);

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int LinkUnix(string existing, string path);

    [Fact]
    public async Task CreatePlanAsync_ShouldExcludeUnsafeFilesWithoutAuthorizingOrMoving()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        await fixture.PublishAsync([
            await fixture.AddAsync(1, "eligible.ttf"),
            await fixture.AddAsync(2, "protected.ttf") with { DirectoryPolicy = FontDirectoryPolicy.Custom | FontDirectoryPolicy.Protected },
            await fixture.AddAsync(3, "alias.ttf") with { PathAliases = ["alias2.ttf"] },
            await fixture.AddAsync(4, "unknown.ttf") with { Health = FontFileHealth.Unclassifiable },
            await fixture.AddAsync(5, "quarantine.ttf"),
            await fixture.AddAsync(6, "busy.ttf")]);
        var analysis = await fixture.SaveAnalysisAsync(5);
        RuntimeFontFace runtime = new(6, Path.Join(fixture.Root, "busy.ttf"), 0, "Example", "Regular", [], 400, 5, 0, false, false, "TrueType", 0, false);
        await using var lease = await fixture.Coordinator.AcquireReadAsync(runtime, CancellationToken.None);
        var prepared = await fixture.Candidates.PrepareForPublicationAsync(analysis with { Id = 0 }, CancellationToken.None);
        await fixture.Repository.SaveRenameCandidatesAsync(prepared with { State = prepared.State with { AnalysisBatchId = analysis.Id } }, fixture.Candidates.ReadRequirements(), null, CancellationToken.None);
        var plan = await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        Assert.Single(plan.Items, item => item.SkipReason is null);
        Assert.Equal(5, plan.Items.Count(item => item.SkipReason is not null));
        Assert.Empty(fixture.Repository.OperationRequests);
        Assert.True(System.IO.File.Exists(Path.Join(fixture.Root, "eligible.ttf")));
    }

    // The device number of a file stored before a restart can differ from the one its file system has now.
    [Fact]
    public async Task ExecuteAndRollback_ShouldAcceptAFileStoredUnderAnotherDeviceNumber()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        var file = await fixture.AddAsync(1, "old.ttf");
        var source = file with { PhysicalIdentity = PhysicalFileIdentityTests.OnAnotherDevice(file.PhysicalIdentity) };
        await fixture.PublishAsync([source]);
        await fixture.SaveAnalysisAsync();
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;

        var renamed = await fixture.Normalizer.ExecuteAsync(request, CancellationToken.None);

        Assert.Equal(RenameItemStatus.Renamed, Assert.Single(renamed.RenameItems).Status);
        var rollback = await new FontOperationRequestStore(fixture.Repository, TimeProvider.System).CreateAsync(FontOperationKind.RollbackNames, renamed.Id, [source.Id], "rollback", CancellationToken.None);
        var restored = await fixture.Normalizer.RollbackAsync(rollback, CancellationToken.None);
        Assert.Equal(RenameItemStatus.RolledBack, Assert.Single(restored.RenameItems).Status);
        Assert.True(System.IO.File.Exists(source.Path));
    }

    [Fact]
    public async Task ExecuteAndRollback_ShouldMoveWithoutChangingBytesAndQueueAnalysis()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        var source = await fixture.AddAsync(1, "old.ttf");
        await fixture.PublishAsync([source]);
        await fixture.SaveAnalysisAsync();
        await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;
        var batch = await fixture.Normalizer.ExecuteAsync(request, CancellationToken.None);
        Assert.Equal(RenameItemStatus.Renamed, Assert.Single(batch.RenameItems).Status);
        Assert.False(System.IO.File.Exists(source.Path));
        Assert.Equal(source.Sha256.ToArray(), SHA256.HashData(await System.IO.File.ReadAllBytesAsync(Path.Join(fixture.Root, "Example-Regular-v2.003.ttf"), TestContext.Current.CancellationToken)));
        Assert.Single(fixture.Repository.OperationRequests, operation => operation.Kind == FontOperationKind.Analyze);
        Assert.All(fixture.Repository.PublishedFiles, file => Assert.Equal(1, file.GenerationId));
        var rollback = await new FontOperationRequestStore(fixture.Repository, TimeProvider.System).CreateAsync(FontOperationKind.RollbackNames, batch.Id, [source.Id], "rollback", CancellationToken.None);
        var restored = await fixture.Normalizer.RollbackAsync(rollback, CancellationToken.None);
        Assert.Equal(RenameItemStatus.RolledBack, Assert.Single(restored.RenameItems).Status);
        Assert.True(System.IO.File.Exists(source.Path));
        // The analysis still waiting since the rename sees the rollback too.
        Assert.Single(fixture.Repository.OperationRequests, operation => operation.Kind == FontOperationKind.Analyze);
        Assert.All(fixture.Repository.PublishedFiles, file => Assert.Equal(1, file.GenerationId));
    }

    [Fact]
    public async Task ExecuteAsync_ShouldFenceOldRuntimePathUntilAnalyzedPublication()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        var source = await fixture.AddAsync(1, "old.ttf");
        await fixture.PublishAsync([source]);
        await fixture.SaveAnalysisAsync();
        await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;

        await fixture.Normalizer.ExecuteAsync(request, CancellationToken.None);

        Assert.False(fixture.Coordinator.IsPathAvailable(source.Path));
        Assert.True(fixture.Coordinator.IsPathAvailable(Path.Join(fixture.Root, "Example-Regular-v2.003.ttf")));
    }

    [Fact]
    public async Task Startup_ShouldRestoreRenameFenceBeforeFollowUpAnalysisIsPersisted()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        var source = await fixture.AddAsync(1, "old.ttf");
        await fixture.PublishAsync([source]);
        await fixture.SaveAnalysisAsync();
        await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;
        fixture.FailAnalysisRequestPersistence = true;
        await Assert.ThrowsAsync<SimulatedCrashException>(() => fixture.Normalizer.ExecuteAsync(request, CancellationToken.None));

        var restartedCoordinator = new FontMaintenanceCoordinator();
        using var libraryFixture = new Jellyfin.Plugin.AssSubsetter.Tests.Services.RuntimeFontLibraryFixture(fixture.Repository, restartedCoordinator);
        var library = libraryFixture.Library;
        var readiness = new FontCatalogReadiness();
        using var startup = Tests.Services.RuntimeFontLibraryFixture.CreateStartupService(
            library,
            fixture.Repository,
            fixture.Manifests,
            new InMemoryQuarantineManifestStore(),
            restartedCoordinator,
            readiness);
        await startup.StartAsync(CancellationToken.None);
        Assert.True(await readiness.WaitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        Assert.False(restartedCoordinator.IsPathAvailable(source.Path));
    }

    [Fact]
    public async Task Startup_ShouldNotFenceAPathRestoredByRollback()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        var source = await fixture.AddAsync(1, "old.ttf");
        await fixture.PublishAsync([source]);
        await fixture.SaveAnalysisAsync();
        await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        var rename = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;
        fixture.FailAnalysisRequestPersistence = true;
        await Assert.ThrowsAsync<SimulatedCrashException>(() => fixture.Normalizer.ExecuteAsync(rename, CancellationToken.None));
        var batch = (await fixture.Repository.GetMaintenanceBatchByOperationRequestAsync(rename.Id, CancellationToken.None))!;
        var rollback = await new FontOperationRequestStore(fixture.Repository, TimeProvider.System)
            .CreateAsync(FontOperationKind.RollbackNames, batch.Id, [source.Id], "rollback-before-refresh", CancellationToken.None);
        await Assert.ThrowsAsync<SimulatedCrashException>(() => fixture.Normalizer.RollbackAsync(rollback, CancellationToken.None));

        var restartedCoordinator = new FontMaintenanceCoordinator();
        using var libraryFixture = new Jellyfin.Plugin.AssSubsetter.Tests.Services.RuntimeFontLibraryFixture(fixture.Repository, restartedCoordinator);
        var library = libraryFixture.Library;
        var readiness = new FontCatalogReadiness();
        using var startup = Tests.Services.RuntimeFontLibraryFixture.CreateStartupService(
            library,
            fixture.Repository,
            fixture.Manifests,
            new InMemoryQuarantineManifestStore(),
            restartedCoordinator,
            readiness);
        await startup.StartAsync(CancellationToken.None);
        Assert.True(await readiness.WaitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        Assert.True(restartedCoordinator.IsPathAvailable(source.Path));
    }

    [Fact]
    public async Task ExecuteAsync_ShouldRefuseChangedEvidenceAndOccupiedTarget()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        var source = await fixture.AddAsync(1, "old.ttf");
        await fixture.PublishAsync([source]);
        await fixture.SaveAnalysisAsync();
        await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;
        await System.IO.File.WriteAllTextAsync(Path.Join(fixture.Root, "Example-Regular-v2.003.ttf"), "occupied", TestContext.Current.CancellationToken);
        var batch = await fixture.Normalizer.ExecuteAsync(request, CancellationToken.None);
        Assert.Equal(RenameItemStatus.DestinationOccupied, Assert.Single(batch.RenameItems).Status);
        Assert.True(System.IO.File.Exists(source.Path));
        Assert.Equal("occupied", await System.IO.File.ReadAllTextAsync(Path.Join(fixture.Root, "Example-Regular-v2.003.ttf"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task MoveCreatesTargetAndRollbackRecreatesOldParents()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        fixture.Rules = new("{family}-{style}", "organized/{family}", true);
        var source = await fixture.AddAsync(1, Path.Join("old", "a", "font.ttf"));
        await fixture.PublishAsync([source]);
        await fixture.SaveAnalysisAsync();
        var plan = await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        var target = Path.Join(fixture.Root, "organized", "Example", "Example-Regular.ttf");
        Assert.Equal(target, plan.Items.Single().NewPath);
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;
        var batch = await fixture.Normalizer.ExecuteAsync(request, CancellationToken.None);
        Assert.Equal(RenameItemStatus.Renamed, batch.RenameItems.Single().Status);
        Assert.Equal(source.Sha256.ToArray(), SHA256.HashData(await System.IO.File.ReadAllBytesAsync(target, TestContext.Current.CancellationToken)));
        Assert.False(Directory.Exists(Path.GetDirectoryName(source.Path)));
        Assert.False(Directory.Exists(Path.Join(fixture.Root, "old")));
        Assert.True(Directory.Exists(fixture.Root));
        fixture.Rules = new("{name}", "changed", false);
        var rollback = await new FontOperationRequestStore(fixture.Repository, TimeProvider.System).CreateAsync(FontOperationKind.RollbackNames, batch.Id, [1], "directory-rollback", CancellationToken.None);
        var restored = await fixture.Normalizer.RollbackAsync(rollback, CancellationToken.None);
        Assert.Equal(RenameItemStatus.RolledBack, restored.RenameItems.Single().Status);
        Assert.True(System.IO.File.Exists(source.Path));
        Assert.False(Directory.Exists(Path.Join(fixture.Root, "organized")));
    }

    [Fact]
    public async Task DirectoryWarningDoesNotUndoRenamedStatus()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        fixture.Rules = new("{family}-{style}", "organized", true);
        fixture.Directories.RemoveError = "directory-remove-failed: denied";
        var source = await fixture.AddAsync(1, Path.Join("old", "font.ttf"));
        await fixture.PublishAsync([source]);
        await fixture.SaveAnalysisAsync();
        await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;
        var batch = await fixture.Normalizer.ExecuteAsync(request, CancellationToken.None);
        Assert.Equal(RenameItemStatus.Renamed, batch.RenameItems.Single().Status);
        var manifest = (await fixture.Manifests.LoadAllAsync(CancellationToken.None)).Single();
        Assert.Contains(manifest.Directories, item => item.Status == RenameDirectoryStatus.Warning);
        Assert.True(Directory.Exists(Path.GetDirectoryName(source.Path)));
        // The directory results endpoint reads the warning from the persisted batch summary.
        var persisted = (await fixture.Repository.GetMaintenanceBatchAsync(batch.Id, CancellationToken.None))!;
        Assert.Contains(SummaryDirectories(persisted), item => item.Status == RenameDirectoryStatus.Warning);
    }

    [Fact]
    public async Task CrashAfterDirectoryIntentDoesNotClaimExistingDirectory()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        fixture.Rules = new("{family}-{style}", "organized", false);
        var source = await fixture.AddAsync(1, "old.ttf");
        await fixture.PublishAsync([source]);
        await fixture.SaveAnalysisAsync();
        await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;
        fixture.Directories.BeforeCreate = () => throw new SimulatedCrashException();
        await Assert.ThrowsAsync<SimulatedCrashException>(() => fixture.Normalizer.ExecuteAsync(request, CancellationToken.None));
        var intent = (await fixture.Manifests.LoadAllAsync(CancellationToken.None)).Single();
        Assert.Equal(RenameDirectoryStatus.Planned, intent.Directories.Single().Status);
        Directory.CreateDirectory(Path.Join(fixture.Root, "organized"));
        fixture.Directories.BeforeCreate = null;
        await fixture.Normalizer.ReconcileAsync(CancellationToken.None);
        await fixture.Normalizer.ReconcileAsync(CancellationToken.None);
        var manifest = (await fixture.Manifests.LoadAllAsync(CancellationToken.None)).Single();
        Assert.Null(manifest.Directories.Single(item => item.Action == RenameDirectoryAction.Create).CreatedByBatch);
        Assert.Equal(RenameItemStatus.Renamed, manifest.Batch.RenameItems.Single().Status);
        Assert.Equal(1, fixture.FileSystem.MoveCount);
    }

    [Fact]
    public async Task CrashAfterMoveResumesWithoutSecondRename()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        fixture.Rules = new("{family}-{style}", "organized", true);
        var source = await fixture.AddAsync(1, Path.Join("old", "a", "font.ttf"));
        await fixture.PublishAsync([source]);
        await fixture.SaveAnalysisAsync();
        await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;
        fixture.FileSystem.AfterMove = () => throw new SimulatedCrashException();
        await Assert.ThrowsAsync<SimulatedCrashException>(() => fixture.Normalizer.ExecuteAsync(request, CancellationToken.None));
        fixture.FileSystem.AfterMove = null;
        await fixture.Normalizer.ReconcileAsync(CancellationToken.None);
        await fixture.Normalizer.ReconcileAsync(CancellationToken.None);
        Assert.Equal(1, fixture.FileSystem.MoveCount);
        Assert.False(Directory.Exists(Path.Join(fixture.Root, "old")));
        var batch = (await fixture.Repository.GetMaintenanceBatchByOperationRequestAsync(request.Id, CancellationToken.None))!;
        Assert.Equal(RenameItemStatus.Renamed, batch.RenameItems.Single().Status);
    }

    [Fact]
    public async Task FailedMoveAfterMovingIsSettledFromTheDiskInsteadOfStayingMoving()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        fixture.Rules = new("{family}-{style}", "organized", true);
        var source = await fixture.AddAsync(1, Path.Join("old", "a", "font.ttf"));
        await fixture.PublishAsync([source]);
        await fixture.SaveAnalysisAsync();
        await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;
        fixture.FileSystem.BeforeMove = () => throw new IOException("The process cannot access the file because it is being used by another process.");

        var batch = await fixture.Normalizer.ExecuteAsync(request, CancellationToken.None);

        var item = batch.RenameItems.Single();
        Assert.Equal(RenameItemStatus.FailedIo, item.Status);
        Assert.Contains("another process", item.Error, StringComparison.Ordinal);
        Assert.NotEqual(MaintenanceBatchStatus.Running, batch.Status);
        Assert.True(System.IO.File.Exists(source.Path));
        Assert.True(fixture.Coordinator.IsPathAvailable(source.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FontLeftUnderItsTemporaryNameGoesBackToItsSourceWhenTheTargetIsTaken(bool settledByAnEarlierVersion)
    {
        await using var fixture = await RenameFixture.CreateAsync();
        var (source, request) = await fixture.AuthorizeSingleAsync("old.ttf");
        fixture.FileSystem.BeforeMove = () => throw new SimulatedCrashException();
        await Assert.ThrowsAsync<SimulatedCrashException>(() => fixture.Normalizer.ExecuteAsync(request, CancellationToken.None));
        fixture.FileSystem.BeforeMove = null;
        var manifest = Assert.Single(await fixture.Manifests.LoadAllAsync(CancellationToken.None));
        var item = Assert.Single(manifest.Batch.RenameItems);
        // The state that a crash between the two moves of a case-only rename leaves.
        System.IO.File.Move(source.Path, item.TemporaryPath);
        await System.IO.File.WriteAllTextAsync(item.NewPath, "occupied", TestContext.Current.CancellationToken);
        if (settledByAnEarlierVersion)
        {
            await fixture.Manifests.SaveAsync(manifest with { Batch = manifest.Batch with { Status = MaintenanceBatchStatus.Partial, RenameItems = [item with { Status = RenameItemStatus.DestinationOccupied }] } }, CancellationToken.None);
        }

        await fixture.Normalizer.ReconcileAsync(CancellationToken.None);

        Assert.True(System.IO.File.Exists(source.Path));
        Assert.False(System.IO.File.Exists(item.TemporaryPath));
        var recovered = Assert.Single((await fixture.Repository.GetMaintenanceBatchByOperationRequestAsync(request.Id, CancellationToken.None))!.RenameItems);
        Assert.Equal(RenameItemStatus.DestinationOccupied, recovered.Status);
        Assert.Single(fixture.Repository.OperationRequests, operation => operation.Kind == FontOperationKind.Analyze);
    }

    [Fact]
    public async Task FontThatCannotLeaveItsTemporaryNameStaysUnfinishedUntilItCan()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        var (source, request) = await fixture.AuthorizeSingleAsync("old.ttf");
        fixture.FileSystem.BeforeMove = () => throw new SimulatedCrashException();
        await Assert.ThrowsAsync<SimulatedCrashException>(() => fixture.Normalizer.ExecuteAsync(request, CancellationToken.None));
        fixture.FileSystem.BeforeMove = null;
        var item = Assert.Single(Assert.Single(await fixture.Manifests.LoadAllAsync(CancellationToken.None)).Batch.RenameItems);
        System.IO.File.Move(source.Path, item.TemporaryPath);
        await System.IO.File.WriteAllTextAsync(item.NewPath, "occupied", TestContext.Current.CancellationToken);
        await System.IO.File.WriteAllTextAsync(source.Path, "occupied", TestContext.Current.CancellationToken);

        await fixture.Normalizer.ReconcileAsync(CancellationToken.None);

        var batch = (await fixture.Repository.GetMaintenanceBatchByOperationRequestAsync(request.Id, CancellationToken.None))!;
        Assert.Equal(MaintenanceBatchStatus.Running, batch.Status);
        Assert.Equal("destination-occupied", Assert.Single(batch.RenameItems).Error);
        Assert.True(System.IO.File.Exists(item.TemporaryPath));

        // The analysis queued because the font vanished under its temporary name runs, and publishes a current report.
        var refresh = (await fixture.Repository.ClaimNextOperationAsync(FontOperationKind.Analyze, CancellationToken.None))!;
        await fixture.Repository.UpdateOperationAsync(refresh with { Status = OperationRequestStatus.Complete }, CancellationToken.None);
        await fixture.PublishAsync([source]);
        var analysis = await fixture.SaveAnalysisAsync(generationId: 2);
        await fixture.Normalizer.ReconcileAsync(CancellationToken.None);
        Assert.Equal(AnalysisBatchStatus.Complete, (await fixture.Repository.GetAnalysisBatchAsync(analysis.Id, CancellationToken.None))!.Status);
        Assert.Null(await fixture.Repository.ClaimNextOperationAsync(FontOperationKind.Analyze, CancellationToken.None));

        System.IO.File.Delete(item.NewPath);
        await fixture.Normalizer.ReconcileAsync(CancellationToken.None);

        batch = (await fixture.Repository.GetMaintenanceBatchByOperationRequestAsync(request.Id, CancellationToken.None))!;
        Assert.Equal(RenameItemStatus.Renamed, Assert.Single(batch.RenameItems).Status);
        Assert.True(System.IO.File.Exists(item.NewPath));
        Assert.Equal(AnalysisBatchStatus.Stale, (await fixture.Repository.GetAnalysisBatchAsync(analysis.Id, CancellationToken.None))!.Status);
        Assert.NotNull(await fixture.Repository.ClaimNextOperationAsync(FontOperationKind.Analyze, CancellationToken.None));
    }

    [Fact]
    public async Task RollbackLeavesAFileThatAQuarantinedCopyNamesAsItsReplacement()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        var (source, request) = await fixture.AuthorizeSingleAsync("old.ttf");
        var batch = await fixture.Normalizer.ExecuteAsync(request, CancellationToken.None);
        var renamed = Assert.Single(batch.RenameItems);
        var copy = Path.Join(fixture.Root, "quarantined.font");
        await System.IO.File.WriteAllBytesAsync(copy, [1], TestContext.Current.CancellationToken);
        await fixture.QuarantineManifests.SaveAsync(
            new QuarantineManifest
            {
                Version = 2,
                EvidenceVersion = Jellyfin.Plugin.AssSubsetter.Fonts.Analysis.FontDuplicateAnalyzer.CurrentEvidenceVersion,
                BatchId = 100,
                AnalysisBatchId = 200,
                OperationIdempotencyKey = "quarantine",
                OperationRequestJson = "{}",
                Items = [new QuarantineManifestItem
                {
                    SourcePath = Path.Join(fixture.Root, "duplicate.ttf"),
                    SourcePhysicalIdentity = "duplicate",
                    StagingPath = copy + ".stage",
                    QuarantinePath = copy,
                    Sha256 = new byte[32],
                    Replacements = [new QuarantineReplacementEvidence(1, renamed.NewPath, source.Size, source.Sha256)],
                    FaceReplacementProofs = [],
                    Status = QuarantineItemStatus.Quarantined
                }]
            },
            CancellationToken.None);
        var rollback = await new FontOperationRequestStore(fixture.Repository, TimeProvider.System).CreateAsync(FontOperationKind.RollbackNames, batch.Id, [1], "rollback-retained", CancellationToken.None);

        var result = await fixture.Normalizer.RollbackAsync(rollback, CancellationToken.None);

        var item = Assert.Single(result.RenameItems);
        Assert.Equal(RenameItemStatus.Skipped, item.Status);
        Assert.Equal("retained-replacement", item.Error);
        Assert.True(System.IO.File.Exists(renamed.NewPath));
    }

    [Fact]
    public async Task ReconcileFinishesACancelledBatchWithoutRenamingFilesItNeverStarted()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        fixture.Rules = new("{family}-{style}", "organized", true);
        var (source, request) = await fixture.AuthorizeSingleAsync(Path.Join("old", "font.ttf"));
        using var cancellation = new CancellationTokenSource();
        fixture.Directories.AfterCreate = cancellation.Cancel;
        fixture.Directories.RemoveError = "directory-remove-failed: denied";
        var cancelled = await fixture.Normalizer.ExecuteAsync(request, cancellation.Token);
        Assert.Equal(MaintenanceBatchStatus.Cancelled, cancelled.Status);
        fixture.Directories.RemoveError = null;

        await fixture.Normalizer.ReconcileAsync(CancellationToken.None);

        var batch = (await fixture.Repository.GetMaintenanceBatchByOperationRequestAsync(request.Id, CancellationToken.None))!;
        Assert.Equal(MaintenanceBatchStatus.Cancelled, batch.Status);
        Assert.Equal(RenameItemStatus.Pending, Assert.Single(batch.RenameItems).Status);
        Assert.Equal(0, fixture.FileSystem.MoveCount);
        Assert.True(System.IO.File.Exists(source.Path));
        Assert.False(Directory.Exists(Path.Join(fixture.Root, "organized")));
    }

    [Fact]
    public async Task DirectoryThatCouldNotBeCreatedFirstIsCreatedForALaterFileOfTheBatch()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        fixture.Rules = new("{family}-{style}-{fingerprint}", "organized", false);
        await fixture.PublishAsync([await fixture.AddAsync(1, "a.ttf"), await fixture.AddAsync(2, "b.ttf")]);
        await fixture.SaveAnalysisAsync();
        await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;
        fixture.Directories.CreateErrors.Enqueue("directory-create-failed: denied");

        var batch = await fixture.Normalizer.ExecuteAsync(request, CancellationToken.None);

        Assert.Equal([RenameItemStatus.FailedIo, RenameItemStatus.Renamed], batch.RenameItems.Select(item => item.Status));
        Assert.True(Assert.Single(Assert.Single(await fixture.Manifests.LoadAllAsync(CancellationToken.None)).Directories, record => record.Action == RenameDirectoryAction.Create).CreatedByBatch);
    }

    [Fact]
    public async Task DamagedBatchDoesNotStopRecoveryOrRenamesOfOthers()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        var damaged = Path.Join(fixture.Root, "manifests", 99.ToString("D20", System.Globalization.CultureInfo.InvariantCulture));
        Directory.CreateDirectory(damaged);
        await System.IO.File.WriteAllTextAsync(Path.Join(damaged, "intent.json"), "{", TestContext.Current.CancellationToken);
        var (_, request) = await fixture.AuthorizeSingleAsync("old.ttf");
        fixture.FileSystem.AfterMove = () => throw new SimulatedCrashException();
        await Assert.ThrowsAsync<SimulatedCrashException>(() => fixture.Normalizer.ExecuteAsync(request, CancellationToken.None));
        fixture.FileSystem.AfterMove = null;

        await fixture.Normalizer.ReconcileAsync(CancellationToken.None);

        var batch = (await fixture.Repository.GetMaintenanceBatchByOperationRequestAsync(request.Id, CancellationToken.None))!;
        Assert.Equal(RenameItemStatus.Renamed, Assert.Single(batch.RenameItems).Status);
        await Assert.ThrowsAnyAsync<Exception>(() => fixture.Manifests.LoadAllAsync(CancellationToken.None));
        Assert.Single(await fixture.Manifests.LoadReadableAsync((_, _) => { }, CancellationToken.None));
    }

    [Fact]
    public async Task FolderThatDiffersOnlyInCaseOnACaseInsensitiveVolumeIsNotMoved()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        fixture.Directories.CaseInsensitive = true;
        var source = await fixture.AddAsync(1, Path.Join("Organized", "Example-Regular.ttf"));
        await fixture.PublishAsync([source]);
        await fixture.SaveAnalysisAsync();
        var snapshot = await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        var evidence = snapshot.Items.Single().File;
        var target = Path.Join(fixture.Root, "organized", "Example-Regular.ttf");
        RenameItemRecord[] items = [new RenameItemRecord { FileId = 1, Evidence = evidence, OldPath = evidence.Path, NewPath = target, SourceRoot = fixture.Root }];
        var request = await fixture.Repository.CreateOperationRequestAsync(
            new OperationRequest
            {
                Kind = FontOperationKind.NormalizeNames,
                IdempotencyKey = "folder-case",
                RequestJson = FontOperationRequestPayloadCodec.CreateRenameExecutionJson(new(snapshot.GenerationId, snapshot.AnalysisBatchId, snapshot.Rules, snapshot.RuleFingerprint, items))
            },
            CancellationToken.None);

        var batch = await fixture.Normalizer.ExecuteAsync(request, CancellationToken.None);

        var item = batch.RenameItems.Single();
        Assert.Equal(RenameItemStatus.Skipped, item.Status);
        Assert.Equal("already-normalized", item.Error);
        Assert.Equal(0, fixture.FileSystem.MoveCount);
        Assert.True(System.IO.File.Exists(source.Path));
    }

    [Fact]
    public async Task CancellationKeepsCompletedItemsAndCleansUnusedCreatedDirectories()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        fixture.Rules = new("{family}-{style}", "organized", false);
        var source = await fixture.AddAsync(1, "old.ttf");
        await fixture.PublishAsync([source]);
        await fixture.SaveAnalysisAsync();
        await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;
        using var cancellation = new CancellationTokenSource();
        fixture.Directories.AfterCreate = cancellation.Cancel;
        var result = await fixture.Normalizer.ExecuteAsync(request, cancellation.Token);
        Assert.Equal(MaintenanceBatchStatus.Cancelled, result.Status);
        Assert.True(System.IO.File.Exists(source.Path));
        Assert.False(Directory.Exists(Path.Join(fixture.Root, "organized")));
        Assert.Equal(0, fixture.FileSystem.MoveCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HiddenOrConcurrentFilesStopAncestorCleanup(bool concurrent)
    {
        await using var fixture = await RenameFixture.CreateAsync();
        fixture.Rules = new("{family}-{style}", "organized", true);
        var source = await fixture.AddAsync(1, Path.Join("old", "a", "font.ttf"));
        var hidden = Path.Join(Path.GetDirectoryName(source.Path)!, ".hidden");
        if (concurrent) fixture.Directories.BeforeRemove = path => System.IO.File.WriteAllText(Path.Join(path, ".hidden"), "keep");
        else await System.IO.File.WriteAllTextAsync(hidden, "keep", TestContext.Current.CancellationToken);
        await fixture.PublishAsync([source]);
        await fixture.SaveAnalysisAsync();
        await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;
        var result = await fixture.Normalizer.ExecuteAsync(request, CancellationToken.None);
        Assert.Equal(RenameItemStatus.Renamed, result.RenameItems.Single().Status);
        Assert.Equal("keep", await System.IO.File.ReadAllTextAsync(hidden, TestContext.Current.CancellationToken));
        Assert.True(Directory.Exists(Path.Join(fixture.Root, "old")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanupStopsAtOtherConfiguredRootOrActiveLease(bool activeLease)
    {
        await using var fixture = await RenameFixture.CreateAsync();
        fixture.Rules = new("{family}-{style}", "organized", true);
        var source = await fixture.AddAsync(1, Path.Join("old", "a", "font.ttf"));
        await fixture.PublishAsync([source]);
        await fixture.SaveAnalysisAsync();
        await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;
        IAsyncDisposable? lease = null;
        fixture.FileSystem.AfterMove = () =>
        {
            if (activeLease) lease = fixture.Coordinator.AcquireExclusiveAsync([Path.Join(Path.GetDirectoryName(source.Path)!, "reserved.ttf")], CancellationToken.None).GetAwaiter().GetResult();
            else fixture.AdditionalRoots = ";" + Path.GetDirectoryName(source.Path);
        };
        try
        {
            var result = await fixture.Normalizer.ExecuteAsync(request, CancellationToken.None);
            Assert.Equal(RenameItemStatus.Renamed, result.RenameItems.Single().Status);
            Assert.True(Directory.Exists(Path.GetDirectoryName(source.Path)));
            Assert.Contains((await fixture.Manifests.LoadAllAsync(CancellationToken.None)).Single().Directories, item => item.Status == RenameDirectoryStatus.Retained);
        }
        finally
        {
            if (lease is not null) await lease.DisposeAsync();
        }
    }

    [Fact]
    public async Task NewRuleRejectsUnstartedBatchButResumesSavedManifest()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        fixture.Rules = new("{family}-{style}", "organized", true);
        var source = await fixture.AddAsync(1, Path.Join("old", "font.ttf"));
        await fixture.PublishAsync([source]);
        await fixture.SaveAnalysisAsync();
        await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;
        var originalRules = fixture.Rules;
        fixture.Rules = new("{name}", "changed", false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Normalizer.ExecuteAsync(request, CancellationToken.None));
        Assert.Empty(await fixture.Manifests.LoadAllAsync(CancellationToken.None));
        fixture.Rules = originalRules;
        fixture.FileSystem.AfterMove = () => throw new SimulatedCrashException();
        await Assert.ThrowsAsync<SimulatedCrashException>(() => fixture.Normalizer.ExecuteAsync(request, CancellationToken.None));
        fixture.FileSystem.AfterMove = null;
        fixture.Rules = new("{name}", "changed", false);
        var result = await fixture.Normalizer.ExecuteAsync(request, CancellationToken.None);
        Assert.Equal(RenameItemStatus.Renamed, result.RenameItems.Single().Status);
        Assert.False(Directory.Exists(Path.Join(fixture.Root, "changed")));
        Assert.False(Directory.Exists(Path.Join(fixture.Root, "old")));
        Assert.Equal(originalRules, (await fixture.Manifests.LoadAllAsync(CancellationToken.None)).Single().Rules);
    }

    [Fact]
    public async Task FailedSourceEvidenceResolvesUnusedDirectoryIntentWithoutClaimingOwnership()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        fixture.Rules = new("{family}-{style}", "organized", false);
        var source = await fixture.AddAsync(1, "old.ttf");
        await fixture.PublishAsync([source]);
        await fixture.SaveAnalysisAsync();
        await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;
        fixture.Directories.BeforeCreate = () => throw new SimulatedCrashException();
        await Assert.ThrowsAsync<SimulatedCrashException>(() => fixture.Normalizer.ExecuteAsync(request, CancellationToken.None));
        fixture.Directories.BeforeCreate = null;
        var target = Path.Join(fixture.Root, "organized");
        Directory.CreateDirectory(target);
        await System.IO.File.WriteAllTextAsync(source.Path, "changed", TestContext.Current.CancellationToken);
        await fixture.Normalizer.ReconcileAsync(CancellationToken.None);
        await fixture.Normalizer.ReconcileAsync(CancellationToken.None);
        var manifest = (await fixture.Manifests.LoadAllAsync(CancellationToken.None)).Single();
        Assert.Equal(RenameItemStatus.EvidenceDrift, manifest.Batch.RenameItems.Single().Status);
        Assert.DoesNotContain(manifest.Directories, item => item.Status == RenameDirectoryStatus.Planned);
        Assert.Null(manifest.Directories.Single().CreatedByBatch);
        Assert.True(Directory.Exists(target));
        Assert.Equal("changed", await System.IO.File.ReadAllTextAsync(source.Path, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CrashAfterCleanupIntentReplaysRemovalWithoutMovingAgain()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        fixture.Rules = new("{family}-{style}", "organized", true);
        var source = await fixture.AddAsync(1, Path.Join("old", "a", "font.ttf"));
        await fixture.PublishAsync([source]);
        await fixture.SaveAnalysisAsync();
        await fixture.Candidates.GetCurrentAsync(CancellationToken.None);
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;
        fixture.Directories.BeforeRemove = _ => throw new SimulatedCrashException();
        await Assert.ThrowsAsync<SimulatedCrashException>(() => fixture.Normalizer.ExecuteAsync(request, CancellationToken.None));
        fixture.Directories.BeforeRemove = null;
        await fixture.Normalizer.ReconcileAsync(CancellationToken.None);
        await fixture.Normalizer.ReconcileAsync(CancellationToken.None);
        Assert.False(Directory.Exists(Path.Join(fixture.Root, "old")));
        Assert.Equal(1, fixture.FileSystem.MoveCount);
        Assert.Equal(RenameItemStatus.Renamed, (await fixture.Manifests.LoadAllAsync(CancellationToken.None)).Single().Batch.RenameItems.Single().Status);
    }

    [Fact]
    public async Task RuleChangeAfterQueueRejectsSavedAuthorizationWithoutCreatingIntent()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        var source = await fixture.AddAsync(1, "old.ttf");
        await fixture.PublishAsync([source]);
        var analysis = await fixture.SaveAnalysisAsync();
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;
        var saved = request.RequestJson;
        fixture.Rules = fixture.Rules with { FolderTemplate = "changed" };
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Normalizer.ExecuteAsync(request, CancellationToken.None));
        Assert.True(System.IO.File.Exists(source.Path));
        Assert.Equal(saved, (await fixture.Repository.GetOperationRequestAsync(request.Id, CancellationToken.None))!.RequestJson);
        Assert.Equal(AnalysisBatchStatus.Complete, (await fixture.Repository.GetAnalysisBatchAsync(analysis.Id, CancellationToken.None))!.Status);
        Assert.Empty(await fixture.Manifests.LoadAllAsync(CancellationToken.None));
    }

    [Fact]
    public async Task MoveIntentWithoutPhysicalChangeDoesNotInvalidateAnalysisOrQueueRefresh()
    {
        await using var fixture = await RenameFixture.CreateAsync();
        await fixture.PublishAsync([await fixture.AddAsync(1, "old.ttf")]);
        var analysis = await fixture.SaveAnalysisAsync();
        var request = (await fixture.Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!;
        fixture.FileSystem.BeforeMove = () => throw new IOException("move refused");
        await fixture.Normalizer.ExecuteAsync(request, CancellationToken.None);
        Assert.Equal(AnalysisBatchStatus.Complete, (await fixture.Repository.GetAnalysisBatchAsync(analysis.Id, CancellationToken.None))!.Status);
        Assert.DoesNotContain(fixture.Repository.OperationRequests, item => item.Kind == FontOperationKind.Analyze);
        Assert.False((await fixture.Manifests.LoadAllAsync(CancellationToken.None)).Single().RefreshRequired);
    }

    private static string LongParent(int length)
        => Path.Join(Path.TrimEndingDirectorySeparator(Path.GetTempPath()), new string('p', length - Path.TrimEndingDirectorySeparator(Path.GetTempPath()).Length - 1));

    private static List<RenameDirectoryRecord> SummaryDirectories(MaintenanceBatch batch)
    {
        using var summary = JsonDocument.Parse(batch.SummaryJson);
        return JsonSerializer.Deserialize<List<RenameDirectoryRecord>>(summary.RootElement.GetProperty("Directories").GetRawText())!;
    }

    private static IReadOnlyDictionary<long, string?> Resolve(IReadOnlyList<FontFileRecord> files) => ResolveState(files).Names;

    private static (IReadOnlyDictionary<long, string?> Names, IReadOnlyDictionary<long, (string? Version, string? Fingerprint)> Provenance) ResolveState(IReadOnlyList<FontFileRecord> files)
    {
        var plan = new FontRenamePlanner(new PlanningDirectories()).Build(1, 1, files, new HashSet<long>(), new(FontNamingRules.DefaultFileNameTemplate, "", false), new FontDirectoryPolicyResolver(Path.TrimEndingDirectorySeparator(Path.GetTempPath()), null, null, false));
        return (plan.Items.ToDictionary(item => item.File.Id, item => item.SkipReason is null && item.NewPath is not null ? Path.GetFileName(item.NewPath) : null),
            plan.Items.ToDictionary(item => item.File.Id, item => (item.SkipReason is null ? item.NamingEvidence.Fields.First(field => field.Name == "version").Value : null, item.CollisionFingerprint)));
    }

    private sealed class PlanningDirectories : IFontRenameDirectoryOperations
    {
        public FontRenameDirectoryProbe Probe(string file, string root, string target) => new(true, true, null);
        public Task<FontRenameDirectoryResult> CreateDirectoryAsync(string path, string root, FontDirectoryPolicyResolver policy, CancellationToken token) => throw new NotSupportedException();
        public Task<FontRenameDirectoryResult> TryRemoveEmptyAsync(string path, string root, FontDirectoryPolicyResolver policy, CancellationToken token) => throw new NotSupportedException();
    }

    private static OpenTypeNameRecord Name(ushort id, string value) => new(3, 1, 1033, id, value);

    private static FontFaceRecord Face(string family, string style) => new()
    {
        FaceIndex = 0,
        FamilyName = family,
        StyleName = style,
        Names = [family],
        NameRecords = [Name(1, family), Name(2, style)],
        StrictFingerprint = Convert.FromHexString("00112233".PadRight(64, '0')),
        Technology = "TrueType",
        Version = "Version 2.003"
    };

    private static FontFileRecord File(long id, string name, params FontFaceRecord[] faces) => new()
    {
        Id = id,
        Path = Path.Join(Path.GetTempPath(), name),
        NormalizedPath = name,
        PhysicalIdentity = name,
        Sha256 = new byte[32],
        Faces = faces,
        Health = FontFileHealth.Healthy,
        DirectoryPolicy = FontDirectoryPolicy.Custom
    };

    private sealed class RenameFixture : IAsyncDisposable
    {
        public string Root { get; } = Path.Join(Path.GetTempPath(), "rename-" + Guid.NewGuid().ToString("N"));
        public InMemoryFontRepository Repository { get; } = new();
        public FontMaintenanceCoordinator Coordinator { get; } = new();
        public FontRenameCandidateService Candidates { get; private set; } = null!;
        public FontFilenameNormalizer Normalizer { get; private set; } = null!;
        public FileRenameManifestStore Manifests { get; private set; } = null!;
        public InMemoryQuarantineManifestStore QuarantineManifests { get; } = new();
        public bool FailAnalysisRequestPersistence { get; set; }
        public ObservedFileSystem FileSystem { get; } = new();
        public ObservedDirectories Directories { get; } = new();
        public string AdditionalRoots { get; set; } = "";
        public FontNamingRules Rules { get; set; } = new(FontNamingRules.DefaultFileNameTemplate, "", false);

        public static Task<RenameFixture> CreateAsync()
        {
            var fixture = new RenameFixture();
            Directory.CreateDirectory(fixture.Root);
            fixture.Manifests = new FileRenameManifestStore(Path.Join(fixture.Root, "manifests"));
            fixture.Repository.BeforeOperationRequestCreate = request =>
            {
                if (fixture.FailAnalysisRequestPersistence && request.Kind == FontOperationKind.Analyze) throw new SimulatedCrashException();
            };
            fixture.Candidates = new FontRenameCandidateService(fixture.Repository, new FontRenamePlanner(fixture.Directories, fixture.Coordinator.IsInUse), () => fixture.Rules, () => new FontDirectoryPolicyResolver(fixture.Root + fixture.AdditionalRoots, null, null, false), TimeProvider.System, fixture.FileSystem, fixture.Directories, fixture.Coordinator, fixture.QuarantineManifests);
            fixture.Normalizer = new FontFilenameNormalizer(fixture.Repository, fixture.Coordinator, fixture.FileSystem, fixture.Manifests, () => new FontDirectoryPolicyResolver(fixture.Root + fixture.AdditionalRoots, null, null, false), new PlatformPhysicalFileIdentityProvider(), fixture.Candidates, fixture.Directories);
            return Task.FromResult(fixture);
        }

        public async Task<FontFileRecord> AddAsync(long id, string name)
        {
            var path = Path.Join(Root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            byte[] bytes = [(byte)id, 1, 2, 3];
            await System.IO.File.WriteAllBytesAsync(path, bytes);
            return File(id, name, Face("Example", "Regular")) with { Path = path, PhysicalIdentity = new PlatformPhysicalFileIdentityProvider().GetIdentity(path), Size = bytes.Length, ModifiedUtc = System.IO.File.GetLastWriteTimeUtc(path), Sha256 = SHA256.HashData(bytes) };
        }

        public async Task<(FontFileRecord Source, OperationRequest Request)> AuthorizeSingleAsync(string name)
        {
            var source = await AddAsync(1, name);
            await PublishAsync([source]);
            await SaveAnalysisAsync();
            await Candidates.GetCurrentAsync(CancellationToken.None);
            return (source, (await Normalizer.CreateCurrentRequestAsync(CancellationToken.None))!);
        }

        public async Task PublishAsync(IReadOnlyList<FontFileRecord> files)
        {
            var generation = await Repository.BeginGenerationAsync(FontInventoryInputComparer.Capture([], new FontDirectoryPolicyResolver(Root + AdditionalRoots, null, null, false), Jellyfin.Plugin.AssSubsetter.Fonts.Analysis.PhysicalFontAnalysisEvidenceSource.AnalysisCompatibilityKey), [], CancellationToken.None);
            await Repository.WriteInventoryAsync(generation, [.. files.Select(file => file with { GenerationId = generation })], CancellationToken.None);

        }

        public async Task<AnalysisBatch> SaveAnalysisAsync(long? quarantineId = null, long generationId = 1)
        {
            var batch = await Repository.PublishAnalysisAsync(new AnalysisBatch
            {
                GenerationId = generationId,
                Status = AnalysisBatchStatus.Complete,
                EvidenceVersion = Jellyfin.Plugin.AssSubsetter.Fonts.Analysis.FontDuplicateAnalyzer.CurrentEvidenceVersion,
                SummaryJson = "{}",
                Groups = quarantineId is null ? [] : [new DuplicateGroupRecord { EvidenceJson = "{}", Members = [new DuplicateGroupMemberRecord { FileId = quarantineId.Value, Decision = DuplicateGroupMemberDecision.QuarantineCandidate, ScoreJson = "{}", Reason = "duplicate" }] }]
            }, CancellationToken.None);
            var prepared = await Candidates.PrepareForPublicationAsync(batch with { Id = 0 }, CancellationToken.None);
            await Repository.SaveRenameCandidatesAsync(prepared with { State = prepared.State with { AnalysisBatchId = batch.Id } }, Candidates.ReadRequirements(), null, CancellationToken.None);
            return batch;
        }

        public ValueTask DisposeAsync()
        {
            Directory.Delete(Root, true);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ObservedDirectories : IFontRenameDirectoryOperations
    {
        private readonly PhysicalFontRenameDirectoryOperations _physical = new();
        public string? RemoveError { get; set; }
        public Queue<string> CreateErrors { get; } = [];
        public Action? BeforeCreate { get; set; }
        public Action? AfterCreate { get; set; }
        public Action<string>? BeforeRemove { get; set; }
        public bool? CaseInsensitive { get; set; }
        public bool IsCaseInsensitive(string path) => CaseInsensitive ?? OperatingSystem.IsWindows();
        public FontRenameDirectoryProbe Probe(string file, string root, string target) => _physical.Probe(file, root, target);
        public async Task<FontRenameDirectoryResult> CreateDirectoryAsync(string path, string root, FontDirectoryPolicyResolver policy, CancellationToken token)
        {
            BeforeCreate?.Invoke();
            if (CreateErrors.TryDequeue(out var error))
            {
                return new(false, null, error);
            }

            var result = await _physical.CreateDirectoryAsync(path, root, policy, token);
            AfterCreate?.Invoke();
            return result;
        }
        public Task<FontRenameDirectoryResult> TryRemoveEmptyAsync(string path, string root, FontDirectoryPolicyResolver policy, CancellationToken token)
        {
            BeforeRemove?.Invoke(path);
            return RemoveError is null ? _physical.TryRemoveEmptyAsync(path, root, policy, token) : Task.FromResult(new FontRenameDirectoryResult(false, null, RemoveError));
        }
    }

    private sealed class SimulatedCrashException : Exception
    {
        public SimulatedCrashException()
        {
        }

        public SimulatedCrashException(string message) : base(message)
        {
        }

        public SimulatedCrashException(string message, Exception innerException) : base(message, innerException)
        {
        }
    }

    private sealed class ObservedFileSystem : IQuarantineFileSystem
    {
        private readonly PhysicalQuarantineFileSystem _physical = new();
        public Action? BeforeMove { get; set; }
        public Action? AfterMove { get; set; }
        public int MoveCount { get; private set; }
        public List<string> HashedPaths { get; } = [];
        public bool FileExists(string path) => _physical.FileExists(path);
        public bool IsSameVolume(string sourcePath, string destinationPath) => _physical.IsSameVolume(sourcePath, destinationPath);
        public bool IsPhysicalPath(string path) => _physical.IsPhysicalPath(path);
        public Task<long> GetAvailableSpaceAsync(string path, CancellationToken token) => _physical.GetAvailableSpaceAsync(path, token);
        public Task CreateDirectoryAsync(string path, CancellationToken token) => _physical.CreateDirectoryAsync(path, token);
        public Task<QuarantineFileEvidence?> ReadEvidenceAsync(string path, CancellationToken token)
        {
            HashedPaths.Add(path);
            return _physical.ReadEvidenceAsync(path, token);
        }

        public Task<QuarantineFileEvidence?> ReadMetadataAsync(string path, CancellationToken token) => _physical.ReadMetadataAsync(path, token);
        public Task CopyAsync(string source, string destination, CancellationToken token) => _physical.CopyAsync(source, destination, token);
        public Task DeleteAsync(string path, CancellationToken token) => _physical.DeleteAsync(path, token);
        public async Task MoveAsync(string source, string destination, CancellationToken token)
        {
            BeforeMove?.Invoke();
            await _physical.MoveAsync(source, destination, token);
            MoveCount++;
            AfterMove?.Invoke();
        }
    }
}
