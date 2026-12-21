using System.Diagnostics;
using System.Globalization;

namespace LLATIA.Agent.Kanban;

public static class KanbanClaimOwner
{
    public static string CreateCurrent(string? instanceId = null)
    {
        using var process = Process.GetCurrentProcess();
        var started = new DateTimeOffset(process.StartTime.ToUniversalTime())
            .ToUnixTimeMilliseconds();
        var machine = Environment.MachineName.Replace(':', '_').Trim();
        var instance = string.IsNullOrWhiteSpace(instanceId)
            ? Guid.NewGuid().ToString("N")
            : instanceId.Trim().Replace(':', '_');
        return $"{machine}:{process.Id.ToString(CultureInfo.InvariantCulture)}:"
            + $"{started.ToString(CultureInfo.InvariantCulture)}:{instance}";
    }

    public static bool IsAlive(string? claimLock)
    {
        if (!TryParse(claimLock, out var machine, out var processId, out var started))
        {
            return false;
        }

        if (!string.Equals(machine, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.HasExited)
            {
                return false;
            }

            var actualStarted = new DateTimeOffset(process.StartTime.ToUniversalTime())
                .ToUnixTimeMilliseconds();
            return actualStarted == started;
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or InvalidOperationException
                or NotSupportedException
                or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static bool TryParse(
        string? claimLock,
        out string machine,
        out int processId,
        out long started)
    {
        machine = string.Empty;
        processId = 0;
        started = 0;
        var parts = claimLock?.Split(':', 4, StringSplitOptions.TrimEntries);
        if (parts is not { Length: 4 }
            || string.IsNullOrWhiteSpace(parts[0])
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out processId)
            || processId <= 0
            || !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out started)
            || started <= 0)
        {
            return false;
        }

        machine = parts[0];
        return true;
    }
}
