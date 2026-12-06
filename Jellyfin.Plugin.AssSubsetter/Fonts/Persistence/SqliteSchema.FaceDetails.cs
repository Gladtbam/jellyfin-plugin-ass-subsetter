using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

/// <content>The version 10 upgrade, which stores the details of Faces once per distinct content.</content>
public static partial class SqliteSchema
{
    private const int FaceDetailUpgradeBatchSize = 1000;

    private const string FaceDetailTables = """
        CREATE TABLE "face_detail" (
            "id" INTEGER NOT NULL CONSTRAINT "PK_face_detail" PRIMARY KEY AUTOINCREMENT,
            "digest" BLOB NOT NULL,
            "names_json" TEXT NOT NULL,
            "axes_json" TEXT NOT NULL,
            "instances_json" TEXT NOT NULL,
            "name_records_json" TEXT NOT NULL,
            "coverage" BLOB NOT NULL
        );
        CREATE TABLE "font_face_detail" (
            "face_id" INTEGER NOT NULL CONSTRAINT "PK_font_face_detail" PRIMARY KEY,
            "detail_id" INTEGER NOT NULL,
            CONSTRAINT "FK_font_face_detail_face_detail_detail_id" FOREIGN KEY ("detail_id") REFERENCES "face_detail" ("id") ON DELETE RESTRICT,
            CONSTRAINT "FK_font_face_detail_font_face_face_id" FOREIGN KEY ("face_id") REFERENCES "font_face" ("id") ON DELETE CASCADE
        );
        CREATE UNIQUE INDEX "IX_face_detail_digest" ON "face_detail" ("digest");
        CREATE INDEX "IX_font_face_detail_detail_id" ON "font_face_detail" ("detail_id");
        """;

    // face_table was declared but never written.
    private const string Version10FaceTables = """
        DROP TABLE face_name;
        DROP TABLE face_name_evidence;
        DROP TABLE face_coverage;
        DROP TABLE font_axis;
        DROP TABLE font_named_instance;
        DROP TABLE face_table;
        """;

    // Version 10 wrote the names, name records, coverage, axes and instances of every Face again for each generation.
    // A Face now refers to its details, stored once per content. Name records and coverage are carried over as stored,
    // and the rest is encoded as the inventory writer encodes it, so later writes of the same Faces find these rows.
    private static async Task UpgradeFrom10Async(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, transaction, FaceDetailTables, cancellationToken).ConfigureAwait(false);
        var detailIds = new Dictionary<string, long>(StringComparer.Ordinal);
        var insertDetail = connection.CreateCommand();
        await using var insertDetailScope = insertDetail.ConfigureAwait(false);
        insertDetail.Transaction = transaction;
        insertDetail.CommandText = """
            INSERT INTO face_detail(digest, names_json, axes_json, instances_json, name_records_json, coverage)
            VALUES ($digest, $names, $axes, $instances, $records, $coverage);
            SELECT last_insert_rowid();
            """;
        var insertLink = connection.CreateCommand();
        await using var insertLinkScope = insertLink.ConfigureAwait(false);
        insertLink.Transaction = transaction;
        insertLink.CommandText = "INSERT INTO font_face_detail(face_id, detail_id) VALUES ($faceId, $detailId);";
        long after = 0;
        while (true)
        {
            var faces = await ReadVersion10FacesAsync(connection, transaction, after, cancellationToken).ConfigureAwait(false);
            if (faces.Count == 0)
            {
                break;
            }

            foreach (var face in faces)
            {
                var detail = FaceDetailCodec.Encode(
                    FaceDetailCodec.SerializeNames(face.Names),
                    FaceDetailCodec.SerializeAxes(face.Axes),
                    FaceDetailCodec.SerializeInstances(face.Instances),
                    face.NameRecordsJson,
                    face.Coverage);
                var key = Convert.ToHexString(detail.Digest);
                if (!detailIds.TryGetValue(key, out var detailId))
                {
                    insertDetail.Parameters.Clear();
                    insertDetail.Parameters.AddWithValue("$digest", detail.Digest);
                    insertDetail.Parameters.AddWithValue("$names", detail.NamesJson);
                    insertDetail.Parameters.AddWithValue("$axes", detail.AxesJson);
                    insertDetail.Parameters.AddWithValue("$instances", detail.InstancesJson);
                    insertDetail.Parameters.AddWithValue("$records", detail.NameRecordsJson);
                    insertDetail.Parameters.AddWithValue("$coverage", detail.Coverage);
                    detailId = Convert.ToInt64(await insertDetail.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
                    detailIds.Add(key, detailId);
                }

                insertLink.Parameters.Clear();
                insertLink.Parameters.AddWithValue("$faceId", face.Id);
                insertLink.Parameters.AddWithValue("$detailId", detailId);
                await insertLink.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            after = faces[^1].Id;
        }

        await ExecuteAsync(connection, transaction, Version10FaceTables, cancellationToken).ConfigureAwait(false);
    }

    // Reads the next batch of Faces after the given identifier with their details, as version 10 stored them.
    private static async Task<List<Version10Face>> ReadVersion10FacesAsync(
        SqliteConnection connection, SqliteTransaction transaction, long after, CancellationToken cancellationToken)
    {
        var faces = new List<Version10Face>(FaceDetailUpgradeBatchSize);
        var command = connection.CreateCommand();
        await using var commandScope = command.ConfigureAwait(false);
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$after", after);
        command.Parameters.AddWithValue("$limit", FaceDetailUpgradeBatchSize);
        command.CommandText = """
            SELECT f.id, e.names_json, c.compact_value
            FROM font_face f
            LEFT JOIN face_name_evidence e ON e.face_id = f.id
            LEFT JOIN face_coverage c ON c.face_id = f.id AND c.coverage_kind = 1
            WHERE f.id > $after
            ORDER BY f.id
            LIMIT $limit;
            """;
        var byId = new Dictionary<long, Version10Face>();
        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var face = new Version10Face(
                    reader.GetInt64(0),
                    await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false) ? FaceDetailCodec.SerializeNameRecords([]) : reader.GetString(1),
                    await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false) ? [] : (byte[])reader.GetValue(2));
                faces.Add(face);
                byId.Add(face.Id, face);
            }
        }

        if (faces.Count == 0)
        {
            return faces;
        }

        // Each Face's rows are read in the order version 10 kept: names by ordinal, axes as inserted, instances by index.
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$after", after);
        command.Parameters.AddWithValue("$last", faces[^1].Id);
        command.CommandText = "SELECT face_id, name FROM face_name WHERE face_id > $after AND face_id <= $last ORDER BY face_id, ordinal;";
        reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                byId[reader.GetInt64(0)].Names.Add(reader.GetString(1));
            }
        }

        command.CommandText = """
            SELECT face_id, tag, minimum_value, default_value, maximum_value, flags, name_id
            FROM font_axis WHERE face_id > $after AND face_id <= $last ORDER BY face_id, id;
            """;
        reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                byId[reader.GetInt64(0)].Axes.Add(new FontVariationAxis(
                    (uint)reader.GetInt64(1),
                    (float)reader.GetDouble(2),
                    (float)reader.GetDouble(3),
                    (float)reader.GetDouble(4),
                    (ushort)reader.GetInt32(5),
                    (ushort)reader.GetInt32(6)));
            }
        }

        command.CommandText = """
            SELECT face_id, instance_index, subfamily_name, full_name, post_script_name, weight, width, is_italic, coordinates_json
            FROM font_named_instance WHERE face_id > $after AND face_id <= $last ORDER BY face_id, instance_index;
            """;
        reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var postScriptName = await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(4);
                byId[reader.GetInt64(0)].Instances.Add(new FontNamedInstance
                {
                    Index = reader.GetInt32(1),
                    SubfamilyName = reader.GetString(2),
                    FullName = reader.GetString(3),
                    PostScriptName = postScriptName,
                    Weight = reader.GetInt32(5),
                    Width = reader.GetInt32(6),
                    IsItalic = reader.GetBoolean(7),
                    Coordinates = JsonSerializer.Deserialize<FontAxisLocation[]>(reader.GetString(8)) ?? []
                });
            }
        }

        return faces;
    }

    private sealed record Version10Face(long Id, string NameRecordsJson, byte[] Coverage)
    {
        public List<string> Names { get; } = [];

        public List<FontVariationAxis> Axes { get; } = [];

        public List<FontNamedInstance> Instances { get; } = [];
    }
}
