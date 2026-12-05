using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>
/// Builds a complete SQLite-backed font inventory generation without exposing it before analysis.
/// </summary>
public sealed class FontInventoryScanner : IDisposable
{
    private const string PublicationInputsChanged = "Font files or analysis inputs changed during analysis; scan again.";
    private const int MaximumFileHashBufferSize = 512 * 1024;
    private const string InventoryScanPhase = "inventory-scan";

    // Unchanged files are split into this many groups, and each day's scan reads one group in full, so the content of
    // every unchanged file is checked at least once per cycle.
    private const int VerificationCycleDays = 7;
    private const int SecondsPerDay = 24 * 60 * 60;
    private static readonly Func<FontFileRecord, bool> _verifyAll = static _ => true;

    private readonly IFontRepository _repository;
    private readonly Func<FontDirectoryPolicyResolver> _policyFactory;
    private readonly IPhysicalFileIdentityProvider _identityProvider;
    private readonly ILogger<FontInventoryScanner> _logger;
    private readonly Func<int> _fileConcurrency;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _scanGate = new(1, 1);

    /// <summary>Initializes a new instance of the <see cref="FontInventoryScanner"/> class.</summary>
    /// <param name="repository">The durable generation repository.</param>
    /// <param name="policyFactory">Creates policy from the current plugin configuration.</param>
    /// <param name="identityProvider">Provides hard-link physical identity evidence.</param>
    /// <param name="logger">The scan diagnostic sink.</param>
    public FontInventoryScanner(
        IFontRepository repository,
        Func<FontDirectoryPolicyResolver> policyFactory,
        IPhysicalFileIdentityProvider identityProvider,
        ILogger<FontInventoryScanner> logger)
        : this(repository, policyFactory, identityProvider, logger, null)
    {
    }

    internal FontInventoryScanner(
        IFontRepository repository,
        Func<FontDirectoryPolicyResolver> policyFactory,
        IPhysicalFileIdentityProvider identityProvider,
        ILogger<FontInventoryScanner> logger,
        Func<int>? fileConcurrency,
        TimeProvider? timeProvider = null)
    {
        _repository = repository;
        _policyFactory = policyFactory;
        _identityProvider = identityProvider;
        _logger = logger;
        _fileConcurrency = fileConcurrency ?? (static () => 4);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Scans every configured root into an unpublished generation for analysis.</summary>
    /// <param name="progress">Receives percentage completion from zero through one hundred.</param>
    /// <param name="forceRebuild">Forces rebuilding derived data even when the inputs match.</param>
    /// <param name="cancellationToken">Cancels before publication, retaining the previous generation.</param>
    /// <returns>The identifier of the staged inventory generation.</returns>
    public async Task<FontInventoryScanResult> StageAsync(IProgress<double>? progress = null, bool forceRebuild = false, CancellationToken cancellationToken = default)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            progress?.Report(0);
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("[AssSubsetter] Font inventory scan started. ForceRebuild: {ForceRebuild}.", forceRebuild);
            }

            await _repository.InitializeAsync(cancellationToken).ConfigureAwait(false);
            var policy = _policyFactory();
            var published = await _repository.GetPublishedAnalysisForReuseAsync(validateFaceScores: true, cancellationToken).ConfigureAwait(false);
            var previous = await _repository.LoadPublishedInventoryForReuseAsync(cancellationToken).ConfigureAwait(false);

            // Records an older inspector wrote lack evidence it now extracts, so they are inspected again rather than
            // reused. A publication between the two reads leaves the version unproven, which is treated the same way.
            if (previous.Count > 0
                && (published.Input?.InspectionVersion != FontFaceInspector.InspectionVersion || published.GenerationId != previous[0].GenerationId))
            {
                previous = [];
            }

            var startedUtc = _timeProvider.GetUtcNow();
            var stopwatch = Stopwatch.StartNew();
            var mustVerify = forceRebuild ? _verifyAll : await LoadVerificationScheduleAsync(previous, startedUtc, cancellationToken).ConfigureAwait(false);
            (var records, var reusedCount, var verifiedCount) = await ObserveAsync(policy, previous, mustVerify, progress, cancellationToken).ConfigureAwait(false);
            var input = FontInventoryInputComparer.Capture(records, policy, PhysicalFontAnalysisEvidenceSource.AnalysisCompatibilityKey);
            var reasons = FontInventoryInputComparer.GetChangeReasons(published.Input, input).ToList();

            if (forceRebuild)
            {
                reasons.Add("derived-data-rebuild");
            }

            if (published.BatchId is null && !reasons.Contains("initial-scan"))
            {
                reasons.Add("analysis-missing");
            }

            progress?.Report(93);
            var changed = reasons.Count > 0;
            var generationId = changed ? await _repository.BeginGenerationAsync(input, reasons, cancellationToken).ConfigureAwait(false) : published.GenerationId!.Value;
            if (changed)
            {
                await _repository.WriteInventoryAsync(generationId, [.. records.Select(file => file with { GenerationId = generationId })], cancellationToken).ConfigureAwait(false);
            }

            progress?.Report(98);

            // The sample also tells the next scan which verification groups came due since this one started.
            var elapsed = stopwatch.Elapsed;
            await _repository.SavePerformanceSampleAsync(
                new PerformanceSample
                {
                    GenerationId = generationId,
                    Phase = InventoryScanPhase,
                    Duration = elapsed,
                    ItemCount = records.Count,
                    ReusedCount = reusedCount,
                    RecordedUtc = startedUtc + elapsed
                },
                cancellationToken).ConfigureAwait(false);
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("[AssSubsetter] Font inventory scan completed. GenerationId: {GenerationId}; Files: {FileCount}; Reused: {ReusedCount}; UnchangedVerified: {VerifiedCount}; Unclassifiable: {UnclassifiableCount}; HasChanges: {HasChanges}; ChangeReasons: {ChangeReasons}; ElapsedMs: {ElapsedMs}.", generationId, records.Count, reusedCount, verifiedCount, records.Count(file => file.Health == FontFileHealth.Unclassifiable), changed, string.Join(",", reasons), (long)elapsed.TotalMilliseconds);
            }

            var snapshot = FontInventoryPublicationSnapshot.Capture(generationId, input, records);
            progress?.Report(100);
            return new(generationId, changed, input, reasons)
            {
                ReusedAnalysisBatchId = changed ? null : published.BatchId,
                PublicationSnapshot = snapshot
            };
        }
        finally
        {
            _scanGate.Release();
        }
    }

    /// <summary>Refuses publication if the captured files or configuration drifted during analysis.</summary>
    /// <param name="scan">The complete scan to publish.</param>
    /// <param name="cancellationToken">Cancels validation before publication.</param>
    /// <param name="progress">Optional progress across the final file observation.</param>
    /// <returns>A task representing validation.</returns>
    public async Task ValidatePublicationInputsAsync(FontInventoryScanResult scan, CancellationToken cancellationToken, IProgress<double>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(scan);
        cancellationToken.ThrowIfCancellationRequested();
        var policy = _policyFactory();
        if (scan.PublicationSnapshot is { } snapshot && snapshot.GenerationId == scan.GenerationId && snapshot.Input == scan.Input)
        {
            await ValidateSnapshotAsync(snapshot, policy, progress, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var files = await _repository.LoadInventoryAsync(scan.GenerationId, cancellationToken).ConfigureAwait(false);
            (var observed, _, _) = await ObserveAsync(policy, files, static _ => false, progress, cancellationToken).ConfigureAwait(false);
            if (FontInventoryInputComparer.Capture(observed, policy, PhysicalFontAnalysisEvidenceSource.AnalysisCompatibilityKey) != scan.Input)
            {
                throw new InvalidOperationException(PublicationInputsChanged);
            }
        }

        progress?.Report(100);
    }

    private async Task ValidateSnapshotAsync(
        FontInventoryPublicationSnapshot snapshot, FontDirectoryPolicyResolver policy, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        (var policyFingerprint, var evidenceFingerprint) = FontInventoryInputComparer.CaptureSettings(policy, PhysicalFontAnalysisEvidenceSource.AnalysisCompatibilityKey);
        if (policyFingerprint != snapshot.Input.PolicyFingerprint || evidenceFingerprint != snapshot.Input.EvidenceFingerprint)
        {
            throw new InvalidOperationException(PublicationInputsChanged);
        }

        var observedFiles = DiscoverFiles(policy, snapshot.Files, static file => file.Path, progress, cancellationToken);
        if (observedFiles.Length != snapshot.Files.Count)
        {
            throw new InvalidOperationException(PublicationInputsChanged);
        }

        await ForEachObservedFileAsync(observedFiles.Length, ValidateFileAsync, progress, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        ValueTask ValidateFileAsync(int index, CancellationToken token)
        {
            var observed = observedFiles[index];
            var expected = snapshot.Files[index];
            if (observed.Path != expected.Path || observed.PhysicalIdentity != expected.PhysicalIdentity
                || observed.LinkKind != expected.LinkKind || observed.Policy != expected.Policy
                || !observed.Aliases.SequenceEqual(expected.Aliases, StringComparer.Ordinal))
            {
                throw new InvalidOperationException(PublicationInputsChanged);
            }

            // The scan read the content of every file it inspected or verified. Between the scan and publication
            // only the metadata is compared again, as an unchanged file between scans is.
            var info = new FileInfo(observed.Path);
            var size = info.Length;
            var modified = info.LastWriteTimeUtc;
            if (size != expected.Size || new DateTimeOffset(modified) != expected.ModifiedUtc)
            {
                throw new InvalidOperationException(PublicationInputsChanged);
            }

            EnsureObservationStable(observed, info, size, modified);
            return ValueTask.CompletedTask;
        }
    }

    private async Task<(IReadOnlyList<FontFileRecord> Records, int ReusedCount, int VerifiedCount)> ObserveAsync(
        FontDirectoryPolicyResolver policy,
        IReadOnlyList<FontFileRecord> previous,
        Func<FontFileRecord, bool> mustVerify,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var observedFiles = DiscoverFiles(policy, previous, static file => file.Path, progress, cancellationToken);
        var reusable = previous.GroupBy(file => file.PhysicalIdentity, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var records = new FontFileRecord[observedFiles.Length];
        var reusedCount = 0;
        var verifiedCount = 0;
        await ForEachObservedFileAsync(observedFiles.Length, ObserveAtIndexAsync, progress, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return (records, reusedCount, verifiedCount);

        async ValueTask ObserveAtIndexAsync(int index, CancellationToken token)
        {
            var observed = observedFiles[index];
            reusable.TryGetValue(observed.PhysicalIdentity, out var existing);
            (var record, var reused, var verified) = await ObserveFileAsync(observed, existing, mustVerify, policy, token).ConfigureAwait(false);
            records[index] = record;
            if (reused)
            {
                Interlocked.Increment(ref reusedCount);
            }

            if (verified)
            {
                Interlocked.Increment(ref verifiedCount);
            }
        }
    }

    private static long Day(DateTimeOffset instant) => instant.ToUnixTimeSeconds() / SecondsPerDay;

    // Spreads files evenly and keeps each in the same group across restarts, unlike string hash codes.
    private static int VerificationGroup(string physicalIdentity)
        => (int)(BinaryPrimitives.ReadUInt32LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(physicalIdentity))) % VerificationCycleDays);

    // A file's group comes due on every day whose number it matches. Each scan reads the groups of the days since the
    // start of the last scan that produced or confirmed the inventory being reused, so every group is read once per
    // cycle however often the scan runs. A scan whose generation was never published does not count, as what it read
    // was not kept. Without such a scan, after a cycle or more, or when the clock went back, every file is read.
    private async Task<Func<FontFileRecord, bool>> LoadVerificationScheduleAsync(
        IReadOnlyList<FontFileRecord> reused, DateTimeOffset startedUtc, CancellationToken cancellationToken)
    {
        if (reused.Count == 0)
        {
            return _verifyAll;
        }

        var generationId = reused[0].GenerationId;
        var samples = await _repository.LoadRecentPerformanceSamplesAsync(50, cancellationToken).ConfigureAwait(false);
        var last = samples.FirstOrDefault(sample => sample.Phase == InventoryScanPhase && sample.GenerationId == generationId);
        if (last is null)
        {
            return _verifyAll;
        }

        var today = Day(startedUtc);
        var elapsedDays = today - Day(last.RecordedUtc - last.Duration);
        if (elapsedDays is < 0 or >= VerificationCycleDays)
        {
            return _verifyAll;
        }

        var firstDueDay = today - elapsedDays + 1;
        return file => (((VerificationGroup(file.PhysicalIdentity) - firstDueDay) % VerificationCycleDays) + VerificationCycleDays) % VerificationCycleDays < elapsedDays;
    }

    /// <summary>Releases the scanner serialization gate.</summary>
    public void Dispose() => _scanGate.Dispose();

    private Task ForEachObservedFileAsync(
        int fileCount, Func<int, CancellationToken, ValueTask> process, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(_fileConcurrency(), 1, Environment.ProcessorCount),
            CancellationToken = cancellationToken
        };
        var completed = 0;
        object progressGate = new();
        return Parallel.ForEachAsync(Enumerable.Range(0, fileCount), options, ProcessFileAsync);

        async ValueTask ProcessFileAsync(int index, CancellationToken token)
        {
            await process(index, token).ConfigureAwait(false);
            if (progress is not null)
            {
                lock (progressGate)
                {
                    completed++;
                    progress.Report(5 + ((completed * 85d) / fileCount));
                }
            }
        }
    }

    private async Task<(FontFileRecord Record, bool Reused, bool Verified)> ObserveFileAsync(
        ObservedFile observed, FontFileRecord? existing, Func<FontFileRecord, bool> mustVerify, FontDirectoryPolicyResolver policy, CancellationToken cancellationToken)
    {
        var info = new FileInfo(observed.Path);
        var size = info.Length;
        var modified = info.LastWriteTimeUtc;
        byte[]? streamedHash = null;
        var verified = false;
        if (existing is { Health: FontFileHealth.Healthy, Faces.Count: > 0 }
            && existing.Size == size && existing.ModifiedUtc == new DateTimeOffset(modified)
            && existing.Faces.All(face => face.NameRecords.Count > 0 && face.UnicodeCoverage.Count > 0))
        {
            // Same physical file, size, and modification time: its content is read only when its group is due.
            if (!mustVerify(existing))
            {
                EnsureObservationStable(observed, info, size, modified);
                return (CloneForGeneration(existing, observed, 0) with { ModifiedUtc = modified }, true, false);
            }

            verified = true;
            streamedHash = await ReadStableHashAsync(observed, info, size, modified, cancellationToken).ConfigureAwait(false);
            if (existing.Sha256.Span.SequenceEqual(streamedHash))
            {
                var reused = CloneForGeneration(existing, observed, 0) with { ModifiedUtc = modified, Sha256 = streamedHash };
                return (reused, true, true);
            }
        }

        var data = await File.ReadAllBytesAsync(observed.Path, cancellationToken).ConfigureAwait(false);
        var hash = SHA256.HashData(data);
        EnsureObservationStable(observed, info, size, modified);
        if (data.LongLength != size || (streamedHash is not null && !streamedHash.AsSpan().SequenceEqual(hash)))
        {
            throw new IOException("Font changed while being scanned: " + observed.Path);
        }

        var record = await InspectFileAsync(observed.Path, observed.PhysicalIdentity, observed.LinkKind, 0, policy, data, cancellationToken).ConfigureAwait(false);
        if (record.Health == FontFileHealth.Healthy && !record.Sha256.Span.SequenceEqual(hash))
        {
            throw new IOException("Font changed while being inspected: " + observed.Path);
        }

        return (record with { Size = size, ModifiedUtc = modified, Sha256 = hash, PathAliases = observed.Aliases, DirectoryPolicy = observed.Policy }, false, verified);
    }

    private async Task<byte[]> ReadStableHashAsync(ObservedFile observed, FileInfo info, long size, DateTime modified, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var bufferSize = (int)Math.Clamp(size, 16 * 1024, MaximumFileHashBufferSize);
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            using var stream = new FileStream(observed.Path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1, options: FileOptions.Asynchronous | FileOptions.SequentialScan);
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, bufferSize), cancellationToken).ConfigureAwait(false)) != 0)
            {
                hash.AppendData(buffer.AsSpan(0, read));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        EnsureObservationStable(observed, info, size, modified);
        return hash.GetHashAndReset();
    }

    private ObservedFile[] DiscoverFiles<TFile>(
        FontDirectoryPolicyResolver policy, IReadOnlyList<TFile> previous, Func<TFile, string> getPath, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        progress?.Report(0);
        foreach (var root in policy.ConfiguredRoots)
        {
            if (!Directory.Exists(root.Path) && ((root.Policy & FontDirectoryPolicy.Custom) != 0 || previous.Any(file => FontPathComparison.IsWithin(getPath(file), root.Path))))
            {
                throw new DirectoryNotFoundException("Configured font directory is unavailable: " + root.Path);
            }
        }

        string[] paths = [.. EnumerateFiles(policy, cancellationToken).Distinct(FontPathComparison.Comparer).OrderBy(path => path, FontPathComparison.Comparer)];
        progress?.Report(2);
        var files = GroupPhysicalFiles(paths, policy);
        progress?.Report(5);
        return files;
    }

    private void EnsureObservationStable(ObservedFile observed, FileInfo info, long size, DateTime modified)
    {
        info.Refresh();
        if (!info.Exists || info.Length != size || info.LastWriteTimeUtc != modified || _identityProvider.GetIdentity(observed.Path) != observed.PhysicalIdentity)
        {
            throw new IOException("Font changed while being scanned: " + observed.Path);
        }
    }

    private static IEnumerable<string> EnumerateFiles(FontDirectoryPolicyResolver policy, CancellationToken cancellationToken)
    {
        foreach (var root in policy.GetScanRoots())
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var path in Directory.EnumerateFiles(root.Path, "*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (FontDirectoryPolicyResolver.IsSupportedFont(path))
                {
                    yield return Path.GetFullPath(path);
                }
            }
        }
    }

    private Task<FontFileRecord> InspectFileAsync(
        string path,
        string physicalIdentity,
        FontLinkKind linkKind,
        long generationId,
        FontDirectoryPolicyResolver policy,
        byte[] data,
        CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var container = OpenTypeFontReader.Read(data);
            var faces = new List<FontFaceRecord>(container.Faces.Count);
            foreach (var face in container.Faces)
            {
                var inspected = FontFaceInspector.Inspect(path, face);
                if (!inspected.IsClassifiable)
                {
                    return Task.FromResult(CreateUnclassifiable(path, physicalIdentity, generationId, info, policy, linkKind, inspected.Error ?? "Font Face could not be classified."));
                }

                faces.Add(new FontFaceRecord
                {
                    FaceIndex = face.FaceIndex,
                    StrictFingerprint = FontFingerprintBuilder.BuildStrictFingerprint(face),
                    FamilyName = inspected.FamilyName,
                    StyleName = inspected.StyleName,
                    Names = inspected.Names,
                    NameRecords = inspected.NameRecords,
                    UnicodeCoverage = inspected.UnicodeCoverage,

                    // Axes that share a tag cannot be pinned or stored one by one, so the Face is kept as static.
                    VariationAxes = FontNamedInstanceReader.HasDistinctTags(inspected.VariationAxes) ? inspected.VariationAxes : [],
                    NamedInstances = inspected.NamedInstances,
                    Weight = inspected.Weight,
                    Width = inspected.Width,
                    Slant = inspected.Slant,
                    IsItalic = inspected.IsItalic,
                    IsFixedPitch = inspected.IsFixedPitch,
                    Technology = inspected.Technology,
                    UnitsPerEm = inspected.UnitsPerEm,
                    Version = inspected.Version,
                    IsRuntimePreferred = (policy.GetPolicy(path) & FontDirectoryPolicy.Preferred) != 0
                });
            }

            return Task.FromResult(new FontFileRecord
            {
                GenerationId = generationId,
                Path = path,
                NormalizedPath = NormalizePath(path),
                PhysicalIdentity = physicalIdentity,
                Size = info.Length,
                ModifiedUtc = info.LastWriteTimeUtc,
                Sha256 = SHA256.HashData(data),
                DirectoryPolicy = policy.GetPolicy(path),
                LinkKind = linkKind,
                Health = FontFileHealth.Healthy,
                Faces = faces
            });
        }
        catch (Exception exception) when (exception is InvalidDataException)
        {
            _logger.LogWarning("Font inventory refused {Path}: {Reason}", path, exception.Message);
            return Task.FromResult(CreateUnclassifiable(path, physicalIdentity, generationId, info, policy, linkKind, exception.Message));
        }
    }

    private static FontFileRecord CreateUnclassifiable(
        string path,
        string physicalIdentity,
        long generationId,
        FileInfo info,
        FontDirectoryPolicyResolver policy,
        FontLinkKind linkKind,
        string error)
    {
        return new FontFileRecord
        {
            GenerationId = generationId,
            Path = path,
            NormalizedPath = NormalizePath(path),
            PhysicalIdentity = physicalIdentity,
            Size = info.Exists ? info.Length : 0,
            ModifiedUtc = info.Exists ? info.LastWriteTimeUtc : DateTimeOffset.MinValue,
            Sha256 = ReadOnlyMemory<byte>.Empty,
            DirectoryPolicy = policy.GetPolicy(path),
            LinkKind = linkKind,
            Health = FontFileHealth.Unclassifiable,
            Error = error,
            Faces = []
        };
    }

    private ObservedFile[] GroupPhysicalFiles(IEnumerable<string> paths, FontDirectoryPolicyResolver policy)
    {
        return
        [
            .. paths
                .Select(path =>
                {
                    var info = new FileInfo(path);
                    var linkKind = info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0
                        ? FontLinkKind.SymbolicOrReparsePoint
                        : FontLinkKind.None;
                    var physicalIdentity = _identityProvider.GetIdentity(path);
                    var groupingIdentity = linkKind == FontLinkKind.SymbolicOrReparsePoint ? physicalIdentity + "\0" + path : physicalIdentity;
                    return new ObservedPath(path, groupingIdentity, physicalIdentity, linkKind, policy.GetPolicy(path));
                })
                .GroupBy(observed => observed.GroupingIdentity, StringComparer.Ordinal)
                .Select(group =>
                {
                    ObservedPath[] members = [.. group];
                    var canonical = members
                        .OrderByDescending(member => (member.Policy & FontDirectoryPolicy.Preferred) != 0)
                        .ThenBy(member => member.Path, FontPathComparison.Comparer)
                        .First();
                    var combinedPolicy = members.Aggregate(FontDirectoryPolicy.None, (current, member) => current | member.Policy);
                    string[] aliases = [.. members.Where(member => member.Path != canonical.Path).Select(member => member.Path).OrderBy(path => path, FontPathComparison.Comparer)];
                    return new ObservedFile(canonical.Path, canonical.PhysicalIdentity, canonical.LinkKind, combinedPolicy, aliases);
                })
                .OrderBy(file => file.Path, FontPathComparison.Comparer)
        ];
    }

    private static FontFileRecord CloneForGeneration(
        FontFileRecord source,
        ObservedFile observed,
        long generationId)
    {
        return source with
        {
            Id = 0,
            GenerationId = generationId,
            Path = observed.Path,
            NormalizedPath = NormalizePath(observed.Path),
            PhysicalIdentity = observed.PhysicalIdentity,
            PathAliases = observed.Aliases,
            DirectoryPolicy = observed.Policy,
            LinkKind = observed.LinkKind,
            Faces = [.. source.Faces.Select(face => face with { Id = 0 })]
        };
    }

    private static string NormalizePath(string path) => FontPathComparison.Key(Path.GetFullPath(path));

    private sealed record ObservedPath(
        string Path,
        string GroupingIdentity,
        string PhysicalIdentity,
        FontLinkKind LinkKind,
        FontDirectoryPolicy Policy);

    private sealed record ObservedFile(
        string Path,
        string PhysicalIdentity,
        FontLinkKind LinkKind,
        FontDirectoryPolicy Policy,
        IReadOnlyList<string> Aliases);
}
