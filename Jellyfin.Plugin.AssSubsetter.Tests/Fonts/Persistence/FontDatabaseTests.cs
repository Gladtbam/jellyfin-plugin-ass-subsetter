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
