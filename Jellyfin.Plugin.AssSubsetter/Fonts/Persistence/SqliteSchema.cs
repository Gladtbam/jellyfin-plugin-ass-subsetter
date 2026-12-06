using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using static Jellyfin.Plugin.AssSubsetter.Fonts.Persistence.FontDatabaseRows;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

/// <summary>Creates the catalog from the single EF persistence model and upgrades catalogs written by earlier releases.</summary>
public static partial class SqliteSchema
{
    /// <summary>The supported font catalog schema version.</summary>
    public const int CurrentVersion = 11;

    // Version 8 shipped from v4.0.0.0 through v4.2.0.0. Deep evidence moves from a row per file, deleted with its
    // generation, to a row per content. The newest file's evidence wins when several files share one content.
    private const string UpgradeFrom8 = """
        CREATE TABLE "deep_evidence_cache" (
            "physical_identity" TEXT NOT NULL,
            "size" INTEGER NOT NULL,
            "modified_utc" TEXT NOT NULL,
            "sha256" BLOB NOT NULL,
            "evidence_key" TEXT NOT NULL,
            "payload_gzip" BLOB NOT NULL,
            CONSTRAINT "PK_deep_evidence_cache" PRIMARY KEY ("physical_identity", "size", "modified_utc", "sha256")
        );
        INSERT INTO deep_evidence_cache(physical_identity, size, modified_utc, sha256, evidence_key, payload_gzip)
        SELECT f.physical_identity, f.size, f.modified_utc, f.sha256, e.evidence_key, e.payload_gzip
        FROM (
            SELECT max(e.file_id) AS file_id
            FROM font_deep_evidence e JOIN font_file f ON f.id = e.file_id
            GROUP BY f.physical_identity, f.size, f.modified_utc, f.sha256) newest
        JOIN font_deep_evidence e ON e.file_id = newest.file_id
        JOIN font_file f ON f.id = newest.file_id;
        DROP TABLE font_deep_evidence;
        """;

    // Nothing ever wrote the axis and named-instance tables of version 9 and earlier, so they are replaced rather than
    // altered: the axis name becomes its name ID, and an instance gains the names, style and position that lookup
    // resolves it by. Inventories written before are inspected again, which the inspection version enforces.
    private const string UpgradeFrom9 = """
        DROP TABLE font_axis;
        DROP TABLE font_named_instance;
        CREATE TABLE "font_axis" (
            "id" INTEGER NOT NULL CONSTRAINT "PK_font_axis" PRIMARY KEY AUTOINCREMENT,
            "face_id" INTEGER NOT NULL,
            "tag" INTEGER NOT NULL,
            "minimum_value" REAL NOT NULL,
            "default_value" REAL NOT NULL,
            "maximum_value" REAL NOT NULL,
            "flags" INTEGER NOT NULL,
            "name_id" INTEGER NOT NULL,
            CONSTRAINT "FK_font_axis_font_face_face_id" FOREIGN KEY ("face_id") REFERENCES "font_face" ("id") ON DELETE CASCADE
        );
        CREATE TABLE "font_named_instance" (
            "id" INTEGER NOT NULL CONSTRAINT "PK_font_named_instance" PRIMARY KEY AUTOINCREMENT,
            "face_id" INTEGER NOT NULL,
            "instance_index" INTEGER NOT NULL,
            "subfamily_name" TEXT NOT NULL,
            "full_name" TEXT NOT NULL,
            "post_script_name" TEXT NULL,
            "weight" INTEGER NOT NULL,
            "width" INTEGER NOT NULL,
            "is_italic" INTEGER NOT NULL,
            "coordinates_json" TEXT NOT NULL,
            CONSTRAINT "FK_font_named_instance_font_face_face_id" FOREIGN KEY ("face_id") REFERENCES "font_face" ("id") ON DELETE CASCADE
        );
        CREATE UNIQUE INDEX "IX_font_axis_face_id_tag" ON "font_axis" ("face_id", "tag");
        CREATE UNIQUE INDEX "IX_font_named_instance_face_id_instance_index" ON "font_named_instance" ("face_id", "instance_index");
        """;

    /// <summary>Creates the current schema and singleton, or upgrades an earlier schema, in one transaction.</summary>
    /// <param name="connection">An initialized SQLite connection.</param>
    /// <param name="cancellationToken">Cancels schema creation.</param>
    /// <returns>The initialization task.</returns>
    /// <exception cref="InvalidDataException">The catalog was written by a newer release, or by one too old to upgrade.</exception>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Commands contain only compile-time upgrade scripts and schema versions.")]
    public static async Task EnsureCreatedAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var command = connection.CreateCommand();
        await using var commandScope = command.ConfigureAwait(false);
        command.CommandText = "PRAGMA user_version;";
        var previousVersion = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
        if (previousVersion == CurrentVersion)
        {
            return;
        }

        if (previousVersion > CurrentVersion)
        {
            throw new InvalidDataException($"Font catalog schema version {previousVersion} was written by a newer release; this release supports version {CurrentVersion}.");
        }

        if (previousVersion < 0 || (previousVersion > 0 && Enumerable.Range(previousVersion, CurrentVersion - previousVersion).Any(version => UpgradeStep(version) is null)))
        {
            throw new InvalidDataException($"Font catalog schema version {previousVersion} is not supported; the current version is {CurrentVersion}.");
        }

        var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var transactionScope = transaction.ConfigureAwait(false);
        command.Transaction = transaction;
        if (previousVersion == 0)
        {
            var context = FontDatabase.CreateContext(connection);
            await using var contextScope = context.ConfigureAwait(false);
            await context.Database.UseTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
            await context.GetService<IRelationalDatabaseCreator>().CreateTablesAsync(cancellationToken).ConfigureAwait(false);
            context.Add(new SchemaInfoRow { SingletonId = 1 });
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            for (var version = previousVersion; version < CurrentVersion; version++)
            {
                await UpgradeStep(version)!(connection, transaction, cancellationToken).ConfigureAwait(false);
            }
        }

        command.CommandText = $"PRAGMA user_version = {CurrentVersion};";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    // Each step upgrades a catalog from the given version to the next one, inside the caller's transaction. After the
    // last one, the catalog must equal one created from the current model; a new version needs a step here as well as
    // the model change.
    private static Func<SqliteConnection, SqliteTransaction, CancellationToken, Task>? UpgradeStep(int fromVersion) => fromVersion switch
    {
        8 => (connection, transaction, cancellationToken) => ExecuteAsync(connection, transaction, UpgradeFrom8, cancellationToken),
        9 => (connection, transaction, cancellationToken) => ExecuteAsync(connection, transaction, UpgradeFrom9, cancellationToken),
        10 => UpgradeFrom10Async,
        _ => null,
    };

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Commands contain only compile-time upgrade scripts.")]
    private static async Task ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        await using var commandScope = command.ConfigureAwait(false);
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
