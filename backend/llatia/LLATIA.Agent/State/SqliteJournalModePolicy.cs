using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace LLATIA.Agent.State;

internal enum SqliteJournalFallbackAction
{
    RefuseIndeterminate,
    PreserveWal,
    SwitchToDelete,
}

internal static class SqliteJournalModePolicy
{
    internal static SqliteJournalFallbackAction DecideWalFallback(string? onDiskMode)
    {
        if (string.IsNullOrWhiteSpace(onDiskMode))
        {
            return SqliteJournalFallbackAction.RefuseIndeterminate;
        }

        return string.Equals(onDiskMode.Trim(), "wal", StringComparison.OrdinalIgnoreCase)
            ? SqliteJournalFallbackAction.PreserveWal
            : SqliteJournalFallbackAction.SwitchToDelete;
    }

    internal static async Task<string> SwitchToDeleteWithoutWaitingAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);

        var previousBusyTimeout = await ReadBusyTimeoutAsync(connection, cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var handle = connection.Handle;
        SqliteException.ThrowExceptionForRC(raw.sqlite3_busy_timeout(handle, 0), handle);
        try
        {
            sqlite3_stmt? statement = null;
            try
            {
                SqliteException.ThrowExceptionForRC(
                    raw.sqlite3_prepare_v2(
                        handle,
                        "PRAGMA journal_mode=DELETE",
                        out statement),
                    handle);
                var result = raw.sqlite3_step(statement);
                SqliteException.ThrowExceptionForRC(result, handle);
                var actual = result == raw.SQLITE_ROW
                    ? Normalize(raw.sqlite3_column_text(statement, 0).utf8_to_string())
                    : null;
                if (!string.Equals(actual, "delete", StringComparison.Ordinal))
                {
                    throw new SqliteException(
                        $"SQLite did not switch to DELETE journal mode (reported '{actual ?? "no result"}').",
                        1);
                }

                return actual!;
            }
            finally
            {
                if (statement is not null)
                {
                    _ = raw.sqlite3_finalize(statement);
                }
            }
        }
        finally
        {
            _ = raw.sqlite3_busy_timeout(handle, previousBusyTimeout);
        }
    }

    private static async Task<int> ReadBusyTimeoutAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout";
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value switch
        {
            long milliseconds => ClampMilliseconds(milliseconds),
            int milliseconds => Math.Max(0, milliseconds),
            _ when int.TryParse(value?.ToString(), out var milliseconds) => Math.Max(0, milliseconds),
            _ => 0,
        };
    }

    private static int ClampMilliseconds(long value)
        => value <= 0 ? 0 : value >= int.MaxValue ? int.MaxValue : (int)value;

    private static string? Normalize(object? value)
    {
        var normalized = value?.ToString()?.Trim().ToLowerInvariant();
        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }
}
