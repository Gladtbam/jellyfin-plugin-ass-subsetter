using System;
using System.Collections;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

/// <summary>
/// A catalog connection whose commands report SQLite corruption errors to the catalog before they reach the caller, so
/// a database that went bad after it was opened is rebuilt on the next start instead of failing every query.
/// </summary>
internal sealed class CorruptionMonitoringConnection : SqliteConnection
{
    private readonly Action<SqliteException> _onCorruption;

    public CorruptionMonitoringConnection(string connectionString, Action<SqliteException> onCorruption)
        : base(connectionString)
    {
        _onCorruption = onCorruption;
    }

    /// <summary>Reports whether an exception is SQLITE_CORRUPT (11) or SQLITE_NOTADB (26).</summary>
    /// <param name="exception">The exception.</param>
    /// <returns>Whether the database file itself is damaged.</returns>
    internal static bool IsCorruption(Exception exception) => exception is SqliteException { SqliteErrorCode: 11 or 26 };

    // The same command the base connection creates, with the same timeout and current transaction.
    public override SqliteCommand CreateCommand()
        => new MonitoredCommand(_onCorruption) { Connection = this, CommandTimeout = DefaultTimeout, Transaction = Transaction };

    private static T Observe<T>(Func<T> action, Action<SqliteException> onCorruption)
    {
        try
        {
            return action();
        }
        catch (SqliteException exception) when (IsCorruption(exception))
        {
            onCorruption(exception);
            throw;
        }
    }

    private static async Task<T> ObserveAsync<T>(Task<T> action, Action<SqliteException> onCorruption)
    {
        try
        {
            return await action.ConfigureAwait(false);
        }
        catch (SqliteException exception) when (IsCorruption(exception))
        {
            onCorruption(exception);
            throw;
        }
    }

    private sealed class MonitoredCommand(Action<SqliteException> onCorruption) : SqliteCommand
    {
        public override SqliteDataReader ExecuteReader(CommandBehavior behavior) => Observe(() => base.ExecuteReader(behavior), onCorruption);

        public override int ExecuteNonQuery() => Observe(base.ExecuteNonQuery, onCorruption);

        public override object? ExecuteScalar() => Observe(base.ExecuteScalar, onCorruption);

        // Entity Framework reads through DbDataReader, so its rows are read through a reader that reports as well.
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => new MonitoredReader(ExecuteReader(behavior), onCorruption);

        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(ExecuteDbDataReader(behavior));
        }
    }

    private sealed class MonitoredReader(SqliteDataReader reader, Action<SqliteException> onCorruption) : DbDataReader
    {
        public override int Depth => reader.Depth;

        public override int FieldCount => reader.FieldCount;

        public override bool HasRows => reader.HasRows;

        public override bool IsClosed => reader.IsClosed;

        public override int RecordsAffected => reader.RecordsAffected;

        public override int VisibleFieldCount => reader.VisibleFieldCount;

        public override object this[int ordinal] => reader[ordinal];

        public override object this[string name] => reader[name];

        public override bool Read() => Observe(reader.Read, onCorruption);

        public override Task<bool> ReadAsync(CancellationToken cancellationToken) => ObserveAsync(reader.ReadAsync(cancellationToken), onCorruption);

        public override bool NextResult() => Observe(reader.NextResult, onCorruption);

        public override Task<bool> NextResultAsync(CancellationToken cancellationToken) => ObserveAsync(reader.NextResultAsync(cancellationToken), onCorruption);

        public override bool GetBoolean(int ordinal) => reader.GetBoolean(ordinal);

        public override byte GetByte(int ordinal) => reader.GetByte(ordinal);

        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => reader.GetBytes(ordinal, dataOffset, buffer, bufferOffset, length);

        public override char GetChar(int ordinal) => reader.GetChar(ordinal);

        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => reader.GetChars(ordinal, dataOffset, buffer, bufferOffset, length);

        public override string GetDataTypeName(int ordinal) => reader.GetDataTypeName(ordinal);

        public override DateTime GetDateTime(int ordinal) => reader.GetDateTime(ordinal);

        public override decimal GetDecimal(int ordinal) => reader.GetDecimal(ordinal);

        public override double GetDouble(int ordinal) => reader.GetDouble(ordinal);

        public override Type GetFieldType(int ordinal) => reader.GetFieldType(ordinal);

        public override T GetFieldValue<T>(int ordinal) => reader.GetFieldValue<T>(ordinal);

        public override Task<T> GetFieldValueAsync<T>(int ordinal, CancellationToken cancellationToken) => reader.GetFieldValueAsync<T>(ordinal, cancellationToken);

        public override float GetFloat(int ordinal) => reader.GetFloat(ordinal);

        public override Guid GetGuid(int ordinal) => reader.GetGuid(ordinal);

        public override short GetInt16(int ordinal) => reader.GetInt16(ordinal);

        public override int GetInt32(int ordinal) => reader.GetInt32(ordinal);

        public override long GetInt64(int ordinal) => reader.GetInt64(ordinal);

        public override string GetName(int ordinal) => reader.GetName(ordinal);

        public override int GetOrdinal(string name) => reader.GetOrdinal(name);

        public override DataTable? GetSchemaTable() => reader.GetSchemaTable();

        public override Stream GetStream(int ordinal) => reader.GetStream(ordinal);

        public override string GetString(int ordinal) => reader.GetString(ordinal);

        public override TextReader GetTextReader(int ordinal) => reader.GetTextReader(ordinal);

        public override object GetValue(int ordinal) => reader.GetValue(ordinal);

        public override int GetValues(object[] values) => reader.GetValues(values);

        public override bool IsDBNull(int ordinal) => reader.IsDBNull(ordinal);

        public override Task<bool> IsDBNullAsync(int ordinal, CancellationToken cancellationToken) => reader.IsDBNullAsync(ordinal, cancellationToken);

        public override IEnumerator GetEnumerator() => reader.GetEnumerator();

        public override void Close() => reader.Close();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                reader.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
