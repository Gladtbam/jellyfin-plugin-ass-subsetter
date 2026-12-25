using System.Collections.Concurrent;
using System.Security.Cryptography;
using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Scanning;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Persistence;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Scanning;

public sealed class FontInventoryScannerTests : IDisposable
{
    // Noon, so a scan never crosses into the next day while it runs.
    private static readonly DateTimeOffset _start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Join(Path.GetTempPath(), "FontScannerTests_" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _denied = [];

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [InlineData(false, 6)]
    [InlineData(true, 6)]
    public async Task InventoryPass_ShouldBoundConcurrentChecksAndPreserveOrder(bool validate, int? configuredConcurrency)
    {
        var token = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        string[] paths = [.. Enumerable.Range(0, 8).Select(index => Path.Join(_root, $"font-{index}.ttf"))];
        foreach (var path in paths.Reverse())
        {
            await File.WriteAllBytesAsync(path, [1, 2, 3, 4], token);
        }

        var repository = new InMemoryFontRepository();
        var expectedConcurrency = Math.Clamp(configuredConcurrency ?? 4, 1, Environment.ProcessorCount);
        var identity = new ConcurrentIdentityProbe(expectedConcurrency);
        using var scanner = new FontInventoryScanner(
            repository,
            () => new FontDirectoryPolicyResolver(_root, null, null, false),
            identity,
            NullLogger<FontInventoryScanner>.Instance,
            fileConcurrency: configuredConcurrency is int setting ? () => setting : null);
        var staged = validate ? await scanner.StageAsync(cancellationToken: token) : null;
        identity.Enabled = true;
        var values = new List<double>();
        var progress = new InlineProgress<double>(values.Add);
        var operation = Task.Run(async () =>
        {
            if (staged is not null)
            {
                await scanner.ValidatePublicationInputsAsync(staged, token, progress);
                return staged;
            }

            return await scanner.StageAsync(progress, cancellationToken: token);
        }, token);

        try
        {
            await identity.ConcurrencyReached.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        }
        finally
        {
            identity.AllowChecksToFinish.TrySetResult();
            await operation;
        }

        var scan = await operation;
        Assert.Equal(0, identity.ExcessChecks);
        Assert.Equal(paths, scan.PublicationSnapshot!.Files.Select(file => file.Path));
        Assert.Equal(values.Order(), values);
        Assert.Equal(100d, values[^1]);
    }

    [Fact]
    public async Task StageAsync_ShouldNotReadPastAFileIntoTheOneReadBeforeIt()
    {
        // One file at a time, so that the cut file is read over the whole one, whose last bytes would complete it.
        var token = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        var whole = GeneratedAnalysisFont.Create();
        var cut = whole[..^16];
        await File.WriteAllBytesAsync(Path.Join(_root, "a.ttf"), whole, token);
        await File.WriteAllBytesAsync(Path.Join(_root, "b.ttf"), cut, token);
        var repository = new InMemoryFontRepository();
        using var scanner = new FontInventoryScanner(
            repository,
            () => new FontDirectoryPolicyResolver(_root, null, null, false),
            new PlatformPhysicalFileIdentityProvider(),
            NullLogger<FontInventoryScanner>.Instance,
            fileConcurrency: () => 1);

        var scan = await scanner.StageAsync(cancellationToken: token);

        var files = (await repository.LoadInventoryAsync(scan.GenerationId, token)).OrderBy(file => file.Path, StringComparer.Ordinal).ToArray();

        Assert.Equal([SHA256.HashData(whole), SHA256.HashData(cut)], files.Select(file => file.Sha256.ToArray()));
        Assert.Equal([FontFileHealth.Healthy, FontFileHealth.Unclassifiable], files.Select(file => file.Health));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValidatePublicationInputsAsync_ShouldUseScanEvidenceWithoutReloadingInventory(bool reusePublishedInventory)
    {
        Directory.CreateDirectory(_root);
        using var stream = SKTypeface.Default.OpenStream();
        using var data = SKData.Create(stream);
        await File.WriteAllBytesAsync(Path.Join(_root, "stable.ttf"), data.ToArray(), TestContext.Current.CancellationToken);
        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository);
        if (reusePublishedInventory)
        {
            await StageAndPublishAsync(scanner, repository);
        }

        var scan = await scanner.StageAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(!reusePublishedInventory, scan.HasChanges);
        var loadsBeforeValidation = repository.InventoryLoadCallCount;
        var progress = new List<double>();
        await scanner.ValidatePublicationInputsAsync(scan, TestContext.Current.CancellationToken, new InlineProgress<double>(progress.Add));

        Assert.Equal(loadsBeforeValidation, repository.InventoryLoadCallCount);
        Assert.Equal(0d, progress[0]);
        Assert.Equal(100d, progress[^1]);
    }

    [Fact]
    public async Task ValidatePublicationInputsAsync_ShouldRejectMetadataOrPolicyDriftWithoutReadingContent()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Join(_root, "drift.ttf");
        await File.WriteAllBytesAsync(path, [1, 2, 3, 4], TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(Path.Join(_root, "stable.ttf"), [1, 2, 3, 4], TestContext.Current.CancellationToken);
        var repository = new InMemoryFontRepository();
        string? protectedRoot = null;
        using var scanner = new FontInventoryScanner(repository,
            () => new FontDirectoryPolicyResolver(_root, protectedRoot, null, false),
            new PathPhysicalFileIdentityProvider(), NullLogger<FontInventoryScanner>.Instance);
        var scan = await scanner.StageAsync(cancellationToken: TestContext.Current.CancellationToken);
        protectedRoot = _root;
        await Assert.ThrowsAsync<InvalidOperationException>(() => scanner.ValidatePublicationInputsAsync(scan, CancellationToken.None));
        protectedRoot = null;

        // The scan has just read the content; publication checks the metadata again, as the next scan would.
        var modified = File.GetLastWriteTimeUtc(path);
        await File.WriteAllBytesAsync(path, [4, 3, 2, 1], TestContext.Current.CancellationToken);
        File.SetLastWriteTimeUtc(path, modified);
        await scanner.ValidatePublicationInputsAsync(scan, CancellationToken.None);
        File.SetLastWriteTimeUtc(path, modified.AddSeconds(2));
        await Assert.ThrowsAsync<InvalidOperationException>(() => scanner.ValidatePublicationInputsAsync(scan, CancellationToken.None));
        await File.WriteAllBytesAsync(path, [4, 3, 2, 1, 0], TestContext.Current.CancellationToken);
        File.SetLastWriteTimeUtc(path, modified);
        await Assert.ThrowsAsync<InvalidOperationException>(() => scanner.ValidatePublicationInputsAsync(scan, CancellationToken.None));
        Assert.Empty(repository.PublishedFiles);
    }

    [Fact]
    public async Task ValidatePublicationInputsAsync_ShouldRejectAliasDriftWhenPhysicalFileCountMatches()
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllBytesAsync(Path.Join(_root, "primary.ttf"), [1, 2, 3, 4], TestContext.Current.CancellationToken);
        var repository = new InMemoryFontRepository();
        using var scanner = new FontInventoryScanner(repository,
            () => new FontDirectoryPolicyResolver(_root, null, null, false),
            new ConstantIdentityProvider(), NullLogger<FontInventoryScanner>.Instance);
        var scan = await scanner.StageAsync(cancellationToken: TestContext.Current.CancellationToken);

        await File.WriteAllBytesAsync(Path.Join(_root, "secondary.ttf"), [1, 2, 3, 4], TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(() => scanner.ValidatePublicationInputsAsync(scan, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ValidatePublicationInputsAsync_ShouldRejectModifiedScanInput()
    {
        Directory.CreateDirectory(_root);
        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository);
        var scan = await scanner.StageAsync(cancellationToken: TestContext.Current.CancellationToken);
        var modified = scan with { Input = scan.Input with { InventoryFingerprint = "different" } };

        await Assert.ThrowsAsync<InvalidOperationException>(() => scanner.ValidatePublicationInputsAsync(modified, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task InitialEmptyInventory_ShouldStageThenReuseCompletePublication()
    {
        Directory.CreateDirectory(_root);
        var repository = new InMemoryFontRepository { ThrowOnFullAnalysisReads = true };
        using var scanner = CreateScanner(repository);
        var first = await scanner.StageAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(first.HasChanges);
        Assert.Contains("initial-scan", first.ChangeReasons);
        await repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = first.GenerationId, Status = AnalysisBatchStatus.Complete, SummaryJson = "{}" }, CancellationToken.None);

        var second = await scanner.StageAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(second.HasChanges);
        Assert.Equal(first.GenerationId, second.GenerationId);
        var repair = await scanner.StageAsync(forceRebuild: true, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(repair.HasChanges);
        Assert.Contains("derived-data-rebuild", repair.ChangeReasons);
    }

    [Fact]
    public void CanonicalInputs_ShouldIgnoreOrderingAndDetectPolicyOrEvidenceChanges()
    {
        var second = Path.Join(_root, "second");
        var initial = new FontDirectoryPolicyResolver(_root + ";" + second, null, null, false);
        var reordered = new FontDirectoryPolicyResolver(second + ";" + _root, null, null, false);
        var before = FontInventoryInputComparer.Capture([], initial, "v1");
        Assert.Equal(before, FontInventoryInputComparer.Capture([], reordered, "v1"));
        Assert.Contains("directory-policy-changed", FontInventoryInputComparer.GetChangeReasons(before, FontInventoryInputComparer.Capture([], new FontDirectoryPolicyResolver(_root + ";" + second, _root, null, false), "v1")));
        Assert.Contains("directory-policy-changed", FontInventoryInputComparer.GetChangeReasons(before, FontInventoryInputComparer.Capture([], new FontDirectoryPolicyResolver(_root + ";" + second, null, _root, false), "v1")));
        Assert.Contains("evidence-version-changed", FontInventoryInputComparer.GetChangeReasons(before, FontInventoryInputComparer.Capture([], initial, "v2")));
    }

    [Fact]
    public void CanonicalInputs_ShouldDigestALargeLibraryInBoundedMemoryAndSeeEveryStoredValue()
    {
        // 4,000 Faces with CJK-sized coverage; written out as one string, as before, this needs hundreds of megabytes,
        // and a few thousand more Faces overflow the largest string .NET can build.
        UnicodeRange[] coverage = [.. Enumerable.Range(0, 2000).Select(index => new UnicodeRange((uint)(0x4E00 + (index * 4)), (uint)(0x4E00 + (index * 4) + 1)))];
        var face = new FontFaceRecord
        {
            FaceIndex = 0,
            StrictFingerprint = new byte[32],
            FamilyName = "Large",
            StyleName = "Regular",
            Names = ["Large"],
            NameRecords = [new OpenTypeNameRecord(3, 1, 0x409, 1, "Large")],
            UnicodeCoverage = [.. coverage],
            Technology = "TrueType"
        };
        List<FontFileRecord> files =
        [
            .. Enumerable.Range(0, 4000).Select(index => new FontFileRecord
            {
                Path = $"/fonts/{index:D5}.ttf",
                NormalizedPath = $"/fonts/{index:D5}.ttf",
                PhysicalIdentity = "id" + index,
                Sha256 = new byte[32],
                Faces = [face]
            })
        ];
        var policy = new FontDirectoryPolicyResolver(_root, null, null, false);

        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var input = FontInventoryInputComparer.Capture(files, policy, "v1");
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;

        Assert.True(allocated < 16L * 1024 * 1024, $"Capture allocated {allocated:N0} bytes.");
        Assert.Equal(input, FontInventoryInputComparer.Capture([.. Enumerable.Reverse(files)], policy, "v1"));
        UnicodeRange[] widened = [.. coverage];
        widened[^1] = widened[^1] with { End = widened[^1].End + 1 };
        List<FontFileRecord> changed = [.. files[..^1], files[^1] with { Faces = [face with { UnicodeCoverage = [.. widened] }] }];
        Assert.NotEqual(input.InventoryFingerprint, FontInventoryInputComparer.Capture(changed, policy, "v1").InventoryFingerprint);
        changed = [.. files[..^1], files[^1] with { Faces = [face with { NameRecords = [new OpenTypeNameRecord(3, 1, 0x409, 1, "Larger")] }] }];
        Assert.NotEqual(input.InventoryFingerprint, FontInventoryInputComparer.Capture(changed, policy, "v1").InventoryFingerprint);
    }

    [Fact]
    public async Task UnchangedScan_ShouldReusePublishedGenerationAndFileIds()
    {
        Directory.CreateDirectory(_root);
        using var stream = SKTypeface.Default.OpenStream();
        using var data = SKData.Create(stream);
        await File.WriteAllBytesAsync(Path.Join(_root, "stable.ttf"), data.ToArray(), TestContext.Current.CancellationToken);
        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository);
        await StageAndPublishAsync(scanner, repository);
        var before = Assert.Single(repository.PublishedFiles);
        var repeated = await scanner.StageAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(repeated.HasChanges);
        var after = Assert.Single(repository.PublishedFiles);
        Assert.Equal(before.GenerationId, after.GenerationId);
        Assert.Equal(before.Id, after.Id);
        Assert.Equal(before.Faces[0].Id, after.Faces[0].Id);
    }

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(7, false, true)]
    [InlineData(-1, false, true)]
    [InlineData(0, true, true)]
    public async Task SameLengthAndMtimeContentChange_ShouldBeFoundOnceTheFileIsVerified(int daysLater, bool forceRebuild, bool found)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Join(_root, "changed.ttf");
        var bytes = DefaultFontBytes();
        await File.WriteAllBytesAsync(path, bytes, TestContext.Current.CancellationToken);
        var repository = new InMemoryFontRepository();
        var clock = new ManualClock(_start);
        using var scanner = CreateScanner(repository, clock);
        await StageAndPublishAsync(scanner, repository);
        var before = Assert.Single(repository.PublishedFiles);
        await RewriteInPlaceAsync(path, bytes);

        clock.UtcNow = _start.AddDays(daysLater);
        var scan = await scanner.StageAsync(forceRebuild: forceRebuild, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(found, scan.HasChanges);
        var after = Assert.Single(await repository.LoadInventoryAsync(scan.GenerationId, TestContext.Current.CancellationToken));
        Assert.Equal(found, after.Sha256.Span.SequenceEqual(SHA256.HashData(bytes)));
        Assert.NotEqual(found, after.Sha256.Span.SequenceEqual(before.Sha256.Span));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(7)]
    public async Task UnchangedMetadata_ShouldVerifyEachFileOncePerCycleWhateverTheScanInterval(int intervalDays)
    {
        var contents = await WriteFontsAsync(21);
        var repository = new InMemoryFontRepository();
        var clock = new ManualClock(_start);
        using var scanner = CreateScanner(repository, clock, new FileNameIdentityProvider());
        await StageAndPublishAsync(scanner, repository);
        foreach ((var path, var bytes) in contents)
        {
            await RewriteInPlaceAsync(path, bytes);
        }

        // Every file holds content its record has not seen, so each scan that reads a file finds it changed.
        var verifications = contents.Keys.ToDictionary(path => path, _ => 0);
        for (var day = intervalDays; day <= 21; day += intervalDays)
        {
            clock.UtcNow = _start.AddDays(day);
            await StageAndPublishAsync(scanner, repository);
            Assert.All(repository.PublishedFiles, file => Assert.Equal(FontFileHealth.Healthy, file.Health));
            var found = Found(repository.PublishedFiles, contents);
            Assert.Equal(intervalDays >= 7, found.Count == contents.Count);
            foreach (var path in found)
            {
                verifications[path]++;
                await RewriteInPlaceAsync(path, contents[path]);
            }
        }

        Assert.All(verifications.Values, count => Assert.Equal(3, count));
    }

    [Fact]
    public async Task ScanThatWasNeverPublished_ShouldNotCountAsVerification()
    {
        var contents = await WriteFontsAsync(21);
        var repository = new InMemoryFontRepository();
        var clock = new ManualClock(_start);
        using var scanner = CreateScanner(repository, clock, new FileNameIdentityProvider());
        await StageAndPublishAsync(scanner, repository);
        foreach ((var path, var bytes) in contents)
        {
            await RewriteInPlaceAsync(path, bytes);
        }

        clock.UtcNow = _start.AddDays(1);
        var abandoned = await scanner.StageAsync(cancellationToken: TestContext.Current.CancellationToken);
        var foundFirst = Found(await repository.LoadInventoryAsync(abandoned.GenerationId, TestContext.Current.CancellationToken), contents);
        clock.UtcNow = _start.AddDays(2);
        var retried = await scanner.StageAsync(cancellationToken: TestContext.Current.CancellationToken);
        var foundSecond = Found(await repository.LoadInventoryAsync(retried.GenerationId, TestContext.Current.CancellationToken), contents);

        Assert.NotEmpty(foundFirst);
        Assert.All(foundFirst, path => Assert.Contains(path, foundSecond));
        Assert.True(foundSecond.Count > foundFirst.Count);
        Assert.True(foundSecond.Count < contents.Count);
    }

    [Fact]
    public async Task PublishedInventoryWithoutAScanRecord_ShouldBeVerifiedInFull()
    {
        var contents = await WriteFontsAsync(7);
        var repository = new InMemoryFontRepository();
        var clock = new ManualClock(_start);
        using var scanner = CreateScanner(repository, clock, new FileNameIdentityProvider());
        var first = await scanner.StageAsync(cancellationToken: TestContext.Current.CancellationToken);
        var copy = await repository.BeginGenerationAsync(first.Input, [], TestContext.Current.CancellationToken);
        await repository.WriteInventoryAsync(copy, [.. (await repository.LoadInventoryAsync(first.GenerationId, TestContext.Current.CancellationToken)).Select(file => file with { GenerationId = copy })], TestContext.Current.CancellationToken);
        await repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = copy, Status = AnalysisBatchStatus.Complete, SummaryJson = "{}" }, TestContext.Current.CancellationToken);
        foreach ((var path, var bytes) in contents)
        {
            await RewriteInPlaceAsync(path, bytes);
        }

        var scan = await scanner.StageAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(contents.Count, Found(await repository.LoadInventoryAsync(scan.GenerationId, TestContext.Current.CancellationToken), contents).Count);
    }

    [Fact]
    public async Task Scan_ShouldRejectContentDriftBetweenStreamedHashAndInspection()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Join(_root, "changed-twice.ttf");
        using var stream = SKTypeface.Default.OpenStream();
        using var data = SKData.Create(stream);
        var bytes = data.ToArray();
        await File.WriteAllBytesAsync(path, bytes, TestContext.Current.CancellationToken);
        var repository = new InMemoryFontRepository();
        var identity = new ConstantIdentityProvider();
        using var scanner = new FontInventoryScanner(repository,
            () => new FontDirectoryPolicyResolver(_root, null, null, false),
            identity, NullLogger<FontInventoryScanner>.Instance);
        await StageAndPublishAsync(scanner, repository);
        var published = Assert.Single(repository.PublishedFiles);
        Assert.Equal(FontFileHealth.Healthy, published.Health);

        var modified = File.GetLastWriteTimeUtc(path);
        bytes[^1] ^= 1;
        await File.WriteAllBytesAsync(path, bytes, TestContext.Current.CancellationToken);
        File.SetLastWriteTimeUtc(path, modified);
        // Reads: grouping, the opened handle, then the check after the streamed digest, before the full read.
        var identityReads = 0;
        identity.BeforeRead = () =>
        {
            if (++identityReads == 3)
            {
                bytes[^1] ^= 2;
                File.WriteAllBytes(path, bytes);
                File.SetLastWriteTimeUtc(path, modified);
            }
        };

        await Assert.ThrowsAsync<IOException>(() => scanner.StageAsync(forceRebuild: true, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UnchangedFileReplacedDuringScan_ShouldFailWithoutReadingContent()
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllBytesAsync(Path.Join(_root, "replaced.ttf"), DefaultFontBytes(), TestContext.Current.CancellationToken);
        var repository = new InMemoryFontRepository();
        var identity = new ReplacingIdentityProvider();
        using var scanner = CreateScanner(repository, new ManualClock(_start), identity);
        await StageAndPublishAsync(scanner, repository);
        var published = Assert.Single(repository.PublishedFiles);

        // Discovery still sees the original file; the check after reading its metadata sees another one.
        identity.ReplaceAfterRead = identity.Reads + 1;

        await Assert.ThrowsAsync<IOException>(() => scanner.StageAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(published.GenerationId, Assert.Single(repository.PublishedFiles).GenerationId);
    }

    [Fact]
    public async Task UnavailablePreviouslyScannedRoot_ShouldFailInsteadOfStagingAnEmptyInventory()
    {
        Directory.CreateDirectory(_root);
        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository);
        await StageAndPublishAsync(scanner, repository);
        Directory.Delete(_root);

        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => scanner.StageAsync(cancellationToken: TestContext.Current.CancellationToken));
    }
    [Fact]
    public async Task RefreshAsync_ShouldRetainTypedNameEvidenceDuringUnchangedReuse()
    {
        Directory.CreateDirectory(_root);
        using var stream = SKTypeface.Default.OpenStream();
        using var data = SKData.Create(stream);
        await File.WriteAllBytesAsync(Path.Join(_root, "named.ttf"), data.ToArray(), TestContext.Current.CancellationToken);
        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository);
        await StageAndPublishAsync(scanner, repository);
        var legacy = Assert.Single(repository.PublishedFiles);

        // The same inspector published the records, so only their missing names keep them from being reused.
        var stripped = legacy with { Faces = [.. legacy.Faces.Select(face => face with { NameRecords = [] })] };
        var incompleteGeneration = await repository.BeginGenerationAsync(CaptureInput(stripped), [], TestContext.Current.CancellationToken);
        await repository.WriteInventoryAsync(incompleteGeneration, [stripped with { GenerationId = incompleteGeneration }], TestContext.Current.CancellationToken);
        await repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = incompleteGeneration, Status = AnalysisBatchStatus.Complete, SummaryJson = "{\"faceScores\":[]}" }, TestContext.Current.CancellationToken);
        await StageAndPublishAsync(scanner, repository);
        Assert.Equal(0, repository.PerformanceSamples[^1].ReusedCount);
        await StageAndPublishAsync(scanner, repository);
        var file = Assert.Single(repository.PublishedFiles);
        Assert.True(file.Health == FontFileHealth.Healthy, file.Error);
        var face = Assert.Single(file.Faces);
        Assert.Contains(face.NameRecords, name => name.NameId == 6 && !string.IsNullOrWhiteSpace(name.Value));
        Assert.Equal(1, repository.PerformanceSamples[^1].ReusedCount);
    }

    [Fact]
    public async Task RefreshAsync_ShouldTrimTheUnreadNamesOfAReusedRecordWithoutReadingTheFileAgain()
    {
        var token = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        await File.WriteAllBytesAsync(Path.Join(_root, "named.ttf"), DefaultFontBytes(), token);
        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository);
        await StageAndPublishAsync(scanner, repository);
        var current = Assert.Single(repository.PublishedFiles);
        Assert.All(current.Faces.SelectMany(face => face.NameRecords), name => Assert.True(InventoryNameRecords.IsKept(name.NameId), $"Name ID {name.NameId}"));

        // A generation the same inspector published while the inventory kept the whole name table.
        OpenTypeNameRecord[] unread = [new(3, 1, 0x409, 0, "Copyright"), new(3, 1, 0x409, 13, "License"), new(3, 1, 0x409, 256, "Instance")];
        var whole = current with { Faces = [.. current.Faces.Select(face => face with { NameRecords = [unread[0], .. face.NameRecords, .. unread[1..]] })] };
        var earlier = await repository.BeginGenerationAsync(CaptureInput(whole), [], token);
        await repository.WriteInventoryAsync(earlier, [whole with { GenerationId = earlier }], token);
        await repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = earlier, Status = AnalysisBatchStatus.Complete, SummaryJson = "{\"faceScores\":[]}" }, token);

        var scan = await scanner.StageAsync(cancellationToken: token);
        await repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = scan.GenerationId, Status = AnalysisBatchStatus.Complete, SummaryJson = "{}" }, token);

        Assert.Equal(["files-changed"], scan.ChangeReasons);
        Assert.Equal(1, repository.PerformanceSamples[^1].ReusedCount);
        var file = Assert.Single(repository.PublishedFiles);
        Assert.Equal(scan.GenerationId, file.GenerationId);
        Assert.Equal(current.Faces.Count, file.Faces.Count);
        for (var index = 0; index < file.Faces.Count; index++)
        {
            Assert.Equal(current.Faces[index].NameRecords, file.Faces[index].NameRecords);
        }
    }

    [Fact]
    public async Task RefreshAsync_ShouldPublishTheAxesAndNamedInstancesOfAVariableFont()
    {
        var token = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        await File.WriteAllBytesAsync(
            Path.Join(_root, "variable.ttf"),
            Fixtures.VariableFontFixture.Create(
                [new("wght", 100, 400, 900)],
                [new(257, [700])],
                Fixtures.VariableFontFixture.English(1, "Example"),
                Fixtures.VariableFontFixture.English(2, "Regular"),
                Fixtures.VariableFontFixture.English(257, "Bold")),
            token);

        // Two axes with one tag cannot be pinned one by one, so that font is published as static.
        await File.WriteAllBytesAsync(
            Path.Join(_root, "repeated.ttf"),
            Fixtures.VariableFontFixture.Create(
                [new("wght", 100, 400, 900), new("wght", 100, 400, 900)],
                [new(257, [700, 700])],
                Fixtures.VariableFontFixture.English(1, "Repeated"),
                Fixtures.VariableFontFixture.English(2, "Regular"),
                Fixtures.VariableFontFixture.English(257, "Bold")),
            token);
        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository);

        await StageAndPublishAsync(scanner, repository);

        var faces = await repository.LoadPublishedRuntimeFacesAsync(token);
        var variable = Assert.Single(faces, face => face.FamilyName == "Example");
        Assert.Equal([OpenTypeTag.FromString("wght")], variable.VariationAxes.Select(axis => axis.Tag));
        Assert.Equal(("Example Bold", 700), (Assert.Single(variable.NamedInstances).FullName, variable.NamedInstances[0].Weight));
        var repeated = Assert.Single(faces, face => face.FamilyName == "Repeated");
        Assert.Empty(repeated.VariationAxes);
        Assert.Empty(repeated.NamedInstances);
    }

    [Fact]
    public async Task RefreshAsync_ShouldReinspectRecordsWrittenByAnOlderInspector()
    {
        Directory.CreateDirectory(_root);
        using var stream = SKTypeface.Default.OpenStream();
        using var data = SKData.Create(stream);
        await File.WriteAllBytesAsync(Path.Join(_root, "older.ttf"), data.ToArray(), TestContext.Current.CancellationToken);
        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository);
        var first = await scanner.StageAsync(cancellationToken: TestContext.Current.CancellationToken);
        var older = await repository.BeginGenerationAsync(first.Input with { InspectionVersion = FontFaceInspector.InspectionVersion - 1 }, [], TestContext.Current.CancellationToken);
        await repository.WriteInventoryAsync(older, [.. (await repository.LoadInventoryAsync(first.GenerationId, TestContext.Current.CancellationToken)).Select(file => file with { GenerationId = older })], TestContext.Current.CancellationToken);
        await repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = older, Status = AnalysisBatchStatus.Complete, SummaryJson = "{}" }, TestContext.Current.CancellationToken);

        var reinspected = await scanner.StageAsync(cancellationToken: TestContext.Current.CancellationToken);

        // Identical evidence still makes a new generation, so the next scan finds the current version and reuses it.
        Assert.Equal(0, repository.PerformanceSamples[^1].ReusedCount);
        Assert.True(reinspected.HasChanges);
        Assert.Contains("inspection-version-changed", FontInventoryInputComparer.GetChangeReasons(first.Input with { InspectionVersion = 1 }, reinspected.Input));
        await repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = reinspected.GenerationId, Status = AnalysisBatchStatus.Complete, SummaryJson = "{}" }, TestContext.Current.CancellationToken);
        await scanner.StageAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, repository.PerformanceSamples[^1].ReusedCount);
    }

    [Fact]
    public async Task RefreshAsync_ShouldReinspectCollectionsTheBaseVersionRefusedOnlyOnMacOS()
    {
        // On macOS the base version refused every collection Face past the first, because Skia could not open it there.
        var token = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        var collection = Fixtures.TestFontBuilder.Collection(Fixtures.GeneratedAnalysisFont.Create(), DefaultFontBytes());
        await File.WriteAllBytesAsync(Path.Join(_root, "pair.ttc"), collection, token);
        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository);
        var first = await scanner.StageAsync(cancellationToken: token);
        var older = await repository.BeginGenerationAsync(first.Input with { InspectionVersion = FontFaceInspector.BaseInspectionVersion }, [], token);
        var refused = (await repository.LoadInventoryAsync(first.GenerationId, token)).Select(file => file with
        {
            GenerationId = older,
            Health = FontFileHealth.Unclassifiable,
            Error = "1 of 2 Faces could not be classified. Face 1: Skia could not open the parsed physical Face.",
            Faces = [file.Faces[0]]
        });
        await repository.WriteInventoryAsync(older, [.. refused], token);
        await repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = older, Status = AnalysisBatchStatus.Complete, SummaryJson = "{}" }, token);

        await StageAndPublishAsync(scanner, repository);

        var record = Assert.Single(repository.PublishedFiles);
        if (OperatingSystem.IsMacOS())
        {
            Assert.Equal(FontFileHealth.Healthy, record.Health);
            Assert.Equal([0, 1], record.Faces.Select(face => face.FaceIndex));
        }
        else
        {
            // Windows and Linux inspected collections correctly all along, so their records are reused as they are.
            Assert.Equal(FontFileHealth.Unclassifiable, record.Health);
            Assert.Equal(0, Assert.Single(record.Faces).FaceIndex);
        }
    }

    [Fact]
    public async Task RefreshAsync_ShouldReinspectIncompleteCoverageBeforeReuse()
    {
        Directory.CreateDirectory(_root);
        using var stream = SKTypeface.Default.OpenStream();
        using var data = SKData.Create(stream);
        await File.WriteAllBytesAsync(Path.Join(_root, "coverage.ttf"), data.ToArray(), TestContext.Current.CancellationToken);
        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository);
        await StageAndPublishAsync(scanner, repository);
        var initial = Assert.Single(repository.PublishedFiles);
        Assert.NotEmpty(Assert.Single(initial.Faces).UnicodeCoverage);

        var incompleteGeneration = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], CancellationToken.None);
        await repository.WriteInventoryAsync(
            incompleteGeneration,
            [initial with { GenerationId = incompleteGeneration, Faces = [.. initial.Faces.Select(face => face with { UnicodeCoverage = [] })] }],
            CancellationToken.None);
        await repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = incompleteGeneration, Status = AnalysisBatchStatus.Complete, SummaryJson = "{\"faceScores\":[]}" }, CancellationToken.None);

        await StageAndPublishAsync(scanner, repository);
        Assert.Equal(0, repository.PerformanceSamples[^1].ReusedCount);
        Assert.NotEmpty(Assert.Single(Assert.Single(repository.PublishedFiles).Faces).UnicodeCoverage);

        await StageAndPublishAsync(scanner, repository);
        Assert.Equal(1, repository.PerformanceSamples[^1].ReusedCount);
    }

    [Fact]
    public async Task RefreshAsync_ShouldDiscoverOtcAndPublishUnclassifiableTerminalRecord()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Join(_root, "broken.otc");
        await File.WriteAllBytesAsync(path, [1, 2, 3, 4], TestContext.Current.CancellationToken);
        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository);

        await StageAndPublishAsync(scanner, repository);

        var record = Assert.Single(repository.PublishedFiles);
        Assert.Equal(path, record.Path);
        Assert.Equal(FontFileHealth.Unclassifiable, record.Health);
    }

    [Fact]
    public async Task RefreshAsync_ShouldReadMacFontSuitcasesThroughTheirSfntResourcesWhateverTheirExtension()
    {
        Directory.CreateDirectory(_root);
        var generated = Fixtures.GeneratedAnalysisFont.Create();
        var system = DefaultFontBytes();
        var files = new Dictionary<string, byte[]>
        {
            ["two.ttm"] = Fixtures.MacSuitcaseBuilder.Build(("sfnt", 9, generated), ("FOND", 1, [0]), ("sfnt", 3, system)),
            ["one.dfont"] = Fixtures.MacSuitcaseBuilder.Build(("sfnt", 1, generated)),
            ["renamed.ttf"] = Fixtures.MacSuitcaseBuilder.Build(("sfnt", 1, system)),
            ["bitmaps.ttm"] = Fixtures.MacSuitcaseBuilder.Build(("NFNT", 1, generated)),
            ["unlisted.suit"] = Fixtures.MacSuitcaseBuilder.Build(("sfnt", 1, generated)),
        };
        foreach (var (name, data) in files)
        {
            await File.WriteAllBytesAsync(Path.Join(_root, name), data, TestContext.Current.CancellationToken);
        }

        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository);
        await StageAndPublishAsync(scanner, repository);

        var records = repository.PublishedFiles.ToDictionary(file => Path.GetFileName(file.Path), StringComparer.Ordinal);
        Assert.Equal(["bitmaps.ttm", "one.dfont", "renamed.ttf", "two.ttm"], records.Keys.Order(StringComparer.Ordinal));
        Assert.All(records, pair => Assert.Equal(SHA256.HashData(files[pair.Key]), pair.Value.Sha256.ToArray()));
        Assert.All(["two.ttm", "one.dfont", "renamed.ttf"], name => Assert.Equal(FontFileHealth.Healthy, records[name].Health));
        string Family(byte[] font) => FontFaceInspector.Inspect(OpenTypeFontReader.Read(font).Faces[0]).FamilyName;

        // The Faces follow the resource IDs, as FreeType numbers them.
        Assert.Equal([Family(system), Family(generated)], records["two.ttm"].Faces.OrderBy(face => face.FaceIndex).Select(face => face.FamilyName));
        Assert.Equal(Family(generated), Assert.Single(records["one.dfont"].Faces).FamilyName);
        Assert.Equal(Family(system), Assert.Single(records["renamed.ttf"].Faces).FamilyName);
        Assert.Equal(FontFileHealth.Unclassifiable, records["bitmaps.ttm"].Health);
        Assert.Equal("The Mac font suitcase holds no sfnt (TrueType) resource that can be read.", records["bitmaps.ttm"].Error);
    }

    [Fact]
    public async Task RefreshAsync_ShouldReuseAnUnchangedUnclassifiableFileUntilItIsDue()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Join(_root, "unchanged.ttf");
        await File.WriteAllBytesAsync(path, [1, 2, 3, 4], TestContext.Current.CancellationToken);
        var repository = new InMemoryFontRepository();
        var clock = new ManualClock(_start);
        using var scanner = CreateScanner(repository, clock, new FileNameIdentityProvider());
        await StageAndPublishAsync(scanner, repository);
        var first = Assert.Single(repository.PublishedFiles);
        Assert.Equal(FontFileHealth.Unclassifiable, first.Health);
        Assert.Equal(SHA256.HashData([1, 2, 3, 4]), first.Sha256.ToArray());

        clock.UtcNow = _start.AddHours(1);
        var unchanged = await scanner.StageAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(unchanged.HasChanges);
        Assert.Equal(1, repository.PerformanceSamples[^1].ReusedCount);

        // The content is still judged once per cycle, as a healthy file's is.
        await RewriteInPlaceAsync(path, [1, 2, 3, 4]);
        clock.UtcNow = _start.AddDays(7);
        var due = await scanner.StageAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(0, repository.PerformanceSamples[^1].ReusedCount);
        Assert.Equal(SHA256.HashData([1, 2, 3, 5]), Assert.Single(await repository.LoadInventoryAsync(due.GenerationId, TestContext.Current.CancellationToken)).Sha256.ToArray());
    }

    [Fact]
    public async Task RefreshAsync_ShouldStoreHardLinkedPathsAsOnePhysicalRecordWithAliases()
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllBytesAsync(Path.Join(_root, "first.ttf"), [1, 2, 3, 4], TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(Path.Join(_root, "second.ttf"), [1, 2, 3, 4], TestContext.Current.CancellationToken);
        var repository = new InMemoryFontRepository();
        using var scanner = new FontInventoryScanner(
            repository,
            () => new FontDirectoryPolicyResolver(_root, null, null, includePlatformDefaults: false),
            new ConstantIdentityProvider(),
            NullLogger<FontInventoryScanner>.Instance);

        await StageAndPublishAsync(scanner, repository);

        var physicalFile = Assert.Single(repository.PublishedFiles);
        Assert.Single(physicalFile.PathAliases);
    }

    [Fact]
    public async Task StageAsync_ShouldStopWhenCancelledWhileObservingFiles()
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllBytesAsync(Path.Join(_root, "broken.ttf"), [1, 2, 3, 4], TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(Path.Join(_root, "another.ttf"), [1, 2, 3, 4], TestContext.Current.CancellationToken);
        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var progress = new InlineProgress<double>(value =>
        {
            if (value > 5)
            {
                cancellation.Cancel();
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scanner.StageAsync(progress, cancellationToken: cancellation.Token));
    }

    [Fact]
    public async Task SymlinkedFile_ShouldBeDescribedByItsTargetSoATargetChangeIsSeen()
    {
        var token = TestContext.Current.CancellationToken;
        var fonts = Path.Join(_root, "fonts");
        var store = Path.Join(_root, "store");
        Directory.CreateDirectory(fonts);
        Directory.CreateDirectory(store);
        var target = Path.Join(store, "real.ttf");
        var bytes = DefaultFontBytes();
        await File.WriteAllBytesAsync(target, bytes, token);
        var link = Path.Join(fonts, "link.ttf");
        SymbolicLinks.CreateOrSkip(link, target, directory: false);
        var repository = new InMemoryFontRepository();
        var clock = new ManualClock(_start);
        using var scanner = CreateScanner(repository, clock, new PlatformPhysicalFileIdentityProvider(), fonts);
        await StageAndPublishAsync(scanner, repository);

        var record = Assert.Single(repository.PublishedFiles);
        Assert.Equal(link, record.Path);
        Assert.Equal(FontFileHealth.Healthy, record.Health);
        Assert.Equal(FontLinkKind.SymbolicOrReparsePoint, record.LinkKind);
        Assert.Equal(bytes.Length, record.Size);
        Assert.Equal(File.GetLastWriteTimeUtc(target), record.ModifiedUtc.UtcDateTime);

        // The link itself is untouched, and no verification group is due within the hour.
        await File.WriteAllBytesAsync(target, [1, 2, 3, 4], token);
        clock.UtcNow = _start.AddHours(1);
        var scan = await scanner.StageAsync(cancellationToken: token);

        var changed = Assert.Single(await repository.LoadInventoryAsync(scan.GenerationId, token));
        Assert.Equal(FontFileHealth.Unclassifiable, changed.Health);
        Assert.Equal(4, changed.Size);
    }

    [Fact]
    public async Task UnreadableFile_ShouldBeUnclassifiableAndTriedAgainWithoutStoppingTheScan()
    {
        var token = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        await File.WriteAllBytesAsync(Path.Join(_root, "good.ttf"), DefaultFontBytes(), token);
        var denied = Path.Join(_root, "denied.ttf");
        await File.WriteAllBytesAsync(denied, DefaultFontBytes(), token);
        DenyAccessOrSkip(denied);
        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository);

        await StageAndPublishAsync(scanner, repository);

        var record = Assert.Single(repository.PublishedFiles, file => file.Path == denied);
        Assert.Equal(FontFileHealth.Unclassifiable, record.Health);
        Assert.Empty(record.Faces);
        Assert.True(record.Sha256.IsEmpty);
        Assert.StartsWith("The font file could not be read: ", record.Error, StringComparison.Ordinal);
        Assert.Equal(FontFileHealth.Healthy, Assert.Single(repository.PublishedFiles, file => file.Path != denied).Health);

        await scanner.StageAsync(cancellationToken: token);
        Assert.Equal(1, repository.PerformanceSamples[^1].ReusedCount);
    }

    [Fact]
    public async Task HealthyFile_ShouldKeepItsRecordWhileHeldByAnotherProcessButNotWhenAccessIsDenied()
    {
        var token = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        var path = Path.Join(_root, "held.ttf");
        await File.WriteAllBytesAsync(path, DefaultFontBytes(), token);
        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository);
        await StageAndPublishAsync(scanner, repository);
        var published = Assert.Single(repository.PublishedFiles);

        // Windows refuses a second open as a sharing violation; .NET reports a held advisory lock the same way on Unix.
        FontInventoryScanResult held;
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            held = await scanner.StageAsync(forceRebuild: true, cancellationToken: token);
        }

        var kept = Assert.Single(await repository.LoadInventoryAsync(held.GenerationId, token));
        Assert.Equal(FontFileHealth.Healthy, kept.Health);
        Assert.Equal(published.Sha256.ToArray(), kept.Sha256.ToArray());
        Assert.Equal(published.Faces.Count, kept.Faces.Count);

        DenyAccessOrSkip(path);
        var denied = await scanner.StageAsync(forceRebuild: true, cancellationToken: token);
        Assert.Equal(FontFileHealth.Unclassifiable, Assert.Single(await repository.LoadInventoryAsync(denied.GenerationId, token)).Health);
    }

    [Fact]
    public async Task UnreadableFolder_ShouldBeSkippedWhileItsPublishedFontsAreKeptUntilARebuild()
    {
        var token = TestContext.Current.CancellationToken;
        var readable = Path.Join(_root, "readable");
        var hidden = Path.Join(_root, "hidden");
        Directory.CreateDirectory(readable);
        Directory.CreateDirectory(hidden);
        await File.WriteAllBytesAsync(Path.Join(readable, "a.ttf"), DefaultFontBytes(), token);
        var kept = Path.Join(hidden, "b.ttf");
        await File.WriteAllBytesAsync(kept, DefaultFontBytes(), token);
        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository);
        await StageAndPublishAsync(scanner, repository);
        var published = Assert.Single(repository.PublishedFiles, file => file.Path == kept);

        DenyAccessOrSkip(hidden);
        var scan = await scanner.StageAsync(cancellationToken: token);

        var files = await repository.LoadInventoryAsync(scan.GenerationId, token);
        Assert.Equal(2, files.Count);
        var carried = Assert.Single(files, file => file.Path == kept);
        Assert.Equal(FontFileHealth.Healthy, carried.Health);
        Assert.Equal(published.Sha256.ToArray(), carried.Sha256.ToArray());
        await scanner.ValidatePublicationInputsAsync(scan, token);

        // A rebuild keeps nothing it could not read.
        var rebuilt = await scanner.StageAsync(forceRebuild: true, cancellationToken: token);
        Assert.DoesNotContain(await repository.LoadInventoryAsync(rebuilt.GenerationId, token), file => file.Path == kept);
        await scanner.ValidatePublicationInputsAsync(rebuilt, token);

        // Once the folder can be read again, the kept record no longer stands for what is there.
        RestoreAccess(hidden);
        await Assert.ThrowsAsync<InvalidOperationException>(() => scanner.ValidatePublicationInputsAsync(scan, token));
    }

    [Fact]
    public async Task FolderLinkWhoseTargetIsGone_ShouldStopTheScanUnlessRebuilt()
    {
        var token = TestContext.Current.CancellationToken;
        var fonts = Path.Join(_root, "fonts");
        var share = Path.Join(_root, "share");
        Directory.CreateDirectory(fonts);
        Directory.CreateDirectory(share);
        await File.WriteAllBytesAsync(Path.Join(fonts, "a.ttf"), DefaultFontBytes(), token);
        await File.WriteAllBytesAsync(Path.Join(share, "b.ttf"), DefaultFontBytes(), token);
        var link = Path.Join(fonts, "share");
        SymbolicLinks.CreateOrSkip(link, share, directory: true);
        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository, TimeProvider.System, root: fonts);
        await StageAndPublishAsync(scanner, repository);
        Assert.Equal(2, repository.PublishedFiles.Count);

        // An unmounted share leaves the link behind with nothing at its target; Unix lists such a link as a file.
        Directory.Delete(share, recursive: true);
        var exception = await Assert.ThrowsAsync<IOException>(() => scanner.StageAsync(cancellationToken: token));
        Assert.Contains(link, exception.Message, StringComparison.Ordinal);
        Assert.Contains("no longer leads to a folder", exception.Message, StringComparison.Ordinal);
        Assert.Equal(2, repository.PublishedFiles.Count);

        var rebuilt = await scanner.StageAsync(forceRebuild: true, cancellationToken: token);
        Assert.Equal(Path.Join(fonts, "a.ttf"), Assert.Single(await repository.LoadInventoryAsync(rebuilt.GenerationId, token)).Path);
    }

    [Fact]
    public async Task FolderLinkWhoseTargetGoesAfterItIsListed_ShouldStopTheScanLikeADanglingJunction()
    {
        // Windows lists a junction whose target is gone as a folder, and only listing the junction itself fails. A
        // link whose target goes between the two listings fails the same way here.
        var token = TestContext.Current.CancellationToken;
        var fonts = Path.Join(_root, "fonts");
        var share = Path.Join(_root, "share");
        Directory.CreateDirectory(fonts);
        Directory.CreateDirectory(share);
        await File.WriteAllBytesAsync(Path.Join(fonts, "a.ttf"), DefaultFontBytes(), token);
        await File.WriteAllBytesAsync(Path.Join(share, "b.ttf"), DefaultFontBytes(), token);
        var link = Path.Join(fonts, "share");
        SymbolicLinks.CreateOrSkip(link, share, directory: true);
        var repository = new InMemoryFontRepository();
        var unmount = false;
        using var scanner = new FontInventoryScanner(
            repository,
            () => new FontDirectoryPolicyResolver(fonts, null, null, includePlatformDefaults: false),
            new PathPhysicalFileIdentityProvider(),
            NullLogger<FontInventoryScanner>.Instance)
        {
            BeforeListingDirectory = directory =>
            {
                if (unmount && directory == link && Directory.Exists(share))
                {
                    Directory.Delete(share, recursive: true);
                }
            }
        };
        await StageAndPublishAsync(scanner, repository);
        Assert.Equal(2, repository.PublishedFiles.Count);

        unmount = true;
        var exception = await Assert.ThrowsAsync<IOException>(() => scanner.StageAsync(cancellationToken: token));
        Assert.Contains(link, exception.Message, StringComparison.Ordinal);

        // A rebuild drops the fonts instead of keeping them as if the folder were only unreadable.
        var rebuilt = await scanner.StageAsync(forceRebuild: true, cancellationToken: token);
        Assert.Single(await repository.LoadInventoryAsync(rebuilt.GenerationId, token));
    }

    [Fact]
    public async Task FolderRemovedAfterItsParentIsListed_ShouldLoseItsFontsRatherThanKeepThem()
    {
        var token = TestContext.Current.CancellationToken;
        var removed = Path.Join(_root, "removed");
        Directory.CreateDirectory(removed);
        await File.WriteAllBytesAsync(Path.Join(_root, "a.ttf"), DefaultFontBytes(), token);
        await File.WriteAllBytesAsync(Path.Join(removed, "b.ttf"), DefaultFontBytes(), token);
        var repository = new InMemoryFontRepository();
        var remove = false;
        using var scanner = new FontInventoryScanner(
            repository,
            () => new FontDirectoryPolicyResolver(_root, null, null, includePlatformDefaults: false),
            new PathPhysicalFileIdentityProvider(),
            NullLogger<FontInventoryScanner>.Instance)
        {
            BeforeListingDirectory = directory =>
            {
                if (remove && directory == removed && Directory.Exists(removed))
                {
                    Directory.Delete(removed, recursive: true);
                }
            }
        };
        await StageAndPublishAsync(scanner, repository);
        Assert.Equal(2, repository.PublishedFiles.Count);

        remove = true;
        var scan = await scanner.StageAsync(cancellationToken: token);

        Assert.Equal(Path.Join(_root, "a.ttf"), Assert.Single(await repository.LoadInventoryAsync(scan.GenerationId, token)).Path);
        await scanner.ValidatePublicationInputsAsync(scan, token);
    }

    [Fact]
    public async Task DirectoryLinks_ShouldBeListedOnceKeepingRealPathsAndTrueHardLinks()
    {
        var token = TestContext.Current.CancellationToken;
        var fonts = Path.Join(_root, "fonts");
        var real = Path.Join(fonts, "real");
        var outside = Path.Join(_root, "outside");
        Directory.CreateDirectory(real);
        Directory.CreateDirectory(outside);
        var first = Path.Join(real, "a.ttf");
        await File.WriteAllBytesAsync(first, DefaultFontBytes(), token);
        var second = Path.Join(real, "b.ttf");
        PhysicalFileIdentityProviderTests.CreateHardLink(second, first);
        PhysicalFileIdentityProviderTests.CreateHardLink(Path.Join(outside, "c.ttf"), first);

        // A link back up the tree and a second way into a listed folder add nothing; a folder reachable only through a
        // link adds the hard link it holds.
        SymbolicLinks.CreateOrSkip(Path.Join(real, "loop"), fonts, directory: true);
        SymbolicLinks.CreateOrSkip(Path.Join(fonts, "alias"), real, directory: true);
        SymbolicLinks.CreateOrSkip(Path.Join(fonts, "external"), outside, directory: true);
        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository, TimeProvider.System, new PlatformPhysicalFileIdentityProvider(), fonts);

        await StageAndPublishAsync(scanner, repository);

        var record = Assert.Single(repository.PublishedFiles);
        Assert.Equal(first, record.Path);
        Assert.Equal([Path.Join(fonts, "external", "c.ttf"), second], record.PathAliases);
    }

    [Fact]
    public async Task CollectionWithAnUnclassifiableFace_ShouldKeepItsOtherFacesButStayUnclassifiable()
    {
        var token = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        var bad = Fixtures.TestFontBuilder.Sfnt().WithName("Broken").WithHead(0).Build();
        await File.WriteAllBytesAsync(Path.Join(_root, "pair.ttc"), Fixtures.TestFontBuilder.Collection(DefaultFontBytes(), bad), token);
        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository);

        await StageAndPublishAsync(scanner, repository);

        // The runtime can use Face 0, while maintenance, which only moves healthy files, leaves the file alone.
        var record = Assert.Single(repository.PublishedFiles);
        Assert.Equal(FontFileHealth.Unclassifiable, record.Health);
        Assert.Equal(0, Assert.Single(record.Faces).FaceIndex);
        Assert.StartsWith("1 of 2 Faces could not be classified. Face 1: ", record.Error, StringComparison.Ordinal);
        Assert.Equal(SHA256.HashSizeInBytes, record.Sha256.Length);
    }

    [Fact]
    public async Task HealthyCollection_ShouldPublishEveryFaceAsTheSameFaceOnItsOwn()
    {
        // Skia's macOS backend opens no collection index above 0 by itself.
        var token = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        var alone = DefaultFontBytes();
        var collection = Fixtures.TestFontBuilder.Collection(Fixtures.GeneratedAnalysisFont.Create(), alone);
        await File.WriteAllBytesAsync(Path.Join(_root, "pair.ttc"), collection, token);
        await File.WriteAllBytesAsync(Path.Join(_root, "alone.ttf"), alone, token);
        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository);

        await StageAndPublishAsync(scanner, repository);

        var pair = Assert.Single(repository.PublishedFiles, file => Path.GetFileName(file.Path) == "pair.ttc");
        var onItsOwn = Assert.Single(Assert.Single(repository.PublishedFiles, file => Path.GetFileName(file.Path) == "alone.ttf").Faces);
        Assert.Equal(FontFileHealth.Healthy, pair.Health);
        Assert.Null(pair.Error);
        Assert.Equal([0, 1], pair.Faces.Select(face => face.FaceIndex));
        var face = pair.Faces[1];
        Assert.NotEqual(onItsOwn.FamilyName, pair.Faces[0].FamilyName);
        Assert.Equal(onItsOwn.StrictFingerprint.ToArray(), face.StrictFingerprint.ToArray());
        Assert.Equal(onItsOwn.FamilyName, face.FamilyName);
        Assert.Equal(onItsOwn.StyleName, face.StyleName);
        Assert.Equal(onItsOwn.Names, face.Names);
        Assert.Equal(onItsOwn.NameRecords, face.NameRecords);
        Assert.Equal(onItsOwn.UnicodeCoverage, face.UnicodeCoverage);
        Assert.Equal((onItsOwn.Weight, onItsOwn.Width, onItsOwn.IsItalic, onItsOwn.UnitsPerEm), (face.Weight, face.Width, face.IsItalic, face.UnitsPerEm));

        // HarfBuzz, which subsets for subtitles, takes the same Face out of the collection by its index.
        var scalar = face.UnicodeCoverage.SelectMany(range => new[] { range.Start, range.End })
            .First(value => !pair.Faces[0].UnicodeCoverage.Any(range => range.Start <= value && value <= range.End));
        var subset = Jellyfin.Plugin.AssSubsetter.Native.HarfBuzzSubsetNative.SubsetFont(collection, 1, [scalar], NullLogger.Instance);
        var renamed = FontNameRewriter.RenameFontFamily(Assert.IsType<byte[]>(subset), "Collection Probe");
        var subsetFace = FontFaceInspector.Inspect(OpenTypeFontReader.Read(Assert.IsType<byte[]>(renamed)).Faces[0]);
        Assert.True(subsetFace.IsClassifiable, subsetFace.Error);
        Assert.Contains(scalar, subsetFace.UnicodeMappings.Keys);
        Assert.Equal(face.UnitsPerEm, subsetFace.UnitsPerEm);
    }

    [Fact]
    public async Task RemovedBuiltInRoot_ShouldStopTheScanUntilARebuild()
    {
        var token = TestContext.Current.CancellationToken;
        await WriteFontsAsync(1);
        var builtIn = Path.Join(_root, "..", Path.GetFileName(_root) + "-built-in");
        Directory.CreateDirectory(builtIn);
        try
        {
            await File.WriteAllBytesAsync(Path.Join(builtIn, "system.ttf"), DefaultFontBytes(), token);
            var repository = new InMemoryFontRepository();
            using var scanner = new FontInventoryScanner(
                repository,
                () => new FontDirectoryPolicyResolver(_root, builtIn, null, includePlatformDefaults: false),
                new PathPhysicalFileIdentityProvider(),
                NullLogger<FontInventoryScanner>.Instance);
            await StageAndPublishAsync(scanner, repository);
            Directory.Delete(builtIn, recursive: true);

            await Assert.ThrowsAsync<DirectoryNotFoundException>(() => scanner.StageAsync(cancellationToken: token));
            var rebuilt = await scanner.StageAsync(forceRebuild: true, cancellationToken: token);

            Assert.Single(await repository.LoadInventoryAsync(rebuilt.GenerationId, token));
        }
        finally
        {
            if (Directory.Exists(builtIn))
            {
                Directory.Delete(builtIn, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ChangedPreferredFolder_ShouldReachTheFacesOfUnchangedFiles()
    {
        await WriteFontsAsync(1);
        var repository = new InMemoryFontRepository();
        string? preferred = null;
        using var scanner = new FontInventoryScanner(
            repository,
            () => new FontDirectoryPolicyResolver(_root, null, preferred, includePlatformDefaults: false),
            new PathPhysicalFileIdentityProvider(),
            NullLogger<FontInventoryScanner>.Instance);
        await StageAndPublishAsync(scanner, repository);
        Assert.False(Assert.Single(Assert.Single(repository.PublishedFiles).Faces).IsRuntimePreferred);

        preferred = _root;
        await StageAndPublishAsync(scanner, repository);
        Assert.Equal(1, repository.PerformanceSamples[^1].ReusedCount);
        Assert.True(Assert.Single(Assert.Single(repository.PublishedFiles).Faces).IsRuntimePreferred);

        preferred = null;
        await StageAndPublishAsync(scanner, repository);
        Assert.False(Assert.Single(Assert.Single(repository.PublishedFiles).Faces).IsRuntimePreferred);
    }

    [Fact]
    public async Task RootThatLostEveryFont_ShouldStopTheScanUnlessRebuiltOrRemoved()
    {
        var token = TestContext.Current.CancellationToken;
        var first = Path.Join(_root, "first");
        var second = Path.Join(_root, "second");
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(second);
        await File.WriteAllBytesAsync(Path.Join(first, "a.ttf"), DefaultFontBytes(), token);
        var mounted = Path.Join(second, "b.ttf");
        await File.WriteAllBytesAsync(mounted, DefaultFontBytes(), token);
        var roots = first + ";" + second;
        var repository = new InMemoryFontRepository();
        using var scanner = new FontInventoryScanner(
            repository,
            () => new FontDirectoryPolicyResolver(roots, null, null, includePlatformDefaults: false),
            new PathPhysicalFileIdentityProvider(),
            NullLogger<FontInventoryScanner>.Instance);
        await StageAndPublishAsync(scanner, repository);

        // An unmounted share or an empty bind mount leaves an empty folder behind.
        File.Delete(mounted);
        var exception = await Assert.ThrowsAsync<IOException>(() => scanner.StageAsync(cancellationToken: token));
        Assert.Contains("now holds no fonts", exception.Message, StringComparison.Ordinal);
        Assert.Equal(2, repository.PublishedFiles.Count);

        var rebuilt = await scanner.StageAsync(forceRebuild: true, cancellationToken: token);
        Assert.Single(await repository.LoadInventoryAsync(rebuilt.GenerationId, token));

        roots = first;
        var removed = await scanner.StageAsync(cancellationToken: token);
        Assert.Single(await repository.LoadInventoryAsync(removed.GenerationId, token));
    }

    // btrfs, ZFS, overlay and network mounts can get another device number each time they are mounted.
    [Fact]
    public async Task RemountUnderAnotherDeviceNumber_ShouldKeepTheInventoryAndTheIdentitiesItStores()
    {
        var token = TestContext.Current.CancellationToken;
        var contents = await WriteFontsAsync(3);
        var paths = contents.Keys.Order(StringComparer.Ordinal).ToArray();
        var devices = paths.ToDictionary(path => path, _ => 1);
        var identity = new DeviceIdentityProvider(path => $"unix:00000000:{devices[path]:x8}:{Array.IndexOf(paths, path):x16}");
        var clock = new ManualClock(_start);
        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository, clock, identity);
        await StageAndPublishAsync(scanner, repository);
        var stored = repository.PublishedFiles.ToDictionary(file => file.Path, file => file.PhysicalIdentity);

        foreach (var path in paths)
        {
            devices[path] = 2;
        }

        var remounted = await scanner.StageAsync(cancellationToken: token);

        Assert.False(remounted.HasChanges);
        Assert.Equal(3, repository.PerformanceSamples[^1].ReusedCount);
        await scanner.ValidatePublicationInputsAsync(remounted, token);

        // A font added later is stored under the new number, and the others keep theirs.
        var added = Path.Join(_root, "added.ttf");
        paths = [.. paths, added];
        devices[added] = 2;
        await File.WriteAllBytesAsync(added, DefaultFontBytes(), token);
        await StageAndPublishAsync(scanner, repository);

        Assert.Equal(4, repository.PublishedFiles.Count);
        Assert.All(stored, pair => Assert.Equal(pair.Value, Assert.Single(repository.PublishedFiles, file => file.Path == pair.Key).PhysicalIdentity));
        Assert.Equal(identity.GetIdentity(added), Assert.Single(repository.PublishedFiles, file => file.Path == added).PhysicalIdentity);
    }

    [Fact]
    public async Task FileSystemsThatSwapTheirDeviceNumbers_ShouldKeepEachFilesOwnContent()
    {
        var token = TestContext.Current.CancellationToken;
        var contents = await WriteFontsAsync(2);
        var paths = contents.Keys.Order(StringComparer.Ordinal).ToArray();
        contents[paths[1]][^1]++;
        await File.WriteAllBytesAsync(paths[1], contents[paths[1]], token);
        File.SetLastWriteTimeUtc(paths[1], File.GetLastWriteTimeUtc(paths[0]));
        var swapped = false;
        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository, new ManualClock(_start), new DeviceIdentityProvider(path => $"mac:{((path == paths[0]) == swapped ? 2 : 1):x8}:{7:x16}"));
        await StageAndPublishAsync(scanner, repository);

        swapped = true;
        await StageAndPublishAsync(scanner, repository);

        Assert.Equal(2, repository.PublishedFiles.DistinctBy(file => file.PhysicalIdentity).Count());
        Assert.Equal(2, Found(repository.PublishedFiles, contents).Count);
    }

    [Fact]
    public async Task RootThatLostEveryFontButOneSharedWithAnother_ShouldStopTheScan()
    {
        var token = TestContext.Current.CancellationToken;
        var first = Path.Join(_root, "first");
        var second = Path.Join(_root, "second");
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(second);
        var shared = Path.Join(first, "shared.ttf");
        await File.WriteAllBytesAsync(shared, DefaultFontBytes(), token);
        await File.WriteAllBytesAsync(Path.Join(second, "own.ttf"), DefaultFontBytes(), token);
        PhysicalFileIdentityProviderTests.CreateHardLink(Path.Join(second, "shared.ttf"), shared);
        var repository = new InMemoryFontRepository();
        using var scanner = new FontInventoryScanner(
            repository,
            () => new FontDirectoryPolicyResolver(first + ";" + second, null, null, includePlatformDefaults: false),
            new PlatformPhysicalFileIdentityProvider(),
            NullLogger<FontInventoryScanner>.Instance);
        await StageAndPublishAsync(scanner, repository);

        // The second folder's mount drops off and leaves its empty mount point; the first still shows the shared font.
        Directory.Move(second, Path.Join(_root, "unmounted"));
        Directory.CreateDirectory(second);
        var exception = await Assert.ThrowsAsync<IOException>(() => scanner.StageAsync(cancellationToken: token));
        Assert.Contains("now holds no fonts", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConfiguredFolderReachedByAnotherPath_ShouldKeepItsPolicyAndNotCountAsEmptied()
    {
        var token = TestContext.Current.CancellationToken;
        var fonts = Path.Join(_root, "volume", "fonts");
        var kept = Path.Join(fonts, "kept");
        Directory.CreateDirectory(kept);
        await File.WriteAllBytesAsync(Path.Join(fonts, "a.ttf"), DefaultFontBytes(), token);
        await File.WriteAllBytesAsync(Path.Join(kept, "b.ttf"), DefaultFontBytes(), token);
        var link = Path.Join(_root, "link");
        SymbolicLinks.CreateOrSkip(link, Path.Join(_root, "volume"), directory: true);
        var custom = fonts;
        var repository = new InMemoryFontRepository();
        using var scanner = new FontInventoryScanner(
            repository,
            () => new FontDirectoryPolicyResolver(custom, kept, null, includePlatformDefaults: false),
            new PlatformPhysicalFileIdentityProvider(),
            NullLogger<FontInventoryScanner>.Instance);
        await StageAndPublishAsync(scanner, repository);

        // The added spelling of the same folder sorts first, so every font is now listed under it.
        custom = Path.Join(link, "fonts") + ";" + fonts;
        await StageAndPublishAsync(scanner, repository);

        Assert.Equal(
            [(Path.Join(link, "fonts", "a.ttf"), FontDirectoryPolicy.Custom), (Path.Join(link, "fonts", "kept", "b.ttf"), FontDirectoryPolicy.Custom | FontDirectoryPolicy.Protected)],
            repository.PublishedFiles.OrderBy(file => file.Path, StringComparer.Ordinal).Select(file => (file.Path, file.DirectoryPolicy)));
    }

    [Fact]
    public async Task ProtectedFolderReachedByAnotherPath_ShouldStayProtectedWhileItCannotBeRead()
    {
        var token = TestContext.Current.CancellationToken;
        var kept = Path.Join(_root, "volume", "fonts", "kept");
        Directory.CreateDirectory(kept);
        await File.WriteAllBytesAsync(Path.Join(_root, "volume", "fonts", "a.ttf"), DefaultFontBytes(), token);
        await File.WriteAllBytesAsync(Path.Join(kept, "b.ttf"), DefaultFontBytes(), token);
        var link = Path.Join(_root, "link");
        SymbolicLinks.CreateOrSkip(link, Path.Join(_root, "volume"), directory: true);
        var repository = new InMemoryFontRepository();
        using var scanner = new FontInventoryScanner(
            repository,
            () => new FontDirectoryPolicyResolver(Path.Join(link, "fonts"), kept, null, includePlatformDefaults: false),
            new PlatformPhysicalFileIdentityProvider(),
            NullLogger<FontInventoryScanner>.Instance);
        await StageAndPublishAsync(scanner, repository);

        DenyAccessOrSkip(kept);
        await StageAndPublishAsync(scanner, repository);

        Assert.Equal(
            FontDirectoryPolicy.Custom | FontDirectoryPolicy.Protected,
            Assert.Single(repository.PublishedFiles, file => Path.GetFileName(file.Path) == "b.ttf").DirectoryPolicy);
    }

    // Linux lists a name that is not UTF-8 with U+FFFD in it, and nothing opens by that name. A file or folder taken away
    // once it is listed looks the same.
    [Fact]
    public async Task FileOrFolderWhoseNameIsNotUtf8_ShouldBeReportedWithoutStoppingTheScan()
    {
        var token = TestContext.Current.CancellationToken;
        await WriteFontsAsync(1);
        var file = Path.Join(_root, "bad\uFFFD.ttf");
        await File.WriteAllBytesAsync(file, DefaultFontBytes(), token);
        var folder = Path.Join(_root, "folder\uFFFD");
        Directory.CreateDirectory(folder);
        var repository = new InMemoryFontRepository();
        using var scanner = new FontInventoryScanner(
            repository,
            () => new FontDirectoryPolicyResolver(_root, null, null, includePlatformDefaults: false),
            new DeviceIdentityProvider(path =>
            {
                if (path == file)
                {
                    File.Delete(file);
                }

                return path;
            }),
            NullLogger<FontInventoryScanner>.Instance)
        {
            BeforeListingDirectory = directory =>
            {
                if (directory == folder)
                {
                    Directory.Delete(folder);
                }
            }
        };

        var scan = await scanner.StageAsync(cancellationToken: token);

        var files = await repository.LoadInventoryAsync(scan.GenerationId, token);
        Assert.Equal(2, files.Count);
        var unreadable = Assert.Single(files, record => record.Health == FontFileHealth.Unclassifiable);
        Assert.Equal(file, unreadable.Path);
        Assert.Contains("not valid UTF-8", unreadable.Error, StringComparison.Ordinal);

        // Linux goes on listing both.
        await File.WriteAllBytesAsync(file, DefaultFontBytes(), token);
        Directory.CreateDirectory(folder);
        await scanner.ValidatePublicationInputsAsync(scan, token);
    }

    [Fact]
    public async Task DanglingSymlink_ShouldBeUnclassifiableWithoutStoppingTheScan()
    {
        var token = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        await File.WriteAllBytesAsync(Path.Join(_root, "good.ttf"), DefaultFontBytes(), token);
        var link = Path.Join(_root, "dangling.ttf");
        SymbolicLinks.CreateOrSkip(link, Path.Join(_root, "missing.bin"), directory: false);
        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository, TimeProvider.System, new PlatformPhysicalFileIdentityProvider());

        await StageAndPublishAsync(scanner, repository);

        var record = Assert.Single(repository.PublishedFiles, file => file.Path == link);
        Assert.Equal(FontFileHealth.Unclassifiable, record.Health);
        Assert.StartsWith("The font file could not be read: ", record.Error, StringComparison.Ordinal);
        Assert.Equal(2, repository.PublishedFiles.Count);
    }

    [Fact]
    public async Task FileWhoseIdentityReadsAsMissingOrALoop_ShouldBeUnclassifiableWithoutStoppingTheScan()
    {
        // Windows reads a link's identity through it: a missing target is FileNotFound, and a loop error 1921. Unix
        // reports both when the file is opened instead. A provider failing the same way runs the Windows path anywhere.
        var token = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        await File.WriteAllBytesAsync(Path.Join(_root, "good.ttf"), DefaultFontBytes(), token);
        var dangling = Path.Join(_root, "dangling.ttf");
        var loop = Path.Join(_root, "loop.ttf");
        await File.WriteAllBytesAsync(dangling, DefaultFontBytes(), token);
        await File.WriteAllBytesAsync(loop, DefaultFontBytes(), token);
        var removeWhenRead = false;
        var identity = new FailingIdentityProvider(path =>
        {
            switch (Path.GetFileName(path))
            {
                case "dangling.ttf":
                    if (removeWhenRead)
                    {
                        File.Delete(path);
                    }

                    return new FileNotFoundException("The system cannot find the file specified.", path);
                case "loop.ttf":
                    return NativeFontFileSystem.CreateWindowsPathException(1921, path);
                default:
                    return null;
            }
        });
        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository, TimeProvider.System, identity);

        var scan = await scanner.StageAsync(cancellationToken: token);

        var files = await repository.LoadInventoryAsync(scan.GenerationId, token);
        Assert.Equal(3, files.Count);
        foreach (var path in new[] { dangling, loop })
        {
            var record = Assert.Single(files, file => file.Path == path);
            Assert.Equal(FontFileHealth.Unclassifiable, record.Health);
            Assert.StartsWith("The font file could not be read: ", record.Error, StringComparison.Ordinal);
        }

        await scanner.ValidatePublicationInputsAsync(scan, token);

        // A file removed after its folder was listed still means the folder changed.
        removeWhenRead = true;
        await Assert.ThrowsAsync<FileNotFoundException>(() => scanner.StageAsync(cancellationToken: token));
    }

    [Fact]
    public async Task FileWhoseIdentityCannotBeRead_ShouldNotBlockPublication()
    {
        var token = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        await File.WriteAllBytesAsync(Path.Join(_root, "good.ttf"), DefaultFontBytes(), token);
        await File.WriteAllBytesAsync(Path.Join(_root, "locked.ttf"), DefaultFontBytes(), token);
        var identity = new FailingIdentityProvider(path => Path.GetFileName(path) == "locked.ttf"
            ? new IOException("The process cannot access the file because it is being used by another process.", unchecked((int)0x80070020))
            : null);
        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository, TimeProvider.System, identity);

        var scan = await scanner.StageAsync(cancellationToken: token);

        Assert.Equal(FontFileHealth.Unclassifiable, Assert.Single(await repository.LoadInventoryAsync(scan.GenerationId, token), file => file.Path.EndsWith("locked.ttf", StringComparison.Ordinal)).Health);
        await scanner.ValidatePublicationInputsAsync(scan, token);
    }

    [Fact]
    public async Task FileTooLargeToRead_ShouldBeUnclassifiableWithoutBeingRead()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Join(_root, "huge.ttf");
        using (var stream = new FileStream(path, FileMode.CreateNew))
        {
            // Sparse where the file system allows it, so nothing is written.
            stream.SetLength(Array.MaxLength + 1L);
        }

        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository);

        await StageAndPublishAsync(scanner, repository);

        var record = Assert.Single(repository.PublishedFiles);
        Assert.Equal(FontFileHealth.Unclassifiable, record.Health);
        Assert.Equal(Array.MaxLength + 1L, record.Size);
    }

    private static async Task StageAndPublishAsync(FontInventoryScanner scanner, InMemoryFontRepository repository)
    {
        var scan = await scanner.StageAsync(cancellationToken: TestContext.Current.CancellationToken);
        if (!scan.HasChanges) return;
        var generationId = scan.GenerationId;
        await repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = generationId, Status = AnalysisBatchStatus.Complete, SummaryJson = "{}" }, TestContext.Current.CancellationToken);

    }

    // The input a scan by the current inspector records for these files.
    private FontAnalysisInputSnapshot CaptureInput(params FontFileRecord[] files)
        => FontInventoryInputComparer.Capture(
            files,
            new FontDirectoryPolicyResolver(_root, null, null, includePlatformDefaults: false),
            Jellyfin.Plugin.AssSubsetter.Fonts.Analysis.PhysicalFontAnalysisEvidenceSource.AnalysisCompatibilityKey);

    private FontInventoryScanner CreateScanner(InMemoryFontRepository repository)
    {
        return new FontInventoryScanner(
            repository,
            () => new FontDirectoryPolicyResolver(_root, null, null, includePlatformDefaults: false),
            new PathPhysicalFileIdentityProvider(),
            NullLogger<FontInventoryScanner>.Instance);
    }

    private FontInventoryScanner CreateScanner(InMemoryFontRepository repository, TimeProvider clock, IPhysicalFileIdentityProvider? identity = null, string? root = null)
    {
        return new FontInventoryScanner(
            repository,
            () => new FontDirectoryPolicyResolver(root ?? _root, null, null, includePlatformDefaults: false),
            identity ?? new PathPhysicalFileIdentityProvider(),
            NullLogger<FontInventoryScanner>.Instance,
            fileConcurrency: null,
            timeProvider: clock);
    }

    private static byte[] DefaultFontBytes()
    {
        using var stream = SKTypeface.Default.OpenStream();
        using var data = SKData.Create(stream);
        return data.ToArray();
    }

    private async Task<Dictionary<string, byte[]>> WriteFontsAsync(int count)
    {
        Directory.CreateDirectory(_root);
        var font = DefaultFontBytes();
        var contents = new Dictionary<string, byte[]>();
        for (var index = 0; index < count; index++)
        {
            var path = Path.Join(_root, $"font-{index:D2}.ttf");
            contents[path] = [.. font];
            await File.WriteAllBytesAsync(path, contents[path], TestContext.Current.CancellationToken);
        }

        return contents;
    }

    // Changes the content but keeps the size and modification time, so only reading the file can tell.
    private static async Task RewriteInPlaceAsync(string path, byte[] bytes)
    {
        var modified = File.GetLastWriteTimeUtc(path);
        bytes[^1]++;
        await File.WriteAllBytesAsync(path, bytes, TestContext.Current.CancellationToken);
        File.SetLastWriteTimeUtc(path, modified);
    }

    private static List<string> Found(IEnumerable<FontFileRecord> files, Dictionary<string, byte[]> contents)
        => [.. files.Where(file => file.Sha256.Span.SequenceEqual(SHA256.HashData(contents[file.Path]))).Select(file => file.Path)];

    // Takes every permission from a file or folder, or skips where permissions are not Unix modes or the account reads
    // everything regardless, as root does.
    private void DenyAccessOrSkip(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Access is denied here through Unix permissions.");
        }
        else
        {
            File.SetUnixFileMode(path, UnixFileMode.None);
            _denied.Add(path);
            try
            {
                if (Directory.Exists(path))
                {
                    _ = Directory.GetFileSystemEntries(path);
                }
                else
                {
                    File.OpenHandle(path).Dispose();
                }
            }
            catch (UnauthorizedAccessException)
            {
                return;
            }

            Assert.Skip("This account reads files whatever their permissions.");
        }
    }

    private static void RestoreAccess(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    public void Dispose()
    {
        foreach (var path in _denied)
        {
            RestoreAccess(path);
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private sealed class ManualClock(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    // Keeps each file's verification group the same from run to run, unlike paths under a random directory.
    private sealed class FileNameIdentityProvider : IPhysicalFileIdentityProvider
    {
        public string GetIdentity(string path) => Path.GetFileName(path);
    }

    // Fails to read the identity of chosen paths, as the platform provider can, and gives every other path its own.
    private sealed class FailingIdentityProvider(Func<string, Exception?> failure) : IPhysicalFileIdentityProvider
    {
        public string GetIdentity(string path) => failure(path) is { } exception ? throw exception : Path.GetFullPath(path);
    }

    private sealed class DeviceIdentityProvider(Func<string, string> identity) : IPhysicalFileIdentityProvider
    {
        public string GetIdentity(string path) => identity(path);
    }

    private sealed class ReplacingIdentityProvider : IPhysicalFileIdentityProvider
    {
        public int Reads { get; private set; }

        public int ReplaceAfterRead { get; set; } = int.MaxValue;

        public string GetIdentity(string path) => ++Reads > ReplaceAfterRead ? "replacement" : "original";
    }

    private sealed class ConstantIdentityProvider : IPhysicalFileIdentityProvider
    {
        public Action? BeforeRead { get; set; }

        public string GetIdentity(string path)
        {
            BeforeRead?.Invoke();
            return "same-physical-file";
        }
    }

    private sealed class ConcurrentIdentityProbe(int expectedConcurrency) : IPhysicalFileIdentityProvider
    {
        private readonly ConcurrentDictionary<string, int> _visits = new();
        private int _active;
        private int _excessChecks;

        public bool Enabled { get; set; }

        public int ExcessChecks => Volatile.Read(ref _excessChecks);

        public TaskCompletionSource ConcurrencyReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource AllowChecksToFinish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string GetIdentity(string path)
        {
            if (!Enabled || _visits.AddOrUpdate(path, 1, static (_, count) => count + 1) != 2)
            {
                return path;
            }

            var active = Interlocked.Increment(ref _active);
            if (active == expectedConcurrency)
            {
                ConcurrencyReached.TrySetResult();
            }
            else if (active > expectedConcurrency)
            {
                Interlocked.Increment(ref _excessChecks);
            }

            try
            {
                AllowChecksToFinish.Task.GetAwaiter().GetResult();
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }

            return path;
        }
    }
}
