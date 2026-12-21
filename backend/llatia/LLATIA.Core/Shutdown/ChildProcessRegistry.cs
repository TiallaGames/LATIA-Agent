
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Shutdown;

public sealed class ChildProcessRegistry : IChildProcessRegistry
{
    private static readonly TimeSpan StartTimeTolerance = TimeSpan.FromSeconds(3);
    private const int MaxAudit = 100;

    private readonly object _gate = new();
    private readonly Dictionary<string, ChildProcessRecord> _records = new(StringComparer.Ordinal);
    private readonly List<ChildProcessAuditEntry> _audit = new();

    public void Register(ChildProcessRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (_gate) _records[record.Id] = record;
        Audit(record.Id, record.ProcessId, "registered", record.OwnerModule);
    }

    public void ReportExited(string id, string exitResult)
    {
        lock (_gate)
        {
            if (_records.TryGetValue(id, out var record))
                _records[id] = record with { State = ChildProcessShutdownState.Exited, LastExitResult = Clip(exitResult, 80) };
        }
    }

    public IReadOnlyList<ChildProcessRecord> Snapshot()
    {
        lock (_gate) return _records.Values.ToList();
    }

    public IReadOnlyList<ChildProcessAuditEntry> Audit(int max = 50)
    {
        lock (_gate) return _audit.TakeLast(Math.Clamp(max, 1, MaxAudit)).ToList();
    }

    public bool AnyAlive()
    {
        foreach (var record in Snapshot())
            if (IsVerifiedAlive(record, out _)) return true;
        return false;
    }

    public async Task<ChildProcessShutdownState> StopAsync(string id, TimeSpan gracefulTimeout, TimeSpan forceTimeout, CancellationToken ct = default)
    {
        ChildProcessRecord? record;
        lock (_gate) _records.TryGetValue(id, out record);
        if (record is null) return ChildProcessShutdownState.Unknown;
        if (record.State is ChildProcessShutdownState.Exited or ChildProcessShutdownState.ForceKilled)
            return record.State;

        SetState(id, ChildProcessShutdownState.GracefulRequested);
        if (record.GracefulStopAsync is not null)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(gracefulTimeout);
                await record.GracefulStopAsync(cts.Token).ConfigureAwait(false);
            }
            catch {                                                                                }
        }

        var deadline = DateTime.UtcNow + gracefulTimeout;
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            if (!IsVerifiedAlive(record, out _)) { SetExited(id, "exited gracefully"); return ChildProcessShutdownState.Exited; }
            await Task.Delay(120, CancellationToken.None).ConfigureAwait(false);
        }
        if (!IsVerifiedAlive(record, out var process)) { SetExited(id, "exited gracefully"); return ChildProcessShutdownState.Exited; }

        if (!record.ProcessTreeKillAllowed || process is null)
        {
            Audit(id, record.ProcessId, "force-skipped", record.ProcessTreeKillAllowed ? "identity unverified" : "tree-kill not allowed");
            return ChildProcessShutdownState.Running;
        }
        try
        {
            Audit(id, record.ProcessId, "force-kill", "graceful window elapsed; killing owned verified tree");
            process.Kill(entireProcessTree: true);
            var forceDeadline = DateTime.UtcNow + forceTimeout;
            while (DateTime.UtcNow < forceDeadline && IsVerifiedAlive(record, out _))
                await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
            SetState(id, ChildProcessShutdownState.ForceKilled, "force-killed after graceful timeout");
            return ChildProcessShutdownState.ForceKilled;
        }
        catch (Exception ex)
        {
            Audit(id, record.ProcessId, "force-failed", ex.GetType().Name);
            return ChildProcessShutdownState.Unknown;
        }
        finally { try { process?.Dispose(); } catch { } }
    }

    public async Task StopAllAsync(TimeSpan gracefulTimeout, TimeSpan forceTimeout, CancellationToken ct = default)
    {
        foreach (var record in Snapshot())
        {
            if (ct.IsCancellationRequested) break;
            try { await StopAsync(record.Id, gracefulTimeout, forceTimeout, ct).ConfigureAwait(false); }
            catch {                                                  }
        }
    }


    private static bool IsVerifiedAlive(ChildProcessRecord record, out Process? verified)
    {
        verified = null;
        if (record.ProcessId <= 0) return false;
        try
        {
            var process = Process.GetProcessById(record.ProcessId);
            if (process.HasExited) { process.Dispose(); return false; }

            var nameOk = string.IsNullOrEmpty(record.ProcessName)
                || string.Equals(process.ProcessName, TrimExe(record.ProcessName), StringComparison.OrdinalIgnoreCase);
            var timeOk = record.StartTimeUtc == default
                || (process.StartTime.ToUniversalTime() - record.StartTimeUtc).Duration() <= StartTimeTolerance;
            if (nameOk && timeOk) { verified = process; return true; }

            process.Dispose();
            return false;
        }
        catch { return false; }
    }

    private static string TrimExe(string name)
        => name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;

    private void SetExited(string id, string note)
    {
        SetState(id, ChildProcessShutdownState.Exited, note);
    }

    private void SetState(string id, ChildProcessShutdownState state, string? exitNote = null)
    {
        lock (_gate)
        {
            if (_records.TryGetValue(id, out var record))
                _records[id] = record with { State = state, LastExitResult = exitNote is null ? record.LastExitResult : Clip(exitNote, 80) };
        }
    }

    private void Audit(string id, int pid, string action, string detail)
    {
        lock (_gate)
        {
            _audit.Add(new ChildProcessAuditEntry(id, pid, action, Clip(detail, 120), DateTimeOffset.UtcNow));
            while (_audit.Count > MaxAudit) _audit.RemoveAt(0);
        }
    }

    private static string Clip(string s, int max) => string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max];
}
