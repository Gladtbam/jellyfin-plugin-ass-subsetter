using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using static Jellyfin.Plugin.AssSubsetter.Fonts.Persistence.FontDatabaseRows;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

/// <content>Database projections and bounded reads through the EF persistence model.</content>
public sealed partial class SqliteFontRepository
{
    /// <summary>Counts the files and Faces in the published inventory.</summary>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The file and Face totals from one database snapshot.</returns>
    public async Task<(long FileCount, long FaceCount)> GetPublishedInventoryCountsAsync(CancellationToken cancellationToken)
    {
        var context = await _database.OpenContextAsync(cancellationToken).ConfigureAwait(false);
        await using var scope = context.ConfigureAwait(false);
        var counts = await context.Set<SchemaInfoRow>().Where(row => row.SingletonId == 1)
            .Select(schema => new
            {
                Files = context.Set<FontFileRow>().LongCount(file => file.GenerationId == schema.PublishedGenerationId),
                Faces = (from file in context.Set<FontFileRow>()
                         join face in context.Set<FontFaceRow>() on file.Id equals face.FileId
                         where file.GenerationId == schema.PublishedGenerationId
                         select face.Id).LongCount()
            }).SingleAsync(cancellationToken).ConfigureAwait(false);
        return (counts.Files, counts.Faces);
    }

    /// <summary>Gets the published inventory generation when it holds at least one physical file.</summary>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The published generation identifier, or null when nothing is published or the published generation is empty.</returns>
    public async Task<long?> GetPublishedInventoryGenerationAsync(CancellationToken cancellationToken)
    {
        var context = await _database.OpenContextAsync(cancellationToken).ConfigureAwait(false);
        await using var scope = context.ConfigureAwait(false);
        // One statement reads the publication pointer and probes the generation index, so both come from one snapshot.
        return await context.Set<SchemaInfoRow>()
            .Where(schema => schema.SingletonId == 1
                && context.Set<FontFileRow>().Any(file => file.GenerationId == schema.PublishedGenerationId))
            .Select(schema => schema.PublishedGenerationId)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Loads file and Face metadata from the currently published generation without large Unicode coverage arrays.</summary>
    /// <param name="cancellationToken">A token that cancels the query.</param>
    /// <returns>The published physical-file inventory.</returns>
    public Task<IReadOnlyList<FontFileRecord>> LoadPublishedInventoryAsync(CancellationToken cancellationToken)
        => LoadInventoryCoreAsync(null, false, cancellationToken);

    /// <summary>Loads physical-file identity and generation evidence for the requested paths in the current publication.</summary>
    /// <param name="paths">The inventory primary paths to match with the host's path comparison.</param>
    /// <param name="cancellationToken">A token that cancels the query.</param>
    /// <returns>The evidence for matching inventory files from one published read snapshot.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="paths"/> is <see langword="null"/>.</exception>
    public async Task<IReadOnlyList<(string Path, string PhysicalIdentity, long GenerationId)>> LoadPublishedFileEvidenceByPathAsync(
        IReadOnlyCollection<string> paths, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(paths);
        cancellationToken.ThrowIfCancellationRequested();
        if (paths.Count == 0)
        {
            return [];
        }

        var requestedPaths = paths.ToHashSet(FontPathComparison.Comparer);
        string[] pathKeys = [.. requestedPaths.Select(FontPathComparison.Key).Distinct(StringComparer.Ordinal)];
        var context = await _database.OpenContextAsync(cancellationToken).ConfigureAwait(false);
        await using var contextScope = context.ConfigureAwait(false);
        // Read the publication pointer and file evidence in one SQLite statement snapshot.
        var files = await (from schema in context.Set<SchemaInfoRow>()
                           join file in context.Set<FontFileRow>() on schema.PublishedGenerationId equals (long?)file.GenerationId
                           where schema.SingletonId == 1 && EF.Parameter(pathKeys).Contains(file.NormalizedPath)
                           select new { file.Path, file.PhysicalIdentity, file.GenerationId })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. files.Where(file => requestedPaths.Contains(file.Path)).Select(file => (file.Path, file.PhysicalIdentity, file.GenerationId))];
    }

    /// <summary>Loads complete published file and Face evidence, including Unicode coverage needed for scan reuse.</summary>
    /// <param name="cancellationToken">A token that cancels the query.</param>
    /// <returns>The published inventory for a new staged generation.</returns>
    public Task<IReadOnlyList<FontFileRecord>> LoadPublishedInventoryForReuseAsync(CancellationToken cancellationToken)
        => LoadInventoryCoreAsync(null, true, cancellationToken);

    /// <summary>Loads file and Face metadata for the requested persisted generation, excluding Unicode coverage arrays.</summary>
    /// <param name="generationId">The persisted generation identifier.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Physical files from that generation ordered by normalized path.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="generationId"/> is zero or negative.</exception>
    public Task<IReadOnlyList<FontFileRecord>> LoadInventoryAsync(long generationId, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(generationId);
        return LoadInventoryCoreAsync(generationId, false, cancellationToken);
    }

    private async Task<IReadOnlyList<FontFileRecord>> LoadInventoryCoreAsync(long? generationId, bool includeCoverage, CancellationToken cancellationToken)
    {
        var context = await _database.OpenContextAsync(cancellationToken).ConfigureAwait(false);
        await using var contextScope = context.ConfigureAwait(false);
        var transaction = await BeginReadSnapshotAsync(context, cancellationToken).ConfigureAwait(false);
        await using var transactionScope = transaction.ConfigureAwait(false);
        var generation = generationId ?? await PublishedGenerationAsync(context, cancellationToken).ConfigureAwait(false);
        var filesQuery = context.Set<FontFileRow>().Where(file => file.GenerationId == generation);
        var result = await ReadInventoryAsync(context, filesQuery, includeCoverage, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    private static async Task<IReadOnlyList<FontFileRecord>> ReadInventoryAsync(
        FontDbContext context, IQueryable<FontFileRow> filesQuery, bool includeCoverage, CancellationToken cancellationToken)
    {
        var files = await filesQuery.OrderBy(file => file.NormalizedPath).ToListAsync(cancellationToken).ConfigureAwait(false);
        var facesQuery = context.Set<FontFaceRow>().Where(face => filesQuery.Select(file => file.Id).Contains(face.FileId));
        var faces = await facesQuery.OrderBy(face => face.FaceIndex).ToListAsync(cancellationToken).ConfigureAwait(false);
        var aliases = await context.Set<FontPathAliasRow>()
            .Where(alias => filesQuery.Select(file => file.Id).Contains(alias.FileId)).OrderBy(alias => alias.NormalizedPath)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var metadata = await LoadFaceMetadataAsync(context, facesQuery.Select(face => face.Id), includeCoverage, cancellationToken).ConfigureAwait(false);
        var variation = await FontVariationCodec.LoadAsync(context, facesQuery.Select(face => face.Id), cancellationToken).ConfigureAwait(false);
        var facesByFile = faces.ToLookup(face => face.FileId);
        var aliasesByFile = aliases.ToLookup(alias => alias.FileId);
        return
        [
            .. files.Select(file => new FontFileRecord
            {
                Id = file.Id, GenerationId = file.GenerationId, Path = file.Path, NormalizedPath = file.NormalizedPath,
                PhysicalIdentity = file.PhysicalIdentity, PathAliases = [.. aliasesByFile[file.Id].Select(alias => alias.Path)],
                Size = file.Size, ModifiedUtc = ParseDate(file.ModifiedUtc), Sha256 = file.Sha256,
                DirectoryPolicy = (FontDirectoryPolicy)file.DirectoryPolicy, LinkKind = (FontLinkKind)file.LinkKind,
                Health = (FontFileHealth)file.Health, Error = file.Error,
                Faces =
                [
                    .. facesByFile[file.Id].Select(face => new FontFaceRecord
                    {
                        Id = face.Id, FaceIndex = face.FaceIndex, StrictFingerprint = face.StrictFingerprint,
                        FamilyName = face.FamilyName, StyleName = face.StyleName, Weight = face.Weight, Width = face.Width,
                        Slant = face.Slant, IsItalic = face.IsItalic, IsFixedPitch = face.IsFixedPitch,
                        Technology = face.Technology, UnitsPerEm = face.UnitsPerEm, Version = face.Version,
                        RetentionScore = face.RetentionScore, IsRuntimePreferred = face.IsRuntimePreferred,
                        Names = [.. metadata.Names[face.Id].Select(name => name.Name)],
                        NameRecords = metadata.Evidence.GetValueOrDefault(face.Id) ?? [],
                        UnicodeCoverage = metadata.Coverage.GetValueOrDefault(face.Id) ?? [],
                        VariationAxes = [.. variation.Axes[face.Id]],
                        NamedInstances = [.. variation.Instances[face.Id]]
                    })
                ]
            })
        ];
    }

    private async Task<IReadOnlyList<RuntimeFontFace>> LoadRuntimeFacesCoreAsync(long? generationId, CancellationToken cancellationToken)
    {
        var context = await _database.OpenContextAsync(cancellationToken).ConfigureAwait(false);
        await using var contextScope = context.ConfigureAwait(false);
        var transaction = await BeginReadSnapshotAsync(context, cancellationToken).ConfigureAwait(false);
        await using var transactionScope = transaction.ConfigureAwait(false);
        var generation = generationId ?? await PublishedGenerationAsync(context, cancellationToken).ConfigureAwait(false);
        var faceIds = from file in context.Set<FontFileRow>()
                                   join face in context.Set<FontFaceRow>() on file.Id equals face.FileId
                                   where file.GenerationId == generation
                                   select face.Id;
        var names = await context.Set<FaceNameRow>().Where(name => faceIds.Contains(name.FaceId)).OrderBy(name => name.Ordinal)
            .Select(name => new { name.FaceId, name.Name }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var namesByFace = names.ToLookup(name => name.FaceId, name => name.Name);
        var variation = await FontVariationCodec.LoadAsync(context, faceIds, cancellationToken).ConfigureAwait(false);
        // Stream the joined projection and build each runtime face once, avoiding metadata dictionaries and record copies.
        var query = from file in context.Set<FontFileRow>()
                    join face in context.Set<FontFaceRow>() on file.Id equals face.FileId
                    join evidence in context.Set<FaceNameEvidenceRow>() on face.Id equals evidence.FaceId into evidenceRows
                    from evidence in evidenceRows.DefaultIfEmpty()
                    join coverage in context.Set<FaceCoverageRow>().Where(row => row.CoverageKind == 1) on face.Id equals coverage.FaceId into coverageRows
                    from coverage in coverageRows.DefaultIfEmpty()
                    where file.GenerationId == generation
                    orderby file.NormalizedPath, face.FaceIndex
                    select new
                    {
                        face.Id, file.Path, file.Sha256, face.FaceIndex, face.FamilyName, face.StyleName, face.Weight, face.Width, face.Slant,
                        face.IsItalic, face.IsFixedPitch, face.Technology, face.RetentionScore, face.IsRuntimePreferred,
                        NamesJson = evidence == null ? null : evidence.NamesJson,
                        Coverage = coverage == null ? null : coverage.CompactValue
                    };
        var faces = new List<RuntimeFontFace>();
        await foreach (var face in query.AsAsyncEnumerable().WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            faces.Add(
                new RuntimeFontFace(face.Id, face.Path, face.FaceIndex, face.FamilyName, face.StyleName, [.. namesByFace[face.Id]], face.Weight, face.Width, face.Slant, face.IsItalic, face.IsFixedPitch, face.Technology, face.RetentionScore, face.IsRuntimePreferred)
            {
                ContentHash = Convert.ToHexString(face.Sha256),
                NameRecords = face.NamesJson is null ? [] : JsonSerializer.Deserialize<OpenTypeNameRecord[]>(face.NamesJson) ?? [],
                UnicodeCoverage = face.Coverage is null ? [] : UnicodeCoverageCodec.Decode(face.Coverage),
                VariationAxes = [.. variation.Axes[face.Id]],
                NamedInstances = [.. variation.Instances[face.Id]]
            });
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return faces;
    }

    private static async Task<(ILookup<long, FaceNameRow> Names, Dictionary<long, IReadOnlyList<OpenTypeNameRecord>> Evidence, Dictionary<long, IReadOnlyList<UnicodeRange>> Coverage)>
        LoadFaceMetadataAsync(FontDbContext context, IQueryable<long> faceIds, bool includeCoverage, CancellationToken cancellationToken)
    {
        var names = await context.Set<FaceNameRow>().Where(name => faceIds.Contains(name.FaceId))
            .OrderBy(name => name.Ordinal).ToListAsync(cancellationToken).ConfigureAwait(false);
        var evidence = await context.Set<FaceNameEvidenceRow>().Where(row => faceIds.Contains(row.FaceId))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var coverage = new Dictionary<long, IReadOnlyList<UnicodeRange>>();
        if (includeCoverage)
        {
            var rows = await context.Set<FaceCoverageRow>().Where(row => row.CoverageKind == 1 && faceIds.Contains(row.FaceId))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var row in rows)
            {
                coverage.Add(row.FaceId, UnicodeCoverageCodec.Decode(row.CompactValue));
            }
        }

        return (names.ToLookup(row => row.FaceId),
            evidence.ToDictionary(row => row.FaceId, row => (IReadOnlyList<OpenTypeNameRecord>)(JsonSerializer.Deserialize<OpenTypeNameRecord[]>(row.NamesJson) ?? [])),
            coverage);
    }

    private static Task<long?> PublishedGenerationAsync(FontDbContext context, CancellationToken cancellationToken)
        => context.Set<SchemaInfoRow>().Where(row => row.SingletonId == 1).Select(row => row.PublishedGenerationId).SingleAsync(cancellationToken);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA1849:Call async methods when in an async method", Justification = "SQLite exposes the deferred flag only on the synchronous overload; the async overload acquires the writer lock.")]
    private static async Task<SqliteTransaction> BeginReadSnapshotAsync(FontDbContext context, CancellationToken cancellationToken)
    {
        // Deferred transactions pin the first SELECT's WAL snapshot without acquiring the writer lock.
        var connection = (SqliteConnection)context.Database.GetDbConnection();
        cancellationToken.ThrowIfCancellationRequested();
        var transaction = connection.BeginTransaction(deferred: true);
        try
        {
            await context.Database.UseTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
