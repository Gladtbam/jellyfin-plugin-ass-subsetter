using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

/// <summary>Inventory-only bulk writer; prepares each statement once per transaction and reuses its parameters.</summary>
internal sealed class SqliteInventoryWriter : IAsyncDisposable
{
    private readonly SqliteConnection _connection;
    private readonly SqliteTransaction _transaction;
    private readonly List<SqliteCommand> _commands = [];
    private SqliteCommand? _insertFile;
    private SqliteCommand? _insertAlias;
    private SqliteCommand? _insertFace;
    private SqliteCommand? _findDetail;
    private SqliteCommand? _insertDetail;
    private SqliteCommand? _insertFaceDetail;

    internal SqliteInventoryWriter(SqliteConnection connection, SqliteTransaction transaction)
    {
        _connection = connection;
        _transaction = transaction;
    }

    internal async Task WriteAsync(long generationId, IReadOnlyList<FontFileRecord> files, CancellationToken cancellationToken)
    {
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fileCommand = Bind(
                ref _insertFile,
                """
                INSERT INTO font_file(generation_id, path, normalized_path, physical_identity, size, modified_utc, sha256, directory_policy, link_kind, health, error)
                VALUES ($generationId, $path, $normalizedPath, $identity, $size, $modified, $sha256, $policy, $link, $health, $error);
                SELECT last_insert_rowid();
                """,
                ("$generationId", generationId),
                ("$path", file.Path),
                ("$normalizedPath", file.NormalizedPath),
                ("$identity", file.PhysicalIdentity),
                ("$size", file.Size),
                ("$modified", file.ModifiedUtc.ToString("O", CultureInfo.InvariantCulture)),
                ("$sha256", file.Sha256.ToArray()),
                ("$policy", (int)file.DirectoryPolicy),
                ("$link", (int)file.LinkKind),
                ("$health", (int)file.Health),
                ("$error", file.Error));
            var fileId = Convert.ToInt64(await fileCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
            foreach (var alias in file.PathAliases)
            {
                await Bind(
                    ref _insertAlias,
                    "INSERT INTO font_path_alias(file_id, path, normalized_path) VALUES ($fileId, $path, $normalizedPath);",
                    ("$fileId", fileId),
                    ("$path", alias),
                    ("$normalizedPath", OperatingSystem.IsWindows() ? alias.ToUpperInvariant() : alias))
                    .ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            foreach (var face in file.Faces)
            {
                var faceCommand = Bind(
                    ref _insertFace,
                    """
                    INSERT INTO font_face(file_id, face_index, strict_fingerprint, family_name, style_name, weight, width, slant, is_italic, is_fixed_pitch, technology, units_per_em, version, retention_score, is_runtime_preferred)
                    VALUES ($fileId, $index, $fingerprint, $family, $style, $weight, $width, $slant, $italic, $fixedPitch, $technology, $units, $version, $score, $preferred);
                    SELECT last_insert_rowid();
                    """,
                    ("$fileId", fileId),
                    ("$index", face.FaceIndex),
                    ("$fingerprint", face.StrictFingerprint.ToArray()),
                    ("$family", face.FamilyName),
                    ("$style", face.StyleName),
                    ("$weight", face.Weight),
                    ("$width", face.Width),
                    ("$slant", face.Slant),
                    ("$italic", face.IsItalic),
                    ("$fixedPitch", face.IsFixedPitch),
                    ("$technology", face.Technology),
                    ("$units", face.UnitsPerEm),
                    ("$version", face.Version),
                    ("$score", face.RetentionScore),
                    ("$preferred", face.IsRuntimePreferred));
                var faceId = Convert.ToInt64(await faceCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
                var detailId = await StoreDetailAsync(FaceDetailCodec.Encode(face), cancellationToken).ConfigureAwait(false);
                await Bind(
                    ref _insertFaceDetail,
                    "INSERT INTO font_face_detail(face_id, detail_id) VALUES ($faceId, $detailId);",
                    ("$faceId", faceId),
                    ("$detailId", detailId))
                    .ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var command in _commands)
        {
            await command.DisposeAsync().ConfigureAwait(false);
        }
    }

    // Details already stored for another Face or generation are referred to, not written again.
    private async Task<long> StoreDetailAsync(EncodedFaceDetail detail, CancellationToken cancellationToken)
    {
        var existing = await Bind(ref _findDetail, "SELECT id FROM face_detail WHERE digest = $digest;", ("$digest", detail.Digest))
            .ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return Convert.ToInt64(existing, CultureInfo.InvariantCulture);
        }

        var inserted = await Bind(
            ref _insertDetail,
            """
            INSERT INTO face_detail(digest, names_json, axes_json, instances_json, name_records_json, coverage)
            VALUES ($digest, $names, $axes, $instances, $records, $coverage);
            SELECT last_insert_rowid();
            """,
            ("$digest", detail.Digest),
            ("$names", detail.NamesJson),
            ("$axes", detail.AxesJson),
            ("$instances", detail.InstancesJson),
            ("$records", detail.NameRecordsJson),
            ("$coverage", detail.Coverage))
            .ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt64(inserted, CultureInfo.InvariantCulture);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "This private helper receives only the fixed inventory INSERT statements above; all values are bound parameters.")]
    private SqliteCommand Bind(ref SqliteCommand? command, string sql, params ReadOnlySpan<(string Name, object? Value)> values)
    {
        if (command is null)
        {
            var preparedCommand = _connection.CreateCommand();
            try
            {
                preparedCommand.Transaction = _transaction;
                preparedCommand.CommandText = sql;
                foreach (var value in values)
                {
                    preparedCommand.Parameters.AddWithValue(value.Name, value.Value ?? DBNull.Value);
                }

                preparedCommand.Prepare();
                _commands.Add(preparedCommand);
            }
            catch
            {
                preparedCommand.Dispose();
                throw;
            }

            command = preparedCommand;
        }
        else
        {
            for (var index = 0; index < values.Length; index++)
            {
                command.Parameters[index].Value = values[index].Value ?? DBNull.Value;
            }
        }

        return command;
    }
}
