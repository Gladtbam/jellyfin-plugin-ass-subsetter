using System.Globalization;
using System.IO.Compression;
using System.Text;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Persistence;

public sealed class SqliteSchemaUpgradeTests : IDisposable
{
    private static readonly string _modified = DateTimeOffset.UnixEpoch.ToString("O", CultureInfo.InvariantCulture);
    private readonly string _root = Path.Join(Path.GetTempPath(), "ass-subsetter-tests", Guid.NewGuid().ToString("N"));

    public SqliteSchemaUpgradeTests()
    {
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public async Task InitializeAsync_ShouldUpgradeAVersion8CatalogToTheSchemaOfAFreshOne()
    {
        var upgradedPath = await CreateVersion8CatalogAsync("upgraded");
        await using (var upgraded = await OpenDatabaseAsync(upgradedPath))
        await using (var fresh = await OpenDatabaseAsync(Path.Join(_root, "fresh.db")))
        {
            Assert.Equal(await ReadSchemaAsync(fresh), await ReadSchemaAsync(upgraded));
        }
    }

    [Fact]
    public async Task InitializeAsync_ShouldUpgradeAVersion9CatalogToTheSchemaOfAFreshOne()
    {
        // Version 9 was never released, but development builds wrote it; its axis tables held no rows.
        var path = Path.Join(_root, "version9.db");
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await ExecuteAsync(connection, SqliteSchemaVersion8.Sql + """
                CREATE TABLE "deep_evidence_cache" (
                    "physical_identity" TEXT NOT NULL,
                    "size" INTEGER NOT NULL,
                    "modified_utc" TEXT NOT NULL,
                    "sha256" BLOB NOT NULL,
                    "evidence_key" TEXT NOT NULL,
                    "payload_gzip" BLOB NOT NULL,
                    CONSTRAINT "PK_deep_evidence_cache" PRIMARY KEY ("physical_identity", "size", "modified_utc", "sha256")
                );
                DROP TABLE font_deep_evidence;
                INSERT INTO scan_generation(id, status, created_utc, input_json, change_reasons_json) VALUES (1, 2, '2026-01-01', '{}', '[]');
                INSERT INTO font_file(id, generation_id, path, normalized_path, physical_identity, size, modified_utc, sha256, directory_policy, link_kind, health)
                VALUES (1, 1, 'a.ttf', 'A.TTF', 'a', 10, $modified, x'0A', 0, 0, 0);
                INSERT INTO font_face(id, file_id, face_index, strict_fingerprint, family_name, style_name, weight, width, slant, is_italic, is_fixed_pitch, technology, units_per_em, retention_score, is_runtime_preferred)
                VALUES (1, 1, 0, x'00', 'Example', 'Regular', 400, 5, 0, 0, 0, 'TrueType', 1000, 0, 0);
                PRAGMA user_version = 9;
                """, ("$modified", _modified));
        }

        await using var upgraded = await OpenDatabaseAsync(path);
        await using var fresh = await OpenDatabaseAsync(Path.Join(_root, "fresh9.db"));
        Assert.Equal(await ReadSchemaAsync(fresh), await ReadSchemaAsync(upgraded));
        await using var upgradedConnection = await upgraded.OpenConnectionAsync(CancellationToken.None);
        Assert.Equal(1L, await ScalarAsync(upgradedConnection, "SELECT COUNT(*) FROM font_face;"));
    }

    [Fact]
    public async Task InitializeAsync_ShouldKeepInventoryAndTheNewestEvidenceForEachContent()
    {
        var path = await CreateVersion8CatalogAsync("evidence", async connection =>
        {
            await ExecuteAsync(connection, """
                INSERT INTO scan_generation(id, status, created_utc, input_json, change_reasons_json) VALUES (1, 2, '2026-01-01', '{}', '[]'), (2, 1, '2026-01-02', '{}', '[]');
                INSERT INTO schema_info(singleton_id, published_generation_id) VALUES (1, 2);
                INSERT INTO font_file(id, generation_id, path, normalized_path, physical_identity, size, modified_utc, sha256, directory_policy, link_kind, health)
                VALUES (1, 1, 'a.ttf', 'A.TTF', 'a', 10, $modified, x'0A', 0, 0, 0),
                       (2, 2, 'a.ttf', 'A.TTF', 'a', 10, $modified, x'0A', 0, 0, 0),
                       (3, 1, 'b.ttf', 'B.TTF', 'b', 20, $modified, x'0B', 0, 0, 0),
                       (4, 2, 'c.ttf', 'C.TTF', 'c', 30, $modified, x'0C', 0, 0, 0),
                       (5, 1, 'a2.ttf', 'A2.TTF', 'a', 10, $modified, x'0D', 0, 0, 0);
                INSERT INTO font_deep_evidence(file_id, evidence_key, payload_gzip)
                VALUES (2, 'deep-new', $newer), (1, 'deep-old', $older), (3, 'deep-new', $only), (5, 'deep-new', $rewritten);
                """, ("$modified", _modified), ("$newer", Compress("newer")), ("$older", Compress("older")), ("$only", Compress("only")), ("$rewritten", Compress("rewritten")));
        });

        await using var database = await OpenDatabaseAsync(path);
        var repository = new SqliteFontRepository(database);

        Assert.Equal("newer", await repository.LoadReusableDeepEvidenceAsync(FileRecord("a", 10, 0x0A), "deep-new", CancellationToken.None));
        Assert.Null(await repository.LoadReusableDeepEvidenceAsync(FileRecord("a", 10, 0x0A), "deep-old", CancellationToken.None));
        Assert.Equal("rewritten", await repository.LoadReusableDeepEvidenceAsync(FileRecord("a", 10, 0x0D), "deep-new", CancellationToken.None));
        Assert.Equal("only", await repository.LoadReusableDeepEvidenceAsync(FileRecord("b", 20, 0x0B), "deep-new", CancellationToken.None));
        Assert.Null(await repository.LoadReusableDeepEvidenceAsync(FileRecord("c", 30, 0x0C), "deep-new", CancellationToken.None));
        await using var connection = await database.OpenConnectionAsync(CancellationToken.None);
        Assert.Equal(3L, await ScalarAsync(connection, "SELECT COUNT(*) FROM deep_evidence_cache;"));
        Assert.Equal(5L, await ScalarAsync(connection, "SELECT COUNT(*) FROM font_file;"));
        Assert.Equal(2L, await ScalarAsync(connection, "SELECT published_generation_id FROM schema_info;"));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'font_deep_evidence';"));
    }

    [Fact]
    public async Task EnsureCreatedAsync_ShouldRollBackAnUpgradeThatFailsPartway()
    {
        // Without the old evidence table the copy fails after the new table was created.
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await ExecuteAsync(connection, SqliteSchemaVersion8.Sql + "DROP TABLE font_deep_evidence; PRAGMA user_version = 8;");

        await Assert.ThrowsAsync<SqliteException>(() => SqliteSchema.EnsureCreatedAsync(connection, TestContext.Current.CancellationToken));

        Assert.Equal(8L, await ScalarAsync(connection, "PRAGMA user_version;"));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'deep_evidence_cache';"));
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'font_file';"));
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    private static FontFileRecord FileRecord(string identity, long size, byte hash) => new()
    {
        Path = identity + ".ttf",
        NormalizedPath = identity.ToUpperInvariant() + ".TTF",
        PhysicalIdentity = identity,
        Size = size,
        ModifiedUtc = DateTimeOffset.UnixEpoch,
        Sha256 = new[] { hash },
        Faces = []
    };

    private static byte[] Compress(string payload)
    {
        using var output = new MemoryStream();
        using (var compressor = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            compressor.Write(Encoding.UTF8.GetBytes(payload));
        }

        return output.ToArray();
    }

    private static async Task<List<string>> ReadSchemaAsync(FontDatabase database)
    {
        await using var connection = await database.OpenConnectionAsync(CancellationToken.None);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT type, name, tbl_name, ifnull(sql, '') FROM sqlite_master ORDER BY type, name;";
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            // SQLite stores each statement as written and ignores its line endings. EF writes Environment.NewLine,
            // while the upgrade script and the version 8 fixture keep those of the checked-out source.
            rows.Add(string.Join('|', reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3).ReplaceLineEndings("\n")));
        }

        rows.Add("user_version=" + await ScalarAsync(connection, "PRAGMA user_version;"));
        return rows;
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken), CultureInfo.InvariantCulture);
    }

    private async Task<string> CreateVersion8CatalogAsync(string name, Func<SqliteConnection, Task>? seed = null)
    {
        var path = Path.Join(_root, name + ".db");
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await ExecuteAsync(connection, SqliteSchemaVersion8.Sql + "PRAGMA user_version = 8;");
        if (seed is not null)
        {
            await seed(connection);
        }

        return path;
    }

    private async Task<FontDatabase> OpenDatabaseAsync(string databasePath)
    {
        var name = Path.GetFileNameWithoutExtension(databasePath);
        var paths = new FontStoragePaths(_root, databasePath, Path.Join(_root, name + "-quarantine"), Path.Join(_root, name + "-manifests"));
        var database = new FontDatabase(paths);
        try
        {
            await database.InitializeAsync(CancellationToken.None);
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }
}
