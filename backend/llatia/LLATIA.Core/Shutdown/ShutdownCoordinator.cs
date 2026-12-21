
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Events;
using LLATIA.Core.Lifecycle;

namespace LLATIA.Core.Shutdown;

public sealed class ShutdownCoordinator : IShutdownCoordinator
{
    private readonly object _gate = new();
    private readonly List<ShutdownParticipant> _participants = new();
    private readonly ShutdownPolicy _policy;
    private readonly IHostLifecycleService? _lifecycle;
    private readonly IShutdownMarkerStore? _markers;
    private readonly IDomainEventBus? _bus;
    private readonly CancellationTokenSource _shutdownCts = new();

    private Task<ShutdownExecutionResult>? _active;
    private ShutdownSnapshot? _snapshot;
    private ShutdownExecutionResult? _last;

    public event Action? Changed;

    private readonly Func<IReadOnlyList<string>>? _childSnapshot;
    private readonly Func<IReadOnlyList<string>>? _interruptedTaskIds;

    public ShutdownCoordinator(
        ShutdownPolicy? policy = null,
        IHostLifecycleService? lifecycle = null,
        IShutdownMarkerStore? markerStore = null,
        IDomainEventBus? bus = null,
        Func<IReadOnlyList<string>>? childSnapshotProvider = null,
        Func<IReadOnlyList<string>>? interruptedTaskIdProvider = null)
    {
        _policy = policy ?? new ShutdownPolicy();
        _lifecycle = lifecycle;
        _markers = markerStore;
        _bus = bus;
        _childSnapshot = childSnapshotProvider;
        _interruptedTaskIds = interruptedTaskIdProvider;
    }

    private IReadOnlyList<string> SafeChildren()
    {
        try { return _childSnapshot?.Invoke() ?? Array.Empty<string>(); } catch { return Array.Empty<string>(); }
    }

    private IReadOnlyList<string> SafeInterrupted()
    {
        try { return _interruptedTaskIds?.Invoke() ?? Array.Empty<string>(); } catch { return Array.Empty<string>(); }
    }

    public bool IsShutdownActive { get { lock (_gate) return _active is not null; } }
    public CancellationToken ShutdownToken => _shutdownCts.Token;
    public ShutdownSnapshot? Snapshot { get { lock (_gate) return _snapshot; } }
    public ShutdownExecutionResult? LastResult { get { lock (_gate) return _last; } }

    public void RegisterParticipant(ShutdownParticipant participant)
    {
        ArgumentNullException.ThrowIfNull(participant);
        lock (_gate)
        {
            if (_active is not null) return;
            if (_participants.Any(p => string.Equals(p.Id, participant.Id, StringComparison.Ordinal))) return;
            _participants.Add(participant);
        }
    }


    public ShutdownPlan BuildPlan(string? attemptId = null)
    {
        List<ShutdownParticipant> participants;
        lock (_gate) participants = _participants.ToList();

        var errors = new List<string>();
        var byId = new Dictionary<string, ShutdownParticipant>(StringComparer.Ordinal);
        foreach (var p in participants)
        {
            if (!byId.TryAdd(p.Id, p)) errors.Add($"duplicate participant id '{p.Id}'");
        }

        foreach (var p in participants)
        {
            foreach (var dep in p.Dependencies)
            {
                if (!byId.TryGetValue(dep.ParticipantId, out var target))
                {
                    if (dep.Required) errors.Add($"'{p.Id}' requires missing participant '{dep.ParticipantId}'");
                    continue;
                }
                if (target.Phase > p.Phase)
                    errors.Add($"'{p.Id}' ({p.Phase}) depends on '{target.Id}' which stops LATER ({target.Phase})");
            }
        }

        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var done = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in participants) Dfs(p.Id);

        void Dfs(string id)
        {
            if (done.Contains(id) || !byId.TryGetValue(id, out var node)) return;
            if (!visiting.Add(id)) return;
            foreach (var dep in node.Dependencies.Where(d => d.Required))
            {
                if (visiting.Contains(dep.ParticipantId))
                    errors.Add($"dependency cycle through '{id}' → '{dep.ParticipantId}'");
                else Dfs(dep.ParticipantId);
            }
            visiting.Remove(id);
            done.Add(id);
        }

        return new ShutdownPlan(attemptId ?? "plan", ShutdownPhaseCatalog.Build(), participants, errors.Distinct().ToList());
    }


    public Task<ShutdownExecutionResult> RequestShutdownAsync(ShutdownRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_gate)
        {
            if (_active is not null)
            {
                Publish(new ShutdownRequested(request.AttemptId, request.Reason, Joined: true));
                return _active;
            }
            Publish(new ShutdownRequested(request.AttemptId, request.Reason, Joined: false));
            _active = RunAsync(request);
            return _active;
        }
    }

    private async Task<ShutdownExecutionResult> RunAsync(ShutdownRequest request)
    {
        await Task.Yield();
        var sw = Stopwatch.StartNew();
        var phaseResults = new List<ShutdownPhaseResult>();
        var failures = new List<ShutdownFailure>();
        var failedFlushCategories = new List<string>();
        var completedParticipants = new List<ShutdownParticipantResult>();
        var outcome = ShutdownOutcome.Completed;
        var modelClean = true;

        using var hardCts = new CancellationTokenSource(_policy.HardTimeout);

        try
        {
            try { _shutdownCts.Cancel(); } catch { }
            try { _ = _lifecycle?.BeginShutdownAsync(); } catch { }

            var plan = BuildPlan(request.AttemptId);
            Publish(new ShutdownPlanCreated(request.AttemptId, plan.Phases.Count, plan.Participants.Count, plan.ValidationErrors.Count));
            foreach (var error in plan.ValidationErrors)
                failures.Add(new ShutdownFailure("(plan)", ShutdownPhase.StopAcceptingWork, "plan-validation", error, Critical: false));

            SafeMarker(m => m.Write(new ShutdownRecoveryMarker
            {
                AttemptId = request.AttemptId,
                StartedUtc = DateTimeOffset.UtcNow,
                Reason = request.Reason,
                OwnedChildProcesses = SafeChildren(),
                InterruptedTaskIds = SafeInterrupted(),
                AppVersion = typeof(ShutdownCoordinator).Assembly.GetName().Version?.ToString() ?? "",
            }));

            var byId = plan.Participants.GroupBy(p => p.Id, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var finished = new HashSet<string>(StringComparer.Ordinal);

            foreach (var phaseDef in plan.Phases)
            {
                if (hardCts.IsCancellationRequested) { outcome = ShutdownOutcome.Forced; break; }
                var members = plan.Participants.Where(p => p.Phase == phaseDef.Phase).ToList();
                UpdateSnapshot(request, phaseDef, phaseResults.Count, plan.Phases.Count, sw, completedParticipants);
                if (members.Count == 0) { phaseResults.Add(new ShutdownPhaseResult(phaseDef.Phase, Array.Empty<ShutdownParticipantResult>(), 0)); continue; }

                Publish(new ShutdownPhaseStarted(request.AttemptId, phaseDef.Phase, members.Count));
                var phaseSw = Stopwatch.StartNew();
                var results = new List<ShutdownParticipantResult>();

                var remaining = new List<ShutdownParticipant>(members);
                while (remaining.Count > 0 && !hardCts.IsCancellationRequested)
                {
                    var batch = remaining.Where(p => p.Dependencies.All(d =>
                            !d.Required || finished.Contains(d.ParticipantId) || !byId.ContainsKey(d.ParticipantId)
                            || byId[d.ParticipantId].Phase != phaseDef.Phase))
                        .Take(Math.Max(1, _policy.MaxPhaseParallelism))
                        .ToList();
                    if (batch.Count == 0) batch = new List<ShutdownParticipant> { remaining[0] };

                    var tasks = batch.Select(p => ExecuteParticipantAsync(p, request, failures, hardCts.Token)).ToList();
                    var batchResults = await Task.WhenAll(tasks).ConfigureAwait(false);
                    foreach (var r in batchResults)
                    {
                        results.Add(r);
                        completedParticipants.Add(r);
                        finished.Add(r.ParticipantId);
                        if (r.Outcome is ShutdownParticipantOutcome.Failed or ShutdownParticipantOutcome.TimedOut
                            && byId.TryGetValue(r.ParticipantId, out var part))
                        {
                            if (part.OwnsStores) { failedFlushCategories.Add(r.ParticipantId); Publish(new ShutdownFlushFailed(request.AttemptId, r.ParticipantId)); }
                            if (part.OwnsNativeResources) modelClean = false;
                        }
                        if (r.Outcome == ShutdownParticipantOutcome.ForceStopped && byId.TryGetValue(r.ParticipantId, out var fp)
                            && fp.OwnsNativeResources) modelClean = false;
                    }
                    remaining.RemoveAll(p => finished.Contains(p.Id));
                    UpdateSnapshot(request, phaseDef, phaseResults.Count, plan.Phases.Count, sw, completedParticipants);
                }

                phaseSw.Stop();
                var phaseResult = new ShutdownPhaseResult(phaseDef.Phase, results, phaseSw.Elapsed.TotalMilliseconds);
                phaseResults.Add(phaseResult);
                Publish(new ShutdownPhaseCompleted(request.AttemptId, phaseDef.Phase, phaseResult.ElapsedMs, phaseResult.HadFailures));
                ReportLifecycle(phaseDef.Phase);

                SafeMarker(m => m.Write(new ShutdownRecoveryMarker
                {
                    AttemptId = request.AttemptId,
                    StartedUtc = DateTimeOffset.UtcNow,
                    Reason = request.Reason,
                    LastCompletedPhase = phaseDef.Phase,
                    IncompleteCriticalParticipants = plan.Participants
                        .Where(p => p.Criticality == ShutdownParticipantCriticality.Critical && !finished.Contains(p.Id))
                        .Select(p => p.Id).Take(20).ToList(),
                    FailedFlushCategories = failedFlushCategories.Distinct().Take(20).ToList(),
                    OwnedChildProcesses = SafeChildren(),
                    InterruptedTaskIds = SafeInterrupted(),
                    AppVersion = typeof(ShutdownCoordinator).Assembly.GetName().Version?.ToString() ?? "",
                }));
            }

            if (hardCts.IsCancellationRequested) outcome = ShutdownOutcome.Forced;
            else if (failures.Any(f => f.Critical)) outcome = ShutdownOutcome.FailedCriticalCleanup;
            else if (failures.Count > 0 || phaseResults.Any(p => p.HadFailures)) outcome = ShutdownOutcome.CompletedWithWarnings;
        }
        catch (Exception ex)
        {
            failures.Add(new ShutdownFailure("(coordinator)", ShutdownPhase.CompleteShutdown,
                ex.GetType().Name, "coordinator fault", Critical: true));
            outcome = ShutdownOutcome.FailedCriticalCleanup;
        }

        sw.Stop();
        var restartAllowed = request.RestartIntent
            && (outcome is ShutdownOutcome.Completed or ShutdownOutcome.CompletedWithWarnings
                || (outcome == ShutdownOutcome.Forced && _policy.AllowRestartAfterForced));

        var result = new ShutdownExecutionResult(request.AttemptId, request.Reason, outcome,
            phaseResults, failures, sw.Elapsed.TotalMilliseconds)
        {
            RestartIntent = request.RestartIntent,
            RestartAllowed = restartAllowed,
            FailedFlushCategories = failedFlushCategories.Distinct().ToList(),
            ModelResourcesReleasedCleanly = modelClean,
        };

        if (outcome is ShutdownOutcome.Completed or ShutdownOutcome.CompletedWithWarnings)
            SafeMarker(m => m.Clear());
        SafeMarker(m => m.WriteLastReport(result));

        try { _lifecycle?.CompleteShutdown(outcome == ShutdownOutcome.Completed ? null : $"shutdown: {outcome}"); } catch { }
        Publish(new ShutdownCompleted(request.AttemptId, outcome, result.ElapsedMs, failures.Count));

        lock (_gate) { _last = result; _snapshot = _snapshot is null ? null : _snapshot with { Active = false }; }
        RaiseChanged();
        return result;
    }


    private async Task<ShutdownParticipantResult> ExecuteParticipantAsync(
        ShutdownParticipant participant, ShutdownRequest request, List<ShutdownFailure> failures, CancellationToken hardToken)
    {
        var sw = Stopwatch.StartNew();
        Publish(new ShutdownParticipantStarted(request.AttemptId, participant.Id, participant.Phase));

        var graceful = participant.GracefulTimeout ?? _policy.DefaultGracefulTimeout;
        var force = participant.ForceTimeout ?? _policy.DefaultForceTimeout;
        using var gracefulCts = CancellationTokenSource.CreateLinkedTokenSource(hardToken);
        gracefulCts.CancelAfter(graceful);
        using var forceCts = CancellationTokenSource.CreateLinkedTokenSource(hardToken);
        forceCts.CancelAfter(graceful + force);

        var context = new ShutdownParticipantContext(request.AttemptId, request.Reason, gracefulCts.Token, forceCts.Token)
        { CorrelationId = request.CorrelationId };

        try
        {
            var work = participant.StopAsync(context);
            var finished = await Task.WhenAny(work, Task.Delay(graceful, CancellationToken.None)).ConfigureAwait(false);
            if (finished == work)
            {
                await work.ConfigureAwait(false);
                sw.Stop();
                Publish(new ShutdownParticipantCompleted(request.AttemptId, participant.Id, sw.Elapsed.TotalMilliseconds));
                return new ShutdownParticipantResult(participant.Id, participant.Phase,
                    ShutdownParticipantOutcome.Completed, sw.Elapsed.TotalMilliseconds, "");
            }

            Publish(new ShutdownParticipantTimedOut(request.AttemptId, participant.Id, graceful.TotalMilliseconds));
            var forceWork = participant.ForceStopAsync?.Invoke(context);
            var awaiting = forceWork is null ? work : Task.WhenAny(work, forceWork).Unwrap();
            var done = await Task.WhenAny(awaiting, Task.Delay(force, CancellationToken.None)).ConfigureAwait(false);
            sw.Stop();
            if (done == awaiting && awaiting.IsCompletedSuccessfully)
            {
                Publish(new ShutdownParticipantForceStopped(request.AttemptId, participant.Id));
                return new ShutdownParticipantResult(participant.Id, participant.Phase,
                    ShutdownParticipantOutcome.ForceStopped, sw.Elapsed.TotalMilliseconds, "stopped within the force window");
            }

            lock (failures) failures.Add(new ShutdownFailure(participant.Id, participant.Phase, "timeout",
                "participant did not stop within graceful+force windows",
                Critical: participant.Criticality == ShutdownParticipantCriticality.Critical));
            return new ShutdownParticipantResult(participant.Id, participant.Phase,
                ShutdownParticipantOutcome.TimedOut, sw.Elapsed.TotalMilliseconds, "abandoned after force window");
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            return new ShutdownParticipantResult(participant.Id, participant.Phase,
                ShutdownParticipantOutcome.Cancelled, sw.Elapsed.TotalMilliseconds, "cancelled cooperatively");
        }
        catch (Exception ex)
        {
            sw.Stop();
            lock (failures) failures.Add(new ShutdownFailure(participant.Id, participant.Phase, ex.GetType().Name,
                "participant threw during stop",
                Critical: participant.Criticality == ShutdownParticipantCriticality.Critical));
            Publish(new ShutdownParticipantFailed(request.AttemptId, participant.Id, ex.GetType().Name,
                participant.Criticality == ShutdownParticipantCriticality.Critical));
            return new ShutdownParticipantResult(participant.Id, participant.Phase,
                ShutdownParticipantOutcome.Failed, sw.Elapsed.TotalMilliseconds, ex.GetType().Name);
        }
    }


    private void ReportLifecycle(ShutdownPhase phase)
    {
        try
        {
            var mapped = phase switch
            {
                ShutdownPhase.StopAutomationsAndBackgroundJobs => LifecyclePhase.ShutdownBackgroundServices,
                ShutdownPhase.StopConnectorsMcpAndExternalProcesses => LifecyclePhase.StopConnectors,
                ShutdownPhase.FlushArtifactsTracesSettingsAndStores => LifecyclePhase.FlushStores,
                ShutdownPhase.StopIpcAndLocalApi => LifecyclePhase.StopLocalApi,
                ShutdownPhase.DisposeContextsEmbeddingsAndModel => LifecyclePhase.DisposeModel,
                _ => (LifecyclePhase?)null,
            };
            if (mapped is { } m) _lifecycle?.ReportShutdownPhase(m);
        }
        catch {                                         }
    }

    private void UpdateSnapshot(ShutdownRequest request, ShutdownPhaseDefinition phase, int phasesCompleted,
        int phaseCount, Stopwatch sw, List<ShutdownParticipantResult> completed)
    {
        var snap = new ShutdownSnapshot(request.AttemptId, request.Reason, Active: true, phase.Phase,
            phase.PlainLanguageLabel, phasesCompleted, phaseCount, sw.Elapsed.TotalMilliseconds,
            GracefulWindowElapsed: sw.Elapsed > _policy.DefaultGracefulTimeout + _policy.DefaultForceTimeout,
            completed.ToList());
        lock (_gate) _snapshot = snap;
        RaiseChanged();
    }

    private void SafeMarker(Action<IShutdownMarkerStore> action)
    {
        try { if (_markers is not null) action(_markers); } catch {                               }
    }

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "Shutdown" }); } catch { }
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); } catch { }
    }
}

public interface IShutdownMarkerStore
{
    ShutdownRecoveryMarker? Read();
    void Write(ShutdownRecoveryMarker marker);
    void Clear();
    void WriteLastReport(ShutdownExecutionResult result);
    ShutdownExecutionResult? ReadLastReport();
}
