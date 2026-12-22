using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

/// <summary>
/// Owns SQLite connection policy and serialized writer access.
/// </summary>
public sealed class FontDatabase : IAsyncDisposable
{
    // The write-ahead log may grow past this during one large transaction, but is cut back to it afterwards.
    private const long DefaultWalSizeLimit = 32L * 1024 * 1024;

    private readonly FontStoragePaths _paths;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<FontDatabase>? _logger;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _writerGate = new(1, 1);
    private readonly Lock _corruptionGate = new();
    private bool _disposed;
    private bool _integrityChecked;
    private int _corruptionDetected;

    // Counts the catalogs this instance has kept aside. A connection reports corruption only of the catalog that was
    // current when it was opened, as one opened earlier may still read the file kept aside.
    private int _epoch;

    /// <summary>Initializes a new instance of the <see cref="FontDatabase"/> class.</summary>
    /// <param name="paths">The fixed catalog, quarantine, and manifest paths.</param>
    /// <param name="timeProvider">The clock used to name preserved corrupt database files.</param>
    /// <param name="logger">Receives corruption and recovery reports.</param>
    public FontDatabase(FontStoragePaths paths, TimeProvider? timeProvider = null, ILogger<FontDatabase>? logger = null)
    {
        _paths = paths;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            // Shared cache exposes table-level SQLITE_LOCKED to readers during staged inventory writes.
            // WAL with private caches lets the report keep reading the published snapshot.
            Cache = SqliteCacheMode.Private,
            Pooling = true
        }.ToString();
    }

    /// <summary>
    /// Gets the preserved corrupt database path when initialization recovered from corruption.
    /// </summary>
    public string? RecoveredCorruptDatabasePath { get; private set; }

    /// <summary>Gets the clock this catalog keeps time by.</summary>
    internal TimeProvider TimeProvider => _timeProvider;

    internal string DatabasePath => _paths.DatabasePath;

    /// <summary>Gets the size the write-ahead log is cut back to after a checkpoint, and above which a write truncates it.</summary>
    internal long WalSizeLimit { get; init; } = DefaultWalSizeLimit;

    /// <summary>Gets a value indicating whether the first initialization checks the whole database with <c>PRAGMA quick_check</c>.</summary>
    internal bool CheckIntegrityOnStart { get; init; } = true;

    // A file beside the catalog that survives a restart, recording that SQLite reported the catalog corrupt.
    private string CorruptionMarkerPath => _paths.DatabasePath + ".corrupt-detected";

    /// <summary>Initializes the database and its schema.</summary>
    /// <param name="cancellationToken">A token that cancels initialization.</param>
    /// <returns><see langword="true"/> when a damaged catalog was set aside for an empty one.</returns>
    public async Task<bool> InitializeAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_paths.RootPath);
        Directory.CreateDirectory(_paths.QuarantinePath);
        Directory.CreateDirectory(_paths.ManifestPath);

        var replaced = false;
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // SQLite reported the catalog corrupt after it was opened, in this run or an earlier one. The inventory is
            // rebuilt by the next scan, so the damaged file is kept aside and a new catalog is created.
            if (Volatile.Read(ref _corruptionDetected) != 0 || File.Exists(CorruptionMarkerPath))
            {
                _logger?.LogCritical("[AssSubsetter] The font catalog {Path} was reported corrupt; it is kept aside and rebuilt.", _paths.DatabasePath);
                PreserveCorruptDatabase();
                replaced = true;
            }

            try
            {
                await InitializeCoreAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (SqliteException exception) when (CorruptionMonitoringConnection.IsCorruption(exception))
            {
                _logger?.LogCritical(exception, "[AssSubsetter] The font catalog {Path} is corrupt; it is kept aside and rebuilt.", _paths.DatabasePath);
                PreserveCorruptDatabase();
                replaced = true;
                await InitializeCoreAsync(cancellationToken).ConfigureAwait(false);
            }

            return replaced;
        }
        finally
        {
            _writerGate.Release();
        }
    }

    internal async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // The epoch is read before the file is opened: a connection that opens the new catalog under the old epoch can
        // only miss a report, never blame the new catalog for the old one's damage.
        var epoch = Volatile.Read(ref _epoch);
        var connection = new CorruptionMonitoringConnection(_connectionString, exception => ReportCorruption(exception, epoch));
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await ExecutePragmaAsync(connection, "PRAGMA foreign_keys = ON;", cancellationToken).ConfigureAwait(false);
            await ExecutePragmaAsync(connection, "PRAGMA busy_timeout = 5000;", cancellationToken).ConfigureAwait(false);
            await ExecutePragmaAsync(connection, "PRAGMA synchronous = NORMAL;", cancellationToken).ConfigureAwait(false);
            await ExecutePragmaAsync(connection, FormattableString.Invariant($"PRAGMA journal_size_limit = {WalSizeLimit};"), cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal async Task<FontDbContext> OpenContextAsync(CancellationToken cancellationToken)
    {
        var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return new FontDbContext(connection, ownsConnection: true);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static FontDbContext CreateContext(SqliteConnection connection) => new(connection);

    internal async Task<T> WriteAsync<T>(Func<SqliteConnection, CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The catalog is only kept aside under the writer gate, so the epoch cannot change during this write.
            var epoch = Volatile.Read(ref _epoch);
            var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var connectionScope = connection.ConfigureAwait(false);
            T result;
            try
            {
                result = await action(connection, cancellationToken).ConfigureAwait(false);
            }
            catch (SqliteException exception) when (CorruptionMonitoringConnection.IsCorruption(exception))
            {
                ReportCorruption(exception, epoch);
                throw;
            }

            await TruncateLargeWalAsync(connection).ConfigureAwait(false);
            return result;
        }
        finally
        {
            _writerGate.Release();
        }
    }

    /// <summary>
    /// Records that SQLite found the catalog corrupt, in memory and in a marker file beside it, so the next
    /// initialization, in this run or after a restart, keeps the damaged file aside and creates a new catalog.
    /// </summary>
    /// <param name="exception">The corruption error.</param>
    internal void ReportCorruption(SqliteException exception) => ReportCorruption(exception, Volatile.Read(ref _epoch));

    private void ReportCorruption(SqliteException exception, int epoch)
    {
        lock (_corruptionGate)
        {
            // A connection opened before the catalog was kept aside may still read the damaged file; the new catalog
            // is not the one it found corrupt.
            if (epoch != _epoch)
            {
                _logger?.LogWarning(exception, "[AssSubsetter] A connection to the font catalog kept aside reported it corrupt; the current catalog {Path} is not affected.", _paths.DatabasePath);
                return;
            }

            if (Interlocked.Exchange(ref _corruptionDetected, 1) != 0)
            {
                return;
            }

            _logger?.LogCritical(exception, "[AssSubsetter] SQLite reported the font catalog {Path} corrupt. It will be kept aside and rebuilt the next time the catalog is initialized, at the next scan or restart.", _paths.DatabasePath);
            try
            {
                File.WriteAllText(CorruptionMarkerPath, exception.Message);
            }
            catch (Exception markerException) when (markerException is IOException or UnauthorizedAccessException)
            {
                _logger?.LogError(markerException, "[AssSubsetter] Could not record the font catalog corruption in {Path}; it is rebuilt only if detected again after a restart.", CorruptionMarkerPath);
            }
        }
    }

    // One large transaction, such as an inventory write, can leave a write-ahead log of hundreds of megabytes that
    // SQLite would otherwise keep and reuse. A checkpoint that truncates it returns the space at once; if readers keep
    // it busy, journal_size_limit cuts it back at a later checkpoint. The write has committed by then, so the checkpoint
    // is neither cancelled nor allowed to fail it: a caller told the write failed would act on a catalog that holds it.
    private async Task TruncateLargeWalAsync(SqliteConnection connection)
    {
        try
        {
            var wal = new FileInfo(_paths.DatabasePath + "-wal");
            if (wal.Exists && wal.Length > WalSizeLimit)
            {
                await ExecutePragmaAsync(connection, "PRAGMA wal_checkpoint(TRUNCATE);", CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(exception, "[AssSubsetter] The font catalog write-ahead log {Path} could not be truncated after a write; a later checkpoint cuts it back.", _paths.DatabasePath + "-wal");
        }
    }

    /// <summary>
    /// Releases the serialized writer gate and clears this catalog's SQLite connection pool so its files can be moved or removed safely.
    /// </summary>
    /// <returns>A completed value task.</returns>
    public ValueTask DisposeAsync()
    {
        _disposed = true;
        ClearOwnPool();
        _writerGate.Dispose();
        return ValueTask.CompletedTask;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Callers pass only hard-coded SQLite PRAGMA statements.")]
    private static async Task ExecutePragmaAsync(SqliteConnection connection, string text, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        await using var commandScope = command.ConfigureAwait(false);
        command.CommandText = text;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task InitializeCoreAsync(CancellationToken cancellationToken)
    {
        var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var connectionScope = connection.ConfigureAwait(false);
        await ExecutePragmaAsync(connection, "PRAGMA journal_mode = WAL;", cancellationToken).ConfigureAwait(false);
        await CheckIntegrityAsync(connection, cancellationToken).ConfigureAwait(false);
        await SqliteSchema.EnsureCreatedAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    // Reads every page once per run, so damage past the header is found at start-up rather than by a later query.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "The command text is a constant PRAGMA.")]
    private async Task CheckIntegrityAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        if (!CheckIntegrityOnStart || _integrityChecked)
        {
            return;
        }

        var command = connection.CreateCommand();
        await using var commandScope = command.ConfigureAwait(false);
        command.CommandText = "PRAGMA quick_check(1);";
        var result = Convert.ToString(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
        if (!string.Equals(result, "ok", StringComparison.Ordinal))
        {
            throw new SqliteException("Font catalog integrity check failed: " + result, 11);
        }

        _integrityChecked = true;
    }

    // ClearAllPools is process-wide: it would also close pooled connections of other catalogs and of the host's own
    // SQLite databases. Pools are keyed by connection string, so clearing ours releases only this catalog's file handles.
    private void ClearOwnPool()
    {
        using var connection = new SqliteConnection(_connectionString);
        SqliteConnection.ClearPool(connection);
    }

    private void PreserveCorruptDatabase()
    {
        ClearOwnPool();
        _integrityChecked = false;
        var suffix = ".corrupt-" + _timeProvider.GetUtcNow().ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
        foreach (var sourcePath in new[] { _paths.DatabasePath, _paths.DatabasePath + "-wal", _paths.DatabasePath + "-shm" })
        {
            if (!File.Exists(sourcePath))
            {
                continue;
            }

            var preservedPath = sourcePath + suffix;
            File.Move(sourcePath, preservedPath);
            if (string.Equals(sourcePath, _paths.DatabasePath, StringComparison.Ordinal))
            {
                RecoveredCorruptDatabasePath = preservedPath;
            }
        }

        // Connections still open on the file kept aside report under the old epoch from here on, so they can neither set
        // the flag again nor leave a marker that would keep the new catalog aside at the next initialization.
        lock (_corruptionGate)
        {
            Interlocked.Increment(ref _epoch);
            File.Delete(CorruptionMarkerPath);
            Volatile.Write(ref _corruptionDetected, 0);
        }

        _logger?.LogCritical("[AssSubsetter] The corrupt font catalog was kept as {Path}; a new one is created and the next scan rebuilds the inventory.", RecoveredCorruptDatabasePath);
    }
}
