using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Events;

namespace LLATIA.Core.Health
{
    public sealed class HealthService : IHealthService
    {
        private readonly IReadOnlyList<IHealthProbe> _probes;
        private readonly HealthPolicy _policy;
        private readonly IDomainEventBus? _bus;
        private readonly IArtifactStore? _artifacts;
        private readonly Action? _onStopping;
        private readonly object _gate = new();
        private readonly SemaphoreSlim _runGate = new(1, 1);
        private readonly CancellationTokenSource _stopping = new();
        private Timer? _debounce;
        private Timer? _periodic;
        private int _stopStarted;

        public HealthService(IReadOnlyList<IHealthProbe> probes, HealthPolicy? policy = null,
            IDomainEventBus? bus = null, IArtifactStore? artifacts = null, Action? onStopping = null)
        {
            _probes = probes ?? Array.Empty<IHealthProbe>();
            _policy = policy ?? new HealthPolicy();
            _bus = bus;
            _artifacts = artifacts;
            _onStopping = onStopping;
        }

        public HealthSnapshot? LatestSnapshot { get; private set; }

        public event Action<HealthSnapshot>? SnapshotChanged;

        public async Task<HealthSnapshot> CheckAllAsync(CancellationToken ct = default)
        {
            using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopping.Token);
            var runToken = runCts.Token;

            await _runGate.WaitAsync(runToken).ConfigureAwait(false);
            try
            {
                var started = DateTimeOffset.UtcNow;
                var sw = Stopwatch.StartNew();
                Publish(new HealthCheckStarted(_probes.Count));

                var results = new List<HealthProbeResult>(_probes.Count);
                foreach (var probe in _probes)
                {
                    runToken.ThrowIfCancellationRequested();
                    results.Add(await RunBoundedAsync(probe, runToken).ConfigureAwait(false));
                }

                runToken.ThrowIfCancellationRequested();

                sw.Stop();
                var snapshot = Aggregate(started, sw.Elapsed, results);

                HealthSnapshot? previous;
                lock (_gate) { previous = LatestSnapshot; LatestSnapshot = snapshot; }

                Publish(new HealthCheckCompleted(snapshot.OverallHealth, snapshot.OverallReadiness,
                    snapshot.CriticalCount, snapshot.WarningCount, snapshot.OptionalUnavailableCount,
                    sw.Elapsed.TotalMilliseconds));
                if (previous is not null && previous.OverallHealth != snapshot.OverallHealth)
                    Publish(new HealthStatusChanged(previous.OverallHealth, snapshot.OverallHealth)
                    { Severity = snapshot.OverallHealth > previous.OverallHealth ? DomainEventSeverity.Warning : DomainEventSeverity.Info });
                if (previous is not null && previous.OverallReadiness != snapshot.OverallReadiness)
                    Publish(new ReadinessChanged(previous.OverallReadiness, snapshot.OverallReadiness));

                try { SnapshotChanged?.Invoke(snapshot); } catch {                                            }
                return snapshot;
            }
            finally { _runGate.Release(); }
        }

        public void RefreshSoon()
        {
            if (IsStopping) return;
            lock (_gate)
            {
                if (IsStopping) return;
                _debounce?.Dispose();
                _debounce = new Timer(_ => FireAndForget(), null, _policy.TriggerDebounce, Timeout.InfiniteTimeSpan);
            }
        }

        public void StartPeriodic()
        {
            if (IsStopping || _policy.PeriodicInterval <= TimeSpan.Zero) return;
            lock (_gate)
            {
                if (IsStopping) return;
                _periodic ??= new Timer(_ => FireAndForget(), null, _policy.PeriodicInterval, _policy.PeriodicInterval);
            }
        }

        private void FireAndForget()
        {
            if (IsStopping) return;
            _ = RunTriggeredCheckAsync();
        }

        private async Task RunTriggeredCheckAsync()
        {
            try { await CheckAllAsync(_stopping.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (IsStopping) { }
            catch {                                              }
        }

        private async Task<HealthProbeResult> RunBoundedAsync(IHealthProbe probe, CancellationToken outer)
        {
            var sw = Stopwatch.StartNew();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
            cts.CancelAfter(_policy.ProbeTimeout);
            try
            {
                var task = probe.CheckAsync(cts.Token);
                var completed = await Task.WhenAny(task, Task.Delay(_policy.ProbeTimeout, CancellationToken.None)).ConfigureAwait(false);
                if (completed != task)
                {
                    cts.Cancel();
                    _ = task.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
                    return new HealthProbeResult(probe.Id, probe.DisplayName, probe.Category,
                        HealthStatus.Unknown, ReadinessStatus.Unknown,
                        $"The check timed out after {_policy.ProbeTimeout.TotalSeconds:0.#}s.")
                    {
                        Severity = HealthSeverity.Warning,
                        Duration = sw.Elapsed,
                        IsOptional = probe.IsOptional,
                        FixHint = "Re-run from Settings → Health; a stuck subsystem may need a restart.",
                    };
                }
                var result = await task.ConfigureAwait(false);
                return result with { Duration = sw.Elapsed, IsOptional = probe.IsOptional || result.IsOptional };
            }
            catch (Exception ex)
            {
                return new HealthProbeResult(probe.Id, probe.DisplayName, probe.Category,
                    HealthStatus.Unhealthy, probe.IsOptional ? ReadinessStatus.OptionalUnavailable : ReadinessStatus.NotReady,
                    $"The check failed ({ex.GetType().Name}).")
                {
                    Severity = probe.IsOptional ? HealthSeverity.Warning : HealthSeverity.Error,
                    Duration = sw.Elapsed,
                    IsOptional = probe.IsOptional,
                    DegradedReasons = new[] { new DegradedReason("probe.failed", "The health check itself failed; the subsystem state is unknown.") },
                };
            }
        }


        private static HealthSnapshot Aggregate(DateTimeOffset started, TimeSpan duration, List<HealthProbeResult> results)
        {
            var overallHealth = HealthStatus.Healthy;
            var anyRequiredNotReady = false;
            var anyRequiredPartial = false;
            int criticals = 0, warnings = 0, optionalUnavailable = 0;

            foreach (var r in results)
            {
                if (r.Severity == HealthSeverity.Critical) criticals++;
                else if (r.Severity is HealthSeverity.Warning or HealthSeverity.Error) warnings++;

                if (r.IsOptional)
                {
                    if (r.Readiness == ReadinessStatus.OptionalUnavailable
                        || r.Status is HealthStatus.Unavailable or HealthStatus.Unhealthy or HealthStatus.Unknown)
                        optionalUnavailable++;
                    continue;
                }

                if (r.Status == HealthStatus.Unhealthy) overallHealth = HealthStatus.Unhealthy;
                else if (r.Status is HealthStatus.Degraded or HealthStatus.Unavailable or HealthStatus.Unknown
                         && overallHealth == HealthStatus.Healthy) overallHealth = HealthStatus.Degraded;

                if (r.Readiness == ReadinessStatus.NotReady) anyRequiredNotReady = true;
                else if (r.Readiness is ReadinessStatus.Partial or ReadinessStatus.Unknown) anyRequiredPartial = true;
            }

            var overallReadiness = anyRequiredNotReady ? ReadinessStatus.NotReady
                : anyRequiredPartial || overallHealth != HealthStatus.Healthy ? ReadinessStatus.Partial
                : ReadinessStatus.Ready;

            return new HealthSnapshot(
                Guid.NewGuid().ToString("N")[..12], started, duration, results,
                overallHealth, overallReadiness, criticals, warnings, optionalUnavailable,
                ReadyForChat: Combine(results, "ai.engine"),
                ReadyForAgentic: Combine(results, "ai.engine", "agentic.tools", "agentic.permissions"),
                ReadyForCompanion: Combine(results, "ipc.server", "unity.companion"),
                ReadyForResearch: Combine(results, "storage.memory", "rag.embeddings"));
        }

        private static ReadinessStatus Combine(List<HealthProbeResult> results, params string[] probeIds)
        {
            var worst = ReadinessStatus.Ready;
            foreach (var id in probeIds)
            {
                HealthProbeResult? found = null;
                foreach (var r in results) if (r.ProbeId == id) { found = r; break; }
                var state = found?.Readiness ?? ReadinessStatus.Unknown;
                if (Rank(state) > Rank(worst)) worst = state;
            }
            return worst;

            static int Rank(ReadinessStatus s) => s switch
            {
                ReadinessStatus.Ready => 0,
                ReadinessStatus.OptionalUnavailable => 1,
                ReadinessStatus.Partial => 2,
                ReadinessStatus.Unknown => 3,
                ReadinessStatus.NotReady => 4,
                _ => 3,
            };
        }

        private void Publish(DomainEvent evt)
        {
            try { _bus?.Publish(evt with { Source = "Health" }); } catch {                   }
        }

        public string? ExportReportArtifact()
        {
            try
            {
                var snap = LatestSnapshot;
                if (_artifacts is null || snap is null) return null;

                var sb = new StringBuilder();
                sb.AppendLine("# Health / Readiness Report");
                sb.AppendLine();
                sb.AppendLine($"- Snapshot `{snap.Id}` · {snap.TakenUtc:u} · {snap.Duration.TotalMilliseconds:0} ms");
                sb.AppendLine($"- Overall: **{snap.OverallHealth}** / readiness **{snap.OverallReadiness}** — {snap.CriticalCount} critical, {snap.WarningCount} warning, {snap.OptionalUnavailableCount} optional-unavailable");
                sb.AppendLine($"- Capabilities: chat {snap.ReadyForChat} · agentic {snap.ReadyForAgentic} · companion {snap.ReadyForCompanion} · research {snap.ReadyForResearch}");
                sb.AppendLine();
                foreach (var group in snap.Results.GroupBy(r => r.Category).OrderBy(g => g.Key.ToString()))
                {
                    sb.AppendLine($"## {group.Key}");
                    foreach (var r in group)
                    {
                        sb.Append($"- **{r.Status}/{r.Readiness}** `{r.ProbeId}` — {r.Message} ({r.Duration.TotalMilliseconds:0} ms)");
                        if (r.IsOptional) sb.Append(" _(optional)_");
                        if (r.RequiresRestart) sb.Append(" _(restart required)_");
                        sb.AppendLine();
                        foreach (var reason in r.DegradedReasons) sb.AppendLine($"  - {reason.Code}: {reason.Message}");
                        if (!string.IsNullOrEmpty(r.FixHint)) sb.AppendLine($"  - Fix: {r.FixHint}");
                        if (!string.IsNullOrEmpty(r.Details)) sb.AppendLine($"  - {r.Details}");
                    }
                    sb.AppendLine();
                }

                var text = Agents.SecretRedactor.Redact(sb.ToString()) ?? sb.ToString();
                var artifact = _artifacts.CreateText(
                    ArtifactKind.Report, "Health / readiness report", text,
                    new ArtifactSource(ArtifactSourceType.Diagnostic, "health"),
                    description: "Redacted health/readiness snapshot");
                return artifact?.Id;
            }
            catch { return null; }
        }

        public async Task StopAsync(CancellationToken ct = default)
        {
            BeginStop();

            await _runGate.WaitAsync(ct).ConfigureAwait(false);
            _runGate.Release();
        }

        public void Dispose() => BeginStop();

        private bool IsStopping => Volatile.Read(ref _stopStarted) != 0;

        private void BeginStop()
        {
            if (Interlocked.Exchange(ref _stopStarted, 1) != 0)
                return;

            try { _onStopping?.Invoke(); } catch {                                      }
            try { _stopping.Cancel(); } catch (ObjectDisposedException) { }
            lock (_gate)
            {
                _debounce?.Dispose(); _debounce = null;
                _periodic?.Dispose(); _periodic = null;
            }
        }
    }
}
