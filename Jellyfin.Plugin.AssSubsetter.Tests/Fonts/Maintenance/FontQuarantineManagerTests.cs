using System.Text.Json;
using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Persistence;
using Jellyfin.Plugin.AssSubsetter.Models;
using Jellyfin.Plugin.AssSubsetter.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Maintenance;

public sealed class FontQuarantineManagerTests
{
    private static readonly double[] _emptyBatchProgress = [0d];

    [Fact]
    public async Task PurgeReplaysAnUncommittedItemAndDoesNotRewriteItDuringTheNextTransition()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true, duplicateCount: 2);
        var quarantined = await fixture.Manager.QuarantineAsync(fixture.Request, null, cancellationToken);
        var first = quarantined.Items[0];
        fixture.TimeProvider.UtcNow = fixture.TimeProvider.UtcNow.AddDays(30);

        var root = Path.Combine(Path.GetTempPath(), "quarantine-checkpoints-" + Guid.NewGuid().ToString("N"));
        var paths = FontStoragePaths.Create(root);
        try
        {
            await using var database = new FontDatabase(paths);
            var repository = new SqliteFontRepository(database);
            await repository.InitializeAsync(cancellationToken);
            var quarantineRoot = Path.Combine(Path.GetTempPath(), "font-quarantine");
            var store = new FileQuarantineManifestStore(paths.ManifestPath, quarantineRoot);
            var original = Assert.Single(await fixture.ManifestStore.LoadAllAsync(cancellationToken));
            await store.SaveAsync(original, cancellationToken);
            var manager = new FontQuarantineManager(
                repository,
                new FontMaintenanceCoordinator(),
                fixture.FileSystem,
                store,
                quarantineRoot,
                fixture.TimeProvider,
                () => new FontDirectoryPolicyResolver(Path.GetDirectoryName(fixture.SourcePath), null, null, false));
            await manager.ReconcileAsync(cancellationToken);

            await using var connection = await database.OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = FormattableString.Invariant($"""
                CREATE TRIGGER reject_quarantine_update BEFORE UPDATE ON quarantine_item
                WHEN NEW.file_id = {first.FileId} AND NEW.status = {(int)QuarantineItemStatus.Purged}
                BEGIN SELECT RAISE(ABORT, 'test failure before SQLite commit'); END;
                """);
            await command.ExecuteNonQueryAsync(cancellationToken);

            await Assert.ThrowsAsync<SqliteException>(() => manager.PurgeExpiredAsync(cancellationToken));
            Assert.False(fixture.FileSystem.FileExists(first.QuarantinePath));
            Assert.Equal(QuarantineItemStatus.Purged, Assert.Single(await store.LoadAllAsync(cancellationToken)).Items[0].Status);
            var persisted = (await repository.GetMaintenanceBatchAsync(quarantined.Id, cancellationToken))!;
            Assert.Equal(QuarantineItemStatus.Quarantined, persisted.Items[0].Status);

            command.CommandText = "DROP TRIGGER reject_quarantine_update;";
            await command.ExecuteNonQueryAsync(cancellationToken);
            await manager.ReconcileAsync(cancellationToken);
            persisted = (await repository.GetMaintenanceBatchAsync(quarantined.Id, cancellationToken))!;
            Assert.Equal(QuarantineItemStatus.Purged, persisted.Items[0].Status);

            command.CommandText = FormattableString.Invariant($"""
                CREATE TRIGGER reject_quarantine_update BEFORE UPDATE ON quarantine_item
                WHEN NEW.file_id = {first.FileId}
                BEGIN SELECT RAISE(ABORT, 'untouched quarantine item was rewritten'); END;
                """);
            await command.ExecuteNonQueryAsync(cancellationToken);
            Assert.Equal(1, await manager.PurgeExpiredAsync(cancellationToken));
            persisted = (await repository.GetMaintenanceBatchAsync(quarantined.Id, cancellationToken))!;
            Assert.All(persisted.Items, item => Assert.Equal(QuarantineItemStatus.Purged, item.Status));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PurgeDoesNotCountAnItemWhoseDeletionFails()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true, duplicateCount: 2);
        var quarantined = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);
        fixture.TimeProvider.UtcNow = fixture.TimeProvider.UtcNow.AddDays(30);
        var blockedPath = quarantined.Items[0].QuarantinePath;
        fixture.FileSystem.DeniedSourceRemovalPath = blockedPath;
        var reports = new List<double>();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Manager.PurgeExpiredAsync(CancellationToken.None, new RecordingProgress(reports.Add)));

        Assert.Equal(_emptyBatchProgress, reports);
        Assert.True(fixture.FileSystem.FileExists(blockedPath));
    }

    [Theory]
    [InlineData(29, 0)]
    [InlineData(30, 2)]
    public async Task PurgeReportsEveryInspectedFileIncludingUnexpiredItems(int days, int expectedPurged)
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true, duplicateCount: 2);
        await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);
        fixture.TimeProvider.UtcNow = fixture.TimeProvider.UtcNow.AddDays(days);
        var reports = new List<double>();

        var purged = await fixture.Manager.PurgeExpiredAsync(CancellationToken.None, new RecordingProgress(reports.Add));

        Assert.Equal(expectedPurged, purged);
        Assert.Contains(50d, reports);
        Assert.Equal(100d, reports[^1]);
        Assert.Equal(reports.OrderBy(value => value), reports);
    }

    [Fact]
    public async Task QuarantineAsync_ShouldRejectUnsupportedAnalysisBeforeMovingAFile()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true, evidenceVersion: 1);

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None));

        Assert.True(fixture.FileSystem.FileExists(fixture.SourcePath));
        Assert.Equal(0, fixture.FileSystem.MoveCount);
    }

    [Fact]
    public async Task QuarantineAsync_ShouldRejectLegacyAnalysisBeforeMovingAFile()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true, evidenceVersion: 2);

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None));

        Assert.True(fixture.FileSystem.FileExists(fixture.SourcePath));
        Assert.Equal(0, fixture.FileSystem.MoveCount);
    }

    [Fact]
    public async Task SaveAsync_ShouldRejectUnsupportedQuarantineProofBeforeReplacingCurrentManifest()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true);
        await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);
        var manifest = Assert.Single(await fixture.ManifestStore.LoadAllAsync(CancellationToken.None));

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ManifestStore.SaveAsync(manifest with { EvidenceVersion = 1 }, CancellationToken.None));

        var actual = Assert.Single(await fixture.ManifestStore.LoadAllAsync(CancellationToken.None));
        Assert.Equal(FontDuplicateAnalyzer.CurrentEvidenceVersion, actual.EvidenceVersion);
        Assert.True(fixture.FileSystem.FileExists(Assert.Single(actual.Items).QuarantinePath));
    }
    [Theory]
    [InlineData(QuarantineItemStatus.Pending)]
    [InlineData(QuarantineItemStatus.Quarantined)]
    public async Task Startup_ShouldFenceMissingOldPathBeforeLoadingPublishedRuntimeIndex(QuarantineItemStatus durableStatus)
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true);
        await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);
        var manifest = Assert.Single(await fixture.ManifestStore.LoadAllAsync(CancellationToken.None));
        await fixture.ManifestStore.SaveAsync(manifest with
        {
            Items = [Assert.Single(manifest.Items) with { Status = durableStatus }]
        }, CancellationToken.None);
        var coordinator = new FontMaintenanceCoordinator();
        using var libraryFixture = new Tests.Services.RuntimeFontLibraryFixture(fixture.Repository, coordinator);
        var library = libraryFixture.Library;
        var readiness = new FontCatalogReadiness();
        using var startup = Tests.Services.RuntimeFontLibraryFixture.CreateStartupService(
            library,
            fixture.Repository,
            new FileRenameManifestStore(Path.Combine(Path.GetTempPath(), "rename-test-" + Guid.NewGuid().ToString("N"))),
            fixture.ManifestStore,
            coordinator,
            readiness);

        await startup.StartAsync(CancellationToken.None);
        Assert.True(await readiness.WaitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        Assert.False(coordinator.IsPathAvailable(fixture.SourcePath));
        Assert.NotEqual(fixture.SourcePath, (await Tests.Services.RuntimeFontLibraryFixture.LookupAsync(library, new FontDescriptor("Family", null, false, false)))?.Path);
    }

    [Fact]
    public async Task Startup_ShouldLeasePathsDiscoveredDuringTheManifestReread()
    {
        var token = TestContext.Current.CancellationToken;
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true, duplicateCount: 2);
        await fixture.Manager.QuarantineAsync(fixture.Request, null, token);
        var manifest = Assert.Single(await fixture.ManifestStore.LoadAllAsync(token));
        var initial = Assert.Single(manifest.Items, item => item.SourcePath == fixture.SourcePath);
        var addedPath = fixture.SecondSourcePath!;
        var coordinator = new FontMaintenanceCoordinator();
        var addedPathWasLeased = false;
        var reads = 0;
        var manifests = new Mock<IQuarantineManifestStore>();
        manifests.Setup(store => store.LoadAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            addedPathWasLeased |= coordinator.IsInUse(addedPath);
            return (IReadOnlyList<QuarantineManifest>)[++reads == 1 ? manifest with { Items = [initial] } : manifest];
        });
        using var libraryFixture = new Tests.Services.RuntimeFontLibraryFixture(fixture.Repository, coordinator);
        var readiness = new FontCatalogReadiness();
        using var startup = Tests.Services.RuntimeFontLibraryFixture.CreateStartupService(
            libraryFixture.Library,
            fixture.Repository,
            new FileRenameManifestStore(Path.Combine(Path.GetTempPath(), "rename-test-" + Guid.NewGuid().ToString("N"))),
            manifests.Object,
            coordinator,
            readiness);

        await startup.StartAsync(token);
        Assert.True(await readiness.WaitAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token));

        Assert.True(addedPathWasLeased);
        Assert.False(coordinator.IsPathAvailable(fixture.SourcePath));
        Assert.False(coordinator.IsPathAvailable(addedPath));
    }

    [Theory]
    [InlineData("reconcile", 1, FontDuplicateAnalyzer.CurrentEvidenceVersion)]
    [InlineData("reconcile", 2, 1)]
    [InlineData("reconcile", 2, 2)]
    [InlineData("purge", 1, FontDuplicateAnalyzer.CurrentEvidenceVersion)]
    [InlineData("purge", 2, 1)]
    [InlineData("purge", 2, 2)]
    [InlineData("restore", 1, FontDuplicateAnalyzer.CurrentEvidenceVersion)]
    [InlineData("restore", 2, 1)]
    [InlineData("restore", 2, 2)]
    public async Task Operations_ShouldRejectUnsupportedPersistedManifestBeforeChangingFiles(string operation, int version, int evidenceVersion)
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true);
        var batch = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);
        var manifest = Assert.Single(await fixture.ManifestStore.LoadAllAsync(CancellationToken.None));
        var item = Assert.Single(manifest.Items);
        fixture.FileSystem.Add(fixture.SourcePath, [1, 2, 3, 4], DateTimeOffset.UnixEpoch);
        var previousMoves = fixture.FileSystem.MoveCount;
        fixture.TimeProvider.UtcNow = fixture.TimeProvider.UtcNow.AddDays(31);
        var root = Path.Combine(Path.GetTempPath(), nameof(FontQuarantineManagerTests), Guid.NewGuid().ToString("N"));
        try
        {
            var batchDirectory = Path.Combine(root, batch.Id.ToString("D20", System.Globalization.CultureInfo.InvariantCulture));
            Directory.CreateDirectory(batchDirectory);
            await File.WriteAllTextAsync(
                Path.Combine(batchDirectory, "manifest.json"),
                JsonSerializer.Serialize(manifest with { Version = version, EvidenceVersion = evidenceVersion }, JsonSerializerOptions.Web),
                TestContext.Current.CancellationToken);
            var quarantineRoot = Path.Combine(Path.GetTempPath(), "font-quarantine");
            var manager = new FontQuarantineManager(
                fixture.Repository,
                new FontMaintenanceCoordinator(),
                fixture.FileSystem,
                new FileQuarantineManifestStore(root, quarantineRoot),
                quarantineRoot,
                fixture.TimeProvider,
                () => new FontDirectoryPolicyResolver(Path.GetDirectoryName(fixture.SourcePath), null, null, false));
            var restore = await new FontOperationRequestStore(fixture.Repository, TimeProvider.System)
                .CreateAsync(FontOperationKind.Restore, batch.Id, [item.FileId], "restore-unsupported-proof", CancellationToken.None);

            await Assert.ThrowsAsync<InvalidDataException>(async () =>
            {
                if (operation == "reconcile")
                {
                    await manager.ReconcileAsync(CancellationToken.None);
                }
                else if (operation == "purge")
                {
                    await manager.PurgeExpiredAsync(CancellationToken.None);
                }
                else
                {
                    await manager.RestoreAsync(restore, CancellationToken.None);
                }
            });

            Assert.Equal(previousMoves, fixture.FileSystem.MoveCount);
            Assert.True(fixture.FileSystem.FileExists(fixture.SourcePath));
            Assert.True(fixture.FileSystem.FileExists(item.QuarantinePath));
            Assert.True(fixture.FileSystem.FileExists(fixture.RetainedPath));
            Assert.Equal(item.Sha256.ToArray(), (await fixture.FileSystem.ReadEvidenceAsync(item.QuarantinePath, CancellationToken.None))!.Sha256.ToArray());
            Assert.Equal(QuarantineItemStatus.Quarantined, Assert.Single((await fixture.Repository.GetMaintenanceBatchAsync(batch.Id, CancellationToken.None))!.Items).Status);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
    [Fact]
    public async Task ReconcileAsync_ShouldRecheckIdentityAfterStagingPromotion()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: false);
        fixture.FileSystem.ThrowAfterCopy = true;
        await Assert.ThrowsAsync<IOException>(() => fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None));
        fixture.FileSystem.ThrowAfterCopy = false;
        fixture.FileSystem.AfterMove = () => fixture.FileSystem.Identities[fixture.SourcePath] = "changed-during-promotion";

        await fixture.Manager.ReconcileAsync(CancellationToken.None);

        Assert.True(fixture.FileSystem.FileExists(fixture.SourcePath));
        Assert.Equal(QuarantineItemStatus.EvidenceDrift, Assert.Single((await fixture.Repository.GetMaintenanceBatchAsync(1, CancellationToken.None))!.Items).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReconcileAsync_ShouldNotRehashSettledQuarantinedItems(bool sameVolume)
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume);
        var batch = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);
        var quarantined = Assert.Single(batch.Items);
        Assert.Equal(QuarantineItemStatus.Quarantined, quarantined.Status);
        Assert.False(fixture.FileSystem.FileExists(quarantined.SourcePath));
        Assert.False(fixture.FileSystem.FileExists(quarantined.StagingPath));
        var reads = new List<string>();
        fixture.FileSystem.AfterEvidenceRead = reads.Add;

        var reconciled = await fixture.Manager.ReconcileAsync(CancellationToken.None);

        Assert.Equal(0, reconciled);
        Assert.Empty(reads);
        Assert.Equal(QuarantineItemStatus.Quarantined, Assert.Single((await fixture.Repository.GetMaintenanceBatchAsync(batch.Id, CancellationToken.None))!.Items).Status);
    }

    [Fact]
    public async Task RestoreAsync_ShouldNotWriteIntoNewlyProtectedSourceDirectory()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true);
        var quarantined = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);
        var request = await new FontOperationRequestStore(fixture.Repository, TimeProvider.System).CreateAsync(FontOperationKind.Restore, quarantined.Id, [2], "protected-restore", CancellationToken.None);
        var manager = fixture.CreateManager(protectedRoot: Path.GetDirectoryName(fixture.SourcePath));

        var result = await manager.RestoreAsync(request, CancellationToken.None);

        Assert.False(fixture.FileSystem.FileExists(fixture.SourcePath));
        Assert.Equal(QuarantineItemStatus.EvidenceDrift, Assert.Single(result.Items).Status);
        Assert.True(fixture.FileSystem.FileExists(Assert.Single(result.Items).QuarantinePath));
    }

    [Fact]
    public async Task ReconcileAsync_ShouldNotDeleteSameBytesWithChangedPhysicalIdentity()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: false);
        fixture.FileSystem.AfterMove = () => throw new IOException("Interrupt after promoted copy.");
        await Assert.ThrowsAsync<IOException>(() => fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None));
        fixture.FileSystem.AfterMove = null;
        fixture.FileSystem.Identities[fixture.SourcePath] = "replacement-inode";

        await fixture.Manager.ReconcileAsync(CancellationToken.None);

        Assert.True(fixture.FileSystem.FileExists(fixture.SourcePath));
        Assert.Equal(QuarantineItemStatus.EvidenceDrift, Assert.Single((await fixture.Repository.GetMaintenanceBatchAsync(1, CancellationToken.None))!.Items).Status);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task QuarantineAsync_ShouldRejectCurrentIdentityOrHardLinkDrift(bool hardLink, bool beforeCopy)
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: beforeCopy);
        void Drift()
        {
            if (hardLink)
            {
                fixture.FileSystem.LinkCounts[fixture.SourcePath] = 2;
            }
            else
            {
                fixture.FileSystem.Identities[fixture.SourcePath] = "different-native-file";
            }
        }

        if (beforeCopy)
        {
            Drift();
        }
        else
        {
            fixture.FileSystem.AfterCopy = Drift;
        }

        var result = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);

        Assert.True(fixture.FileSystem.FileExists(fixture.SourcePath));
        Assert.Equal(QuarantineItemStatus.EvidenceDrift, Assert.Single(result.Items).Status);
    }

    [Fact]
    public async Task QuarantineAsync_ShouldInvalidateSourceProtectedAfterAnalysis()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true);
        var currentManager = fixture.CreateManager(protectedRoot: Path.GetDirectoryName(fixture.SourcePath));

        var result = await currentManager.QuarantineAsync(fixture.Request, null, CancellationToken.None);

        Assert.True(fixture.FileSystem.FileExists(fixture.SourcePath));
        Assert.Equal(QuarantineItemStatus.EvidenceDrift, Assert.Single(result.Items).Status);
        Assert.Equal(0, fixture.FileSystem.MoveCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QuarantineAsync_ShouldKeepSourceWhenItsPathBecomesLinked(bool beforeCopy)
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: beforeCopy);
        void RedirectSource() => fixture.FileSystem.UnsafeParents.Add(Path.GetDirectoryName(fixture.SourcePath)!);
        if (beforeCopy)
        {
            RedirectSource();
        }
        else
        {
            fixture.FileSystem.AfterCopy = RedirectSource;
        }

        var result = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);

        Assert.True(fixture.FileSystem.FileExists(fixture.SourcePath));
        Assert.Equal(QuarantineItemStatus.EvidenceDrift, Assert.Single(result.Items).Status);
    }

    [Fact]
    public async Task QuarantineAsync_ShouldDeleteSourceOnlyAfterVerifiedCopy()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: false);
        fixture.FileSystem.CorruptCopiedBytes = true;

        var result = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);

        Assert.True(fixture.FileSystem.FileExists(fixture.SourcePath));
        var item = Assert.Single(result.Items);
        Assert.False(fixture.FileSystem.FileExists(item.QuarantinePath));
        Assert.Equal(QuarantineItemStatus.FailedVerification, item.Status);
    }

    [Fact]
    public async Task QuarantineAsync_ShouldPersistStagedBeforePromotionAndVerifyFinalCopy()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: false);
        var stagedPersisted = false;
        fixture.FileSystem.AfterMove = () =>
        {
            var manifest = Assert.Single(fixture.ManifestStore
                .LoadAllAsync(CancellationToken.None)
                .GetAwaiter()
                .GetResult());
            stagedPersisted = Assert.Single(manifest.Items).Status == QuarantineItemStatus.Staged;
        };

        var result = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);

        Assert.True(stagedPersisted);
        Assert.Equal(QuarantineItemStatus.Quarantined, Assert.Single(result.Items).Status);
    }

    [Fact]
    public async Task QuarantineAsync_ShouldKeepSourceWhenPromotedCopyFailsVerification()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: false);
        fixture.FileSystem.CorruptMovedBytes = true;

        var result = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);

        Assert.Equal(QuarantineItemStatus.FailedVerification, Assert.Single(result.Items).Status);
        Assert.True(fixture.FileSystem.FileExists(fixture.SourcePath));
    }

    [Fact]
    public async Task QuarantineAsync_ShouldUseAtomicMoveOnSameVolume()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true);

        var result = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);

        var item = Assert.Single(result.Items);
        Assert.False(fixture.FileSystem.FileExists(fixture.SourcePath));
        Assert.True(fixture.FileSystem.FileExists(item.QuarantinePath));
        Assert.Equal(QuarantineItemStatus.Quarantined, item.Status);
        Assert.Equal(1, fixture.FileSystem.MoveCount);
        Assert.Equal(0, fixture.FileSystem.CopyCount);
        Assert.Contains(fixture.FileSystem.CreatedDirectories, path => Path.GetFileName(path) == "items");
    }

    [Fact]
    public async Task QuarantineAsync_WhenSourceRemovalIsDenied_ShouldRecordFailedItemAndContinue()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true, duplicateCount: 2);
        fixture.FileSystem.DeniedSourceRemovalPath = fixture.SourcePath;

        var result = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);

        Assert.Equal(MaintenanceBatchStatus.Partial, result.Status);
        var denied = Assert.Single(result.Items, item => item.FileId == 2);
        var successful = Assert.Single(result.Items, item => item.FileId == 3);
        Assert.Equal(QuarantineItemStatus.FailedIo, denied.Status);
        Assert.Contains("permission", denied.Error, StringComparison.OrdinalIgnoreCase);
        Assert.True(fixture.FileSystem.FileExists(fixture.SourcePath));
        Assert.False(fixture.FileSystem.FileExists(denied.QuarantinePath));
        Assert.Equal(QuarantineItemStatus.Quarantined, successful.Status);
        Assert.False(fixture.FileSystem.FileExists(fixture.SecondSourcePath!));
        var persisted = Assert.IsType<MaintenanceBatch>(
            await fixture.Repository.GetMaintenanceBatchAsync(result.Id, CancellationToken.None));
        Assert.Equal(MaintenanceBatchStatus.Partial, persisted.Status);
    }

    [Fact]
    public async Task ReconcileAsync_WhenOldFailedMoveLeftCopy_ShouldKeepSourceAndCloseBatch()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true);
        fixture.FileSystem.DeniedSourceRemovalPath = fixture.SourcePath;
        var initial = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);
        var failed = Assert.Single(initial.Items);
        fixture.FileSystem.Add(failed.QuarantinePath, [1, 2, 3, 4], DateTimeOffset.UnixEpoch);
        await fixture.Repository.UpdateMaintenanceBatchAsync(
            initial with { Status = MaintenanceBatchStatus.Running, CompletedUtc = null },
            CancellationToken.None);

        await fixture.Manager.ReconcileAsync(CancellationToken.None);

        var persisted = Assert.IsType<MaintenanceBatch>(
            await fixture.Repository.GetMaintenanceBatchAsync(initial.Id, CancellationToken.None));
        var recovered = Assert.Single(persisted.Items);
        Assert.Equal(MaintenanceBatchStatus.Partial, persisted.Status);
        Assert.Equal(QuarantineItemStatus.FailedIo, recovered.Status);
        Assert.True(fixture.FileSystem.FileExists(fixture.SourcePath));
        Assert.False(fixture.FileSystem.FileExists(failed.QuarantinePath));
    }

    [Fact]
    public async Task QuarantineAsync_ShouldReportCompletedFileCounts()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true, duplicateCount: 2);
        var percentages = new List<double>();

        await fixture.Manager.QuarantineAsync(
            fixture.Request,
            new RecordingProgress(percentages.Add),
            CancellationToken.None);

        Assert.Contains(50d, percentages);
        Assert.Equal(100d, percentages[^1]);
        Assert.Equal(percentages.OrderBy(value => value), percentages);
    }

    [Fact]
    public async Task QuarantineAsync_ShouldRejectInsufficientCrossVolumeSpaceBeforeCopy()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: false);
        fixture.FileSystem.AvailableSpace = 0;

        await Assert.ThrowsAsync<IOException>(() => fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None));

        Assert.True(fixture.FileSystem.FileExists(fixture.SourcePath));
        Assert.Equal(0, fixture.FileSystem.CopyCount);
    }

    [Fact]
    public async Task QuarantineAsync_ShouldSkipChangedSourceEvidence()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true);
        fixture.FileSystem.Add(fixture.SourcePath, [9, 9, 9, 9], DateTimeOffset.UnixEpoch);

        var result = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);

        Assert.Equal(QuarantineItemStatus.EvidenceDrift, Assert.Single(result.Items).Status);
        Assert.True(fixture.FileSystem.FileExists(fixture.SourcePath));
    }

    [Fact]
    public async Task QuarantineAsync_ShouldSkipWhenRetainedReplacementIsMissing()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true);
        await fixture.FileSystem.DeleteAsync(fixture.RetainedPath, CancellationToken.None);

        var result = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);

        Assert.Equal(QuarantineItemStatus.ReplacementMissing, Assert.Single(result.Items).Status);
        Assert.True(fixture.FileSystem.FileExists(fixture.SourcePath));
    }

    [Fact]
    public async Task QuarantineAsync_ShouldKeepSourceWhenItChangesDuringCrossVolumeCopy()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: false);
        fixture.FileSystem.AfterCopy = () => fixture.FileSystem.Add(
            fixture.SourcePath,
            [9, 9, 9, 9],
            DateTimeOffset.UnixEpoch.AddSeconds(1));

        var result = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);

        Assert.Equal(QuarantineItemStatus.EvidenceDrift, Assert.Single(result.Items).Status);
        Assert.True(fixture.FileSystem.FileExists(fixture.SourcePath));
    }

    [Fact]
    public async Task QuarantineAsync_ShouldKeepASourceRewrittenInPlaceDuringCrossVolumeCopy()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: false);
        // Same length and modification time: only the content hash before deletion can tell.
        fixture.FileSystem.AfterCopy = () => fixture.FileSystem.Add(fixture.SourcePath, [9, 9, 9, 9], DateTimeOffset.UnixEpoch);

        var result = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);

        Assert.Equal(QuarantineItemStatus.EvidenceDrift, Assert.Single(result.Items).Status);
        Assert.Equal(System.Security.Cryptography.SHA256.HashData([9, 9, 9, 9]), (await fixture.FileSystem.ReadEvidenceAsync(fixture.SourcePath, CancellationToken.None))!.Sha256.ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QuarantineAsync_ShouldKeepASourceTouchedAfterItsContentWasHashed(bool sameVolume)
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume);
        // The replacement is hashed after the source, so a later touch leaves only metadata to tell.
        fixture.FileSystem.AfterEvidenceRead = path =>
        {
            if (string.Equals(path, fixture.RetainedPath, StringComparison.OrdinalIgnoreCase))
            {
                fixture.FileSystem.AfterEvidenceRead = null;
                fixture.FileSystem.Add(fixture.SourcePath, [1, 2, 3, 4], DateTimeOffset.UnixEpoch.AddSeconds(1));
            }
        };

        var result = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);

        Assert.Equal(QuarantineItemStatus.EvidenceDrift, Assert.Single(result.Items).Status);
        Assert.True(fixture.FileSystem.FileExists(fixture.SourcePath));
        Assert.Equal(0, fixture.FileSystem.MoveCount);
        Assert.Equal(0, fixture.FileSystem.CopyCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QuarantineAsync_ShouldHashEachFileOnceExceptBeforeDeletingACrossVolumeSource(bool sameVolume)
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume);

        var result = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);

        var item = Assert.Single(result.Items);
        Assert.Equal(QuarantineItemStatus.Quarantined, item.Status);
        var hashes = fixture.FileSystem.HashedPaths.CountBy(path => path).ToDictionary(StringComparer.OrdinalIgnoreCase);
        var metadata = fixture.FileSystem.MetadataPaths.CountBy(path => path).ToDictionary(StringComparer.OrdinalIgnoreCase);
        if (sameVolume)
        {
            Assert.Equal(2, hashes.Count);
            Assert.Equal(1, hashes[fixture.SourcePath]);
            Assert.Equal(1, hashes[fixture.RetainedPath]);
            Assert.Equal(1, Assert.Single(metadata).Value);
            Assert.Equal(1, metadata[fixture.SourcePath]);
        }
        else
        {
            Assert.Equal(4, hashes.Count);
            Assert.Equal(2, hashes[fixture.SourcePath]);
            Assert.Equal(1, hashes[item.StagingPath]);
            Assert.Equal(1, hashes[item.QuarantinePath]);
            Assert.Equal(2, hashes[fixture.RetainedPath]);
            Assert.Equal(3, Assert.Single(metadata).Value);
            Assert.Equal(3, metadata[fixture.SourcePath]);
        }
    }

    [Fact]
    public async Task QuarantineAsync_ShouldRejectCollectionWithUncoveredUniqueFace()
    {
        var fixture = await QuarantineFixture.CreateAsync(
            sameVolume: true,
            includeUncoveredFace: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Manager.QuarantineAsync(
            fixture.Request,
            null,
            CancellationToken.None));

        Assert.True(fixture.FileSystem.FileExists(fixture.SourcePath));
    }

    [Fact]
    public async Task RestoreAsync_ShouldRefuseOccupiedOriginalPathWithoutOverwrite()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true);
        var quarantined = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);
        fixture.FileSystem.Add(fixture.SourcePath, [7, 7, 7], DateTimeOffset.UnixEpoch);
        var restoreRequest = await new FontOperationRequestStore(fixture.Repository, TimeProvider.System).CreateAsync(
            FontOperationKind.Restore,
            quarantined.Id,
            [2],
            "restore-request",
            CancellationToken.None);

        var result = await fixture.Manager.RestoreAsync(restoreRequest, CancellationToken.None);

        var item = Assert.Single(result.Items);
        Assert.Equal(QuarantineItemStatus.DestinationOccupied, item.Status);
        Assert.True(fixture.FileSystem.FileExists(item.QuarantinePath));
        Assert.Equal(3, (await fixture.FileSystem.ReadEvidenceAsync(fixture.SourcePath, CancellationToken.None))!.Size);
    }

    [Fact]
    public async Task RestoreAsync_ShouldRejectPhysicalIdOutsideManifest()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true);
        var quarantined = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);
        var restoreRequest = await new FontOperationRequestStore(fixture.Repository, TimeProvider.System).CreateAsync(
            FontOperationKind.Restore,
            quarantined.Id,
            [999],
            "restore-unknown",
            CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Manager.RestoreAsync(restoreRequest, CancellationToken.None));

        Assert.True(fixture.FileSystem.FileExists(Assert.Single(quarantined.Items).QuarantinePath));
    }

    [Fact]
    public async Task ReconcileAsync_ShouldFinishRestoreAfterSourcePromotionCrash()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: false);
        var quarantined = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);
        var restoreRequest = await new FontOperationRequestStore(fixture.Repository, TimeProvider.System).CreateAsync(
            FontOperationKind.Restore,
            quarantined.Id,
            [2],
            "restore-crash",
            CancellationToken.None);
        fixture.FileSystem.AfterMove = () => throw new IOException("Simulated crash after restore promotion.");

        await Assert.ThrowsAsync<IOException>(() => fixture.Manager.RestoreAsync(restoreRequest, CancellationToken.None));
        fixture.FileSystem.AfterMove = null;
        await fixture.Manager.ReconcileAsync(CancellationToken.None);

        var manifest = Assert.Single(await fixture.ManifestStore.LoadAllAsync(CancellationToken.None));
        Assert.Equal(QuarantineItemStatus.Restored, Assert.Single(manifest.Items).Status);
        Assert.True(fixture.FileSystem.FileExists(fixture.SourcePath));
        Assert.False(fixture.FileSystem.FileExists(Assert.Single(quarantined.Items).QuarantinePath));
    }

    [Fact]
    public async Task PurgeExpiredAsync_ShouldEnforceFixedThirtyDayMinimum()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true);
        var quarantined = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);
        var item = Assert.Single(quarantined.Items);
        fixture.TimeProvider.UtcNow = fixture.TimeProvider.UtcNow.AddDays(29);

        var early = await fixture.Manager.PurgeExpiredAsync(CancellationToken.None);

        Assert.Equal(0, early);
        Assert.True(fixture.FileSystem.FileExists(item.QuarantinePath));
        fixture.TimeProvider.UtcNow = fixture.TimeProvider.UtcNow.AddDays(1);

        var expired = await fixture.Manager.PurgeExpiredAsync(CancellationToken.None);

        Assert.Equal(1, expired);
        Assert.False(fixture.FileSystem.FileExists(item.QuarantinePath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReconcileAsync_ShouldCompleteInterruptedRestoreIntent(bool sameVolume)
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume);
        var quarantined = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);
        var request = await new FontOperationRequestStore(fixture.Repository, TimeProvider.System).CreateAsync(
            FontOperationKind.Restore, quarantined.Id, [2], "restore-current-interrupted", CancellationToken.None);
        fixture.FileSystem.AfterMove = () => throw new IOException("Interrupted after restore promotion.");
        await Assert.ThrowsAsync<IOException>(() => fixture.Manager.RestoreAsync(request, CancellationToken.None));
        fixture.FileSystem.AfterMove = null;
        var manifest = Assert.Single(await fixture.ManifestStore.LoadAllAsync(CancellationToken.None));
        var item = Assert.Single(manifest.Items);
        Assert.Equal(QuarantineItemStatus.Restoring, item.Status);

        var reconciled = await fixture.Manager.ReconcileAsync(CancellationToken.None);

        Assert.Equal(1, reconciled);
        Assert.Equal(QuarantineItemStatus.Restored, Assert.Single(Assert.Single(await fixture.ManifestStore.LoadAllAsync(CancellationToken.None)).Items).Status);
        Assert.True(fixture.FileSystem.FileExists(item.SourcePath));
        Assert.False(fixture.FileSystem.FileExists(item.QuarantinePath));
        Assert.Equal(System.Security.Cryptography.SHA256.HashData([1, 2, 3, 4]), (await fixture.FileSystem.ReadEvidenceAsync(item.SourcePath, CancellationToken.None))!.Sha256.ToArray());
    }

    [Theory]
    [InlineData("source-protected", false)]
    [InlineData("source-protected", true)]
    [InlineData("source-unconfigured", false)]
    [InlineData("source-unconfigured", true)]
    [InlineData("quarantine-protected", false)]
    [InlineData("quarantine-protected", true)]
    [InlineData("source-redirected", false)]
    [InlineData("source-redirected", true)]
    [InlineData("quarantine-redirected", false)]
    [InlineData("quarantine-redirected", true)]
    [InlineData("replacement-redirected", false)]
    [InlineData("replacement-redirected", true)]
    public async Task PurgeExpiredAsync_ShouldKeepCopiesWhenCurrentPolicyOrPathsAreUnsafe(string drift, bool duringVerification)
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true);
        var quarantined = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);
        var item = Assert.Single(quarantined.Items);
        fixture.TimeProvider.UtcNow = fixture.TimeProvider.UtcNow.AddDays(31);
        var customRoot = Path.GetDirectoryName(fixture.SourcePath);
        string? protectedRoot = null;
        var manager = fixture.CreateManager(policy: () => new FontDirectoryPolicyResolver(customRoot, protectedRoot, null, false));
        void ChangeSafety()
        {
            switch (drift)
            {
                case "source-protected":
                    protectedRoot = Path.GetDirectoryName(fixture.SourcePath);
                    break;
                case "source-unconfigured":
                    customRoot = null;
                    break;
                case "quarantine-protected":
                    protectedRoot = Path.GetDirectoryName(item.QuarantinePath);
                    break;
                case "source-redirected":
                    fixture.FileSystem.UnsafeParents.Add(Path.GetDirectoryName(fixture.SourcePath)!);
                    break;
                case "quarantine-redirected":
                    fixture.FileSystem.UnsafeParents.Add(Path.GetDirectoryName(item.QuarantinePath)!);
                    break;
                case "replacement-redirected":
                    fixture.FileSystem.UnsafeParents.Add(Path.GetDirectoryName(fixture.RetainedPath)!);
                    break;
            }
        }

        if (duringVerification)
        {
            fixture.FileSystem.AfterEvidenceRead = path =>
            {
                if (path == item.QuarantinePath)
                {
                    ChangeSafety();
                }
            };
        }
        else
        {
            ChangeSafety();
        }

        var purged = await manager.PurgeExpiredAsync(CancellationToken.None);

        Assert.Equal(0, purged);
        Assert.True(fixture.FileSystem.FileExists(item.QuarantinePath));
        Assert.True(fixture.FileSystem.FileExists(fixture.RetainedPath));
        var current = Assert.Single((await fixture.Repository.GetMaintenanceBatchAsync(quarantined.Id, CancellationToken.None))!.Items);
        Assert.Equal(QuarantineItemStatus.Quarantined, current.Status);
        Assert.False(string.IsNullOrWhiteSpace(current.Error));
        Assert.Equal(System.Security.Cryptography.SHA256.HashData([1, 2, 3, 4]), (await fixture.FileSystem.ReadEvidenceAsync(item.QuarantinePath, CancellationToken.None))!.Sha256.ToArray());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RestoreAsync_ShouldWorkAfterPurgeSafetyBlockIsRemoved(bool redirectQuarantine, bool duringVerification)
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true);
        var quarantined = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);
        var item = Assert.Single(quarantined.Items);
        fixture.TimeProvider.UtcNow = fixture.TimeProvider.UtcNow.AddDays(31);
        string? protectedRoot = null;
        var quarantineParent = Path.GetDirectoryName(item.QuarantinePath)!;
        var manager = fixture.CreateManager(policy: () => new FontDirectoryPolicyResolver(
            Path.GetDirectoryName(fixture.SourcePath), protectedRoot, null, false));
        void BlockPurge()
        {
            if (redirectQuarantine)
            {
                fixture.FileSystem.UnsafeParents.Add(quarantineParent);
            }
            else
            {
                protectedRoot = Path.GetDirectoryName(fixture.SourcePath);
            }
        }

        if (duringVerification)
        {
            fixture.FileSystem.AfterEvidenceRead = path =>
            {
                if (path == item.QuarantinePath)
                {
                    BlockPurge();
                }
            };
        }
        else
        {
            BlockPurge();
        }

        Assert.Equal(0, await manager.PurgeExpiredAsync(CancellationToken.None));
        Assert.True(fixture.FileSystem.FileExists(item.QuarantinePath));
        fixture.FileSystem.AfterEvidenceRead = null;
        fixture.FileSystem.UnsafeParents.Remove(quarantineParent);
        protectedRoot = null;
        var request = await new FontOperationRequestStore(fixture.Repository, TimeProvider.System).CreateAsync(
            FontOperationKind.Restore, quarantined.Id, [item.FileId], "restore-after-purge-safety-block", CancellationToken.None);

        var restored = await manager.RestoreAsync(request, CancellationToken.None);

        Assert.Equal(MaintenanceBatchStatus.Complete, restored.Status);
        Assert.Equal(QuarantineItemStatus.Restored, Assert.Single(restored.Items).Status);
        Assert.True(fixture.FileSystem.FileExists(item.SourcePath));
        Assert.False(fixture.FileSystem.FileExists(item.QuarantinePath));
        Assert.Equal(System.Security.Cryptography.SHA256.HashData([1, 2, 3, 4]), (await fixture.FileSystem.ReadEvidenceAsync(item.SourcePath, CancellationToken.None))!.Sha256.ToArray());
    }

    [Fact]
    public async Task PurgeExpiredAsync_ShouldExcludeRestoredItems()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true);
        var quarantined = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);
        var restoreRequest = await new FontOperationRequestStore(fixture.Repository, System.TimeProvider.System).CreateAsync(
            FontOperationKind.Restore,
            quarantined.Id,
            [2],
            "restore-success",
            CancellationToken.None);
        var restored = await fixture.Manager.RestoreAsync(restoreRequest, CancellationToken.None);
        fixture.TimeProvider.UtcNow = fixture.TimeProvider.UtcNow.AddDays(31);

        var purged = await fixture.Manager.PurgeExpiredAsync(CancellationToken.None);

        Assert.Equal(QuarantineItemStatus.Restored, Assert.Single(restored.Items).Status);
        Assert.Equal(0, purged);
        Assert.True(fixture.FileSystem.FileExists(fixture.SourcePath));
    }

    [Fact]
    public async Task PurgeExpiredAsync_ShouldKeepItemWhenReplacementDisappears()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true);
        var quarantined = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);
        await fixture.FileSystem.DeleteAsync(fixture.RetainedPath, CancellationToken.None);
        fixture.TimeProvider.UtcNow = fixture.TimeProvider.UtcNow.AddDays(31);

        var purged = await fixture.Manager.PurgeExpiredAsync(CancellationToken.None);

        var current = (await fixture.Repository.GetMaintenanceBatchAsync(quarantined.Id, CancellationToken.None))!;
        var item = Assert.Single(current.Items);
        Assert.Equal(0, purged);
        Assert.Equal(QuarantineItemStatus.ReplacementMissing, item.Status);
        Assert.True(fixture.FileSystem.FileExists(item.QuarantinePath));
    }

    [Fact]
    public async Task QuarantineAsync_ShouldPreserveExistingCopiesWhenCancelledWaitingForLease()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: false);
        using var initialCancellation = new CancellationTokenSource();
        await fixture.Manager.QuarantineAsync(
            fixture.Request,
            new RecordingProgress(_ => initialCancellation.Cancel()),
            initialCancellation.Token);
        var item = Assert.Single(Assert.Single(await fixture.ManifestStore.LoadAllAsync(CancellationToken.None)).Items);
        fixture.FileSystem.Add(item.StagingPath, [7, 8, 9], DateTimeOffset.UnixEpoch);
        fixture.FileSystem.Add(item.QuarantinePath, [1, 2, 3, 4], DateTimeOffset.UnixEpoch);
        var coordinator = new FontMaintenanceCoordinator();
        var manager = fixture.CreateManager(coordinator: coordinator);
        await using var heldLease = await coordinator.AcquireExclusiveAsync([item.SourcePath], CancellationToken.None);
        using var cancellation = new CancellationTokenSource();

        var pending = manager.QuarantineAsync(fixture.Request, null, cancellation.Token);
        Assert.False(pending.IsCompleted);
        await cancellation.CancelAsync();
        var result = await pending;

        Assert.Equal(QuarantineItemStatus.Cancelled, Assert.Single(result.Items).Status);
        Assert.True(fixture.FileSystem.FileExists(item.StagingPath));
        Assert.True(fixture.FileSystem.FileExists(item.QuarantinePath));
        Assert.Equal(System.Security.Cryptography.SHA256.HashData([7, 8, 9]), (await fixture.FileSystem.ReadEvidenceAsync(item.StagingPath, CancellationToken.None))!.Sha256.ToArray());
        Assert.Equal(item.Sha256.ToArray(), (await fixture.FileSystem.ReadEvidenceAsync(item.QuarantinePath, CancellationToken.None))!.Sha256.ToArray());
        Assert.True(fixture.FileSystem.FileExists(item.SourcePath));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ReconcileAsync_ShouldPreserveExistingStagingAfterCancellation(bool quarantineCopyExists, bool stagingMatches)
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: false);
        using var initialCancellation = new CancellationTokenSource();
        await fixture.Manager.QuarantineAsync(
            fixture.Request,
            new RecordingProgress(_ => initialCancellation.Cancel()),
            initialCancellation.Token);
        var item = Assert.Single(Assert.Single(await fixture.ManifestStore.LoadAllAsync(CancellationToken.None)).Items);
        byte[] stagingBytes = stagingMatches ? [1, 2, 3, 4] : [7, 8, 9];
        fixture.FileSystem.Add(item.StagingPath, stagingBytes, DateTimeOffset.UnixEpoch);
        if (quarantineCopyExists)
        {
            fixture.FileSystem.Add(item.QuarantinePath, [1, 2, 3, 4], DateTimeOffset.UnixEpoch);
        }

        var coordinator = new FontMaintenanceCoordinator();
        var manager = fixture.CreateManager(coordinator: coordinator);
        await using (var heldLease = await coordinator.AcquireExclusiveAsync([item.SourcePath], CancellationToken.None))
        {
            using var cancellation = new CancellationTokenSource();
            var pending = manager.QuarantineAsync(fixture.Request, null, cancellation.Token);
            Assert.False(pending.IsCompleted);
            await cancellation.CancelAsync();
            Assert.Equal(QuarantineItemStatus.Cancelled, Assert.Single((await pending).Items).Status);
        }

        fixture.FileSystem.Add(item.SourcePath, [9, 9, 9, 9], DateTimeOffset.UnixEpoch);
        await manager.ReconcileAsync(CancellationToken.None);
        Assert.Equal(QuarantineItemStatus.Cancelled, Assert.Single(Assert.Single(await fixture.ManifestStore.LoadAllAsync(CancellationToken.None)).Items).Status);
        Assert.True(fixture.FileSystem.FileExists(item.StagingPath));
        Assert.Equal(System.Security.Cryptography.SHA256.HashData(stagingBytes), (await fixture.FileSystem.ReadEvidenceAsync(item.StagingPath, CancellationToken.None))!.Sha256.ToArray());
        fixture.FileSystem.Add(item.SourcePath, [1, 2, 3, 4], DateTimeOffset.UnixEpoch);
        fixture.FileSystem.Add(item.StagingPath, [1, 2, 3, 4], DateTimeOffset.UnixEpoch);
        await manager.ReconcileAsync(CancellationToken.None);
        await manager.ReconcileAsync(CancellationToken.None);

        var reconciled = Assert.Single(Assert.Single(await fixture.ManifestStore.LoadAllAsync(CancellationToken.None)).Items);
        Assert.Equal(QuarantineItemStatus.Cancelled, reconciled.Status);
        Assert.NotNull(reconciled.Error);
        Assert.True(fixture.FileSystem.FileExists(item.SourcePath));
        Assert.Equal(System.Security.Cryptography.SHA256.HashData([1, 2, 3, 4]), (await fixture.FileSystem.ReadEvidenceAsync(item.SourcePath, CancellationToken.None))!.Sha256.ToArray());
        Assert.True(fixture.FileSystem.FileExists(item.StagingPath));
        Assert.Equal(System.Security.Cryptography.SHA256.HashData([1, 2, 3, 4]), (await fixture.FileSystem.ReadEvidenceAsync(item.StagingPath, CancellationToken.None))!.Sha256.ToArray());
        Assert.Equal(quarantineCopyExists, fixture.FileSystem.FileExists(item.QuarantinePath));
        if (quarantineCopyExists)
        {
            Assert.Equal(System.Security.Cryptography.SHA256.HashData([1, 2, 3, 4]), (await fixture.FileSystem.ReadEvidenceAsync(item.QuarantinePath, CancellationToken.None))!.Sha256.ToArray());
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task QuarantineAsync_ShouldRestoreAvailabilityOnlyForUnchangedSourceAfterCancelledMutation(bool sameVolume, bool sourceChanged)
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume);
        var coordinator = new FontMaintenanceCoordinator();
        var manager = fixture.CreateManager(coordinator: coordinator);
        using var cancellation = new CancellationTokenSource();
        fixture.FileSystem.BeforeMutation = path =>
        {
            if (!string.Equals(path, fixture.SourcePath, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            Assert.False(coordinator.IsPathAvailable(path));
            if (sourceChanged)
            {
                fixture.FileSystem.Add(path, [9, 9, 9, 9], DateTimeOffset.UnixEpoch);
            }

            cancellation.Cancel();
        };

        var result = await manager.QuarantineAsync(fixture.Request, null, cancellation.Token);

        Assert.Equal(QuarantineItemStatus.Cancelled, Assert.Single(result.Items).Status);
        Assert.True(fixture.FileSystem.FileExists(fixture.SourcePath));
        byte[] expectedBytes = sourceChanged ? [9, 9, 9, 9] : [1, 2, 3, 4];
        Assert.Equal(System.Security.Cryptography.SHA256.HashData(expectedBytes), (await fixture.FileSystem.ReadEvidenceAsync(fixture.SourcePath, CancellationToken.None))!.Sha256.ToArray());
        Assert.Equal(!sourceChanged, coordinator.IsPathAvailable(fixture.SourcePath));
    }

    [Fact]
    public async Task QuarantineAsync_ShouldPreserveVerifiedPromotedCopyWhenCancellationFindsCorruptSource()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: false);
        using var cancellation = new CancellationTokenSource();
        var progress = new RecordingProgress(value =>
        {
            if (value == 80d)
            {
                fixture.FileSystem.Add(fixture.SourcePath, [9, 9, 9, 9], DateTimeOffset.UnixEpoch);
                cancellation.Cancel();
            }
        });

        var result = await fixture.Manager.QuarantineAsync(fixture.Request, progress, cancellation.Token);

        var item = Assert.Single(result.Items);
        Assert.Equal(QuarantineItemStatus.Cancelled, item.Status);
        Assert.True(fixture.FileSystem.FileExists(item.QuarantinePath));
        Assert.Equal(System.Security.Cryptography.SHA256.HashData([1, 2, 3, 4]), (await fixture.FileSystem.ReadEvidenceAsync(item.QuarantinePath, CancellationToken.None))!.Sha256.ToArray());
        Assert.Equal(System.Security.Cryptography.SHA256.HashData([9, 9, 9, 9]), (await fixture.FileSystem.ReadEvidenceAsync(fixture.SourcePath, CancellationToken.None))!.Sha256.ToArray());
    }

    [Fact]
    public async Task QuarantineAsync_ShouldStopBeforeLaterItemsAndResumeSameBatchAfterCancellation()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true, duplicateCount: 2);
        using var cancellation = new CancellationTokenSource();
        fixture.FileSystem.AfterMove = cancellation.Cancel;

        var cancelled = await fixture.Manager.QuarantineAsync(fixture.Request, null, cancellation.Token);

        Assert.Equal(MaintenanceBatchStatus.Cancelled, cancelled.Status);
        Assert.False(fixture.FileSystem.FileExists(fixture.SourcePath));
        Assert.True(fixture.FileSystem.FileExists(fixture.SecondSourcePath!));
        fixture.FileSystem.AfterMove = null;

        var resumed = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);

        Assert.Equal(cancelled.Id, resumed.Id);
        Assert.Equal(MaintenanceBatchStatus.Complete, resumed.Status);
        Assert.All(resumed.Items, item => Assert.Equal(QuarantineItemStatus.Quarantined, item.Status));
        Assert.False(fixture.FileSystem.FileExists(fixture.SecondSourcePath!));
    }

    [Fact]
    public async Task QuarantineAsync_ShouldReuseBatchWhenInitialManifestWasNotPersisted()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true);
        var interrupted = await fixture.Repository.SaveMaintenanceBatchAsync(
            new MaintenanceBatch
            {
                OperationRequestId = fixture.Request.Id,
                Kind = FontOperationKind.Quarantine,
                Status = MaintenanceBatchStatus.Running,
                StartedUtc = fixture.TimeProvider.UtcNow,
                SummaryJson = "{}"
            },
            CancellationToken.None);

        var result = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);

        Assert.Equal(interrupted.Id, result.Id);
        Assert.Equal(QuarantineItemStatus.Quarantined, Assert.Single(result.Items).Status);
    }

    [Fact]
    public async Task ReconcileAsync_ShouldFinishVerifiedStagingCopyAfterInterruption()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: false);
        fixture.FileSystem.ThrowAfterCopy = true;
        await Assert.ThrowsAsync<IOException>(() => fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None));
        fixture.FileSystem.ThrowAfterCopy = false;

        var reconciled = await fixture.Manager.ReconcileAsync(CancellationToken.None);

        var manifest = Assert.Single(await fixture.ManifestStore.LoadAllAsync(CancellationToken.None));
        var item = Assert.Single(manifest.Items);
        Assert.Equal(1, reconciled);
        Assert.Equal(QuarantineItemStatus.Quarantined, item.Status);
        Assert.False(fixture.FileSystem.FileExists(fixture.SourcePath));
        Assert.True(fixture.FileSystem.FileExists(item.QuarantinePath));
    }

    [Fact]
    public async Task ReconcileAsync_ShouldImportButNotAdvanceWhenSourceBecomesProtected()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: false);
        fixture.FileSystem.ThrowAfterCopy = true;
        await Assert.ThrowsAsync<IOException>(() => fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None));
        fixture.FileSystem.ThrowAfterCopy = false;
        var rebuilt = new InMemoryFontRepository();
        var manager = fixture.CreateManager(rebuilt, protectedRoot: Path.GetDirectoryName(fixture.SourcePath));

        Assert.Equal(0, await manager.ReconcileAsync(CancellationToken.None));

        Assert.NotNull(await rebuilt.GetMaintenanceBatchAsync(1, CancellationToken.None));
        Assert.True(fixture.FileSystem.FileExists(fixture.SourcePath));
        Assert.True(fixture.FileSystem.FileExists(Assert.Single(await fixture.ManifestStore.LoadAllAsync(CancellationToken.None)).Items[0].StagingPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconcileAsync_ShouldNotMutateThroughRedirectedSourceOrStagingParent(bool redirectStaging)
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: false);
        fixture.FileSystem.ThrowAfterCopy = true;
        await Assert.ThrowsAsync<IOException>(() => fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None));
        fixture.FileSystem.ThrowAfterCopy = false;
        var item = Assert.Single(Assert.Single(await fixture.ManifestStore.LoadAllAsync(CancellationToken.None)).Items);
        fixture.FileSystem.UnsafeParents.Add(Path.GetDirectoryName(redirectStaging ? item.StagingPath : item.SourcePath)!);

        Assert.Equal(0, await fixture.Manager.ReconcileAsync(CancellationToken.None));
        Assert.True(fixture.FileSystem.FileExists(fixture.SourcePath));
        Assert.True(fixture.FileSystem.FileExists(item.StagingPath));
    }

    [Fact]
    public async Task ReconcileAsync_ShouldRecheckPathSafetyImmediatelyBeforeSourceDeletion()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: false);
        fixture.FileSystem.ThrowAfterCopy = true;
        await Assert.ThrowsAsync<IOException>(() => fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None));
        fixture.FileSystem.ThrowAfterCopy = false;
        fixture.FileSystem.AfterMove = () => fixture.FileSystem.UnsafeParents.Add(Path.GetDirectoryName(fixture.SourcePath)!);

        await fixture.Manager.ReconcileAsync(CancellationToken.None);

        Assert.True(fixture.FileSystem.FileExists(fixture.SourcePath));
        Assert.Equal(QuarantineItemStatus.EvidenceDrift, Assert.Single(Assert.Single(await fixture.ManifestStore.LoadAllAsync(CancellationToken.None)).Items).Status);
    }

    [Fact]
    public async Task ReconcileAsync_ShouldKeepSourceWhenFinalPromotionFailsVerification()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: false);
        fixture.FileSystem.ThrowAfterCopy = true;
        await Assert.ThrowsAsync<IOException>(() => fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None));
        fixture.FileSystem.ThrowAfterCopy = false;
        fixture.FileSystem.CorruptMovedBytes = true;

        await fixture.Manager.ReconcileAsync(CancellationToken.None);

        var manifest = Assert.Single(await fixture.ManifestStore.LoadAllAsync(CancellationToken.None));
        Assert.Equal(QuarantineItemStatus.FailedVerification, Assert.Single(manifest.Items).Status);
        Assert.True(fixture.FileSystem.FileExists(fixture.SourcePath));
    }

    [Fact]
    public async Task ReconcileAsync_ShouldRevalidateSourceAfterPromotionBeforeDeletion()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: false);
        fixture.FileSystem.ThrowAfterCopy = true;
        await Assert.ThrowsAsync<IOException>(() => fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None));
        fixture.FileSystem.ThrowAfterCopy = false;
        fixture.FileSystem.AfterMove = () => fixture.FileSystem.Add(
            fixture.SourcePath,
            [9, 9, 9, 9],
            DateTimeOffset.UnixEpoch.AddSeconds(1));

        await fixture.Manager.ReconcileAsync(CancellationToken.None);

        var manifest = Assert.Single(await fixture.ManifestStore.LoadAllAsync(CancellationToken.None));
        Assert.Equal(QuarantineItemStatus.EvidenceDrift, Assert.Single(manifest.Items).Status);
        Assert.True(fixture.FileSystem.FileExists(fixture.SourcePath));
    }

    [Fact]
    public async Task ReconcileAsync_ShouldResumeWhenCrashPrecedesPromotedPersistence()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: false);
        fixture.FileSystem.ThrowAfterCopy = true;
        await Assert.ThrowsAsync<IOException>(() => fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None));
        fixture.FileSystem.ThrowAfterCopy = false;
        fixture.FileSystem.AfterMove = () => throw new IOException("Simulated crash before promoted persistence.");
        await Assert.ThrowsAsync<IOException>(() => fixture.Manager.ReconcileAsync(CancellationToken.None));
        fixture.FileSystem.AfterMove = null;

        await fixture.Manager.ReconcileAsync(CancellationToken.None);

        var manifest = Assert.Single(await fixture.ManifestStore.LoadAllAsync(CancellationToken.None));
        Assert.Equal(QuarantineItemStatus.Quarantined, Assert.Single(manifest.Items).Status);
        Assert.False(fixture.FileSystem.FileExists(fixture.SourcePath));
    }

    [Fact]
    public async Task ReconcileAsync_ShouldNotDeleteRecreatedSourceForCompletedQuarantine()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true);
        await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);
        fixture.FileSystem.Add(fixture.SourcePath, [1, 2, 3, 4], DateTimeOffset.UnixEpoch);

        await fixture.Manager.ReconcileAsync(CancellationToken.None);

        Assert.True(fixture.FileSystem.FileExists(fixture.SourcePath));
    }

    [Fact]
    public async Task ReconcileAsync_ShouldRemoveLeftoverStagingWithoutCountingACompletedQuarantine()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true);
        await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);
        var item = Assert.Single(Assert.Single(await fixture.ManifestStore.LoadAllAsync(CancellationToken.None)).Items);
        Assert.Equal(QuarantineItemStatus.Quarantined, item.Status);
        fixture.FileSystem.Add(item.StagingPath, [1, 2, 3, 4], DateTimeOffset.UnixEpoch);

        var reconciled = await fixture.Manager.ReconcileAsync(CancellationToken.None);

        var reconciledItem = Assert.Single(Assert.Single(await fixture.ManifestStore.LoadAllAsync(CancellationToken.None)).Items);
        Assert.Equal(0, reconciled);
        Assert.Equal(item, reconciledItem);
        Assert.False(fixture.FileSystem.FileExists(item.StagingPath));
        Assert.True(fixture.FileSystem.FileExists(item.QuarantinePath));
    }

    [Fact]
    public async Task ReconcileAsync_ShouldImportManifestAfterDatabaseRebuild()
    {
        var fixture = await QuarantineFixture.CreateAsync(sameVolume: true);
        var original = await fixture.Manager.QuarantineAsync(fixture.Request, null, CancellationToken.None);
        var rebuiltRepository = new InMemoryFontRepository();
        var rebuiltManager = new FontQuarantineManager(
            rebuiltRepository,
            new FontMaintenanceCoordinator(),
            fixture.FileSystem,
            fixture.ManifestStore,
            Path.Combine(Path.GetTempPath(), "font-quarantine"),
            fixture.TimeProvider,
            () => new FontDirectoryPolicyResolver(Path.GetDirectoryName(fixture.SourcePath), null, null, false));

        await rebuiltManager.ReconcileAsync(CancellationToken.None);

        var imported = await rebuiltRepository.GetMaintenanceBatchAsync(original.Id, CancellationToken.None);
        Assert.NotNull(imported);
        Assert.Equal(original.OperationRequestId, imported.OperationRequestId);
        Assert.Equal(QuarantineItemStatus.Quarantined, Assert.Single(imported.Items).Status);
    }

    private sealed class QuarantineFixture
    {
        private QuarantineFixture(
            FontQuarantineManager manager,
            InMemoryFontRepository repository,
            FakeQuarantineFileSystem fileSystem,
            InMemoryQuarantineManifestStore manifestStore,
            OperationRequest request,
            string sourcePath,
            string? secondSourcePath,
            string retainedPath,
            AdjustableTimeProvider timeProvider)
        {
            Manager = manager;
            Repository = repository;
            FileSystem = fileSystem;
            ManifestStore = manifestStore;
            Request = request;
            SourcePath = sourcePath;
            SecondSourcePath = secondSourcePath;
            RetainedPath = retainedPath;
            TimeProvider = timeProvider;
        }

        public FontQuarantineManager Manager { get; }

        public InMemoryFontRepository Repository { get; }

        public FakeQuarantineFileSystem FileSystem { get; }

        public InMemoryQuarantineManifestStore ManifestStore { get; }

        public OperationRequest Request { get; }

        public string SourcePath { get; }

        public string? SecondSourcePath { get; }

        public string RetainedPath { get; }

        public AdjustableTimeProvider TimeProvider { get; }

        public FontQuarantineManager CreateManager(
            IFontRepository? repository = null,
            string? protectedRoot = null,
            FontMaintenanceCoordinator? coordinator = null,
            Func<FontDirectoryPolicyResolver>? policy = null)
            => new(
                repository ?? Repository,
                coordinator ?? new FontMaintenanceCoordinator(),
                FileSystem,
                ManifestStore,
                Path.Combine(Path.GetTempPath(), "font-quarantine"),
                TimeProvider,
                policy ?? (() => new FontDirectoryPolicyResolver(Path.GetDirectoryName(SourcePath), protectedRoot, null, false)));

        public static async Task<QuarantineFixture> CreateAsync(
            bool sameVolume,
            int duplicateCount = 1,
            bool includeUncoveredFace = false,
            int evidenceVersion = FontDuplicateAnalyzer.CurrentEvidenceVersion)
        {
            var repository = new InMemoryFontRepository();
            var generationId = await repository.BeginGenerationAsync(Jellyfin.Plugin.AssSubsetter.Fonts.Inventory.FontAnalysisInputSnapshot.Empty, [], CancellationToken.None);
            var sourcePath = Path.Combine(Path.GetTempPath(), "font-source", "duplicate.ttf");
            var secondSourcePath = Path.Combine(Path.GetTempPath(), "font-source", "duplicate-2.ttf");
            var retainedPath = Path.Combine(Path.GetTempPath(), "font-retained", "retained.ttf");
            byte[] duplicateBytes = [1, 2, 3, 4];
            byte[] retainedBytes = [5, 6, 7, 8];
            var retained = File(1, generationId, retainedPath, retainedBytes, 11);
            var duplicate = File(2, generationId, sourcePath, duplicateBytes, 12);
            if (includeUncoveredFace)
            {
                var firstFace = Assert.Single(duplicate.Faces);
                duplicate = duplicate with
                {
                    Faces = [firstFace, firstFace with { Id = 14, FaceIndex = 1 }]
                };
            }

            var secondDuplicate = File(3, generationId, secondSourcePath, duplicateBytes, 13);
            FontFileRecord[] inventory = duplicateCount == 1 ? [retained, duplicate] : [retained, duplicate, secondDuplicate];
            await repository.WriteInventoryAsync(generationId, inventory, CancellationToken.None);

            var analysis = await repository.PublishAnalysisAsync(
                new AnalysisBatch
                {
                    GenerationId = generationId,
                    Status = AnalysisBatchStatus.Complete,
                    EvidenceVersion = evidenceVersion,
                    StartedUtc = DateTimeOffset.UnixEpoch,
                    CompletedUtc = DateTimeOffset.UnixEpoch,
                    SummaryJson = "{}",
                    Relations =
                    [
                        .. inventory.Skip(1).Select(candidate => new FontRelationRecord
                        {
                            LeftFaceId = 11,
                            RightFaceId = candidate.Faces[0].Id,
                            RelationshipKind = FontRelationshipKind.StrictFaceDuplicate,
                            ReplacementDirection = FontReplacementDirection.LeftReplacesRight,
                            EvidenceVersion = evidenceVersion,
                            EvidenceJson = "{}"
                        })
                    ],
                    Groups =
                    [
                        .. inventory.Skip(1).Select(candidate =>
                            new DuplicateGroupRecord
                            {
                                RetainedFaceId = 11,
                                EvidenceJson = "{}",
                                ReclaimableBytes = candidate.Size,
                                Members =
                                [
                                    Member(11, 1, DuplicateGroupMemberDecision.Retained),
                                    Member(candidate.Faces[0].Id, candidate.Id, DuplicateGroupMemberDecision.QuarantineCandidate)
                                ]
                            })
                    ]
                },
                CancellationToken.None);
            var requestStore = new FontOperationRequestStore(repository, System.TimeProvider.System);
            var request = await requestStore.CreateAsync(
                FontOperationKind.Quarantine,
                analysis.Id,
                [.. inventory.Skip(1).Select(file => file.Id)],
                "quarantine-request",
                CancellationToken.None);
            var fileSystem = new FakeQuarantineFileSystem(sameVolume);
            fileSystem.Add(sourcePath, duplicateBytes, duplicate.ModifiedUtc);
            if (duplicateCount > 1)
            {
                fileSystem.Add(secondSourcePath, duplicateBytes, secondDuplicate.ModifiedUtc);
            }
            fileSystem.Add(retainedPath, retainedBytes, retained.ModifiedUtc);
            var quarantineRoot = Path.Combine(Path.GetTempPath(), "font-quarantine");
            var timeProvider = new AdjustableTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var manifestStore = new InMemoryQuarantineManifestStore();
            var manager = new FontQuarantineManager(
                repository,
                new FontMaintenanceCoordinator(),
                fileSystem,
                manifestStore,
                quarantineRoot,
                timeProvider,
                () => new FontDirectoryPolicyResolver(Path.GetDirectoryName(sourcePath), null, null, false));
            return new QuarantineFixture(
                manager,
                repository,
                fileSystem,
                manifestStore,
                request,
                sourcePath,
                duplicateCount > 1 ? secondSourcePath : null,
                retainedPath,
                timeProvider);
        }

        private static FontFileRecord File(
            long fileId,
            long generationId,
            string path,
            byte[] bytes,
            long faceId)
        {
            return new FontFileRecord
            {
                Id = fileId,
                GenerationId = generationId,
                Path = path,
                NormalizedPath = path.ToUpperInvariant(),
                PhysicalIdentity = path,
                Size = bytes.Length,
                ModifiedUtc = DateTimeOffset.UnixEpoch,
                Sha256 = System.Security.Cryptography.SHA256.HashData(bytes),
                Health = FontFileHealth.Healthy,
                Faces =
                [
                    new FontFaceRecord
                    {
                        Id = faceId,
                        FaceIndex = 0,
                        StrictFingerprint = new byte[32],
                        FamilyName = "Family",
                        StyleName = "Regular",
                        Names = ["Family"],
                        Technology = "TrueType"
                    }
                ]
            };
        }

        private static DuplicateGroupMemberRecord Member(
            long faceId,
            long fileId,
            DuplicateGroupMemberDecision decision)
        {
            return new DuplicateGroupMemberRecord
            {
                FaceId = faceId,
                FileId = fileId,
                Decision = decision,
                ScoreJson = "{}",
                Reason = decision.ToString()
            };
        }
    }

    private sealed class FakeQuarantineFileSystem(bool sameVolume) : IQuarantineFileSystem
    {
        private readonly Dictionary<string, (byte[] Bytes, DateTimeOffset ModifiedUtc)> _files = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, string> Identities { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, uint> LinkCounts { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool CorruptCopiedBytes { get; set; }

        public bool CorruptMovedBytes { get; set; }

        public long AvailableSpace { get; set; } = long.MaxValue;

        public int CopyCount { get; private set; }

        public int MoveCount { get; private set; }

        public List<string> CreatedDirectories { get; } = [];

        public HashSet<string> UnsafeParents { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool IsPhysicalPath(string path) => !UnsafeParents.Any(parent => Path.GetFullPath(path).StartsWith(Path.GetFullPath(parent) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

        public Action<string>? BeforeMutation { get; set; }

        public Action? AfterMove { get; set; }

        public string? DeniedSourceRemovalPath { get; set; }

        public bool ThrowAfterCopy { get; set; }

        public Action? AfterCopy { get; set; }

        public Action<string>? AfterEvidenceRead { get; set; }

        public List<string> HashedPaths { get; } = [];

        public List<string> MetadataPaths { get; } = [];

        public void Add(string path, byte[] bytes, DateTimeOffset modifiedUtc)
            => _files[path] = (bytes, modifiedUtc);

        public bool FileExists(string path) => _files.ContainsKey(path);

        public bool IsSameVolume(string sourcePath, string destinationPath) => sameVolume;

        public Task<long> GetAvailableSpaceAsync(string destinationPath, CancellationToken cancellationToken)
            => Task.FromResult(AvailableSpace);

        public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CreatedDirectories.Add(path);
            return Task.CompletedTask;
        }

        public Task<QuarantineFileEvidence?> ReadEvidenceAsync(string path, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_files.TryGetValue(path, out var file))
            {
                return Task.FromResult<QuarantineFileEvidence?>(null);
            }

            var evidence = new QuarantineFileEvidence(
                file.Bytes.Length,
                file.ModifiedUtc,
                System.Security.Cryptography.SHA256.HashData(file.Bytes),
                Identities.GetValueOrDefault(path, path),
                LinkCounts.GetValueOrDefault(path, 1U));
            HashedPaths.Add(path);
            AfterEvidenceRead?.Invoke(path);
            return Task.FromResult<QuarantineFileEvidence?>(evidence);
        }

        public Task<QuarantineFileEvidence?> ReadMetadataAsync(string path, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MetadataPaths.Add(path);
            return Task.FromResult(_files.TryGetValue(path, out var file)
                ? new QuarantineFileEvidence(
                    file.Bytes.Length,
                    file.ModifiedUtc,
                    ReadOnlyMemory<byte>.Empty,
                    Identities.GetValueOrDefault(path, path),
                    LinkCounts.GetValueOrDefault(path, 1U))
                : null);
        }

        public Task CopyAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken)
        {
            CopyCount++;
            var source = _files[sourcePath];
            byte[] bytes = [.. source.Bytes];
            if (CorruptCopiedBytes)
            {
                bytes[0] ^= 0xff;
            }

            _files.Add(destinationPath, (bytes, source.ModifiedUtc));
            AfterCopy?.Invoke();
            if (ThrowAfterCopy)
            {
                throw new IOException("Simulated interruption after copy.");
            }

            return Task.CompletedTask;
        }

        public Task MoveAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken)
        {
            BeforeMutation?.Invoke(sourcePath);
            cancellationToken.ThrowIfCancellationRequested();
            MoveCount++;
            _files.Add(destinationPath, _files[sourcePath]);
            if (string.Equals(sourcePath, DeniedSourceRemovalPath, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnauthorizedAccessException("Permission denied while removing the source.");
            }

            _files.Remove(sourcePath);
            if (CorruptMovedBytes)
            {
                (var bytes, var modifiedUtc) = _files[destinationPath];
                bytes = [.. bytes];
                bytes[0] ^= 0xff;
                _files[destinationPath] = (bytes, modifiedUtc);
            }

            AfterMove?.Invoke();
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string path, CancellationToken cancellationToken)
        {
            BeforeMutation?.Invoke(path);
            cancellationToken.ThrowIfCancellationRequested();
            if (string.Equals(path, DeniedSourceRemovalPath, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnauthorizedAccessException("Permission denied while removing the source.");
            }

            _files.Remove(path);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingProgress(Action<double> record) : IProgress<double>
    {
        public void Report(double value) => record(value);
    }

    private sealed class AdjustableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
