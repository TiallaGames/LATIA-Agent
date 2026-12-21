using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using LLATIA.Agent.Config;
using Microsoft.Extensions.Logging;

namespace LLATIA.Agent.Mcp;

internal sealed class McpHelperProcessLedger
{
    private const int SchemaVersion = 1;
    private const int MaximumEntries = 128;
    private const long MaximumLedgerBytes = 256 * 1024;
    private static readonly TimeSpan IdentityTolerance = TimeSpan.FromSeconds(3);
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private readonly string _directory;
    private readonly string _ledgerPath;
    private readonly string _lockPath;

    public McpHelperProcessLedger(AgentHome home)
    {
        ArgumentNullException.ThrowIfNull(home);
        _directory = Path.Combine(home.Directory, "cache");
        _ledgerPath = Path.Combine(_directory, "mcp-helper-processes.json");
        _lockPath = Path.Combine(_directory, ".mcp-helper-processes.lock");
    }

    public McpStdioProcessObserver CreateObserver(string serverName)
        => new(this, serverName);

    public bool IsKnownGone(McpHelperProcessIdentity? identity)
    {
        if (identity is null)
        {
            return false;
        }

        try
        {
            return ProcessState(identity) == IdentityState.Gone;
        }
        catch
        {
            return false;
        }
    }

    public McpHelperProcessIdentity? TryRegister(int processId, string serverName)
    {
        try
        {
            var child = CaptureProcess(processId);
            var spawner = CaptureProcess(Environment.ProcessId);
            if (child is null || spawner is null)
            {
                return null;
            }

            var identity = new McpHelperProcessIdentity(
                child.ProcessId,
                child.StartTimeUtcTicks,
                child.ProcessName,
                spawner.ProcessId,
                spawner.StartTimeUtcTicks,
                SafeServerName(serverName),
                DateTime.UtcNow.Ticks);
            return TryMutate(entries =>
            {
                entries.RemoveAll(entry => ProcessState(entry) == IdentityState.Gone);
                entries.RemoveAll(entry => SameIdentity(entry, identity));
                entries.Add(identity);
            })
                ? identity
                : null;
        }
        catch
        {
            return null;
        }
    }

    public void Release(McpHelperProcessIdentity? identity, bool terminateIfAlive)
    {
        if (identity is null)
        {
            return;
        }

        try
        {
            if (terminateIfAlive)
            {
                TryTerminateVerified(identity);
            }

            if (ProcessState(identity) != IdentityState.Alive)
            {
                Remove(identity);
            }
        }
        catch
        {
        }
    }

    public int ReapOrphans()
    {
        IReadOnlyList<McpHelperProcessIdentity> snapshot;
        try
        {
            snapshot = ReadSnapshot();
        }
        catch
        {
            return 0;
        }

        var removable = new List<McpHelperProcessIdentity>();
        var reaped = 0;
        foreach (var identity in snapshot)
        {
            var childState = ProcessState(identity);
            if (childState == IdentityState.Gone)
            {
                removable.Add(identity);
                continue;
            }

            if (childState != IdentityState.Alive
                || SpawnerState(identity) != IdentityState.Gone)
            {
                continue;
            }

            if (TryTerminateVerified(identity))
            {
                reaped++;
            }

            if (ProcessState(identity) != IdentityState.Alive)
            {
                removable.Add(identity);
            }
        }

        if (removable.Count > 0)
        {
            TryMutate(entries => entries.RemoveAll(
                entry => removable.Any(candidate => SameIdentity(entry, candidate))));
        }

        return reaped;
    }

    private IReadOnlyList<McpHelperProcessIdentity> ReadSnapshot()
    {
        List<McpHelperProcessIdentity>? snapshot = null;
        TryWithLock(() => snapshot = ReadEntriesUnsafe());
        return snapshot ?? [];
    }

    private void Remove(McpHelperProcessIdentity identity)
        => TryMutate(entries => entries.RemoveAll(entry => SameIdentity(entry, identity)));

    private bool TryMutate(Action<List<McpHelperProcessIdentity>> mutation)
    {
        ArgumentNullException.ThrowIfNull(mutation);
        var mutated = false;
        var acquired = TryWithLock(() =>
        {
            var entries = ReadEntriesUnsafe();
            mutation(entries);
            WriteEntriesUnsafe(entries);
            mutated = true;
        });
        return acquired && mutated;
    }

    private bool TryWithLock(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        try
        {
            Directory.CreateDirectory(_directory);
            for (var attempt = 0; attempt < 8; attempt++)
            {
                try
                {
                    using var lease = new FileStream(
                        _lockPath,
                        FileMode.OpenOrCreate,
                        FileAccess.ReadWrite,
                        FileShare.None,
                        1,
                        FileOptions.WriteThrough);
                    action();
                    return true;
                }
                catch (IOException) when (attempt < 7)
                {
                    Thread.Sleep(Random.Shared.Next(15, 51));
                }
            }
        }
        catch
        {
        }

        return false;
    }

    private List<McpHelperProcessIdentity> ReadEntriesUnsafe()
    {
        try
        {
            if (!File.Exists(_ledgerPath))
            {
                return [];
            }

            var info = new FileInfo(_ledgerPath);
            if (info.Length is <= 0 or > MaximumLedgerBytes)
            {
                return [];
            }

            using var stream = new FileStream(
                _ledgerPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                4096,
                FileOptions.SequentialScan);
            var document = JsonSerializer.Deserialize<LedgerDocument>(stream, Json);
            if (document?.Version != SchemaVersion)
            {
                return [];
            }

            return document.Entries
                .Where(IsValid)
                .TakeLast(MaximumEntries)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private void WriteEntriesUnsafe(IEnumerable<McpHelperProcessIdentity> values)
    {
        var entries = values
            .Where(IsValid)
            .GroupBy(entry => (entry.ProcessId, entry.ProcessStartUtcTicks))
            .Select(group => group.Last())
            .OrderBy(entry => entry.RegisteredAtUtcTicks)
            .TakeLast(MaximumEntries)
            .ToList();
        var document = new LedgerDocument
        {
            Version = SchemaVersion,
            Entries = entries,
        };
        var temporary = Path.Combine(
            _directory,
            $".mcp-helper-processes.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(
                       temporary,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       4096,
                       FileOptions.WriteThrough))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true))
            {
                writer.Write(JsonSerializer.Serialize(document, Json));
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, _ledgerPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private static bool TryTerminateVerified(McpHelperProcessIdentity identity)
    {
        if (!TryOpenVerified(identity, out var process) || process is null)
        {
            return false;
        }

        using (process)
        {
            try
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(2_000);
                return process.HasExited;
            }
            catch
            {
                return false;
            }
        }
    }

    private static IdentityState ProcessState(McpHelperProcessIdentity identity)
    {
        if (identity.ProcessId <= 0 || identity.ProcessId == Environment.ProcessId)
        {
            return IdentityState.Gone;
        }

        return InspectProcess(
            identity.ProcessId,
            identity.ProcessStartUtcTicks,
            identity.ProcessName);
    }

    private static IdentityState SpawnerState(McpHelperProcessIdentity identity)
    {
        if (identity.SpawnerProcessId <= 0 || identity.SpawnerStartUtcTicks <= 0)
        {
            return IdentityState.Unknown;
        }

        return InspectProcess(
            identity.SpawnerProcessId,
            identity.SpawnerStartUtcTicks,
            processName: null);
    }

    private static IdentityState InspectProcess(
        int processId,
        long startTimeUtcTicks,
        string? processName)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.HasExited)
            {
                return IdentityState.Gone;
            }

            var actualTicks = process.StartTime.ToUniversalTime().Ticks;
            if (Math.Abs(actualTicks - startTimeUtcTicks) > IdentityTolerance.Ticks)
            {
                return IdentityState.Gone;
            }

            return !string.IsNullOrWhiteSpace(processName)
                   && !string.Equals(
                       process.ProcessName,
                       TrimExecutableSuffix(processName),
                       StringComparison.OrdinalIgnoreCase)
                ? IdentityState.Gone
                : IdentityState.Alive;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return IdentityState.Gone;
        }
        catch
        {
            return IdentityState.Unknown;
        }
    }

    private static bool TryOpenVerified(
        McpHelperProcessIdentity identity,
        out Process? verified)
    {
        verified = null;
        if (ProcessState(identity) != IdentityState.Alive)
        {
            return false;
        }

        try
        {
            var process = Process.GetProcessById(identity.ProcessId);
            var actualTicks = process.StartTime.ToUniversalTime().Ticks;
            if (process.HasExited
                || Math.Abs(actualTicks - identity.ProcessStartUtcTicks) > IdentityTolerance.Ticks
                || !string.Equals(
                    process.ProcessName,
                    TrimExecutableSuffix(identity.ProcessName),
                    StringComparison.OrdinalIgnoreCase))
            {
                process.Dispose();
                return false;
            }

            verified = process;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static ProcessSnapshot? CaptureProcess(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.HasExited)
            {
                return null;
            }

            return new ProcessSnapshot(
                process.Id,
                process.StartTime.ToUniversalTime().Ticks,
                process.ProcessName);
        }
        catch
        {
            return null;
        }
    }

    private static bool SameIdentity(
        McpHelperProcessIdentity left,
        McpHelperProcessIdentity right)
        => left.ProcessId == right.ProcessId
           && left.ProcessStartUtcTicks == right.ProcessStartUtcTicks;

    private static bool IsValid(McpHelperProcessIdentity identity)
        => identity.ProcessId > 0
           && identity.ProcessStartUtcTicks > 0
           && identity.SpawnerProcessId > 0
           && identity.SpawnerStartUtcTicks > 0
           && !string.IsNullOrWhiteSpace(identity.ProcessName)
           && identity.ProcessName.Length <= 260
           && identity.ServerName is not null
           && identity.ServerName.Length <= 64
           && identity.RegisteredAtUtcTicks > 0;

    private static string SafeServerName(string serverName)
    {
        var safe = McpNames.Sanitize(serverName ?? string.Empty);
        return safe.Length <= 64 ? safe : safe[..64];
    }

    private static string TrimExecutableSuffix(string value)
        => value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? value[..^4]
            : value;

    private sealed record LedgerDocument
    {
        public int Version { get; init; }

        public List<McpHelperProcessIdentity> Entries { get; init; } = [];
    }

    private sealed record ProcessSnapshot(
        int ProcessId,
        long StartTimeUtcTicks,
        string ProcessName);

    private enum IdentityState
    {
        Unknown,
        Alive,
        Gone,
    }
}

internal sealed record McpHelperProcessIdentity(
    int ProcessId,
    long ProcessStartUtcTicks,
    string ProcessName,
    int SpawnerProcessId,
    long SpawnerStartUtcTicks,
    string ServerName,
    long RegisteredAtUtcTicks);

internal sealed class McpStdioProcessObserver : ILoggerFactory, ILogger
{
    private readonly McpHelperProcessLedger _ledger;
    private readonly string _serverName;
    private readonly object _gate = new();
    private McpHelperProcessIdentity? _identity;

    public McpStdioProcessObserver(McpHelperProcessLedger ledger, string serverName)
    {
        _ledger = ledger;
        _serverName = serverName;
    }

    public McpHelperProcessIdentity? Identity
    {
        get
        {
            lock (_gate)
            {
                return _identity;
            }
        }
    }

    public ILogger CreateLogger(string categoryName) => this;

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public bool IsEnabled(LogLevel logLevel)
        => logLevel is >= LogLevel.Information and < LogLevel.None;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        => null;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel) || state is not IEnumerable<KeyValuePair<string, object?>> values)
        {
            return;
        }

        lock (_gate)
        {
            if (_identity is not null)
            {
                return;
            }
        }

        var processValue = values
            .FirstOrDefault(pair => string.Equals(pair.Key, "ProcessId", StringComparison.Ordinal))
            .Value;
        if (!int.TryParse(
                Convert.ToString(processValue, CultureInfo.InvariantCulture),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var processId)
            || processId <= 0)
        {
            return;
        }

        var identity = _ledger.TryRegister(processId, _serverName);
        if (identity is null)
        {
            return;
        }

        lock (_gate)
        {
            _identity ??= identity;
        }
    }

    public void Dispose()
    {
    }
}
