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

    [Fact]
    public async Task InitializeAsync_ShouldUpgradeAVersion10CatalogToTheSchemaOfAFreshOne()
    {
        var path = await CreateVersion10CatalogAsync("version10", connection => SeedVersion10FacesAsync(connection));
        await using var upgraded = await OpenDatabaseAsync(path);
        await using var fresh = await OpenDatabaseAsync(Path.Join(_root, "fresh10.db"));
        Assert.Equal(await ReadSchemaAsync(fresh), await ReadSchemaAsync(upgraded));
    }

    [Fact]
    public async Task InitializeAsync_ShouldStoreVersion10FaceDetailsOncePerContentAsLaterWritesStoreThem()
    {
        var path = await CreateVersion10CatalogAsync("details", connection => SeedVersion10FacesAsync(connection));
        await using var database = await OpenDatabaseAsync(path);
        var repository = new SqliteFontRepository(database);
        var token = TestContext.Current.CancellationToken;
        await using (var connection = await database.OpenConnectionAsync(token))
        {
            // The two generations' copies of one Face now share a row; the other Face has its own.
            Assert.Equal(2L, await ScalarAsync(connection, "SELECT COUNT(*) FROM face_detail;"));
            Assert.Equal(3L, await ScalarAsync(connection, "SELECT COUNT(*) FROM font_face_detail;"));
            Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(DISTINCT detail_id) FROM font_face_detail WHERE face_id IN (1, 2);"));
            Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name IN ('face_name', 'face_name_evidence', 'face_coverage', 'font_axis', 'font_named_instance', 'face_table');"));
        }

        var published = await repository.LoadPublishedInventoryForReuseAsync(token);
        AssertVersion10Face(Assert.Single(published.Single(file => file.Path == "a.ttf").Faces), coverage: true);
        var other = Assert.Single(published.Single(file => file.Path == "b.ttf").Faces);
        Assert.Equal(["Other"], other.Names);
        Assert.Empty(other.NameRecords);
        Assert.Empty(other.UnicodeCoverage);
        Assert.Empty(other.VariationAxes);
        Assert.Empty(other.NamedInstances);
        AssertVersion10Face(Assert.Single(Assert.Single(await repository.LoadInventoryAsync(1, token)).Faces), coverage: false);
        var runtime = (await repository.LoadPublishedRuntimeFacesAsync(token)).Single(face => face.Path == "a.ttf");
        Assert.Equal(Version10Face.Names, runtime.Names);
        Assert.Equal(Version10Face.UnicodeCoverage, runtime.UnicodeCoverage);
        Assert.Equal(Version10Face.VariationAxes, runtime.VariationAxes);

        // A scan that writes the same Face again finds the upgraded row rather than storing a second copy.
        var next = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
        await repository.WriteInventoryAsync(next, [Version10File("a.ttf") with { Faces = [Version10Face] }], token);
        await using (var connection = await database.OpenConnectionAsync(token))
        {
            Assert.Equal(2L, await ScalarAsync(connection, "SELECT COUNT(*) FROM face_detail;"));
            Assert.Equal(4L, await ScalarAsync(connection, "SELECT COUNT(*) FROM font_face_detail;"));
        }
    }

    [Fact]
    public async Task EnsureCreatedAsync_ShouldRollBackAVersion10UpgradeThatFailsPartway()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await ExecuteAsync(connection, SqliteSchemaVersion10.Sql + "PRAGMA user_version = 10;");
        await SeedVersion10FacesAsync(connection, coordinatesJson: "not json");

        await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() => SqliteSchema.EnsureCreatedAsync(connection, TestContext.Current.CancellationToken));

        Assert.Equal(10L, await ScalarAsync(connection, "PRAGMA user_version;"));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name IN ('face_detail', 'font_face_detail');"));
        Assert.Equal(2L, await ScalarAsync(connection, "SELECT COUNT(*) FROM face_name_evidence;"));
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    private static readonly FontFaceRecord Version10Face = new()
    {
        FaceIndex = 0,
        StrictFingerprint = new byte[32],
        FamilyName = "Example",
        StyleName = "Regular",
        Names = ["Example", "Example Bold"],
        NameRecords = [new OpenTypeNameRecord(3, 1, 1033, 1, "Example"), new OpenTypeNameRecord(3, 1, 1033, 4, "Example Bold")],
        UnicodeCoverage = [new UnicodeRange(0x20, 0x7E)],
        VariationAxes = [new FontVariationAxis(0x77676874, 100, 400, 900.5f, 0, 256)],
        NamedInstances =
        [
            new FontNamedInstance
            {
                Index = 0,
                SubfamilyName = "Bold",
                FullName = "Example Bold",
                PostScriptName = "Example-Bold",
                Coordinates = [new FontAxisLocation(0x77676874, 700)],
                Weight = 700,
                Width = 5
            }
        ],
        Weight = 400,
        Width = 5,
        Technology = "TrueType",
        UnitsPerEm = 1000
    };

    private static FontFileRecord Version10File(string path) => new()
    {
        Path = path,
        NormalizedPath = path.ToUpperInvariant(),
        PhysicalIdentity = path,
        Size = 10,
        ModifiedUtc = DateTimeOffset.UnixEpoch,
        Sha256 = new byte[32],
        Faces = []
    };

    private static void AssertVersion10Face(FontFaceRecord face, bool coverage)
    {
        Assert.Equal(Version10Face.Names, face.Names);
        Assert.Equal(Version10Face.NameRecords, face.NameRecords);
        Assert.Equal(coverage ? Version10Face.UnicodeCoverage : [], face.UnicodeCoverage);
        Assert.Equal(Version10Face.VariationAxes, face.VariationAxes);
        var instance = Assert.Single(face.NamedInstances);
        var expected = Version10Face.NamedInstances[0];
        Assert.Equal(expected with { Coordinates = instance.Coordinates }, instance);
        Assert.Equal(expected.Coordinates, instance.Coordinates);
    }

    // Two generations hold the same Face of a.ttf as version 10 wrote it, with its names, name records, coverage, axis
    // and instance; the second also holds b.ttf, whose Face has names but no name records or coverage rows.
    private static Task SeedVersion10FacesAsync(SqliteConnection connection, string coordinatesJson = "[{\"Tag\":2003265652,\"Value\":700}]")
        => ExecuteAsync(connection, """
            INSERT INTO scan_generation(id, status, created_utc, input_json, change_reasons_json) VALUES (1, 2, '2026-01-01', '{}', '[]'), (2, 2, '2026-01-02', '{}', '[]');
            INSERT INTO schema_info(singleton_id, published_generation_id) VALUES (1, 2);
            INSERT INTO font_file(id, generation_id, path, normalized_path, physical_identity, size, modified_utc, sha256, directory_policy, link_kind, health)
            VALUES (1, 1, 'a.ttf', 'A.TTF', 'a.ttf', 10, $modified, zeroblob(32), 0, 0, 0),
                   (2, 2, 'a.ttf', 'A.TTF', 'a.ttf', 10, $modified, zeroblob(32), 0, 0, 0),
                   (3, 2, 'b.ttf', 'B.TTF', 'b.ttf', 10, $modified, zeroblob(32), 0, 0, 0);
            INSERT INTO font_face(id, file_id, face_index, strict_fingerprint, family_name, style_name, weight, width, slant, is_italic, is_fixed_pitch, technology, units_per_em, retention_score, is_runtime_preferred)
            VALUES (1, 1, 0, zeroblob(32), 'Example', 'Regular', 400, 5, 0, 0, 0, 'TrueType', 1000, 0, 0),
                   (2, 2, 0, zeroblob(32), 'Example', 'Regular', 400, 5, 0, 0, 0, 'TrueType', 1000, 0, 0),
                   (3, 3, 0, zeroblob(32), 'Other', 'Regular', 400, 5, 0, 0, 0, 'TrueType', 1000, 0, 0);
            INSERT INTO face_name(face_id, ordinal, name, normalized_name)
            VALUES (1, 0, 'Example', 'EXAMPLE'), (1, 1, 'Example Bold', 'EXAMPLE BOLD'),
                   (2, 1, 'Example Bold', 'EXAMPLE BOLD'), (2, 0, 'Example', 'EXAMPLE'),
                   (3, 0, 'Other', 'OTHER');
            INSERT INTO face_name_evidence(face_id, names_json)
            VALUES (1, '[{"PlatformId":3,"EncodingId":1,"LanguageId":1033,"NameId":1,"Value":"Example"},{"PlatformId":3,"EncodingId":1,"LanguageId":1033,"NameId":4,"Value":"Example Bold"}]'),
                   (2, '[{"PlatformId":3,"EncodingId":1,"LanguageId":1033,"NameId":1,"Value":"Example"},{"PlatformId":3,"EncodingId":1,"LanguageId":1033,"NameId":4,"Value":"Example Bold"}]');
            INSERT INTO face_coverage(face_id, coverage_kind, compact_value) VALUES (1, 1, x'000000200000007E'), (2, 1, x'000000200000007E');
            INSERT INTO font_axis(face_id, tag, minimum_value, default_value, maximum_value, flags, name_id)
            VALUES (1, 2003265652, 100, 400, 900.5, 0, 256), (2, 2003265652, 100, 400, 900.5, 0, 256);
            INSERT INTO font_named_instance(face_id, instance_index, subfamily_name, full_name, post_script_name, weight, width, is_italic, coordinates_json)
            VALUES (1, 0, 'Bold', 'Example Bold', 'Example-Bold', 700, 5, 0, $coordinates),
                   (2, 0, 'Bold', 'Example Bold', 'Example-Bold', 700, 5, 0, $coordinates);
            """, ("$modified", _modified), ("$coordinates", coordinatesJson));

    private async Task<string> CreateVersion10CatalogAsync(string name, Func<SqliteConnection, Task> seed)
    {
        var path = Path.Join(_root, name + ".db");
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await ExecuteAsync(connection, SqliteSchemaVersion10.Sql + "PRAGMA user_version = 10;");
        await seed(connection);
        return path;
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
