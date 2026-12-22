using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Persistence;

public sealed class FontDatabaseTests
{
    // In WAL mode SQLite deletes the -wal file when the last connection to a database closes,
    // so the file's presence shows whether a catalog still has an open or pooled connection.

    [Fact]
    public async Task DisposeAsync_ShouldCloseItsOwnPooledConnections()
    {
        await using var catalog = await CatalogScope.CreateAsync();
        Assert.True(File.Exists(catalog.WalPath));

        await catalog.Database.DisposeAsync();

        Assert.False(File.Exists(catalog.WalPath));
    }

    [Fact]
    public async Task DisposeAsync_ShouldLeaveOtherCatalogsConnectionsUsable()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var idleSurvivor = await CatalogScope.CreateAsync();
        await using var busySurvivor = await CatalogScope.CreateAsync();
        await using var disposed = await CatalogScope.CreateAsync();
        await using var open = await busySurvivor.Database.OpenConnectionAsync(cancellationToken);
        Assert.Equal(1L, await SelectOneAsync(open, cancellationToken));

        await disposed.Database.DisposeAsync();

        Assert.False(File.Exists(disposed.WalPath));
        Assert.True(File.Exists(idleSurvivor.WalPath));
        Assert.Equal(1L, await SelectOneAsync(open, cancellationToken));
        await using var reopened = await idleSurvivor.Database.OpenConnectionAsync(cancellationToken);
        Assert.Equal(1L, await SelectOneAsync(reopened, cancellationToken));
    }

    [Fact]
    public async Task InitializeAsync_ShouldFindDamagePastTheHeaderAndRebuildTheCatalog()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var paths = CreatePaths();
        try
        {
            await WritePublishedInventoryAsync(paths, cancellationToken);
            DamageMiddleOfDatabase(paths);

            await using var database = new FontDatabase(paths);
            var repository = new SqliteFontRepository(database);
            await repository.InitializeAsync(cancellationToken);

            Assert.NotNull(database.RecoveredCorruptDatabasePath);
            Assert.True(File.Exists(database.RecoveredCorruptDatabasePath));
            Assert.Empty(await repository.LoadPublishedInventoryForReuseAsync(cancellationToken));
        }
        finally
        {
            DeleteCatalog(paths);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CorruptionSeenAfterOpening_ShouldRebuildTheCatalogAtTheNextInitialization(bool restart)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var paths = CreatePaths();
        try
        {
            await WritePublishedInventoryAsync(paths, cancellationToken);
            DamageMiddleOfDatabase(paths);

            // Damage that the start-up check does not reach, or that appears later, is first met by a query.
            var database = new FontDatabase(paths) { CheckIntegrityOnStart = false };
            var repository = new SqliteFontRepository(database);
            await repository.InitializeAsync(cancellationToken);
            var exception = await Assert.ThrowsAsync<SqliteException>(() => repository.LoadPublishedInventoryForReuseAsync(cancellationToken));
            Assert.Equal(11, exception.SqliteErrorCode);
            Assert.True(File.Exists(paths.DatabasePath + ".corrupt-detected"));
            Assert.Null(database.RecoveredCorruptDatabasePath);

            if (restart)
            {
                await database.DisposeAsync();
                database = new FontDatabase(paths) { CheckIntegrityOnStart = false };
                repository = new SqliteFontRepository(database);
            }

            await using var databaseScope = database;
            await repository.InitializeAsync(cancellationToken);

            Assert.NotNull(database.RecoveredCorruptDatabasePath);
            Assert.False(File.Exists(paths.DatabasePath + ".corrupt-detected"));
            Assert.Empty(await repository.LoadPublishedInventoryForReuseAsync(cancellationToken));
        }
        finally
        {
            DeleteCatalog(paths);
        }
    }

    [Fact]
    public async Task WriteAsync_ShouldTruncateAWriteAheadLogThatGrewPastItsLimit()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var paths = CreatePaths();
        var limited = CreatePaths();
        try
        {
            // The same write leaves a large log under the default limit, and an empty one under a small limit.
            await using (var database = new FontDatabase(paths))
            {
                await WriteInventoryAsync(new SqliteFontRepository(database), cancellationToken);
                Assert.True(new FileInfo(paths.DatabasePath + "-wal").Length > 256 * 1024);
            }

            await using (var database = new FontDatabase(limited) { WalSizeLimit = 256 * 1024 })
            {
                await WriteInventoryAsync(new SqliteFontRepository(database), cancellationToken);
                Assert.Equal(0, new FileInfo(limited.DatabasePath + "-wal").Length);
            }
        }
        finally
        {
            DeleteCatalog(paths);
            DeleteCatalog(limited);
        }
    }

    [Fact]
    public async Task WriteAsync_ShouldReportACommittedWriteWhenTheCheckpointAfterItIsCancelled()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var paths = CreatePaths();
        try
        {
            // Any log is past this limit, so every write is followed by a checkpoint.
            await using var database = new FontDatabase(paths) { WalSizeLimit = 1 };
            await database.InitializeAsync(cancellationToken);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            var result = await database.WriteAsync(
                async (connection, token) =>
                {
                    await ExecuteAsync(connection, "CREATE TABLE probe(value INTEGER); INSERT INTO probe VALUES (7);", token);

                    // The caller gives up once the row has committed.
                    await cancellation.CancelAsync();
                    return 7L;
                },
                cancellation.Token);

            Assert.Equal(7L, result);
            await using var reader = await database.OpenConnectionAsync(cancellationToken);
            Assert.Equal(7L, await ScalarAsync(reader, "SELECT value FROM probe;", cancellationToken));
        }
        finally
        {
            DeleteCatalog(paths);
        }
    }

    [Fact]
    public async Task CorruptionMetThroughAConnectionToTheCatalogKeptAside_ShouldNotKeepTheNewCatalogAside()
    {
        if (OperatingSystem.IsWindows())
        {
            // SQLite opens its files without delete sharing, so Windows refuses to move a catalog a connection holds.
            Assert.Skip("Windows does not move a catalog while a connection holds it open.");
        }

        var cancellationToken = TestContext.Current.CancellationToken;
        var paths = CreatePaths();
        var marker = paths.DatabasePath + ".corrupt-detected";
        try
        {
            await using var database = new FontDatabase(paths) { CheckIntegrityOnStart = false };
            await database.InitializeAsync(cancellationToken);
            string? keptAside;
            await using (var old = await database.OpenConnectionAsync(cancellationToken))
            {
                // A function failing with SQLITE_CORRUPT stands for damage met while reading.
                old.CreateFunction<long>("damaged", () => throw new SqliteException("database disk image is malformed", 11));
                await Assert.ThrowsAsync<SqliteException>(() => ScalarAsync(old, "SELECT damaged();", cancellationToken));
                Assert.True(File.Exists(marker));

                await database.InitializeAsync(cancellationToken);
                keptAside = database.RecoveredCorruptDatabasePath;
                Assert.NotNull(keptAside);
                await using (var current = await database.OpenConnectionAsync(cancellationToken))
                {
                    await ExecuteAsync(current, "CREATE TABLE survivor(value INTEGER); INSERT INTO survivor VALUES (1);", cancellationToken);
                }

                // The old connection still reads the file kept aside, and meets its damage again.
                await Assert.ThrowsAsync<SqliteException>(() => ScalarAsync(old, "SELECT damaged();", cancellationToken));
            }

            Assert.False(File.Exists(marker));
            await database.InitializeAsync(cancellationToken);
            Assert.Equal(keptAside, database.RecoveredCorruptDatabasePath);
            await using (var current = await database.OpenConnectionAsync(cancellationToken))
            {
                Assert.Equal(1L, await ScalarAsync(current, "SELECT value FROM survivor;", cancellationToken));

                // Damage met on the current catalog is still recorded.
                current.CreateFunction<long>("damaged", () => throw new SqliteException("database disk image is malformed", 11));
                await Assert.ThrowsAsync<SqliteException>(() => ScalarAsync(current, "SELECT damaged();", cancellationToken));
            }

            Assert.True(File.Exists(marker));
        }
        finally
        {
            DeleteCatalog(paths);
        }
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string text, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<object?> ScalarAsync(SqliteConnection connection, string text, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        return await command.ExecuteScalarAsync(cancellationToken);
    }

    private static FontStoragePaths CreatePaths()
    {
        var root = Path.Join(Path.GetTempPath(), "ass-subsetter-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return new FontStoragePaths(root, Path.Join(root, "catalog.db"), Path.Join(root, "quarantine"), Path.Join(root, "manifests"));
    }

    private static void DeleteCatalog(FontStoragePaths paths)
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(paths.RootPath))
        {
            Directory.Delete(paths.RootPath, recursive: true);
        }
    }

    private static async Task WritePublishedInventoryAsync(FontStoragePaths paths, CancellationToken cancellationToken)
    {
        // Closing the last connection checkpoints the log into the database file.
        await using var database = new FontDatabase(paths);
        var repository = new SqliteFontRepository(database);
        var generationId = await WriteInventoryAsync(repository, cancellationToken);
        await repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = generationId, Status = AnalysisBatchStatus.Complete, SummaryJson = "{\"faceScores\":[]}" }, cancellationToken);
    }

    private static async Task<long> WriteInventoryAsync(SqliteFontRepository repository, CancellationToken cancellationToken)
    {
        await repository.InitializeAsync(cancellationToken);
        UnicodeRange[] coverage = [.. Enumerable.Range(0, 2000).Select(index => new UnicodeRange((uint)(0x4E00 + (index * 4)), (uint)(0x4E00 + (index * 4) + 1)))];
        FontFileRecord[] files =
        [
            .. Enumerable.Range(0, 200).Select(index => new FontFileRecord
            {
                Path = $"/fonts/{index:D3}.ttf",
                NormalizedPath = $"/fonts/{index:D3}.ttf",
                PhysicalIdentity = "id" + index,
                Sha256 = new byte[32],
                Faces =
                [
                    new FontFaceRecord
                    {
                        FaceIndex = 0,
                        StrictFingerprint = BitConverter.GetBytes(index),
                        FamilyName = "Family " + index,
                        StyleName = "Regular",
                        Names = ["Family " + index],
                        NameRecords = [new OpenTypeNameRecord(3, 1, 0x409, 1, "Family " + index)],
                        UnicodeCoverage = [.. coverage],
                        Technology = "TrueType"
                    }
                ]
            })
        ];
        var generationId = await repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, ["test"], cancellationToken);
        await repository.WriteInventoryAsync(generationId, files, cancellationToken);
        return generationId;
    }

    private static void DamageMiddleOfDatabase(FontStoragePaths paths)
    {
        SqliteConnection.ClearAllPools();
        Assert.False(File.Exists(paths.DatabasePath + "-wal"));
        using var stream = new FileStream(paths.DatabasePath, FileMode.Open, FileAccess.ReadWrite);
        stream.Position = stream.Length / 2 / 4096 * 4096;
        stream.Write(Enumerable.Repeat((byte)0xA5, 64 * 1024).ToArray());
    }

    private static async Task<long> SelectOneAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1;";
        return Assert.IsType<long>(await command.ExecuteScalarAsync(cancellationToken));
    }

    private sealed class CatalogScope : IAsyncDisposable
    {
        private CatalogScope(FontStoragePaths paths, FontDatabase database)
        {
            Paths = paths;
            Database = database;
        }

        public FontStoragePaths Paths { get; }

        public FontDatabase Database { get; }

        public string WalPath => Paths.DatabasePath + "-wal";

        public static async Task<CatalogScope> CreateAsync()
        {
            var root = Path.Join(Path.GetTempPath(), "ass-subsetter-tests", Guid.NewGuid().ToString("N"));
            var paths = new FontStoragePaths(root, Path.Join(root, "catalog.db"), Path.Join(root, "quarantine"), Path.Join(root, "manifests"));
            var database = new FontDatabase(paths);
            try
            {
                await database.InitializeAsync(TestContext.Current.CancellationToken);
                return new CatalogScope(paths, database);
            }
            catch
            {
                await database.DisposeAsync();
                Directory.Delete(root, recursive: true);
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Database.DisposeAsync();
            Directory.Delete(Paths.RootPath, recursive: true);
        }
    }
}
