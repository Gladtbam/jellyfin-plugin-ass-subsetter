using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Jellyfin.Plugin.AssSubsetter.Native;
using SkiaSharp;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <summary>Loads lightweight catalog evidence and reuses versioned deep glyph evidence for unchanged candidate files.</summary>
public sealed class PhysicalFontAnalysisEvidenceSource : IFontAnalysisEvidenceSource
{
    // Only the libraries that produce the evidence are part of the key. A runtime or host kernel update leaves the
    // evidence unchanged, and keying on it would discard every cached result and re-analyse the whole library. The
    // evidence keeps the names the inspector decoded, so a new inspection version is part of it.
    internal static readonly string DeepEvidenceKey = string.Join(
        '|',
        "deep-v16",
        "inspection-" + FontFaceInspector.InspectionVersion.ToString(CultureInfo.InvariantCulture),
        RuntimeInformation.ProcessArchitecture,
        typeof(SKTypeface).Assembly.GetName().Version,
        HarfBuzzSubsetNative.GetNativeVersion(),
        FreeTypeNative.IsAvailable,
        FreeTypeNative.NativeVersion,
        LibassFontVerifier.IsAvailable,
        LibassFontVerifier.NativeVersion);

    // Payloads are large next to the evidence read from them, so only a few files' are in memory at once.
    private const int PayloadsPerLoad = 8;

    internal static readonly string AnalysisCompatibilityKey = FontDuplicateAnalyzer.CurrentEvidenceVersion + "|" + DeepEvidenceKey;

    private readonly IFontAnalysisEvidenceRepository _repository;
    private readonly Func<string, CancellationToken, Task<byte[]>> _readFile;
    private readonly Func<byte[], int, InspectedFontFace, FontVerificationStatus> _verifyFreeType;
    private readonly Func<byte[], InspectedFontFace, FontVerificationStatus> _verifyLibass;
    private readonly Func<int> _inspectionConcurrency;
    private InventorySnapshot? _inventorySnapshot;

    /// <summary>Initializes a new instance of the <see cref="PhysicalFontAnalysisEvidenceSource"/> class.</summary>
    /// <param name="repository">The durable staged and published font inventory.</param>
    public PhysicalFontAnalysisEvidenceSource(IFontAnalysisEvidenceRepository repository)
        : this(repository, FontFileContent.ReadAllBytesAsync)
    {
    }

    internal PhysicalFontAnalysisEvidenceSource(
        IFontAnalysisEvidenceRepository repository,
        Func<string, CancellationToken, Task<byte[]>> readFile,
        Func<byte[], int, InspectedFontFace, FontVerificationStatus>? verifyFreeType = null,
        Func<byte[], InspectedFontFace, FontVerificationStatus>? verifyLibass = null,
        Func<int>? inspectionConcurrency = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _readFile = readFile ?? throw new ArgumentNullException(nameof(readFile));
        _verifyFreeType = verifyFreeType ?? FreeTypeFontVerifier.Verify;
        _verifyLibass = verifyLibass ?? LibassFontVerifier.Verify;
        _inspectionConcurrency = inspectionConcurrency ?? (static () => 2);
    }

    /// <summary>Loads lightweight candidate-bucketing evidence belonging exclusively to the requested generation.</summary>
    /// <param name="generationId">The inventory generation to analyze.</param>
    /// <param name="cancellationToken">A token that cancels catalog access.</param>
    /// <returns>The immutable lightweight analysis and retention snapshot.</returns>
    public async Task<FontAnalysisSnapshot> LoadAsync(long generationId, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(generationId);
        var inventory = await _repository.LoadInventoryAsync(generationId, cancellationToken).ConfigureAwait(false);
        if (inventory.Any(file => file.GenerationId != generationId))
        {
            throw new InvalidOperationException("The requested inventory generation contains mismatched file records.");
        }

        Volatile.Write(ref _inventorySnapshot, new InventorySnapshot(
            generationId,
            inventory.ToDictionary(file => file.Id)));
        FontFileRecord[] generationFiles = [.. inventory.Where(file => file.Faces.Count > 0)];
        var faces = new List<FontFaceEvidence>(generationFiles.Sum(file => file.Faces.Count));
        var retentionFiles = new List<FontRetentionFile>(generationFiles.Length);
        foreach (var file in generationFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FontRetentionFace[] retentionFaces =
            [
                .. file.Faces
                    .Select(face => new FontRetentionFace(
                        face.Id,
                        face.Technology,
                        file.Health == FontFileHealth.Healthy,
                        new FontRetentionQualityEvidence(new HashSet<FontQualitySignal>(), null)))
            ];
            foreach (var face in file.Faces)
            {
                faces.Add(LightweightFace(file, face));
            }

            retentionFiles.Add(RetentionFile(file, retentionFaces));
        }

        return new FontAnalysisSnapshot(faces, new DirectoryPolicySnapshot(retentionFiles));
    }

    /// <summary>Drops the inventory an analysis of the generation kept, with what that analysis learned about it.</summary>
    /// <param name="generationId">The inventory generation the analysis read.</param>
    public void Release(long generationId)
    {
        var snapshot = Volatile.Read(ref _inventorySnapshot);
        if (snapshot?.GenerationId == generationId)
        {
            Interlocked.CompareExchange(ref _inventorySnapshot, null, snapshot);
        }
    }

    /// <summary>Loads complete comparison evidence only for selected candidate physical files, reusing verified cache entries.</summary>
    /// <param name="generationId">The staged or published inventory generation.</param>
    /// <param name="fileIds">The distinct candidate physical-file identifiers.</param>
    /// <param name="glyphFaceIds">The Faces whose rendered glyphs are fingerprinted, or <see langword="null"/> for every Face.</param>
    /// <param name="cancellationToken">A token that cancels file reading or glyph evidence construction.</param>
    /// <returns>The replacement deep Face and file-quality evidence.</returns>
    public async Task<FontDeepAnalysisEvidence> LoadFilesAsync(
        long generationId,
        IReadOnlyList<long> fileIds,
        IReadOnlySet<long>? glyphFaceIds,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(generationId);
        ArgumentNullException.ThrowIfNull(fileIds);
        HashSet<long> requested = [.. fileIds];
        if (requested.Count != fileIds.Count || requested.Any(fileId => fileId <= 0))
        {
            throw new ArgumentException("Candidate physical-file identifiers must be distinct and positive.", nameof(fileIds));
        }

        var snapshot = Volatile.Read(ref _inventorySnapshot);
        if (snapshot is null || snapshot.GenerationId != generationId)
        {
            var inventory = await _repository.LoadInventoryAsync(generationId, cancellationToken).ConfigureAwait(false);
            if (inventory.Any(file => file.GenerationId != generationId))
            {
                throw new InvalidOperationException("The requested inventory generation contains mismatched file records.");
            }

            snapshot = new InventorySnapshot(generationId, inventory.ToDictionary(file => file.Id));
            Volatile.Write(ref _inventorySnapshot, snapshot);
        }

        FontFileRecord[] selected =
        [
            .. requested
                .Where(snapshot.Files.ContainsKey)
                .Select(fileId => snapshot.Files[fileId])
                .OrderBy(file => file.Id)
        ];
        if (selected.Length != requested.Count)
        {
            throw new InvalidOperationException("One or more candidate physical files are absent from the requested inventory.");
        }

        var glyphIndexesByFile = glyphFaceIds is null
            ? null
            : Array.ConvertAll(selected, file => file.Faces.Where(face => glyphFaceIds.Contains(face.Id)).Select(face => face.FaceIndex).ToHashSet());
        var evidenceByIndex = new (FileEvidence? Evidence, bool Save)[selected.Length];

        // A load for rendered fingerprints follows the first load of a batch and inspects some of its files again.
        // Only the previous load's statuses are offered, which stays within the analyzer's per-batch memory bound.
        var earlierVerifications = snapshot.LastLoadVerifications;
        var verifications = new ConcurrentDictionary<VerificationKey, Dictionary<string, FontVerificationStatus>>();
        var uncached = new List<int>();
        foreach (var indexes in Enumerable.Range(0, selected.Length).Chunk(PayloadsPerLoad))
        {
            var payloads = await LoadCachedPayloadsAsync([.. indexes.Select(index => selected[index])], cancellationToken).ConfigureAwait(false);
            foreach (var index in indexes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (snapshot.UnclassifiableFiles.TryGetValue(selected[index].Id, out var unclassifiable))
                {
                    evidenceByIndex[index] = (unclassifiable, false);
                    continue;
                }

                var cached = payloads.TryGetValue(selected[index].Id, out var payload)
                    ? RebindCachedEvidence(selected[index], payload, glyphIndexesByFile?[index])
                    : null;
                evidenceByIndex[index] = (cached, false);
                if (cached is null)
                {
                    uncached.Add(index);
                }
            }
        }

        var contentGroups = uncached.GroupBy(index => (selected[index].Size, Convert.ToHexString(selected[index].Sha256.Span))).ToArray();
        var concurrency = Math.Clamp(_inspectionConcurrency(), 1, Environment.ProcessorCount);
        if (contentGroups.Length > 1 && concurrency > 1)
        {
            var options = new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = cancellationToken };
            await Parallel.ForEachAsync(contentGroups, options, InspectGroupAsync).ConfigureAwait(false);
        }
        else
        {
            foreach (var group in contentGroups)
            {
                await InspectGroupAsync(group, cancellationToken).ConfigureAwait(false);
            }
        }

        var faces = new List<FontFaceEvidence>(selected.Sum(file => file.Faces.Count));
        var retentionFiles = new List<FontRetentionFile>(selected.Length);
        foreach (var resolved in evidenceByIndex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var evidence = resolved.Evidence ?? throw new InvalidOperationException("A requested physical file has no deep analysis result.");
            if (resolved.Save)
            {
                var payload = FontDeepEvidenceJson.Serialize(new FontDeepAnalysisEvidence(evidence.Faces, [evidence.RetentionFile]));
                await _repository.SaveDeepEvidenceAsync(evidence.RetentionFile.FileId, DeepEvidenceKey, payload, cancellationToken).ConfigureAwait(false);
            }

            faces.AddRange(evidence.Faces);
            retentionFiles.Add(evidence.RetentionFile);
        }

        snapshot.LastLoadVerifications = verifications;
        return new FontDeepAnalysisEvidence(faces, retentionFiles);

        async ValueTask InspectGroupAsync(IEnumerable<int> group, CancellationToken token)
        {
            // Identical copies can share the union of requested Face indexes.
            var glyphIndexes = glyphIndexesByFile is null
                ? null
                : group.SelectMany(index => glyphIndexesByFile[index]).ToHashSet();
            FileEvidence? shared = null;
            foreach (var index in group)
            {
                token.ThrowIfCancellationRequested();
                var evidence = await InspectFileAsync(selected[index], shared, glyphIndexes, earlierVerifications, verifications, token)
                    .ConfigureAwait(false);
                var reusable = evidence.Faces.Count > 0 && evidence.Faces.All(face => face.IsClassifiable);
                if (reusable)
                {
                    shared ??= evidence;
                }
                else if (evidence.Faces.Count > 0 && evidence.Faces.All(face => !face.IsClassifiable))
                {
                    // Never cached durably, so without this every later load in the run would read the file again.
                    snapshot.UnclassifiableFiles.TryAdd(selected[index].Id, evidence);
                }

                evidenceByIndex[index] = (evidence, reusable);
            }
        }
    }

    private async Task<IReadOnlyDictionary<long, string>> LoadCachedPayloadsAsync(
        IReadOnlyList<FontFileRecord> files, CancellationToken cancellationToken)
    {
        // Only files whose size and modification time still match the inventory may reuse evidence.
        FontFileRecord[] unchanged =
        [
            .. files.Where(file =>
            {
                var info = new FileInfo(file.Path);
                return info.Exists && info.Length == file.Size && new DateTimeOffset(info.LastWriteTimeUtc) == file.ModifiedUtc;
            })
        ];
        return await _repository.LoadReusableDeepEvidenceAsync(unchanged, DeepEvidenceKey, cancellationToken).ConfigureAwait(false);
    }

    private static FileEvidence? RebindCachedEvidence(FontFileRecord file, string payload, HashSet<int>? glyphIndexes)
    {
        try
        {
            var cached = FontDeepEvidenceJson.Deserialize(payload);
            var evidence = cached.Files.Count == 1
                ? RebindEvidence(file, new FileEvidence(cached.Faces, cached.Files[0]), requireSamePhysicalFile: true, glyphIndexes)
                : null;
            if (evidence is null)
            {
                // The new evidence replaces this entry. Without the Faces it already holds glyphs for, two loads that
                // ask for different Faces of one collection would each discard what the other needs, on every analysis.
                glyphIndexes?.UnionWith(cached.Faces.Where(face => face.IsDeepEvidenceComplete).Select(face => face.FaceIndex));
            }

            return evidence;
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException or NotSupportedException or DecoderFallbackException)
        {
            // A malformed derived cache entry cannot authorize a relationship.
            return null;
        }
    }

    private static FileEvidence? RebindEvidence(
        FontFileRecord file, FileEvidence evidence, bool requireSamePhysicalFile, IReadOnlySet<int>? glyphIndexes)
    {
        if (evidence.Faces.Count != file.Faces.Count || evidence.RetentionFile.Faces.Count != file.Faces.Count)
        {
            return null;
        }

        var cachedFaces = requireSamePhysicalFile ? [.. evidence.Faces.OrderBy(face => face.FaceIndex)] : evidence.Faces;
        var currentFaces = requireSamePhysicalFile ? [.. file.Faces.OrderBy(face => face.FaceIndex)] : file.Faces;
        var cachedRetention = evidence.RetentionFile.Faces;
        if (cachedFaces.Select(face => face.FaceId).Order().SequenceEqual(cachedRetention.Select(face => face.FaceId).Order()) is false)
        {
            return null;
        }

        var reboundFaces = new FontFaceEvidence[currentFaces.Count];
        var reboundRetention = new FontRetentionFace[currentFaces.Count];
        for (var index = 0; index < currentFaces.Count; index++)
        {
            var current = currentFaces[index];
            var previous = cachedFaces[index];
            var quality = cachedRetention.FirstOrDefault(face => face.FaceId == previous.FaceId);
            if (quality is null || !previous.IsClassifiable)
            {
                return null;
            }

            // The gates are recomputed from the stored verification so a changed rule applies to cached evidence.
            var verification = quality.Quality.Verification;
            var mappingVerified = verification.TryGetValue("skia", out var skia) && skia == FontVerificationStatus.Passed;
            var functionalError = FontVerificationRules.FunctionalError(verification);
            var functional = mappingVerified && functionalError is null;
            var loads = mappingVerified && FontVerificationRules.LoadError(verification) is null;

            // Glyph evidence is only ever compared for functionally verified Faces.
            var hasRequiredEvidence = !functional
                || previous.IsDeepEvidenceComplete
                || (previous.IsMappingOnlyEvidence && glyphIndexes?.Contains(current.FaceIndex) == false);
            if (!hasRequiredEvidence
                || previous.FaceIndex != current.FaceIndex
                || (requireSamePhysicalFile && previous.PhysicalFileId != file.PhysicalIdentity)
                || !previous.FileHash.Span.SequenceEqual(file.Sha256.Span)
                || !previous.StrictFingerprint.Span.SequenceEqual(current.StrictFingerprint.Span))
            {
                return null;
            }

            reboundFaces[index] = previous with
            {
                FaceId = current.Id,
                IsClassifiable = true,
                IsLoadVerified = loads,
                IsFunctionallyVerified = functional,
                IsDeepEvidenceComplete = functional && previous.IsDeepEvidenceComplete,
                IsMappingOnlyEvidence = functional && previous.IsMappingOnlyEvidence,
                ClassificationError = functional ? null : previous.ClassificationError ?? functionalError,
                FileId = file.Id,
                PhysicalFileId = file.PhysicalIdentity,
                Identity = FontIdentityResolver.WithLookupNames(previous.Identity, current)
            };
            reboundRetention[index] = quality with { FaceId = current.Id, IsClassifiable = true };
        }

        return new FileEvidence(reboundFaces, RetentionFile(file, reboundRetention));
    }

    private async Task<FileEvidence> InspectFileAsync(
        FontFileRecord file,
        FileEvidence? shared,
        IReadOnlySet<int>? glyphIndexes,
        IReadOnlyDictionary<VerificationKey, Dictionary<string, FontVerificationStatus>> earlierVerifications,
        ConcurrentDictionary<VerificationKey, Dictionary<string, FontVerificationStatus>> verifications,
        CancellationToken cancellationToken)
    {
        try
        {
            var data = await _readFile(file.Path, cancellationToken).ConfigureAwait(false);
            if (data.LongLength != file.Size || !SHA256.HashData(data).AsSpan().SequenceEqual(file.Sha256.Span))
            {
                return Unclassifiable(file, "Physical file evidence changed after inventory publication.");
            }

            if (shared is not null)
            {
                var samePhysicalFile = shared.Faces[0].PhysicalFileId == file.PhysicalIdentity
                    && shared.RetentionFile.ModifiedUtc == file.ModifiedUtc;
                if (RebindEvidence(file, shared, requireSamePhysicalFile: samePhysicalFile, glyphIndexes) is { } rebound)
                {
                    return rebound;
                }
            }

            // A Mac font suitcase is read as the SFNT or TTC of its sfnt resources, as the inventory read it.
            data = MacFontSuitcase.Standardize(data);
            var container = OpenTypeFontReader.Read(data);
            var sourceFaces = container.Faces.ToDictionary(face => face.FaceIndex);
            var analysisFaces = new List<FontFaceEvidence>(file.Faces.Count);
            var retentionFaces = new List<FontRetentionFace>(file.Faces.Count);

            // Skia reads every Face of the file from one view of the bytes already in memory, as the inventory scan
            // does, instead of from a native copy of the whole file made for each Face.
            using var skiaData = SkiaFaceLoader.Wrap(data);
            foreach (var record in file.Faces)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!sourceFaces.TryGetValue(record.FaceIndex, out var sourceFace))
                {
                    AddUnclassifiableFace(file, record, "The published Face index no longer exists.", analysisFaces, retentionFaces);
                    continue;
                }

                var inspected = FontFaceInspector.Inspect(sourceFace);
                var fingerprints = FontFingerprintBuilder.BuildFace(sourceFace, inspected);
                if (!inspected.IsClassifiable || !fingerprints.IsSemanticEvidenceComplete || !fingerprints.StrictFingerprint.Span.SequenceEqual(record.StrictFingerprint.Span))
                {
                    AddUnclassifiableFace(
                        file,
                        record,
                        inspected.Error ?? SemanticDiagnostic(sourceFace, inspected, fingerprints, record),
                        analysisFaces,
                        retentionFaces);
                    continue;
                }

                // A Face is checked as the copy its subsets are made from, when there is one. A Face drawn through a
                // legacy cmap has a Unicode copy: Skia, FreeType, HarfBuzz and libass find characters through a Unicode
                // cmap, and libass without iconv only so. A Face whose format 4 cmap looks glyph IDs up past its declared
                // length has a copy that declares the length it uses, which HarfBuzz reads as FreeType reads the Face.
                // A Face whose post table HarfBuzz cannot read has a copy with a version 3.0 one, which renders the same.
                var copy = SubsetSource.For(sourceFace)?.Data;
                var (checkedData, checkedFace) = copy is null ? (data, sourceFace) : (copy, OpenTypeFontReader.Read(copy).Faces[0]);
                var includeFingerprints = glyphIndexes?.Contains(record.FaceIndex) != false;
                using var copySkiaData = copy is null ? null : SkiaFaceLoader.Wrap(copy);
                var mapping = GlyphEvidenceReader.Read(
                    copySkiaData ?? skiaData,
                    checkedFace,
                    inspected,
                    includeFingerprints,
                    cancellationToken,
                    out var mappingError);
                var characters = mapping?.Characters;
                var identity = FontIdentityResolver.WithLookupNames(FontIdentityResolver.Resolve(inspected), record);
                var verificationKey = new VerificationKey(file.Id, record.FaceIndex, mapping is not null);
                if (!earlierVerifications.TryGetValue(verificationKey, out var verification))
                {
                    verification = FontQualityVerifier.Verify(checkedData, checkedFace, inspected, mapping is not null, _verifyFreeType, _verifyLibass, sourceFace, cancellationToken);
                }

                verifications[verificationKey] = verification;
                var verificationError = FontVerificationRules.FunctionalError(verification);
                var classifiable = mapping is not null && verificationError is null;
                var loads = mapping is not null && FontVerificationRules.LoadError(verification) is null;
                analysisFaces.Add(new FontFaceEvidence
                {
                    FaceId = record.Id,
                    FileId = file.Id,
                    IsClassifiable = true,
                    IsLoadVerified = loads,
                    IsFunctionallyVerified = classifiable,
                    ClassificationError = classifiable ? null : string.Join(" ", new[] { mappingError, verificationError }.Where(error => error is not null)),
                    IsDeepEvidenceComplete = classifiable && includeFingerprints,
                    IsMappingOnlyEvidence = classifiable && !includeFingerprints,
                    PhysicalFileId = file.PhysicalIdentity,
                    FaceIndex = record.FaceIndex,
                    FileHash = file.Sha256,
                    StrictFingerprint = fingerprints.StrictFingerprint,
                    SemanticFingerprints = fingerprints.SemanticFingerprints,
                    FontMetricsFingerprint = FontFingerprintBuilder.BuildFontMetrics(sourceFace),
                    Identity = identity,
                    Technology = inspected.Technology,
                    UnitsPerEm = inspected.UnitsPerEm,
                    IsFixedPitch = inspected.IsFixedPitch,
                    UnicodeCoverage = inspected.UnicodeCoverage,
                    VariationSelectors = inspected.VariationSelectors.ToHashSet(),
                    GlyphMap = mapping?.GlyphMap ?? ReadOnlyMemory<byte>.Empty,
                    VariationGlyphs = mapping?.VariationGlyphs ?? [],
                    VariationFingerprints = mapping?.Variations ?? [],
                    CharacterFingerprints = characters ?? [],
                    BlankCharacters = mapping?.BlankCharacters ?? [],
                    UnencodedGlyphsFingerprint = mapping?.UnencodedGlyphs ?? ReadOnlyMemory<byte>.Empty
                });
                retentionFaces.Add(new FontRetentionFace(
                    record.Id,
                    inspected.Technology,
                    true,
                    FontVerificationRules.Quality(inspected, identity, classifiable, verification)));
            }

            return new FileEvidence(analysisFaces, RetentionFile(file, retentionFaces));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return Unclassifiable(file, exception.Message);
        }
    }

    private static string SemanticDiagnostic(OpenTypeFace sourceFace, InspectedFontFace inspected, FontFaceFingerprints fingerprints, FontFaceRecord record)
    {
        if (!fingerprints.StrictFingerprint.Span.SequenceEqual(record.StrictFingerprint.Span))
        {
            return "The published strict Face fingerprint differs from the current font content.";
        }

        if (!fingerprints.IsSemanticEvidenceComplete
            && sourceFace.Tables.ContainsKey(OpenTypeTag.FromString("glyf"))
            && !FontGlyphCanonicalizer.TryBuild(sourceFace, out _, out _, out var glyphError))
        {
            return "TrueType outline parsing failed: " + (glyphError ?? "unknown reason");
        }

        return inspected.IsMappingComplete
            ? "Complete semantic parsing could not be verified."
            : "OpenType cmap mappings are incomplete or unsupported.";
    }

    private static FileEvidence Unclassifiable(FontFileRecord file, string reason)
    {
        var faces = new List<FontFaceEvidence>(file.Faces.Count);
        var retentionFaces = new List<FontRetentionFace>(file.Faces.Count);
        foreach (var record in file.Faces)
        {
            AddUnclassifiableFace(file, record, reason, faces, retentionFaces);
        }

        return new FileEvidence(faces, RetentionFile(file, retentionFaces));
    }

    private static FontFaceEvidence LightweightFace(FontFileRecord file, FontFaceRecord face)
    {
        return new FontFaceEvidence
        {
            FaceId = face.Id,
            FileId = file.Id,
            IsClassifiable = file.Health == FontFileHealth.Healthy,
            ClassificationError = file.Error,
            IsDeepEvidenceComplete = false,
            PhysicalFileId = file.PhysicalIdentity,
            FaceIndex = face.FaceIndex,
            FileHash = file.Sha256,
            StrictFingerprint = face.StrictFingerprint,
            Identity = FallbackIdentity(face),
            Technology = face.Technology,
            UnitsPerEm = face.UnitsPerEm,
            IsFixedPitch = face.IsFixedPitch,
            ScannedRuntimePreferred = face.IsRuntimePreferred,
            ScannedRetentionScore = face.RetentionScore
        };
    }

    private static void AddUnclassifiableFace(
        FontFileRecord file,
        FontFaceRecord record,
        string reason,
        List<FontFaceEvidence> faces,
        List<FontRetentionFace> retentionFaces)
    {
        var identity = FallbackIdentity(record);
        faces.Add(new FontFaceEvidence
        {
            FaceId = record.Id,
            FileId = file.Id,
            IsClassifiable = false,
            ClassificationError = reason,
            IsDeepEvidenceComplete = false,
            PhysicalFileId = file.PhysicalIdentity,
            FaceIndex = record.FaceIndex,
            FileHash = file.Sha256,
            StrictFingerprint = record.StrictFingerprint,
            Identity = identity,
            Technology = record.Technology,
            UnitsPerEm = record.UnitsPerEm,
            IsFixedPitch = record.IsFixedPitch
        });
        retentionFaces.Add(new FontRetentionFace(
            record.Id,
            record.Technology,
            false,
            new FontRetentionQualityEvidence(new HashSet<FontQualitySignal>(), null)));
    }

    private static FontIdentityEvidence FallbackIdentity(FontFaceRecord face)
    {
        var family = FontIdentityResolver.NormalizeValue(face.FamilyName);
        var style = FontIdentityResolver.NormalizeValue(face.StyleName);
        return new FontIdentityEvidence(
            null,
            family,
            style,
            0,
            0,
            null,
            null,
            family + "\u001f" + style,
            face.Names.Select(FontIdentityResolver.NormalizeValue).ToHashSet(StringComparer.Ordinal),
            null,
            face.Weight,
            face.Width,
            face.Slant,
            new FontVersionEvidence(null, false, []));
    }

    private static FontRetentionFile RetentionFile(FontFileRecord file, IReadOnlyList<FontRetentionFace> faces)
    {
        return new FontRetentionFile
        {
            FileId = file.Id,
            Path = file.Path,
            NormalizedPath = file.NormalizedPath,
            Size = file.Size,
            ModifiedUtc = file.ModifiedUtc,
            DirectoryPolicy = file.DirectoryPolicy,
            LinkKind = file.LinkKind,
            Health = file.Health,
            Faces = faces
        };
    }

    private readonly record struct VerificationKey(long FileId, int FaceIndex, bool Mapped);

    // One analysis run's inventory, with what the run learned that the durable cache does not keep. Files no Face of
    // which could be classified hold no glyph data, so keeping them for the run is small next to what the analyzer
    // keeps for every Face.
    private sealed record InventorySnapshot(long GenerationId, IReadOnlyDictionary<long, FontFileRecord> Files)
    {
        public ConcurrentDictionary<long, FileEvidence> UnclassifiableFiles { get; } = new();

        public IReadOnlyDictionary<VerificationKey, Dictionary<string, FontVerificationStatus>> LastLoadVerifications { get; set; } =
            new Dictionary<VerificationKey, Dictionary<string, FontVerificationStatus>>();
    }

    private sealed record FileEvidence(
        IReadOnlyList<FontFaceEvidence> Faces,
        FontRetentionFile RetentionFile);
}
