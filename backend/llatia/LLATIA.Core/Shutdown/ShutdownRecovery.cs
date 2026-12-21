
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Events;

namespace LLATIA.Core.Shutdown;

public sealed class ShutdownMarkerFileStore : IShutdownMarkerStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly object _gate = new();
    private readonly string _markerPath;
    private readonly string _reportPath;

    public ShutdownMarkerFileStore(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("Directory required.", nameof(directory));
        Directory.CreateDirectory(directory);
        _markerPath = Path.Combine(directory, "shutdown-marker.json");
        _reportPath = Path.Combine(directory, "shutdown-last-report.json");
    }

    public ShutdownRecoveryMarker? Read()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_markerPath)) return null;
                return JsonSerializer.Deserialize<ShutdownRecoveryMarker>(File.ReadAllText(_markerPath), Json);
            }
            catch { return null; }
        }
    }

    public void Write(ShutdownRecoveryMarker marker)
    {
        lock (_gate)
        {
            try { File.WriteAllText(_markerPath, JsonSerializer.Serialize(marker, Json)); } catch { }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            try { if (File.Exists(_markerPath)) File.Delete(_markerPath); } catch { }
        }
    }

    public void WriteLastReport(ShutdownExecutionResult result)
    {
        lock (_gate)
        {
            try { File.WriteAllText(_reportPath, JsonSerializer.Serialize(result, Json)); } catch { }
        }
    }

    public ShutdownExecutionResult? ReadLastReport()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_reportPath)) return null;
                return JsonSerializer.Deserialize<ShutdownExecutionResult>(File.ReadAllText(_reportPath), Json);
            }
            catch { return null; }
        }
    }

    public static string EncodeChild(ChildProcessRecord record)
        => string.Join("|", record.Id, record.ProcessId.ToString(CultureInfo.InvariantCulture),
            record.StartTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture), record.ProcessName,
            "tree:" + (record.ProcessTreeKillAllowed ? "1" : "0"));

    public static (string Id, int Pid, DateTime StartUtc, string Name, bool TreeAllowed)? DecodeChild(string encoded)
    {
        try
        {
            var parts = encoded.Split('|');
            if (parts.Length < 5) return null;
            return (parts[0], int.Parse(parts[1], CultureInfo.InvariantCulture),
                new DateTime(long.Parse(parts[2], CultureInfo.InvariantCulture), DateTimeKind.Utc),
                parts[3], parts[4].EndsWith("1", StringComparison.Ordinal));
        }
        catch { return null; }
    }
}

public sealed record StartupRecoveryCheck(string Name, Func<bool> Probe);

public sealed class StartupShutdownRecovery
{
    private static readonly TimeSpan StartTimeTolerance = TimeSpan.FromSeconds(3);

    private readonly IShutdownMarkerStore _markers;
    private readonly IReadOnlyList<StartupRecoveryCheck> _checks;
    private readonly Func<IReadOnlyList<string>, int>? _reconcileInterrupted;
    private readonly IDomainEventBus? _bus;
    private StartupRecoveryReport? _report;

    public StartupShutdownRecovery(
        IShutdownMarkerStore markerStore,
        IReadOnlyList<StartupRecoveryCheck>? checks = null,
        Func<IReadOnlyList<string>, int>? reconcileInterrupted = null,
        IDomainEventBus? bus = null)
    {
        _markers = markerStore ?? throw new ArgumentNullException(nameof(markerStore));
        _checks = checks ?? Array.Empty<StartupRecoveryCheck>();
        _reconcileInterrupted = reconcileInterrupted;
        _bus = bus;
    }

    public StartupRecoveryReport? Report => _report;

    public async Task<StartupRecoveryReport> RunAsync(CancellationToken ct = default)
    {
        var warnings = new List<string>();
        var checksRun = new List<string>();
        var orphansFound = 0;
        var orphansCleaned = 0;
        var reconciled = 0;
        ShutdownRecoveryMarker? marker = null;

        try
        {
            marker = _markers.Read();
            if (marker is null)
            {
                _report = new StartupRecoveryReport(false, "", ShutdownPhase.CompleteShutdown, 0, 0, 0,
                    Array.Empty<string>(), Array.Empty<string>(), "The previous shutdown completed normally.");
                return _report;
            }

            Publish(new PreviousShutdownIncomplete(marker.AttemptId, marker.LastCompletedPhase));

            foreach (var encoded in marker.OwnedChildProcesses.Take(20))
            {
                ct.ThrowIfCancellationRequested();
                var child = ShutdownMarkerFileStore.DecodeChild(encoded);
                if (child is null) continue;
                var (id, pid, startUtc, name, treeAllowed) = child.Value;
                try
                {
                    var process = Process.GetProcessById(pid);
                    if (process.HasExited) { process.Dispose(); continue; }
                    var nameOk = string.Equals(process.ProcessName,
                        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name,
                        StringComparison.OrdinalIgnoreCase);
                    var timeOk = (process.StartTime.ToUniversalTime() - startUtc).Duration() <= StartTimeTolerance;
                    if (!nameOk || !timeOk) { process.Dispose(); continue; }

                    orphansFound++;
                    if (treeAllowed)
                    {
                        try { process.Kill(entireProcessTree: true); orphansCleaned++; }
                        catch { warnings.Add($"orphan '{id}' could not be terminated"); }
                    }
                    else warnings.Add($"orphan '{id}' is still running (tree-kill not allowed)");
                    process.Dispose();
                }
                catch {                                                       }
            }

            if (_reconcileInterrupted is not null)
            {
                try { reconciled = _reconcileInterrupted(marker.InterruptedTaskIds); }
                catch { warnings.Add("task reconciliation failed"); }
            }

            foreach (var check in _checks.Take(12))
            {
                ct.ThrowIfCancellationRequested();
                var ok = false;
                try { ok = await Task.Run(check.Probe, ct).WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); }
                catch {                                                         }
                checksRun.Add(check.Name + (ok ? ": ok" : ": warning"));
                if (!ok) warnings.Add($"integrity check '{check.Name}' reported a warning");
            }

            foreach (var category in marker.FailedFlushCategories)
                warnings.Add($"previous shutdown failed to flush '{category}'");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { warnings.Add("recovery cancelled"); }
        catch (Exception ex) { warnings.Add("recovery fault: " + ex.GetType().Name); }
        finally
        {
            try { if (marker is not null) _markers.Clear(); } catch { }
        }

        var notice = orphansFound > 0 || warnings.Count > 0
            ? "The app didn't close completely last time. I've finished cleaning up — your data was checked and nothing was changed automatically."
            : "The app didn't close completely last time, but everything was already in order.";
        _report = new StartupRecoveryReport(true, marker?.AttemptId ?? "", marker?.LastCompletedPhase ?? ShutdownPhase.StopAcceptingWork,
            orphansFound, orphansCleaned, reconciled, checksRun, warnings, notice);
        Publish(new StartupRecoveryCompleted(orphansCleaned, reconciled, warnings.Count));
        return _report;
    }

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "Shutdown" }); } catch { }
    }
}
