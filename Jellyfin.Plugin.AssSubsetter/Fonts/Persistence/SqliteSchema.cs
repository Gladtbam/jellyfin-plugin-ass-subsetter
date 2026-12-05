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
public static class SqliteSchema
{
    /// <summary>The supported font catalog schema version.</summary>
    public const int CurrentVersion = 9;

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

        if (previousVersion < 0 || (previousVersion > 0 && Enumerable.Range(previousVersion, CurrentVersion - previousVersion).Any(version => UpgradeScript(version) is null)))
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
                command.CommandText = UpgradeScript(version);
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        command.CommandText = $"PRAGMA user_version = {CurrentVersion};";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    // Each script upgrades a catalog from the given version to the next one. After the last one, the catalog must
    // equal one created from the current model; a new version needs a script here as well as the model change.
    private static string? UpgradeScript(int fromVersion) => fromVersion switch
    {
        8 => UpgradeFrom8,
        _ => null,
    };
}
