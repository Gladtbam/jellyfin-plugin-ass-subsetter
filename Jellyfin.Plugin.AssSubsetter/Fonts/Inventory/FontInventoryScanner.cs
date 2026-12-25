using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>
/// Builds a complete SQLite-backed font inventory generation without exposing it before analysis.
/// </summary>
public sealed class FontInventoryScanner : IDisposable
{
    private const string PublicationInputsChanged = "Font files or analysis inputs changed during analysis; scan again.";
    private const string InventoryScanPhase = "inventory-scan";
    private const string UndecodableName = "Its name is not valid UTF-8, so it cannot be opened. Rename it to have its fonts read.";

    // Unchanged files are split into this many groups, and each day's scan reads one group in full, so the content of
    // every unchanged file is checked at least once per cycle.
    private const int VerificationCycleDays = 7;
    private const int SecondsPerDay = 24 * 60 * 60;

    // Directory links are followed, as administrators link font folders into a root, but no deeper than Linux resolves
    // nested links, in case a loop cannot be recognized by its physical identity.
    private const int MaximumDirectoryLinkDepth = 40;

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
    }

    private enum LinkState
    {
        NotALink,
        Resolves,
        Dangling,
        Removed
    }

    /// <summary>Gets a callback run before each folder is listed, after its parent was, so a test can change it in between.</summary>
    internal Action<string>? BeforeListingDirectory { get; init; }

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

        var discovery = DiscoverFiles(policy, snapshot.Files, static file => file.Path, progress, cancellationToken);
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
            (var size, var modified) = TryReadPathMetadata(observed.Path);
            if (size != expected.Size || modified != expected.ModifiedUtc
                || TryReadPathMetadata(observed.Path) != (size, modified)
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
        var discovery = DiscoverFiles(policy, carryForward ? published : [], static file => file.Path, progress, cancellationToken);
        var observedFiles = discovery.Files;
        var reusable = new ReusableRecords(previous, observedFiles);
        var records = new FontFileRecord[observedFiles.Length];
        var reusedCount = 0;
        var verifiedCount = 0;
        var memory = new ScanMemory(new FontBuffers(), new CoveragePages());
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
            (var record, var reused, var verified) = await ObserveFileAsync(observed, existing, mustVerify, policy, memory, token).ConfigureAwait(false);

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
            var directoryPolicy = aliases.Aggregate(policy.GetPolicy(file.Path), (current, alias) => current | policy.GetPolicy(alias));
            carried.Add(publishedIsReusable
                ? file with
                {
                    Id = 0,
                    GenerationId = 0,
                    PathAliases = aliases,
                    DirectoryPolicy = directoryPolicy,
                    Faces = ReuseFaces(file, directoryPolicy)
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
            if (expected.Length > 0 && !current.Any(file => IsUnder(file, root.Path)) && !expected.Any(file => present.Contains(file.PhysicalIdentity)))
            {
                throw new IOException(
                    $"Configured font directory {root.Path} now holds no fonts, but the published inventory has {expected.Length} there. "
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

    // A record whose content was judged can be reused while the file's metadata is unchanged: a healthy one, or an
    // unclassifiable one whose bytes were read, which its digest shows. One that could not be read is tried again.
    private static bool IsReusable(FontFileRecord existing)
        => existing.Health switch
        {
            FontFileHealth.Healthy => existing.Faces.Count > 0,
            FontFileHealth.Unclassifiable => existing.Sha256.Length == SHA256.HashSizeInBytes,
            _ => false
        }
        && existing.Faces.All(face => face.NameRecords.Count > 0 && face.UnicodeCoverage.Count > 0);

    // The file is opened once, and its length, modification time and, on Windows, identity are read from that handle,
    // so a symbolic link is described by its target, and the bytes read are the ones the metadata describes.
    private async Task<(FontFileRecord Record, bool Reused, bool Verified)> ObserveFileAsync(
        ObservedFile observed, FontFileRecord? existing, Func<FontFileRecord, bool> mustVerify, FontDirectoryPolicyResolver policy, ScanMemory memory, CancellationToken cancellationToken)
    {
        if (observed.IdentityError is not null)
        {
            return Unreadable(observed, existing, observed.IdentityError, transient: false);
        }

        SafeFileHandle handle;
        try
        {
            handle = File.OpenHandle(observed.Path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception exception) when (IsReadFailure(exception, observed.Path))
        {
            return Unreadable(observed, existing, exception);
        }

        using (handle)
        {
            if (_identityProvider.GetIdentity(handle, observed.Path) != observed.PhysicalIdentity)
            {
                throw new IOException("Font changed while being scanned: " + observed.Path);
            }

            (var size, var modified) = ReadHandleMetadata(handle);
            byte[]? streamedHash = null;
            var verified = false;
            if (existing is not null && IsReusable(existing) && existing.Size == size && existing.ModifiedUtc == modified)
            {
                // Same physical file, size, and modification time: its content is read only when its group is due.
                if (!mustVerify(existing))
                {
                    EnsureObservationStable(observed, handle, size, modified);
                    return (Reuse(existing, observed) with { ModifiedUtc = modified }, true, false);
                }

                verified = true;
                try
                {
                    streamedHash = await FontFileContent.ReadHashAsync(handle, size, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    return Unreadable(observed, existing, exception);
                }

                EnsureObservationStable(observed, handle, size, modified);
                if (existing.Sha256.Span.SequenceEqual(streamedHash))
                {
                    var reused = Reuse(existing, observed) with { ModifiedUtc = modified, Sha256 = streamedHash };
                    return (reused, true, true);
                }
            }

            if (size > Array.MaxLength)
            {
                return (CreateUnclassifiable(observed, size, modified, ReadOnlyMemory<byte>.Empty, $"The file is {size} bytes, more than the inventory can read."), false, verified);
            }

            using var file = memory.Files.Rent((int)size);
            bool complete;
            try
            {
                complete = await FontFileContent.ReadAllAsync(handle, file.Memory, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return Unreadable(observed, existing, exception);
            }

            if (!complete)
            {
                throw new IOException("Font changed while being scanned: " + observed.Path);
            }

            var hash = SHA256.HashData(file.Memory.Span);
            EnsureObservationStable(observed, handle, size, modified);
            if (streamedHash is not null && !streamedHash.AsSpan().SequenceEqual(hash))
            {
                throw new IOException("Font changed while being scanned: " + observed.Path);
            }

            var record = InspectFile(observed, policy, file, memory.Pages, hash, size, modified, cancellationToken);
            return (record, false, verified);
        }
    }

    // Opening a file can fail for reasons that do not mean it changed: its permissions, another process locking it,
    // or a link whose target is missing. Those make the file unreadable. A file that is gone means the folder changed.
    private static bool IsReadFailure(Exception exception, string path)
        => exception switch
        {
            UnauthorizedAccessException => true,
            FileNotFoundException or DirectoryNotFoundException => IsDanglingLink(path) || HasUndecodableName(path),
            IOException => true,
            _ => false
        };

    // A Linux file name is bytes, and .NET reads bytes that are not UTF-8 as U+FFFD, which names no file, so nothing can
    // open the file by its listed name. The same name appears when the file is truly gone; the next scan tells.
    private static bool HasUndecodableName(string path) => path.Contains('\uFFFD', StringComparison.Ordinal);

    // Whether a folder still holds an entry by this name, even a link whose target is gone.
    private static bool IsStillListed(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists || info.LinkTarget is not null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsDanglingLink(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is not { Exists: true };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private (FontFileRecord Record, bool Reused, bool Verified) Unreadable(ObservedFile observed, FontFileRecord? existing, Exception exception)
        => Unreadable(
            observed,
            existing,
            exception is FileNotFoundException or DirectoryNotFoundException && HasUndecodableName(observed.Path) ? UndecodableName : exception.Message,
            IsSharingViolation(exception));

    // Another process holding the file without sharing it, as Windows does with fonts in use, fails the open or the read
    // with a sharing or lock violation that passes. On Unix, .NET reports a conflicting advisory lock the same way.
    private static bool IsSharingViolation(Exception exception)
        => exception is IOException { HResult: var result } and not (FileNotFoundException or DirectoryNotFoundException)
            && (OperatingSystem.IsWindows()
                ? result is unchecked((int)0x80070020) or unchecked((int)0x80070021)
                : result == (OperatingSystem.IsLinux() ? 11 : 35));

    // A file that cannot be read stays in the inventory as unclassifiable, with no Faces, so the runtime and maintenance
    // leave it alone and the report shows why. A healthy file another process holds for the moment, whose size and
    // modification time are unchanged, keeps its record instead.
    private (FontFileRecord Record, bool Reused, bool Verified) Unreadable(ObservedFile observed, FontFileRecord? existing, string error, bool transient)
    {
        (var size, var modified) = TryReadPathMetadata(observed.Path);
        if (transient && existing is { Health: FontFileHealth.Healthy } && existing.Size == size && existing.ModifiedUtc == modified)
        {
            _logger.LogWarning("[AssSubsetter] Font {Path} could not be read, and is unchanged since it was last read; its record is kept: {Reason}", observed.Path, error);
            return (Reuse(existing, observed), true, false);
        }

        _logger.LogWarning("[AssSubsetter] Font {Path} could not be read: {Reason}", observed.Path, error);
        return (CreateUnclassifiable(observed, size, modified, ReadOnlyMemory<byte>.Empty, "The font file could not be read: " + error), false, false);
    }

    private static (long Size, DateTimeOffset ModifiedUtc) ReadHandleMetadata(SafeFileHandle handle)
        => (RandomAccess.GetLength(handle), new DateTimeOffset(File.GetLastWriteTimeUtc(handle)));

    // The metadata of the file a path leads to, following links, read without opening the file.
    private static (long Size, DateTimeOffset ModifiedUtc) ReadPathMetadata(string path)
    {
        FileSystemInfo info = new FileInfo(path);
        if (info.LinkTarget is not null)
        {
            info = info.ResolveLinkTarget(returnFinalTarget: true) ?? info;
        }

        return info is FileInfo { Exists: true } file
            ? (file.Length, new DateTimeOffset(file.LastWriteTimeUtc))
            : (0, DateTimeOffset.MinValue);
    }

    private static (long Size, DateTimeOffset ModifiedUtc) TryReadPathMetadata(string path)
    {
        try
        {
            return ReadPathMetadata(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return (0, DateTimeOffset.MinValue);
        }
    }

    private void EnsureObservationStable(ObservedFile observed, SafeFileHandle handle, long size, DateTimeOffset modified)
    {
        if (ReadHandleMetadata(handle) != (size, modified) || _identityProvider.GetIdentity(observed.Path) != observed.PhysicalIdentity)
        {
            throw new IOException("Font changed while being scanned: " + observed.Path);
        }
    }

    private Discovery DiscoverFiles<TFile>(
        FontDirectoryPolicyResolver policy, IReadOnlyList<TFile> published, Func<TFile, string> getPath, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        progress?.Report(0);
        foreach (var root in policy.ConfiguredRoots)
        {
            if (!Directory.Exists(root.Path) && ((root.Policy & FontDirectoryPolicy.Custom) != 0 || published.Any(file => FontPathComparison.IsWithin(getPath(file), root.Path))))
            {
                throw new DirectoryNotFoundException("Configured font directory is unavailable: " + root.Path);
            }
        }

        var listing = EnumerateFiles(policy, cancellationToken);
        progress?.Report(2);
        var files = GroupPhysicalFiles(listing.Files, policy);
        progress?.Report(5);
        return new Discovery(files, listing.Inaccessible, listing.VanishedLinks);
    }

    // Walks every root once. Each physical directory is listed once, by its identity, so nested roots, a link back up
    // the tree, or two links to one folder add nothing twice. Folders reached without a link are listed first, so a
    // file keeps its real path whenever it has one; links are followed afterwards, fewest first. A folder that cannot
    // be listed is sorted by why, the same way on every platform: one that exists but cannot be read is skipped and
    // reported, so it does not stop the scan; a link whose target no longer resolves is reported for the caller to
    // weigh against the fonts it held; and a folder removed since its parent was listed holds no fonts any more.
    // A configured folder can be reached by another path first, through a link or a second mount of the same file
    // system. It is recognized by its identity, so its fonts keep its policy under whichever path they are listed.
    private Listing EnumerateFiles(FontDirectoryPolicyResolver policy, CancellationToken cancellationToken)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
            ReturnSpecialDirectories = false
        };
        var files = new List<DiscoveredPath>();
        var inaccessible = new List<string>();
        var vanishedLinks = new List<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var direct = new Stack<PendingDirectory>();
        var linked = new Queue<PendingDirectory>();
        var rootPolicies = new Dictionary<string, FontDirectoryPolicy>(StringComparer.Ordinal);
        foreach (var root in policy.GetScanRoots().Reverse())
        {
            direct.Push(new PendingDirectory(root.Path, false, 0, FontDirectoryPolicy.None));
            var key = DirectoryKey(root.Path);
            rootPolicies[key] = rootPolicies.GetValueOrDefault(key) | root.Policy;
        }

        while (direct.Count > 0 || linked.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Only the folders queued as links are links themselves; a folder below one is reached through it.
            var isLink = direct.Count == 0;
            (var directory, var viaLink, var linkDepth, var inheritedPolicy) = isLink ? linked.Dequeue() : direct.Pop();
            BeforeListingDirectory?.Invoke(directory);
            var identity = DirectoryKey(directory);
            if (!visited.Add(identity))
            {
                continue;
            }

            var folderPolicy = inheritedPolicy | rootPolicies.GetValueOrDefault(identity);

            List<FileSystemInfo> entries;
            try
            {
                entries = [.. new DirectoryInfo(directory).EnumerateFileSystemInfos("*", options)];
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                var fullPath = Path.GetFullPath(directory);
                var link = isLink ? GetLinkState(directory) : LinkState.NotALink;
                if (link == LinkState.Dangling)
                {
                    _logger.LogWarning("[AssSubsetter] Font folder link {Directory} no longer leads to a folder: {Reason}", directory, exception.Message);
                    vanishedLinks.Add(fullPath);
                }
                else if (exception is DirectoryNotFoundException or FileNotFoundException && HasUndecodableName(directory))
                {
                    _logger.LogWarning("[AssSubsetter] Font folder {Directory} was skipped: {Reason}", directory, UndecodableName);
                    inaccessible.Add(fullPath);
                }
                else if (link == LinkState.Removed || (exception is DirectoryNotFoundException or FileNotFoundException && WasRemoved(directory)))
                {
                    _logger.LogInformation("[AssSubsetter] Font folder {Directory} was removed during the scan.", directory);
                }
                else
                {
                    _logger.LogWarning("[AssSubsetter] Font folder {Directory} could not be read and was skipped: {Reason}", directory, exception.Message);
                    inaccessible.Add(fullPath);
                }

                continue;
            }

            foreach (var entry in entries)
            {
                if (entry is DirectoryInfo subdirectory)
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) == 0)
                    {
                        direct.Push(new PendingDirectory(subdirectory.FullName, viaLink, linkDepth, folderPolicy));
                    }
                    else if (linkDepth < MaximumDirectoryLinkDepth)
                    {
                        linked.Enqueue(new PendingDirectory(subdirectory.FullName, true, linkDepth + 1, folderPolicy));
                    }
                    else
                    {
                        _logger.LogWarning("[AssSubsetter] Font folder link {Directory} is nested too deeply and was not followed.", subdirectory.FullName);
                    }
                }
                else if (FontDirectoryPolicyResolver.IsSupportedFont(entry.Name))
                {
                    files.Add(new DiscoveredPath(Path.GetFullPath(entry.FullName), viaLink, folderPolicy));
                }
                else if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 && GetLinkState(entry.FullName) == LinkState.Dangling)
                {
                    // Unix lists a link whose target is gone as a file, whatever it led to. Whether it was a folder of
                    // fonts is weighed against the published inventory.
                    vanishedLinks.Add(Path.GetFullPath(entry.FullName));
                }
            }
        }

        return new Listing(files, inaccessible, vanishedLinks);
    }

    // Whether a link still leads somewhere. A link removed itself is not dangling, and one whose target cannot be told
    // for want of permission counts as leading somewhere, so its folder is kept as unreadable rather than lost.
    private static LinkState GetLinkState(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);
            if (info.LinkTarget is null)
            {
                return info.Exists ? LinkState.NotALink : LinkState.Removed;
            }

            return info.ResolveLinkTarget(returnFinalTarget: true) is { } target && Path.Exists(target.FullName) ? LinkState.Resolves : LinkState.Dangling;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return LinkState.Removed;
        }
        catch (IOException)
        {
            // A link loop, or more links in a row than the system follows.
            return LinkState.Dangling;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or SecurityException)
        {
            return LinkState.Resolves;
        }
    }

    // A folder is removed when it is gone while its parent is still there; when the parent is gone too, as on a share
    // that dropped off, the folder may come back and is treated as unreadable instead.
    private static bool WasRemoved(string directory)
    {
        try
        {
            return !Directory.Exists(directory) && Path.GetDirectoryName(Path.GetFullPath(directory)) is { } parent && Directory.Exists(parent);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
    }

    // A directory's physical identity, following links, or where none can be read, the full path of the folder a link
    // finally resolves to.
    private static string DirectoryKey(string directory)
    {
        try
        {
            if (NativeFontFileSystem.GetPhysicalIdentity(directory) is { } identity)
            {
                return identity;
            }

            var target = new DirectoryInfo(directory).ResolveLinkTarget(returnFinalTarget: true);
            return "path:" + FontPathComparison.Key(Path.GetFullPath(target?.FullName ?? directory));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            return "path:" + FontPathComparison.Key(Path.GetFullPath(directory));
        }
    }

    private FontFileRecord InspectFile(
        ObservedFile observed,
        FontDirectoryPolicyResolver policy,
        FontBuffers.Loan file,
        CoveragePages pages,
        byte[] hash,
        long size,
        DateTimeOffset modified,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte[]? suitcaseFont;
        OpenTypeContainer container;
        try
        {
            // A Mac font suitcase is read as the SFNT or TTC of its sfnt resources; its hash stays the file's own.
            suitcaseFont = MacFontSuitcase.ReadFont(file.Memory);
            container = OpenTypeFontReader.Read(suitcaseFont ?? file.Memory);
        }
        catch (InvalidDataException exception)
        {
            _logger.LogWarning("Font inventory refused {Path}: {Reason}", observed.Path, exception.Message);
            return CreateUnclassifiable(observed, size, modified, hash, exception.Message);
        }

        // Skia reads every Face of a collection from one view of the bytes already in memory, pinned until Skia
        // releases its last reference instead of copied.
        var faces = new List<FontFaceRecord>(container.Faces.Count);
        var errors = new List<(int FaceIndex, string Error)>();
        using (var skiaData = suitcaseFont is null ? SkiaFaceLoader.Wrap(file) : SkiaFaceLoader.Wrap(suitcaseFont))
        {
            foreach (var face in container.Faces)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var inspected = FontFaceInspector.InspectForInventory(skiaData, face);
                if (!inspected.IsClassifiable)
                {
                    errors.Add((face.FaceIndex, inspected.Error ?? "Font Face could not be classified."));
                    continue;
                }

                faces.Add(new FontFaceRecord
                {
                    FaceIndex = face.FaceIndex,
                    StrictFingerprint = FontFingerprintBuilder.BuildStrictFingerprint(face),
                    FamilyName = inspected.FamilyName,
                    StyleName = inspected.StyleName,
                    Names = inspected.Names,
                    NameRecords = inspected.NameRecords,
                    UnicodeCoverage = UnicodeRangeCollection.Create([.. inspected.UnicodeCoverage], pages),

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
                    IsRuntimePreferred = (observed.Policy & FontDirectoryPolicy.Preferred) != 0
                });
            }
        }

        if (errors.Count > 0)
        {
            var error = container.Faces.Count == 1
                ? errors[0].Error
                : $"{errors.Count} of {container.Faces.Count} Faces could not be classified. Face {errors[0].FaceIndex}: {errors[0].Error}";
            _logger.LogWarning("Font inventory refused {Path}: {Reason}", observed.Path, error);

            // A collection keeps the Faces that classify, for the runtime, while the file as a whole stays
            // unclassifiable, which keeps maintenance from moving or renaming it.
            return CreateUnclassifiable(observed, size, modified, hash, error) with { Faces = faces };
        }

        return Describe(observed, size, modified, hash) with { Health = FontFileHealth.Healthy, Faces = faces };
    }

    private static FontFileRecord CreateUnclassifiable(
        ObservedFile observed,
        long size,
        DateTimeOffset modified,
        ReadOnlyMemory<byte> hash,
        string error)
        => Describe(observed, size, modified, hash) with { Health = FontFileHealth.Unclassifiable, Error = error };

    private static FontFileRecord Describe(ObservedFile observed, long size, DateTimeOffset modified, ReadOnlyMemory<byte> hash) => new()
    {
        Path = observed.Path,
        NormalizedPath = NormalizePath(observed.Path),
        PhysicalIdentity = observed.PhysicalIdentity,
        PathAliases = observed.Aliases,
        Size = size,
        ModifiedUtc = modified,
        Sha256 = hash,
        DirectoryPolicy = observed.Policy,
        LinkKind = observed.LinkKind,
        Faces = []
    };

    // Groups the paths of one physical file. A path reached through a directory link joins the file's other paths as a
    // hard-link alias only when the file has at least that many links; otherwise it is the same link seen twice, and
    // only the paths not reached through a link are kept. A path not reached through a link is preferred as the file's.
    private ObservedFile[] GroupPhysicalFiles(IReadOnlyList<DiscoveredPath> paths, FontDirectoryPolicyResolver policy)
    {
        return
        [
            .. paths
                .DistinctBy(discovered => discovered.Path, FontPathComparison.Comparer)
                .Select(discovered =>
                {
                    var path = discovered.Path;
                    var info = new FileInfo(path);
                    var linkKind = info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0
                        ? FontLinkKind.SymbolicOrReparsePoint
                        : FontLinkKind.None;
                    string physicalIdentity;
                    string? identityError = null;
                    try
                    {
                        physicalIdentity = _identityProvider.GetIdentity(path);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                        && (exception is not (FileNotFoundException or DirectoryNotFoundException) || IsStillListed(path)))
                    {
                        // A file that is gone means the folder changed, and stops the scan. One still listed whose
                        // identity reads as missing is a link whose target is gone, as Windows reports it; Unix reports
                        // it when the file is opened instead. Either way it is kept as a file that cannot be read.
                        physicalIdentity = Path.GetFullPath(path);
                        identityError = exception.Message;
                    }

                    var groupingIdentity = linkKind == FontLinkKind.SymbolicOrReparsePoint ? physicalIdentity + "\0" + path : physicalIdentity;
                    return new ObservedPath(path, groupingIdentity, physicalIdentity, linkKind, policy.GetPolicy(path) | discovered.FolderPolicy, discovered.ViaDirectoryLink, identityError);
                })
                .GroupBy(observed => observed.GroupingIdentity, StringComparer.Ordinal)
                .Select(group =>
                {
                    ObservedPath[] members = [.. group];
                    if (members.Length > 1 && members.Any(member => member.ViaDirectoryLink)
                        && _identityProvider.GetLinkCount(members[0].Path) < members.Length)
                    {
                        ObservedPath[] direct = [.. members.Where(member => !member.ViaDirectoryLink)];
                        members = direct.Length > 0 ? direct : [members.MinBy(member => member.Path, FontPathComparison.Comparer)!];
                    }

                    var canonical = members
                        .OrderByDescending(member => (member.Policy & FontDirectoryPolicy.Preferred) != 0)
                        .ThenBy(member => member.ViaDirectoryLink)
                        .ThenBy(member => member.Path, FontPathComparison.Comparer)
                        .First();
                    var combinedPolicy = members.Aggregate(FontDirectoryPolicy.None, (current, member) => current | member.Policy);
                    string[] aliases = [.. members.Where(member => member.Path != canonical.Path).Select(member => member.Path).OrderBy(path => path, FontPathComparison.Comparer)];
                    return new ObservedFile(canonical.Path, canonical.PhysicalIdentity, canonical.LinkKind, combinedPolicy, aliases, canonical.IdentityError);
                })
                .OrderBy(file => file.Path, FontPathComparison.Comparer)
        ];
    }

    private static FontFileRecord Reuse(FontFileRecord source, ObservedFile observed)
    {
        return source with
        {
            Id = 0,
            GenerationId = 0,
            Path = observed.Path,
            NormalizedPath = NormalizePath(observed.Path),
            PhysicalIdentity = observed.PhysicalIdentity,
            PathAliases = observed.Aliases,
            DirectoryPolicy = observed.Policy,
            LinkKind = observed.LinkKind,
            Faces = ReuseFaces(source, observed.Policy)
        };
    }

    // Reused Faces start as newly inspected ones do: the last publication's scores and preference were for its own files
    // and folders, and the coming analysis writes new ones.
    private static IReadOnlyList<FontFaceRecord> ReuseFaces(FontFileRecord source, FontDirectoryPolicy policy)
        => [.. source.Faces.Select(face => face with { Id = 0, RetentionScore = 0, IsRuntimePreferred = (policy & FontDirectoryPolicy.Preferred) != 0 })];

    private static string NormalizePath(string path) => FontPathComparison.Key(Path.GetFullPath(path));

    private readonly record struct PendingDirectory(string Path, bool ViaLink, int LinkDepth, FontDirectoryPolicy InheritedPolicy);

    // The published records a scan can reuse. A file is looked up by its path first, where its file system may have
    // another device number since it was recorded, and then by its identity, which finds it after a move.
    private sealed class ReusableRecords(IReadOnlyList<FontFileRecord> records, IReadOnlyList<ObservedFile> observed)
    {
        private readonly Dictionary<string, FontFileRecord> _byPath = records.DistinctBy(record => record.Path, FontPathComparison.Comparer).ToDictionary(record => record.Path, FontPathComparison.Comparer);
        private readonly Dictionary<string, FontFileRecord> _byIdentity = records.DistinctBy(record => record.PhysicalIdentity, StringComparer.Ordinal).ToDictionary(record => record.PhysicalIdentity, StringComparer.Ordinal);
        private readonly HashSet<string> _observedIdentities = observed.Select(file => file.PhysicalIdentity).ToHashSet(StringComparer.Ordinal);

        internal FontFileRecord? Find(ObservedFile file)
            => _byPath.TryGetValue(file.Path, out var record) && PhysicalFileIdentity.IsSameFile(record.PhysicalIdentity, file.PhysicalIdentity)
                ? record
                : _byIdentity.GetValueOrDefault(file.PhysicalIdentity);

        // Whether a reused record's identity differs from the observed one and names no other file of this scan.
        internal bool IsRemounted(ObservedFile file, FontFileRecord record)
            => record.PhysicalIdentity != file.PhysicalIdentity && !_observedIdentities.Contains(record.PhysicalIdentity);
    }

    // What the inspections of one scan share.
    private sealed record ScanMemory(FontBuffers Files, CoveragePages Pages);

    private sealed record Observation(
        IReadOnlyList<FontFileRecord> Records, int ReusedCount, int VerifiedCount, IReadOnlyList<string> CarriedPaths, IReadOnlyList<string> VanishedLinks);

    private sealed record Discovery(ObservedFile[] Files, IReadOnlyList<string> InaccessibleDirectories, IReadOnlyList<string> VanishedLinks);

    private sealed record Listing(List<DiscoveredPath> Files, List<string> Inaccessible, List<string> VanishedLinks);

    private sealed record DiscoveredPath(string Path, bool ViaDirectoryLink, FontDirectoryPolicy FolderPolicy);

    private sealed record ObservedPath(
        string Path,
        string GroupingIdentity,
        string PhysicalIdentity,
        FontLinkKind LinkKind,
        FontDirectoryPolicy Policy,
        bool ViaDirectoryLink,
        string? IdentityError);

    private sealed record ObservedFile(
        string Path,
        string PhysicalIdentity,
        FontLinkKind LinkKind,
        FontDirectoryPolicy Policy,
        IReadOnlyList<string> Aliases,
        string? IdentityError);
}
