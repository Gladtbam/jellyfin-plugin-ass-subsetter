using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Maintenance;

public sealed class FileQuarantineManifestStoreTests
{
    private static readonly JsonSerializerOptions _manifestJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    [Theory]
    [InlineData(1, FontDuplicateAnalyzer.CurrentEvidenceVersion)]
    [InlineData(2, 2)]
    public async Task SaveAsync_ShouldRejectUnsupportedFormat(int version, int evidenceVersion)
    {
        var root = TemporaryRoot();
        var manifest = Manifest(root) with { Version = version, EvidenceVersion = evidenceVersion };

        await Assert.ThrowsAsync<InvalidDataException>(() => new FileQuarantineManifestStore(root).SaveAsync(manifest, TestContext.Current.CancellationToken));

        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task SaveAsync_ShouldRejectMissingIdentity()
    {
        var root = TemporaryRoot();
        var manifest = Manifest(root);
        manifest = manifest with { Items = [manifest.Items[0] with { SourcePhysicalIdentity = " " }] };

        await Assert.ThrowsAsync<InvalidDataException>(() => new FileQuarantineManifestStore(root).SaveAsync(manifest, TestContext.Current.CancellationToken));

        Assert.False(Directory.Exists(root));
    }

    [Theory]
    [InlineData("version")]
    [InlineData("evidenceVersion")]
    [InlineData("sourcePhysicalIdentity")]
    public async Task LoadAllAsync_ShouldRejectMissingRequiredFormatField(string field)
    {
        var root = TemporaryRoot();
        try
        {
            var store = new FileQuarantineManifestStore(root);
            await store.SaveAsync(Manifest(root), TestContext.Current.CancellationToken);
            var path = Path.Join(root, "00000000000000000007", "manifest.json");
            var json = JsonNode.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken))!;
            var target = field == "sourcePhysicalIdentity" ? json["items"]![0]!.AsObject() : json.AsObject();
            Assert.True(target.Remove(field));
            await File.WriteAllTextAsync(path, json.ToJsonString(), TestContext.Current.CancellationToken);

            await Assert.ThrowsAsync<JsonException>(() => store.LoadAllAsync(TestContext.Current.CancellationToken));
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
    public async Task SaveAsync_ShouldRoundTripCurrentEvidenceAndOriginalPaths()
    {
        var root = TemporaryRoot();
        try
        {
            var store = new FileQuarantineManifestStore(root);
            var manifest = Manifest(root);

            await store.SaveAsync(manifest, TestContext.Current.CancellationToken);
            var actual = Assert.Single(await store.LoadAllAsync(TestContext.Current.CancellationToken));

            Assert.Equal(FontDuplicateAnalyzer.CurrentEvidenceVersion, actual.EvidenceVersion);
            Assert.Equal(manifest.Items[0].SourcePath, actual.Items[0].SourcePath);
            Assert.True(File.Exists(Path.Join(root, "00000000000000000007", "manifest.json")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SaveAsync_ShouldRejectNonGeneratedDestinationPath()
    {
        var root = TemporaryRoot();
        try
        {
            var store = new FileQuarantineManifestStore(root);
            var manifest = Manifest(root);
            manifest = manifest with
            {
                Items =
                [
                    manifest.Items[0] with { StagingPath = Path.Join(root, "outside.stage") }
                ]
            };

            await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(manifest, TestContext.Current.CancellationToken));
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
    public async Task LoadAllAsync_ShouldFollowAMovedDataDirectory()
    {
        var root = TemporaryRoot();
        var moved = TemporaryRoot();
        try
        {
            var stored = Manifest(root);
            await new FileQuarantineManifestStore(root).SaveAsync(stored, TestContext.Current.CancellationToken);
            Directory.Move(root, moved);

            var store = new FileQuarantineManifestStore(moved);
            var loaded = Assert.Single(await store.LoadAllAsync(TestContext.Current.CancellationToken));

            var item = Assert.Single(loaded.Items);
            Assert.Equal(Manifest(moved).Items[0].QuarantinePath, item.QuarantinePath);
            Assert.Equal(Manifest(moved).Items[0].StagingPath, item.StagingPath);
            Assert.Equal(stored.Items[0].SourcePath, item.SourcePath);
            await store.SaveAsync(loaded with { Items = [item with { Status = QuarantineItemStatus.Restored }] }, TestContext.Current.CancellationToken);
            var reloaded = Assert.Single(await new FileQuarantineManifestStore(moved).LoadAllAsync(TestContext.Current.CancellationToken));
            Assert.Equal(QuarantineItemStatus.Restored, Assert.Single(reloaded.Items).Status);
        }
        finally
        {
            foreach (var directory in new[] { root, moved }.Where(Directory.Exists))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SaveAsync_ShouldSeparateManifestAndQuarantineRoots()
    {
        var root = TemporaryRoot();
        var manifestRoot = Path.Join(root, "manifests");
        var quarantineRoot = Path.Join(root, "quarantine");
        try
        {
            var store = new FileQuarantineManifestStore(manifestRoot, quarantineRoot);
            var manifest = Manifest(quarantineRoot);

            await store.SaveAsync(manifest, TestContext.Current.CancellationToken);

            Assert.True(File.Exists(Path.Join(manifestRoot, "00000000000000000007", "manifest.json")));
            Assert.Single(await store.LoadAllAsync(TestContext.Current.CancellationToken));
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
    public async Task SaveAsync_ShouldWriteOnlyWhatChanged()
    {
        Assert.Equal(await TransitionGrowthAsync(2), await TransitionGrowthAsync(40));
    }

    [Fact]
    public async Task SaveAsync_ShouldKeepEveryItemStateThroughAnotherStore()
    {
        var root = TemporaryRoot();
        try
        {
            var token = TestContext.Current.CancellationToken;
            var store = new FileQuarantineManifestStore(root);
            var manifest = Manifest(root, 3);
            await store.SaveAsync(manifest, token);
            var written = await File.ReadAllBytesAsync(ManifestPath(root), token);
            var quarantinedUtc = DateTimeOffset.UnixEpoch.AddDays(2);
            manifest = WithItem(manifest, 0, item => item with { Status = QuarantineItemStatus.Staged });
            await store.SaveAsync(manifest, token);
            manifest = WithItem(manifest, 2, item => item with { Status = QuarantineItemStatus.FailedIo, Error = "io-failure: locked" });
            await store.SaveAsync(manifest, token);
            manifest = WithItem(manifest, 0, item => item with { Status = QuarantineItemStatus.Quarantined, QuarantinedUtc = quarantinedUtc, ExpiresUtc = quarantinedUtc.AddDays(30) });
            await store.SaveAsync(manifest, token);

            // A store that did not write the batch continues it, and a copy with the same evidence and states adds nothing.
            var other = new FileQuarantineManifestStore(root);
            var loaded = Assert.Single(await other.LoadAllAsync(token));
            AssertStates(manifest, loaded);
            var size = StoredSize(root);
            await other.SaveAsync(loaded, token);
            Assert.Equal(size, StoredSize(root));
            manifest = WithItem(manifest, 0, item => item with { Status = QuarantineItemStatus.Restored, RestoredUtc = quarantinedUtc.AddDays(1) });
            await other.SaveAsync(manifest, token);

            AssertStates(manifest, Assert.Single(await new FileQuarantineManifestStore(root).LoadAllAsync(token)));
            Assert.Equal(written, await File.ReadAllBytesAsync(ManifestPath(root), token));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task UnfinishedAppend_ShouldBeIgnoredAndReplacedByTheNextSave(bool firstAppend, bool endsLine)
    {
        var root = TemporaryRoot();
        try
        {
            var token = TestContext.Current.CancellationToken;
            var store = new FileQuarantineManifestStore(root);
            var manifest = Manifest(root, 2);
            await store.SaveAsync(manifest, token);
            if (!firstAppend)
            {
                manifest = WithItem(manifest, 0, item => item with { Status = QuarantineItemStatus.Staged });
                await store.SaveAsync(manifest, token);
            }

            const string Unfinished = "{\"items\":[{\"index\":1,\"fileId\":43,\"status\":7,\"err";
            await File.AppendAllTextAsync(JournalPath(root), endsLine ? Unfinished + "\n" : Unfinished, token);
            AssertStates(manifest, Assert.Single(await store.LoadAllAsync(token)));

            manifest = WithItem(manifest, 1, item => item with { Status = QuarantineItemStatus.Staged });
            await store.SaveAsync(manifest, token);

            AssertStates(manifest, Assert.Single(await new FileQuarantineManifestStore(root).LoadAllAsync(token)));
            Assert.DoesNotContain(Unfinished, await File.ReadAllTextAsync(JournalPath(root), token), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LoadAllAsync_ShouldRejectAnUnreadableEntryBeforeLaterOnes()
    {
        var root = TemporaryRoot();
        try
        {
            var token = TestContext.Current.CancellationToken;
            var store = new FileQuarantineManifestStore(root);
            var manifest = Manifest(root, 2);
            await store.SaveAsync(manifest, token);
            await store.SaveAsync(WithItem(manifest, 0, item => item with { Status = QuarantineItemStatus.Staged }), token);
            await store.SaveAsync(WithItem(manifest, 1, item => item with { Status = QuarantineItemStatus.Staged }), token);
            var lines = await File.ReadAllLinesAsync(JournalPath(root), token);
            Assert.Equal(3, lines.Length);
            lines[1] = lines[1][..^4];
            await File.WriteAllLinesAsync(JournalPath(root), lines, token);

            await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAllAsync(token));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LoadReadableAsync_ShouldReportADamagedBatchAndLoadTheOthers()
    {
        var root = TemporaryRoot();
        try
        {
            var token = TestContext.Current.CancellationToken;
            var store = new FileQuarantineManifestStore(root);
            await store.SaveAsync(Manifest(root), token);
            var damaged = Path.Join(root, "00000000000000000099", "manifest.json");
            Directory.CreateDirectory(Path.GetDirectoryName(damaged)!);
            await File.WriteAllTextAsync(damaged, "{ not json", token);
            var reported = new List<string>();

            var loaded = await store.LoadReadableAsync((path, exception) => reported.Add(path + ":" + exception.GetType().Name), token);

            Assert.Equal(7, Assert.Single(loaded).BatchId);
            Assert.StartsWith(damaged + ":", Assert.Single(reported), StringComparison.Ordinal);
            await Assert.ThrowsAnyAsync<Exception>(() => store.LoadAllAsync(token));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LoadAllAsync_ShouldParseABatchAgainOnlyAfterItsFilesChange()
    {
        var root = TemporaryRoot();
        try
        {
            var token = TestContext.Current.CancellationToken;
            var store = new FileQuarantineManifestStore(root);
            var manifest = Manifest(root, 2);
            await store.SaveAsync(manifest, token);
            await store.SaveAsync(WithItem(manifest, 0, item => item with { Status = QuarantineItemStatus.Staged }), token);
            var first = Assert.Single(await store.LoadAllAsync(token));
            var journal = JournalPath(root);
            var written = File.GetLastWriteTimeUtc(journal);
            var length = new FileInfo(journal).Length;
            await File.WriteAllBytesAsync(journal, [.. Enumerable.Repeat((byte)'x', (int)length)], token);
            File.SetLastWriteTimeUtc(journal, written);

            // Same length and write time: the batch is not parsed again.
            Assert.Same(first, Assert.Single(await store.LoadAllAsync(token)));

            File.SetLastWriteTimeUtc(journal, written.AddSeconds(2));
            Assert.NotSame(first, Assert.Single(await store.LoadAllAsync(token)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SaveAsync_ShouldKeepTheRestorePathThroughAnotherStore()
    {
        var root = TemporaryRoot();
        try
        {
            var token = TestContext.Current.CancellationToken;
            var store = new FileQuarantineManifestStore(root);
            var manifest = Manifest(root);
            await store.SaveAsync(manifest, token);
            var beside = Path.Join(root, "..", "source (restored).ttf");
            manifest = WithItem(manifest, 0, item => item with { Status = QuarantineItemStatus.Restoring, RestoredPath = beside });
            await store.SaveAsync(manifest, token);

            var other = new FileQuarantineManifestStore(root);
            Assert.Equal(beside, Assert.Single(Assert.Single(await other.LoadAllAsync(token)).Items).RestoredPath);
            manifest = WithItem(manifest, 0, item => item with { Status = QuarantineItemStatus.Restored, RestoredUtc = DateTimeOffset.UnixEpoch });
            await other.SaveAsync(manifest, token);

            var restored = Assert.Single(Assert.Single(await new FileQuarantineManifestStore(root).LoadAllAsync(token)).Items);
            Assert.Equal(QuarantineItemStatus.Restored, restored.Status);
            Assert.Equal(beside, restored.RestoredPath);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("{\"items\":[{\"index\":2,\"fileId\":44,\"status\":1}]}")]
    [InlineData("{\"items\":[{\"index\":-1,\"fileId\":42,\"status\":1}]}")]
    [InlineData("{\"items\":[{\"index\":1,\"fileId\":42,\"status\":1}]}")]
    [InlineData("{\"items\":[{\"index\":0,\"fileId\":42,\"status\":99}]}")]
    [InlineData("{}")]
    [InlineData("{\"manifestSha256\":\"00\"}")]
    public async Task LoadAllAsync_ShouldRejectAnEntryThatDoesNotMatchTheManifest(string entry)
    {
        var root = TemporaryRoot();
        try
        {
            var token = TestContext.Current.CancellationToken;
            var store = new FileQuarantineManifestStore(root);
            var manifest = Manifest(root, 2);
            await store.SaveAsync(manifest, token);
            await store.SaveAsync(WithItem(manifest, 0, item => item with { Status = QuarantineItemStatus.Staged }), token);
            Assert.Single(await store.LoadAllAsync(token));
            await File.AppendAllTextAsync(JournalPath(root), entry + "\n" + entry + "\n", token);

            await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAllAsync(token));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LoadAllAsync_ShouldRejectAJournalThatDoesNotNameItsManifest()
    {
        var root = TemporaryRoot();
        try
        {
            var token = TestContext.Current.CancellationToken;
            var store = new FileQuarantineManifestStore(root);
            var manifest = Manifest(root, 2);
            await store.SaveAsync(manifest, token);
            await store.SaveAsync(WithItem(manifest, 0, item => item with { Status = QuarantineItemStatus.Staged }), token);
            await store.SaveAsync(WithItem(manifest, 1, item => item with { Status = QuarantineItemStatus.Staged }), token);
            var lines = await File.ReadAllLinesAsync(JournalPath(root), token);
            await File.WriteAllTextAsync(JournalPath(root), lines[1] + "\n" + lines[2] + "\n", token);

            await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAllAsync(token));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ManifestRewrittenWithoutTheJournal_ShouldKeepItsStatesAndRestartTheJournal()
    {
        var root = TemporaryRoot();
        try
        {
            var token = TestContext.Current.CancellationToken;
            var store = new FileQuarantineManifestStore(root);
            var manifest = Manifest(root, 2);
            await store.SaveAsync(manifest, token);
            var quarantinedUtc = DateTimeOffset.UnixEpoch.AddDays(2);
            manifest = WithItem(manifest, 0, item => item with { Status = QuarantineItemStatus.Quarantined, QuarantinedUtc = quarantinedUtc, ExpiresUtc = quarantinedUtc.AddDays(30) });
            await store.SaveAsync(manifest, token);

            // An earlier version reads the manifest without the journal and rewrites it whole with what it did next.
            var rewritten = WithItem(manifest, 0, item => item with { Status = QuarantineItemStatus.Restored, RestoredUtc = quarantinedUtc.AddDays(1) });
            await File.WriteAllBytesAsync(ManifestPath(root), JsonSerializer.SerializeToUtf8Bytes(rewritten, _manifestJson), token);
            AssertStates(rewritten, Assert.Single(await store.LoadAllAsync(token)));

            rewritten = WithItem(rewritten, 1, item => item with { Status = QuarantineItemStatus.EvidenceDrift, Error = "drift" });
            await store.SaveAsync(rewritten, token);

            AssertStates(rewritten, Assert.Single(await new FileQuarantineManifestStore(root).LoadAllAsync(token)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task JournalReplacedByAnOlderCopy_ShouldTakeTheNextSaveWhole()
    {
        var root = TemporaryRoot();
        try
        {
            var token = TestContext.Current.CancellationToken;
            var store = new FileQuarantineManifestStore(root);
            var manifest = Manifest(root, 3);
            await store.SaveAsync(manifest, token);
            for (var index = 0; index < 3; index++)
            {
                manifest = WithItem(manifest, index, item => item with { Status = QuarantineItemStatus.Staged });
                await store.SaveAsync(manifest, token);
            }

            // A backup restores the journal as it was two saves ago, behind the store that wrote the newer one.
            var lines = await File.ReadAllLinesAsync(JournalPath(root), token);
            await File.WriteAllTextAsync(JournalPath(root), lines[0] + "\n" + lines[1] + "\n", token);
            manifest = WithItem(manifest, 0, item => item with { Status = QuarantineItemStatus.Promoted });
            await store.SaveAsync(manifest, token);

            AssertStates(manifest, Assert.Single(await new FileQuarantineManifestStore(root).LoadAllAsync(token)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ManifestRemovedBehindTheStore_ShouldNotTakeItsOldJournal()
    {
        var root = TemporaryRoot();
        try
        {
            var token = TestContext.Current.CancellationToken;
            var store = new FileQuarantineManifestStore(root);
            var manifest = Manifest(root, 2);
            await store.SaveAsync(manifest, token);
            await store.SaveAsync(WithItem(manifest, 0, item => item with { Status = QuarantineItemStatus.Staged }), token);
            File.Delete(ManifestPath(root));

            await store.SaveAsync(manifest, token);

            AssertStates(manifest, Assert.Single(await new FileQuarantineManifestStore(root).LoadAllAsync(token)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("request")]
    [InlineData("count")]
    [InlineData("source")]
    [InlineData("sha256")]
    [InlineData("replacement")]
    [InlineData("proof")]
    public async Task SaveAsync_ShouldRejectChangedEvidenceOfAStoredBatch(string change)
    {
        var root = TemporaryRoot();
        try
        {
            var token = TestContext.Current.CancellationToken;
            var store = new FileQuarantineManifestStore(root);
            var manifest = Manifest(root, 2);
            await store.SaveAsync(manifest, token);
            var written = await File.ReadAllBytesAsync(ManifestPath(root), token);
            var changed = change switch
            {
                "request" => manifest with { OperationRequestJson = "{\"batchId\":9,\"selectedFileIds\":[43]}" },
                "count" => manifest with { Items = [manifest.Items[0]] },
                "source" => WithItem(manifest, 1, item => item with { SourcePath = item.SourcePath + ".moved" }),
                "sha256" => WithItem(manifest, 1, item => item with { Sha256 = Enumerable.Repeat((byte)1, 32).ToArray() }),
                "replacement" => WithItem(manifest, 1, item => item with { Replacements = [item.Replacements[0] with { Sha256 = Enumerable.Repeat((byte)1, 32).ToArray() }] }),
                _ => WithItem(manifest, 1, item => item with { FaceReplacementProofs = [item.FaceReplacementProofs[0] with { ReplacementFaceId = 99 }] })
            };

            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(WithItem(changed, 0, item => item with { Status = QuarantineItemStatus.Staged }), token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => new FileQuarantineManifestStore(root).SaveAsync(changed, token));

            Assert.Equal(written, await File.ReadAllBytesAsync(ManifestPath(root), token));
            Assert.False(File.Exists(JournalPath(root)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<long> TransitionGrowthAsync(int count)
    {
        var root = TemporaryRoot();
        try
        {
            var token = TestContext.Current.CancellationToken;
            var store = new FileQuarantineManifestStore(root);
            var manifest = Manifest(root, count);
            await store.SaveAsync(manifest, token);
            var written = await File.ReadAllBytesAsync(ManifestPath(root), token);
            manifest = WithItem(manifest, 0, item => item with { Status = QuarantineItemStatus.Staged });
            await store.SaveAsync(manifest, token);
            var before = StoredSize(root);
            manifest = WithItem(manifest, 1, item => item with { Status = QuarantineItemStatus.Staged });
            await store.SaveAsync(manifest, token);
            manifest = WithItem(manifest, 1, item => item with { Status = QuarantineItemStatus.Staged });
            await store.SaveAsync(manifest, token);
            Assert.Equal(written, await File.ReadAllBytesAsync(ManifestPath(root), token));
            return StoredSize(root) - before;
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void AssertStates(QuarantineManifest expected, QuarantineManifest actual)
    {
        Assert.Equal(expected.Items.Count, actual.Items.Count);
        Assert.Equal(
            expected.Items.Select(item => (item.FileId, item.Status, item.QuarantinedUtc, item.ExpiresUtc, item.RestoredUtc, item.Error)),
            actual.Items.Select(item => (item.FileId, item.Status, item.QuarantinedUtc, item.ExpiresUtc, item.RestoredUtc, item.Error)));
    }

    private static QuarantineManifest WithItem(QuarantineManifest manifest, int index, Func<QuarantineManifestItem, QuarantineManifestItem> change)
    {
        QuarantineManifestItem[] items = [.. manifest.Items];
        items[index] = change(items[index]);
        return manifest with { Items = items };
    }

    private static long StoredSize(string root)
        => Directory.EnumerateFiles(Path.Join(root, "00000000000000000007")).Sum(path => new FileInfo(path).Length);

    private static string ManifestPath(string root) => Path.Join(root, "00000000000000000007", "manifest.json");

    private static string JournalPath(string root) => Path.Join(root, "00000000000000000007", "journal.jsonl");

    private static QuarantineManifest Manifest(string root, int count = 1)
    {
        var itemRoot = Path.Join(root, "00000000000000000007", "items");
        var fileIds = Enumerable.Range(42, count).Select(fileId => (long)fileId).ToArray();
        return new QuarantineManifest
        {
            Version = 2,
            EvidenceVersion = FontDuplicateAnalyzer.CurrentEvidenceVersion,
            BatchId = 7,
            OperationRequestId = 8,
            OperationIdempotencyKey = "quarantine-request",
            OperationRequestJson = JsonSerializer.Serialize(new { batchId = 9, selectedFileIds = fileIds }),
            AnalysisBatchId = 9,
            CreatedUtc = DateTimeOffset.UnixEpoch,
            Items =
            [
                .. fileIds.Select(fileId => new QuarantineManifestItem
                {
                    FileId = fileId,
                    SourcePath = Path.Join(root, "..", fileId == 42 ? "source.ttf" : "source-" + fileId + ".ttf"),
                    SourcePhysicalIdentity = "source-identity-" + fileId,
                    StagingPath = Path.Join(itemRoot, fileId.ToString("D20", System.Globalization.CultureInfo.InvariantCulture) + ".stage"),
                    QuarantinePath = Path.Join(itemRoot, fileId.ToString("D20", System.Globalization.CultureInfo.InvariantCulture) + ".font"),
                    Size = 3,
                    ModifiedUtc = DateTimeOffset.UnixEpoch,
                    Sha256 = new byte[32],
                    Replacements = count == 1 ? [] : [new QuarantineReplacementEvidence(100 + fileId, Path.Join(root, "..", "retained-" + fileId + ".ttf"), 3, new byte[32])],
                    FaceReplacementProofs = count == 1 ? [] : [new QuarantineFaceReplacementProof(fileId * 10, fileId * 10 + 1, 100 + fileId, FontRelationshipKind.IdenticalFileHash, FontReplacementDirection.LeftReplacesRight, "TrueType")],
                    Status = QuarantineItemStatus.Pending
                })
            ]
        };
    }

    private static string TemporaryRoot()
        => Path.Join(Path.GetTempPath(), nameof(FileQuarantineManifestStoreTests), Guid.NewGuid().ToString("N"));
}
