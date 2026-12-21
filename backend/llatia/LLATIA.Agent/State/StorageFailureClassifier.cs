using System.ComponentModel;
using Microsoft.Data.Sqlite;

namespace LLATIA.Agent.State;

public static class StorageFailureClassifier
{
    private const int SqliteFull = 13;
    private const int ErrorHandleDiskFull = 39;
    private const int ErrorDiskFull = 112;

    private static readonly string[] DiskFullMarkers =
    [
        "no space left on device",
        "not enough space",
        "database or disk is full",
        "disk full",
        "full disk",
        "enospc",
        "sqlite_full",
        "error_disk_full",
        "error_handle_disk_full",
        "0x80070070",
        "0x80070027",
    ];

    public static bool IsDiskFull(Exception? exception)
    {
        if (exception is null)
        {
            return false;
        }

        var pending = new Stack<Exception>();
        var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        pending.Push(exception);
        while (pending.TryPop(out var current))
        {
            if (!visited.Add(current))
            {
                continue;
            }

            if (current is SqliteException sqlite
                && (sqlite.SqliteErrorCode == SqliteFull
                    || sqlite.SqliteExtendedErrorCode == SqliteFull))
            {
                return true;
            }

            if (current is Win32Exception win32 && IsWindowsDiskFullCode(win32.NativeErrorCode))
            {
                return true;
            }

            if (current is IOException io && IsDiskFullNativeCode(io.HResult))
            {
                return true;
            }

            if (IsDiskFullMessage(current.Message))
            {
                return true;
            }

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    pending.Push(inner);
                }
            }
            else if (current.InnerException is not null)
            {
                pending.Push(current.InnerException);
            }
        }

        return false;
    }

    public static bool IsDiskFullMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        return DiskFullMarkers.Any(marker =>
            message.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    internal static bool IsDiskFullNativeCode(int code)
    {
        if (IsWindowsDiskFullCode(code) || code == 28)
        {
            return true;
        }

        return (code & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000)
               && IsWindowsDiskFullCode(code & 0xFFFF);
    }

    private static bool IsWindowsDiskFullCode(int code)
        => code is ErrorHandleDiskFull or ErrorDiskFull;
}
