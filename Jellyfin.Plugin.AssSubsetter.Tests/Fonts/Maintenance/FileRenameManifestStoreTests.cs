using System.Globalization;
using System.Text.Json;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Maintenance;

public sealed class FileRenameManifestStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "manifest-rename-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task ImmutableRulesAndEvaluatedEvidenceCannotChange()
    {
        var store = new FileRenameManifestStore(Path.Combine(_root, "journal"));
        var intent = Manifest();
        await store.SaveAsync(intent, CancellationToken.None);
        var changed = intent.Rules with { RemoveEmptyDirectories = !intent.Rules.RemoveEmptyDirectories };
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(intent with { Rules = changed, RuleFingerprint = changed.GetFingerprint() }, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(intent with { Batch = intent.Batch with { RenameItems = [intent.Batch.RenameItems[0] with { NamingEvidence = new([new("name", 4, 0, "name-table", "tampered")], []) }] } }, CancellationToken.None));
    }

    [Fact]
    public async Task JournalRequiresRelatedRootBoundedPathsAndMonotonicResults()
    {
        var store = new FileRenameManifestStore(Path.Combine(_root, "journal"));
        var intent = Manifest();
        await store.SaveAsync(intent, CancellationToken.None);
        var planned = new RenameDirectoryRecord(Path.Combine(_root, "old"), _root, RenameDirectoryAction.RemoveEmpty, RenameDirectoryStatus.Planned, null, null);
        var next = intent with { Directories = [planned] };
        await store.SaveAsync(next, CancellationToken.None);
        await store.SaveAsync(next with { Directories = [planned with { Status = RenameDirectoryStatus.Completed }] }, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(next, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(intent with { Directories = [planned with { Path = Path.Combine(_root, "unrelated") }] }, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(intent with { Directories = [planned with { Path = _root }] }, CancellationToken.None));
        Assert.Equal(RenameDirectoryStatus.Completed, (await store.LoadAllAsync(CancellationToken.None)).Single().Directories.Single().Status);
    }

    [Fact]
    public async Task RootEscapeAndWrongTemporaryParentAreRejected()
    {
        var store = new FileRenameManifestStore(Path.Combine(_root, "journal"));
        var intent = Manifest();
        var item = intent.Batch.RenameItems.Single();
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(intent with { Batch = intent.Batch with { RenameItems = [item with { NewPath = Path.Combine(_root + "-other", "target.ttf") }] } }, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(intent with { Batch = intent.Batch with { RenameItems = [item with { TemporaryPath = Path.Combine(_root, "bad.tmp") }] } }, CancellationToken.None));
    }

    [Theory]
    [InlineData(".ttm", true)]
    [InlineData(".dfont", true)]
    [InlineData(".suit", false)]
    public async Task SaveAsync_ShouldAcceptTheExtensionsTheInventoryReads(string extension, bool accepted)
    {
        var store = new FileRenameManifestStore(Path.Combine(_root, "journal"));
        var manifest = Manifest(extension: extension);

        Task Save() => store.SaveAsync(manifest, CancellationToken.None);

        if (accepted)
        {
            await Save();
        }
        else
        {
            await Assert.ThrowsAsync<InvalidDataException>(Save);
        }
    }

    [Fact]
    public async Task JournalStillRejectsTamperedIdentityPathsAndEvidence()
    {
        var store = new FileRenameManifestStore(Path.Combine(_root, "journal"));
        var original = Manifest();
        await store.SaveAsync(original, CancellationToken.None);
        var item = original.Batch.RenameItems.Single();
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(original with { RuleFingerprint = new string('0', 64) }, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(original with { Request = original.Request with { IdempotencyKey = "changed" } }, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(original with { Batch = original.Batch with { RenameItems = [item with { Evidence = item.Evidence with { Sha256 = new byte[31] } }] } }, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(original with { Batch = original.Batch with { RenameItems = [item with { Evidence = item.Evidence with { PhysicalIdentity = "changed" } }] } }, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(original with { Batch = original.Batch with { RenameItems = [item with { NewPath = Path.Combine(_root + "-other", "target.ttf") }] } }, CancellationToken.None));
        Assert.Equal(FontNamingRules.CurrentFormatVersion, (await store.LoadAllAsync(CancellationToken.None)).Single().Rules.FormatVersion);
    }
    [Fact]
    public async Task SaveAsync_ShouldWriteOnlyWhatChanged()
    {
        // The same transitions cost the same in a batch of two files as in a batch of forty.
        Assert.Equal(await TransitionGrowthAsync(2), await TransitionGrowthAsync(40));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnfinishedAppend_ShouldBeIgnoredAndReplacedByTheNextSave(bool endsLine)
    {
        var store = new FileRenameManifestStore(Path.Combine(_root, "journal"));
        var manifest = Manifest(2);
        await store.SaveAsync(manifest, CancellationToken.None);
        manifest = WithItem(manifest, 0, manifest.Batch.RenameItems[0] with { Status = RenameItemStatus.Moving });
        await store.SaveAsync(manifest, CancellationToken.None);

        // A crash part way through the next append leaves the start of a line, which may include its line break.
        await File.AppendAllTextAsync(JournalPath(), endsLine ? "{\"Checkpoint\":fal\n" : "{\"Checkpoint\":fal", CancellationToken.None);
        Assert.Equal(RenameItemStatus.Moving, (await store.LoadAllAsync(CancellationToken.None)).Single().Batch.RenameItems[0].Status);

        manifest = WithItem(manifest, 0, manifest.Batch.RenameItems[0] with { Status = RenameItemStatus.Renamed });
        await store.SaveAsync(manifest, CancellationToken.None);
        var loaded = (await new FileRenameManifestStore(Path.Combine(_root, "journal")).LoadAllAsync(CancellationToken.None)).Single();
        Assert.Equal([RenameItemStatus.Renamed, RenameItemStatus.Pending], loaded.Batch.RenameItems.Select(item => item.Status));
    }

    [Fact]
    public async Task LoadAllAsync_ShouldRejectAnUnreadableEntryBeforeLaterOnes()
    {
        var store = new FileRenameManifestStore(Path.Combine(_root, "journal"));
        var manifest = Manifest(2);
        await store.SaveAsync(manifest, CancellationToken.None);
        await store.SaveAsync(WithItem(manifest, 0, manifest.Batch.RenameItems[0] with { Status = RenameItemStatus.Moving }), CancellationToken.None);
        var journal = await File.ReadAllTextAsync(JournalPath(), CancellationToken.None);

        // Only the last line can be cut short by a crash; a damaged line with entries after it is corruption.
        await File.WriteAllTextAsync(JournalPath(), "{\"Checkpoint\":fal\n" + journal, CancellationToken.None);

        await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAllAsync(CancellationToken.None));
    }

    [Fact]
    public async Task LoadAllAsync_ShouldRepeatTheChecksOfEverySave()
    {
        var store = new FileRenameManifestStore(Path.Combine(_root, "journal"));
        var intent = Manifest();
        await store.SaveAsync(intent, CancellationToken.None);
        var planned = new RenameDirectoryRecord(Path.Combine(_root, "old"), _root, RenameDirectoryAction.RemoveEmpty, RenameDirectoryStatus.Planned, null, null);
        await store.SaveAsync(intent with { Directories = [planned] }, CancellationToken.None);
        await store.SaveAsync(intent with { Directories = [planned with { Status = RenameDirectoryStatus.Completed }] }, CancellationToken.None);
        var entries = (await File.ReadAllTextAsync(JournalPath(), CancellationToken.None)).Split('\n', StringSplitOptions.RemoveEmptyEntries);

        // Repeating the save that planned the removal after the one that completed it would move the result back.
        await File.AppendAllTextAsync(JournalPath(), entries[0] + "\n", CancellationToken.None);

        await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAllAsync(CancellationToken.None));
    }

    [Fact]
    public async Task SnapshotsFromEarlierVersions_ShouldLoadAndCompactWithoutChangingState()
    {
        var root = Path.Combine(_root, "journal");
        var batch = Path.Combine(root, 1L.ToString("D20", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(batch);
        var intent = Manifest(2);
        var planned = new RenameDirectoryRecord(Path.Combine(_root, "old"), _root, RenameDirectoryAction.RemoveEmpty, RenameDirectoryStatus.Planned, null, null);
        var moving = WithItem(intent, 0, intent.Batch.RenameItems[0] with { Status = RenameItemStatus.Moving }) with { Directories = [planned] };
        var renamed = WithItem(moving, 0, moving.Batch.RenameItems[0] with { Status = RenameItemStatus.Renamed }) with { Directories = [planned with { Status = RenameDirectoryStatus.Completed }], RefreshRequired = true };

        // Earlier versions saved the intent and then a full snapshot on every save, the first of them being the intent.
        await File.WriteAllBytesAsync(Path.Combine(batch, "intent.json"), JsonSerializer.SerializeToUtf8Bytes(intent), CancellationToken.None);
        RenameManifest[] snapshots = [intent, moving, renamed];
        for (var index = 0; index < snapshots.Length; index++)
        {
            await File.WriteAllBytesAsync(Path.Combine(batch, string.Create(CultureInfo.InvariantCulture, $"state-{index + 1:D20}.json")), JsonSerializer.SerializeToUtf8Bytes(snapshots[index]), CancellationToken.None);
        }

        var store = new FileRenameManifestStore(root);
        var loaded = (await store.LoadAllAsync(CancellationToken.None)).Single();
        AssertState(loaded, RenameItemStatus.Pending);

        // A save after upgrading applies on top of the snapshots, and compaction keeps it.
        await store.SaveAsync(WithItem(loaded, 1, loaded.Batch.RenameItems[1] with { Status = RenameItemStatus.InUse, Error = "in-use" }), CancellationToken.None);
        var last = Directory.GetFiles(batch, "state-*.json").Order(StringComparer.Ordinal).Last();
        var lastBytes = await File.ReadAllBytesAsync(last, CancellationToken.None);
        await store.CompactLegacySnapshotsAsync(CancellationToken.None);
        Assert.Empty(Directory.GetFiles(batch, "state-*.json"));
        AssertState((await new FileRenameManifestStore(root).LoadAllAsync(CancellationToken.None)).Single(), RenameItemStatus.InUse);

        // A crash while deleting the snapshots can leave a later one without those before it, which the journal replaces.
        await File.WriteAllBytesAsync(last, lastBytes, CancellationToken.None);
        AssertState((await new FileRenameManifestStore(root).LoadAllAsync(CancellationToken.None)).Single(), RenameItemStatus.InUse);
        await store.CompactLegacySnapshotsAsync(CancellationToken.None);
        Assert.Empty(Directory.GetFiles(batch, "state-*.json"));
        AssertState((await new FileRenameManifestStore(root).LoadAllAsync(CancellationToken.None)).Single(), RenameItemStatus.InUse);
    }

    private static void AssertState(RenameManifest manifest, RenameItemStatus second)
    {
        Assert.Equal([RenameItemStatus.Renamed, second], manifest.Batch.RenameItems.Select(item => item.Status));
        Assert.Equal(RenameDirectoryStatus.Completed, manifest.Directories.Single().Status);
        Assert.True(manifest.RefreshRequired);
    }

    private static RenameManifest WithItem(RenameManifest manifest, int index, RenameItemRecord item)
    {
        RenameItemRecord[] items = [.. manifest.Batch.RenameItems];
        items[index] = item;
        return manifest with { Batch = manifest.Batch with { RenameItems = items } };
    }

    private async Task<long[]> TransitionGrowthAsync(int count)
    {
        var root = Path.Combine(_root, "journal-" + count.ToString(CultureInfo.InvariantCulture));
        var store = new FileRenameManifestStore(root);
        var manifest = Manifest(count);
        await store.SaveAsync(manifest, CancellationToken.None);
        var growth = new List<long>();
        foreach (var status in new[] { RenameItemStatus.Moving, RenameItemStatus.Renamed })
        {
            var before = StoredSize(root);
            manifest = WithItem(manifest, 0, manifest.Batch.RenameItems[0] with { Status = status });
            await store.SaveAsync(manifest, CancellationToken.None);
            growth.Add(StoredSize(root) - before);
        }

        Assert.Equal(RenameItemStatus.Renamed, (await store.LoadAllAsync(CancellationToken.None)).Single().Batch.RenameItems[0].Status);
        return [.. growth];
    }

    private static long StoredSize(string root) => new DirectoryInfo(root).EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length);

    private string JournalPath() => Path.Combine(_root, "journal", 1L.ToString("D20", CultureInfo.InvariantCulture), "journal.jsonl");

    private RenameManifest Manifest(int count = 1, string extension = ".ttf")
    {
        var rules = new FontNamingRules("{family}", "new", true);
        var items = Enumerable.Range(1, count).Select(id =>
        {
            var file = FontNamingTestData.File(Path.Combine(_root, "old", id == 1 ? "source" + extension : string.Create(CultureInfo.InvariantCulture, $"source{id}{extension}")), FontNamingTestData.Face(names: [(1, "A")])) with { Id = id };
            return new RenameItemRecord { FileId = id, Evidence = file, SourceRoot = _root, OldPath = file.Path, NewPath = Path.Combine(_root, "new", id == 1 ? "A" + extension : string.Create(CultureInfo.InvariantCulture, $"A{id}{extension}")), TemporaryPath = Path.Combine(_root, "old", string.Create(CultureInfo.InvariantCulture, $".ass-subsetter-rename-1-{id}.tmp")) };
        }).ToArray();
        var request = new OperationRequest { Id = 1, Kind = FontOperationKind.NormalizeNames, IdempotencyKey = "test", RequestJson = Jellyfin.Plugin.AssSubsetter.Fonts.Persistence.FontOperationRequestPayloadCodec.CreateRenameExecutionJson(new(1, 1, rules, rules.GetFingerprint(), [.. items.Select(item => item with { TemporaryPath = string.Empty })])) };
        return new RenameManifest(request, new MaintenanceBatch { Id = 1, OperationRequestId = 1, Kind = request.Kind, Status = MaintenanceBatchStatus.Running, SummaryJson = "{}", RenameItems = items }, false) { Rules = rules, RuleFingerprint = rules.GetFingerprint() };
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
