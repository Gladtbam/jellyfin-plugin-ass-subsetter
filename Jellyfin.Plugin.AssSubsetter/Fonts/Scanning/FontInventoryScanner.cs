using System;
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
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Scanning;

/// <summary>
/// Builds a complete SQLite-backed font inventory generation without exposing it before analysis.
/// </summary>
public sealed class FontInventoryScanner : IDisposable
{
    private const string PublicationInputsChanged = "Font files or analysis inputs changed during analysis; scan again.";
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
    private readonly FontFileDiscovery _discovery;
    private readonly FontFileObserver _observer;
    private readonly SemaphoreSlim _scanGate = new(1, 1);

    /// <summary>Initializes a new instance of the <see cref="FontInventoryScanner"/> class.</summary>
    /// <param name="repository">The durable generation repository.</param>
    /// <param name="policyFactory">Creates policy from the current plugin configuration.</param>
    /// <param name="identityProvider">Provides hard-link physical identity evidence.</param>
    /// <param name="logger">The scan diagnostic sink.</param>
    /// <param name="fileConcurrency">How many files are read at a time; 4 when omitted.</param>
    /// <param name="timeProvider">The clock that decides when a file is due for verification.</param>
    internal FontInventoryScanner(
        IFontRepository repository,
        Func<FontDirectoryPolicyResolver> policyFactory,
        IPhysicalFileIdentityProvider identityProvider,
        ILogger<FontInventoryScanner> logger,
        Func<int>? fileConcurrency = null,
        TimeProvider? timeProvider = null)
    {
        _repository = repository;
        _policyFactory = policyFactory;
        _identityProvider = identityProvider;
        _logger = logger;
        _fileConcurrency = fileConcurrency ?? (static () => 4);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _discovery = new FontFileDiscovery(identityProvider, logger);
        _observer = new FontFileObserver(identityProvider, logger);
    }

    /// <summary>Gets a callback run before each folder is listed, after its parent was, so a test can change it in between.</summary>
    internal Action<string>? BeforeListingDirectory
    {
        get => _discovery.BeforeListingDirectory;
        init => _discovery.BeforeListingDirectory = value;
    }

    /// <summary>Scans every configured root into an unpublished generation for analysis.</summary>
    /// <param name="progress">Receives percentage completion from zero through one hundred.</param>
    /// <param name="forceRebuild">
    /// Forces rebuilding derived data even when the inputs match, and accepts that fonts the published inventory has
    /// are gone: those of a configured directory that no longer holds any, of a folder link whose target no longer
    /// resolves, and of a folder that cannot be read, whose records are otherwise kept.
    /// </param>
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

            var policy = _policyFactory();
            var published = await _repository.GetPublishedAnalysisForReuseAsync(validateFaceScores: true, cancellationToken).ConfigureAwait(false);
            var publishedFiles = await _repository.LoadPublishedInventoryForReuseAsync(cancellationToken).ConfigureAwait(false);

            // Records an older inspector wrote lack evidence it now extracts, so they are inspected again rather than
            // reused. A publication between the two reads leaves the version unproven, which is treated the same way.
            var previous = publishedFiles;
            if (previous.Count > 0
                && (published.Input?.InspectionVersion != FontFaceInspector.InspectionVersion || published.GenerationId != previous[0].GenerationId))
            {
                previous = [];
            }

            var startedUtc = _timeProvider.GetUtcNow();
            var stopwatch = Stopwatch.StartNew();
            var mustVerify = forceRebuild ? _verifyAll : await LoadVerificationScheduleAsync(previous, startedUtc, cancellationToken).ConfigureAwait(false);
            var observation = await ObserveAsync(policy, publishedFiles, previous, mustVerify, carryForward: !forceRebuild, progress, cancellationToken).ConfigureAwait(false);
            var records = observation.Records;
            if (!forceRebuild)
            {
                EnsureNoRootWasEmptied(policy, publishedFiles, records);
            }

            EnsureNoLinkVanished(observation.VanishedLinks, publishedFiles, records, forceRebuild);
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
                    ReusedCount = observation.ReusedCount,
                    RecordedUtc = startedUtc + elapsed
                },
                cancellationToken).ConfigureAwait(false);
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("[AssSubsetter] Font inventory scan completed. GenerationId: {GenerationId}; Files: {FileCount}; Reused: {ReusedCount}; UnchangedVerified: {VerifiedCount}; Unclassifiable: {UnclassifiableCount}; CarriedForward: {CarriedCount}; HasChanges: {HasChanges}; ChangeReasons: {ChangeReasons}; ElapsedMs: {ElapsedMs}.", generationId, records.Count, observation.ReusedCount, observation.VerifiedCount, records.Count(file => file.Health == FontFileHealth.Unclassifiable), observation.CarriedPaths.Count, changed, string.Join(",", reasons), (long)elapsed.TotalMilliseconds);
            }

            var snapshot = FontInventoryPublicationSnapshot.Capture(generationId, input, records, observation.CarriedPaths);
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
            var observation = await ObserveAsync(policy, files, files, static _ => false, carryForward: true, progress, cancellationToken).ConfigureAwait(false);
            if (FontInventoryInputComparer.Capture(observation.Records, policy, PhysicalFontAnalysisEvidenceSource.AnalysisCompatibilityKey) != scan.Input)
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

        var discovery = _discovery.Discover(policy, snapshot.Files, static file => file.Path, progress, cancellationToken);
        var observedFiles = discovery.Files;
        FontInventoryPublicationSnapshot.FileEvidence[] expectedFiles = [.. snapshot.Files.Where(file => !file.IsCarriedForward)];

        // A file carried forward is still unobservable only while its directory still cannot be read.
        if (observedFiles.Length != expectedFiles.Length
            || snapshot.Files.Any(file => file.IsCarriedForward && !discovery.InaccessibleDirectories.Any(directory => FontPathComparison.IsWithin(file.Path, directory))))
        {
            throw new InvalidOperationException(PublicationInputsChanged);
        }

        await ForEachObservedFileAsync(observedFiles.Length, ValidateFileAsync, progress, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        ValueTask ValidateFileAsync(int index, CancellationToken token)
        {
            var observed = observedFiles[index];
            var expected = expectedFiles[index];
            if (observed.Path != expected.Path || !PhysicalFileIdentity.IsSameFile(expected.PhysicalIdentity, observed.PhysicalIdentity)
                || observed.LinkKind != expected.LinkKind || observed.Policy != expected.Policy
                || !observed.Aliases.SequenceEqual(expected.Aliases, StringComparer.Ordinal))
            {
                throw new InvalidOperationException(PublicationInputsChanged);
            }

            // The scan read the content of every file it inspected or verified. Between the scan and publication
            // only the metadata is compared again, as an unchanged file between scans is. A file whose identity could
            // not be read was listed under its path just now, as in the scan, and reading it again would only fail.
            (var size, var modified) = FontFileObserver.TryReadPathMetadata(observed.Path);
            if (size != expected.Size || modified != expected.ModifiedUtc
                || FontFileObserver.TryReadPathMetadata(observed.Path) != (size, modified)
                || (observed.IdentityError is null && _identityProvider.GetIdentity(observed.Path) != observed.PhysicalIdentity))
            {
                throw new InvalidOperationException(PublicationInputsChanged);
            }

            return ValueTask.CompletedTask;
        }
    }

    private async Task<Observation> ObserveAsync(
        FontDirectoryPolicyResolver policy,
        IReadOnlyList<FontFileRecord> published,
        IReadOnlyList<FontFileRecord> previous,
        Func<FontFileRecord, bool> mustVerify,
        bool carryForward,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        // A rebuild accepts that a root which had published fonts is gone.
        var discovery = _discovery.Discover(policy, carryForward ? published : [], static file => file.Path, progress, cancellationToken);
        var observedFiles = discovery.Files;
        var reusable = new ReusableRecords(previous, observedFiles);
        var records = new FontFileRecord[observedFiles.Length];
        var reusedCount = 0;
        var verifiedCount = 0;
        var memory = new FontFileObserver.ScanMemory(new FontBuffers(), new CoveragePages());
        await ForEachObservedFileAsync(observedFiles.Length, ObserveAtIndexAsync, progress, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var carried = carryForward ? CarryForward(policy, discovery.InaccessibleDirectories, published, previous.Count > 0, records) : [];
        IEnumerable<FontFileRecord> all = carried.Count == 0
            ? records
            : records.Concat(carried).OrderBy(file => file.Path, FontPathComparison.Comparer);

        // Inspected, reused and carried records alike keep only the name records the inventory reads, so records
        // published while the inventory kept the whole name table are trimmed as they are reused, without reading their
        // files again.
        return new Observation([.. all.Select(InventoryNameRecords.Trim)], reusedCount + carried.Count, verifiedCount, [.. carried.Select(file => file.Path)], discovery.VanishedLinks);

        async ValueTask ObserveAtIndexAsync(int index, CancellationToken token)
        {
            var observed = observedFiles[index];
            var existing = reusable.Find(observed);
            (var record, var reused, var verified) = await _observer.ObserveAsync(observed, existing, mustVerify, policy, memory, token).ConfigureAwait(false);

            // A record found under another device number keeps the identity it is stored by, so a remount alone neither
            // changes the inventory nor drops the analysis evidence kept for the file.
            records[index] = reused && reusable.IsRemounted(observed, existing!) ? record with { PhysicalIdentity = existing!.PhysicalIdentity } : record;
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

    // Files the published inventory has under a directory this scan could not read are kept as they were, so they do
    // not vanish from the runtime and the report while the directory is unreadable; the next scan that can read it
    // replaces them, and a rebuild drops them. Kept records cannot be inspected again, so when the published records
    // came from an older inspector, each file is kept as an unclassifiable record that names the directory instead.
    private List<FontFileRecord> CarryForward(
        FontDirectoryPolicyResolver policy,
        IReadOnlyList<string> inaccessibleDirectories,
        IReadOnlyList<FontFileRecord> published,
        bool publishedIsReusable,
        IReadOnlyList<FontFileRecord> observed)
    {
        if (inaccessibleDirectories.Count == 0 || published.Count == 0)
        {
            return [];
        }

        var observedIdentities = observed.Select(file => file.PhysicalIdentity).ToHashSet(StringComparer.Ordinal);
        var observedPaths = observed.SelectMany(file => file.PathAliases.Append(file.Path)).ToHashSet(FontPathComparison.Comparer);
        var carried = new List<FontFileRecord>();
        foreach (var file in published)
        {
            var directory = inaccessibleDirectories.FirstOrDefault(directory => FontPathComparison.IsWithin(file.Path, directory));
            if (directory is null || observedIdentities.Contains(file.PhysicalIdentity) || observedPaths.Contains(file.Path))
            {
                continue;
            }

            string[] aliases = [.. file.PathAliases.Where(alias => !observedPaths.Contains(alias))];

            // A folder protected under another path was recognized by its identity, which cannot be read now either.
            var directoryPolicy = aliases.Aggregate(policy.GetPolicy(file.Path), (current, alias) => current | policy.GetPolicy(alias))
                | (file.DirectoryPolicy & FontDirectoryPolicy.Protected);
            carried.Add(publishedIsReusable
                ? file with
                {
                    Id = 0,
                    GenerationId = 0,
                    PathAliases = aliases,
                    DirectoryPolicy = directoryPolicy,
                    Faces = FontFileObserver.ReuseFaces(file, directoryPolicy)
                }
                : file with
                {
                    Id = 0,
                    GenerationId = 0,
                    PathAliases = aliases,
                    DirectoryPolicy = directoryPolicy,
                    Sha256 = ReadOnlyMemory<byte>.Empty,
                    Health = FontFileHealth.Unclassifiable,
                    Error = "The folder holding this font could not be read: " + directory,
                    Faces = []
                });
        }

        if (carried.Count > 0)
        {
            _logger.LogWarning(
                "[AssSubsetter] Kept {Count} published font records from folders the scan could not read: {Directories}.",
                carried.Count,
                string.Join(", ", inaccessibleDirectories));
        }

        return carried;
    }

    // An unmounted network share or an empty bind mount still exists as an empty directory. Publishing its emptiness
    // would drop every font it held, so a configured root whose fonts all vanished stops the scan instead, unless the
    // administrator asks for a rebuild. A root removed from the configuration is not checked.
    private static void EnsureNoRootWasEmptied(FontDirectoryPolicyResolver policy, IReadOnlyList<FontFileRecord> published, IReadOnlyList<FontFileRecord> current)
    {
        if (published.Count == 0)
        {
            return;
        }

        // Fonts the scan now lists under another path, as when a second root leads to the same folder, are not lost.
        var present = current.Select(file => file.PhysicalIdentity).ToHashSet(StringComparer.Ordinal);
        foreach (var root in policy.ConfiguredRoots)
        {
            FontFileRecord[] expected = [.. published.Where(file => IsUnder(file, root.Path))];
            var lost = expected.Count(file => !present.Contains(file.PhysicalIdentity));
            if (lost > 0 && !current.Any(file => IsUnder(file, root.Path)))
            {
                throw new IOException(
                    $"Configured font directory {root.Path} now holds no fonts, but the published inventory has {expected.Length} there, {lost} of them found nowhere else. "
                    + "It may be an unmounted drive or share, or an empty container bind mount. Mount it again, remove it from the "
                    + "configuration, or run a rebuild to accept that it is empty.");
            }
        }
    }

    // A folder link whose target no longer resolves, such as a link or junction to an unmounted share, drops every font
    // under it at once, while the root around it still holds others. Like an emptied root, that stops the scan unless
    // the administrator asks for a rebuild, which drops them. A font still found through another path is not lost.
    private void EnsureNoLinkVanished(IReadOnlyList<string> links, IReadOnlyList<FontFileRecord> published, IReadOnlyList<FontFileRecord> current, bool acceptLoss)
    {
        if (links.Count == 0 || published.Count == 0)
        {
            return;
        }

        var present = current.Select(file => file.PhysicalIdentity).ToHashSet(StringComparer.Ordinal);
        foreach (var link in links)
        {
            var lost = published.Count(file => !present.Contains(file.PhysicalIdentity) && IsUnder(file, link));
            if (lost == 0)
            {
                continue;
            }

            if (!acceptLoss)
            {
                throw new IOException(
                    $"Font folder link {link} no longer leads to a folder, but the published inventory has {lost} fonts there. "
                    + "It may point to an unmounted drive or share. Mount it again, fix or remove the link, or run a rebuild "
                    + "to accept that they are gone.");
            }

            _logger.LogWarning("[AssSubsetter] Font folder link {Link} no longer leads to a folder; the rebuild drops the {Count} published fonts under it.", link, lost);
        }
    }

    private static bool IsUnder(FontFileRecord file, string directory)
        => FontPathComparison.IsWithin(file.Path, directory) || file.PathAliases.Any(alias => FontPathComparison.IsWithin(alias, directory));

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

    // The published records a scan can reuse. A file is looked up by its path first, where its file system may have
    // another device number since it was recorded, and then by its identity, which finds it after a move.
    private sealed class ReusableRecords(IReadOnlyList<FontFileRecord> records, IReadOnlyList<ObservedFontFile> observed)
    {
        private readonly Dictionary<string, FontFileRecord> _byPath = records.DistinctBy(record => record.Path, FontPathComparison.Comparer).ToDictionary(record => record.Path, FontPathComparison.Comparer);
        private readonly Dictionary<string, FontFileRecord> _byIdentity = records.DistinctBy(record => record.PhysicalIdentity, StringComparer.Ordinal).ToDictionary(record => record.PhysicalIdentity, StringComparer.Ordinal);
        private readonly HashSet<string> _observedIdentities = observed.Select(file => file.PhysicalIdentity).ToHashSet(StringComparer.Ordinal);

        internal FontFileRecord? Find(ObservedFontFile file)
            => _byPath.TryGetValue(file.Path, out var record) && PhysicalFileIdentity.IsSameFile(record.PhysicalIdentity, file.PhysicalIdentity)
                ? record
                : _byIdentity.GetValueOrDefault(file.PhysicalIdentity);

        // Whether a reused record's identity differs from the observed one and names no other file of this scan.
        internal bool IsRemounted(ObservedFontFile file, FontFileRecord record)
            => record.PhysicalIdentity != file.PhysicalIdentity && !_observedIdentities.Contains(record.PhysicalIdentity);
    }

    private sealed record Observation(
        IReadOnlyList<FontFileRecord> Records, int ReusedCount, int VerifiedCount, IReadOnlyList<string> CarriedPaths, IReadOnlyList<string> VanishedLinks);
}
