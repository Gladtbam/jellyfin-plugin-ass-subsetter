using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Jellyfin.Plugin.AssSubsetter.Fonts.Scanning;
using Jellyfin.Plugin.AssSubsetter.Models;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Runtime;

/// <summary>
/// Owns the published in-memory font lookup snapshot and read leases used by subtitle processing.
/// </summary>
public sealed class RuntimeFontLibrary : IDisposable, IFontDependencyObserver
{
    private readonly IFontRepository _repository;
    private readonly FontInventoryScanner _scanner;
    private readonly FontMaintenanceCoordinator _coordinator;
    private readonly Func<RuntimeFontFace, bool> _canSelect;
    private readonly Func<CancellationToken, Task<IReadOnlyCollection<string>?>>? _computeQuarantineFences;
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private readonly SubtitleFontRequestCache _subtitleRequests = new();
    private readonly AsyncLocal<SubtitleFontDependencyValidation?> _dependencyValidation = new();
    private PublishedFonts _published = PublishedFonts.Empty;

    // Whether _published holds a publication, guarded by _loadGate.
    private bool _snapshotLoaded;

    /// <summary>Initializes a new instance of the <see cref="RuntimeFontLibrary"/> class backed by SQLite.</summary>
    /// <param name="repository">The durable font catalog.</param>
    /// <param name="scanner">The staged inventory scanner.</param>
    /// <param name="coordinator">The file read/maintenance coordinator.</param>
    /// <param name="computeQuarantineFences">
    ///     Recomputes the quarantine fences against a newly published inventory, or returns <see langword="null"/> to keep
    ///     the current ones. Without it, fences set by quarantine stay until restart.
    /// </param>
    public RuntimeFontLibrary(
        IFontRepository repository,
        FontInventoryScanner scanner,
        FontMaintenanceCoordinator coordinator,
        Func<CancellationToken, Task<IReadOnlyCollection<string>?>>? computeQuarantineFences = null)
    {
        _computeQuarantineFences = computeQuarantineFences;
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _canSelect = face => _coordinator.IsPathAvailable(face.Path);
    }

    /// <summary>Gets a value indicating whether the current snapshot holds any font.</summary>
    internal bool HasFonts => !Volatile.Read(ref _published).Index.IsEmpty;

    /// <summary>Gets a number that changes with every published snapshot, so a result can tell that it is out of date.</summary>
    internal long SnapshotVersion => Volatile.Read(ref _published).Version;

    /// <summary>
    /// Finds the fonts of one subtitle that no Face of the current snapshot matches, and those whose matched family
    /// lacks characters the subtitle draws. Selects as a conversion does, but reads no font file.
    /// </summary>
    /// <param name="requests">The characters drawn with each requested font.</param>
    /// <returns>One entry per request the library cannot fully draw.</returns>
    internal IReadOnlyList<MissingFont> FindMissingFonts(IEnumerable<KeyValuePair<FontDescriptor, HashSet<uint>>> requests)
    {
        ArgumentNullException.ThrowIfNull(requests);
        var snapshot = Volatile.Read(ref _published);
        var missing = new List<MissingFont>();
        foreach (var (descriptor, characters) in requests)
        {
            var selection = snapshot.Index.Resolve(descriptor, _canSelect, characters);
            uint[] undrawn = [.. FontFallbackIndex.UncoveredCharacters([(characters, selection)]).Where(MissingFont.IsVisible)];
            if (undrawn.Length > 0)
            {
                // Characters no Face of the family has stay with the primary, so that is the file that lacks them.
                missing.Add(new MissingFont(descriptor.FontName, selection?.Primary.Path, undrawn));
            }
        }

        return missing;
    }

    /// <summary>Describes the fonts a subtitle's output is drawn from in the current snapshot, for its cache identity.</summary>
    /// <param name="sourcePath">The source subtitle.</param>
    /// <param name="includeFallback">Whether the output also draws what no requested font covers, as a SUP does.</param>
    /// <returns>The dependencies.</returns>
    internal SubtitleFontDependencies GetSubtitleDependencies(string sourcePath, bool includeFallback = false)
    {
        var requests = _subtitleRequests.Get(sourcePath);
        var snapshot = Volatile.Read(ref _published);
        var selections = new Dictionary<string, string>(StringComparer.Ordinal);
        var resolved = includeFallback ? new List<(IReadOnlyCollection<uint>, FontSelection?)>(requests.Count) : null;
        foreach (var request in requests)
        {
            var selection = snapshot.Index.Resolve(request.Descriptor, _canSelect, request.Characters);

            // Production SQLite snapshots always project SHA-256. An incomplete
            // custom snapshot must fail content validation rather than read without a lease.
            selections[request.CanonicalKey] = SubtitleFontDependencies.SelectionIdentity(selection, PublishedHash);
            resolved?.Add((request.Characters, selection));
        }

        // Computed by the same function, from the same selections, as AcquireFontsAsync computes it for conversion.
        var fallback = resolved is null
            ? null
            : snapshot.Fallback.Plan(FontFallbackIndex.UncoveredCharacters(resolved), _canSelect).Identity(PublishedHash);
        return new SubtitleFontDependencies(selections, fallback);
    }

    internal SubtitleFontDependencyValidation BeginDependencyValidation(SubtitleFontDependencies dependencies)
    {
        var previous = _dependencyValidation.Value;
        var validation = new SubtitleFontDependencyValidation(dependencies, () => _dependencyValidation.Value = previous);
        _dependencyValidation.Value = validation;
        return validation;
    }

    /// <inheritdoc />
    void IFontDependencyObserver.ObserveFile(string path, string contentHash) => _dependencyValidation.Value?.ObserveFile(path, contentHash);

    /// <inheritdoc />
    void IFontDependencyObserver.ObserveRequest(FontRequest request, FontSelection? selection) => _dependencyValidation.Value?.ObserveRequest(request, selection);

    /// <inheritdoc />
    void IFontDependencyObserver.ObserveFallback(FontFallbackPlan plan) => _dependencyValidation.Value?.ObserveFallback(plan);

    /// <summary>
    /// Selects the Faces of every font request of one subtitle from one snapshot and leases each file they use once,
    /// so a file shared by several requests or Faces is read once.
    /// </summary>
    /// <param name="requests">The subtitle's font requests.</param>
    /// <param name="cancellationToken">Cancels waiting for stable file leases.</param>
    /// <returns>The selections and their leases.</returns>
    internal Task<FontAcquisition> AcquireFontsAsync(IReadOnlyList<FontRequest> requests, CancellationToken cancellationToken)
        => AcquireFontsAsync(requests, includeFallback: false, cancellationToken);

    /// <summary>
    /// Selects the Faces of every font request of one subtitle from one snapshot, and optionally the fallback Faces
    /// for what they do not cover, and leases each file they use once.
    /// </summary>
    /// <param name="requests">The subtitle's font requests.</param>
    /// <param name="includeFallback">Whether to choose and lease fallback Faces, which only a SUP draws with.</param>
    /// <param name="cancellationToken">Cancels waiting for stable file leases.</param>
    /// <returns>The selections, the fallback plan, and their leases.</returns>
    internal async Task<FontAcquisition> AcquireFontsAsync(IReadOnlyList<FontRequest> requests, bool includeFallback, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requests);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = Volatile.Read(ref _published);
            FontSelection?[] selections = [.. requests.Select(request => snapshot.Index.Resolve(request.Descriptor, _canSelect, request.Characters))];
            var fallback = includeFallback
                ? snapshot.Fallback.Plan(
                    FontFallbackIndex.UncoveredCharacters(requests.Select((request, index) => (request.Characters, selections[index]))),
                    _canSelect)
                : FontFallbackPlan.None;
            RuntimeFontFace[] faces =
            [
                .. selections
                    .SelectMany(selection => selection?.Parts ?? [])
                    .Concat(fallback.Parts)
                    .Select(part => part.Face)
                    .DistinctBy(face => FontAcquisition.PathKey(face.Path), FontPathComparison.Comparer)
                    .OrderBy(face => FontAcquisition.PathKey(face.Path), FontPathComparison.Comparer)
            ];

            // Exclusive maintenance takes its paths in the same order, so holding earlier leases while waiting for a
            // later path cannot deadlock against it.
            var leases = new List<FontFileLease>(faces.Length);
            try
            {
                foreach (var face in faces)
                {
                    leases.Add(await _coordinator.AcquireReadAsync(face, cancellationToken).ConfigureAwait(false));
                }
            }
            catch
            {
                await ReleaseAsync(leases).ConfigureAwait(false);
                throw;
            }

            var selected = selections.SelectMany(selection => selection?.Parts ?? []).Concat(fallback.Parts).All(part => _canSelect(part.Face));
            if (selected && ReferenceEquals(snapshot, Volatile.Read(ref _published)))
            {
                return new FontAcquisition(selections, leases, fallback);
            }

            await ReleaseAsync(leases).ConfigureAwait(false);
        }
    }

    private static async Task ReleaseAsync(List<FontFileLease> leases)
    {
        foreach (var lease in leases)
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Releases synchronization resources owned by the library.</summary>
    public void Dispose() => _loadGate.Dispose();

    /// <summary>Restores durable path fences within the same boundary as startup snapshot publication.</summary>
    /// <param name="restoreFencesAsync">Restores maintenance fences before the snapshot becomes visible.</param>
    /// <param name="cancellationToken">A token that cancels repository access.</param>
    /// <returns>A task representing guarded snapshot publication.</returns>
    public async Task LoadPublishedSnapshotAsync(Func<CancellationToken, Task>? restoreFencesAsync, CancellationToken cancellationToken)
    {
        await _loadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _repository.InitializeAsync(cancellationToken).ConfigureAwait(false);
            if (restoreFencesAsync is not null)
            {
                await restoreFencesAsync(cancellationToken).ConfigureAwait(false);
            }

            await LoadPublishedFacesAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _loadGate.Release();
        }
    }

    /// <summary>
    /// Loads the published snapshot when startup could not, so an analysis that finds nothing to publish still leaves
    /// subtitles with fonts. The analysis has just proven that the publication matches the folders, so no renamed path
    /// needs a fence, only the quarantined ones do.
    /// </summary>
    /// <param name="cancellationToken">Cancels repository access.</param>
    /// <returns>Whether the snapshot was loaded by this call.</returns>
    public async Task<bool> EnsurePublishedSnapshotLoadedAsync(CancellationToken cancellationToken)
    {
        await _loadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_snapshotLoaded)
            {
                return false;
            }

            if (_computeQuarantineFences is not null && await _computeQuarantineFences(cancellationToken).ConfigureAwait(false) is { } fences)
            {
                _coordinator.ReplaceQuarantineFences(fences);
            }

            await LoadPublishedFacesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _loadGate.Release();
        }
    }

    private async Task LoadPublishedFacesAsync(CancellationToken cancellationToken)
    {
        var faces = await _repository.LoadPublishedRuntimeFacesAsync(cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _published, new PublishedFonts(faces));
        _snapshotLoaded = true;
    }

    /// <summary>Stages an inventory generation without changing the published runtime snapshot.</summary>
    /// <param name="progress">Receives percentage completion.</param>
    /// <param name="forceRebuild">Forces rebuilding derived data.</param>
    /// <param name="cancellationToken">Cancels the scan and retains the previous snapshot.</param>
    /// <returns>The staged generation identifier.</returns>
    public Task<FontInventoryScanResult> StageInventoryAsync(IProgress<double>? progress = null, bool forceRebuild = false, CancellationToken cancellationToken = default)
        => _scanner.StageAsync(progress, forceRebuild, cancellationToken);

    /// <summary>Validates the captured inputs before publication.</summary>
    /// <param name="scan">The completed scan.</param>
    /// <param name="cancellationToken">Cancels validation.</param>
    /// <param name="progress">Optional progress during final input verification.</param>
    /// <returns>A task representing validation.</returns>
    public Task ValidatePublicationInputsAsync(FontInventoryScanResult scan, CancellationToken cancellationToken, IProgress<double>? progress = null)
        => _scanner.ValidatePublicationInputsAsync(scan, cancellationToken, progress);

    /// <summary>Publishes a completed analysis generation and its prepared runtime index under the startup-load boundary.</summary>
    /// <param name="batch">The complete unpersisted analysis.</param>
    /// <param name="cancellationToken">Cancels before durable publication.</param>
    /// <returns>A task representing publication.</returns>
    /// <param name="preparedCandidates">The candidate result prepared before final input validation.</param>
    public async Task<AnalysisBatch> PublishAnalyzedGenerationAsync(AnalysisBatch batch, CancellationToken cancellationToken, FontRenameCandidatePreparation? preparedCandidates = null)
    {
        ArgumentNullException.ThrowIfNull(batch);

        await _loadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (batch.Status != AnalysisBatchStatus.Complete || batch.Id != 0)
            {
                throw new InvalidOperationException("Publication requires a completed unpersisted analysis.");
            }

            var faces = await _repository.LoadRuntimeFacesAsync(batch.GenerationId, cancellationToken).ConfigureAwait(false);
            var scores = batch.FaceScores.ToDictionary(face => face.FaceId);
            var prepared = new PublishedFonts(
            [
                .. faces.Select(face => scores.TryGetValue(face.FaceId, out var score)
                    ? face with { RetentionScore = score.RetentionScore, IsRuntimePreferred = score.IsRuntimePreferred }
                    : face)
            ]);
            cancellationToken.ThrowIfCancellationRequested();
            var published = await _repository.PublishAnalysisAsync(batch, cancellationToken, preparedCandidates).ConfigureAwait(false);

            // The new inventory no longer lists a quarantined file unless the scan saw it before it moved, so fences set
            // by quarantine are recomputed against it rather than kept until restart. New fences take effect before the
            // snapshot changes and stale ones are dropped after, so no reader sees fewer fences than either needs.
            var quarantineFences = _computeQuarantineFences is null
                ? null
                : await _computeQuarantineFences(CancellationToken.None).ConfigureAwait(false);
            foreach (var path in quarantineFences ?? [])
            {
                _coordinator.SetPathAvailable(path, false);
            }

            Volatile.Write(ref _published, prepared);
            _snapshotLoaded = true;
            _coordinator.ClearRenameFences();
            if (quarantineFences is not null)
            {
                _coordinator.ReplaceQuarantineFences(quarantineFences);
            }

            return published;
        }
        finally
        {
            _loadGate.Release();
        }
    }

    /// <summary>Finds a Face that can cover the subtitle characters in the current memory snapshot.</summary>
    /// <param name="descriptor">The requested ASS font attributes.</param>
    /// <param name="requiredCharacters">Unicode scalar values used by the subtitle for this font.</param>
    /// <param name="cancellationToken">Cancels waiting for a stable file lease.</param>
    /// <returns>A stable file lease, or <see langword="null"/> when the snapshot is cold or no Face matches.</returns>
    public async Task<FontFileLease?> AcquireFontAsync(FontDescriptor descriptor, IReadOnlyCollection<uint> requiredCharacters, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        while (true)
        {
            var snapshot = Volatile.Read(ref _published);
            var face = snapshot.Index.Find(descriptor, _canSelect, requiredCharacters);
            if (face is null)
            {
                return null;
            }

            var lease = await _coordinator.AcquireReadAsync(face, cancellationToken).ConfigureAwait(false);
            if (_canSelect(face) && ReferenceEquals(snapshot, Volatile.Read(ref _published)))
            {
                return lease;
            }

            await lease.DisposeAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private static string PublishedHash(RuntimeFontFace face) => string.IsNullOrEmpty(face.ContentHash) ? "unpublished" : face.ContentHash;

    /// <summary>
    /// The lookup and fallback indexes of one published snapshot, swapped together so that a selection and the
    /// fallback for what it lacks always come from the same Faces.
    /// </summary>
    private sealed class PublishedFonts
    {
        private static long _lastVersion;

        // Ordering a large library for fallback takes tens of milliseconds, which only SUP output needs, so it is
        // built on first use rather than on every publish.
        private readonly Lazy<FontFallbackIndex> _fallback;

        internal PublishedFonts(IReadOnlyList<RuntimeFontFace> faces)
        {
            Index = new RuntimeFontIndex(faces);
            _fallback = new Lazy<FontFallbackIndex>(() => new FontFallbackIndex(faces), LazyThreadSafetyMode.ExecutionAndPublication);
        }

        internal static PublishedFonts Empty { get; } = new([]);

        internal long Version { get; } = Interlocked.Increment(ref _lastVersion);

        internal RuntimeFontIndex Index { get; }

        internal FontFallbackIndex Fallback => _fallback.Value;
    }
}
