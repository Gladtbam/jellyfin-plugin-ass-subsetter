using System.Collections.Concurrent;
using System.Security.Cryptography;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Persistence;
using SkiaSharp;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;

public sealed class FontInventoryScannerTests : IDisposable
{
    // Noon, so a scan never crosses into the next day while it runs.
    private static readonly DateTimeOffset _start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Join(Path.GetTempPath(), "FontScannerTests_" + Guid.NewGuid().ToString("N"));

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
        var identityReads = 0;
        identity.BeforeRead = () =>
        {
            if (++identityReads == 2)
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
        await File.WriteAllBytesAsync(Path.Combine(_root, "named.ttf"), data.ToArray(), TestContext.Current.CancellationToken);
        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository);
        await StageAndPublishAsync(scanner, repository);
        var legacy = Assert.Single(repository.PublishedFiles);
        var incompleteGeneration = await repository.BeginGenerationAsync(Jellyfin.Plugin.AssSubsetter.Fonts.Inventory.FontAnalysisInputSnapshot.Empty, [], TestContext.Current.CancellationToken);
        await repository.WriteInventoryAsync(incompleteGeneration, [legacy with { GenerationId = incompleteGeneration, Faces = [.. legacy.Faces.Select(face => face with { NameRecords = [] })] }], TestContext.Current.CancellationToken);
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
        await File.WriteAllBytesAsync(Path.Combine(_root, "older.ttf"), data.ToArray(), TestContext.Current.CancellationToken);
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
    public async Task RefreshAsync_ShouldReinspectIncompleteCoverageBeforeReuse()
    {
        Directory.CreateDirectory(_root);
        using var stream = SKTypeface.Default.OpenStream();
        using var data = SKData.Create(stream);
        await File.WriteAllBytesAsync(Path.Combine(_root, "coverage.ttf"), data.ToArray(), TestContext.Current.CancellationToken);
        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository);
        await StageAndPublishAsync(scanner, repository);
        var initial = Assert.Single(repository.PublishedFiles);
        Assert.NotEmpty(Assert.Single(initial.Faces).UnicodeCoverage);

        var incompleteGeneration = await repository.BeginGenerationAsync(Jellyfin.Plugin.AssSubsetter.Fonts.Inventory.FontAnalysisInputSnapshot.Empty, [], CancellationToken.None);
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
    public async Task RefreshAsync_ShouldReinspectUnclassifiablePhysicalFileEvenWhenUnchanged()
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllBytesAsync(Path.Join(_root, "unchanged.ttf"), [1, 2, 3, 4], TestContext.Current.CancellationToken);
        var repository = new InMemoryFontRepository();
        using var scanner = CreateScanner(repository);
        await StageAndPublishAsync(scanner, repository);

        await StageAndPublishAsync(scanner, repository);

        Assert.Equal(0, repository.PerformanceSamples[^1].ReusedCount);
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

    private static async Task StageAndPublishAsync(FontInventoryScanner scanner, InMemoryFontRepository repository)
    {
        var scan = await scanner.StageAsync(cancellationToken: TestContext.Current.CancellationToken);
        if (!scan.HasChanges) return;
        var generationId = scan.GenerationId;
        await repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = generationId, Status = AnalysisBatchStatus.Complete, SummaryJson = "{}" }, TestContext.Current.CancellationToken);

    }

    private FontInventoryScanner CreateScanner(InMemoryFontRepository repository)
    {
        return new FontInventoryScanner(
            repository,
            () => new FontDirectoryPolicyResolver(_root, null, null, includePlatformDefaults: false),
            new PathPhysicalFileIdentityProvider(),
            NullLogger<FontInventoryScanner>.Instance);
    }

    private FontInventoryScanner CreateScanner(InMemoryFontRepository repository, TimeProvider clock, IPhysicalFileIdentityProvider? identity = null)
    {
        return new FontInventoryScanner(
            repository,
            () => new FontDirectoryPolicyResolver(_root, null, null, includePlatformDefaults: false),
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

    public void Dispose()
    {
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
