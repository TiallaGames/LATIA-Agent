
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using LLATIA.Core.Events;

namespace LLATIA.Core.Agents;

public sealed class AgentTaskService : IAgentTaskService
{
    private const int MaxTasks = 200;
    private const int MaxEventsPerTask = 200;

    private readonly object _gate = new();
    private readonly Dictionary<AgentTaskId, AgentTask> _tasks = new();
    private readonly Dictionary<AgentTaskId, CancellationTokenSource> _cts = new();
    private readonly IDomainEventBus? _bus;
    private readonly Correlation.ICorrelationContextAccessor? _correlation;

    public AgentTaskService(IDomainEventBus? bus = null, Correlation.ICorrelationContextAccessor? correlation = null)
    {
        _bus = bus;
        _correlation = correlation;
    }

    public event Action<AgentTaskSnapshot>? TaskCreated;
    public event Action<AgentTaskSnapshot>? TaskUpdated;

    public AgentTaskSnapshot CreateTask(AgentTaskKind kind, string title, string origin, string? correlationId = null)
    {
        var task = new AgentTask
        {
            Id = AgentTaskId.New(),
            Kind = kind,
            Title = Trim(SecretRedactor.Redact(title), 160),
            Origin = origin ?? string.Empty,
            CorrelationId = !string.IsNullOrWhiteSpace(correlationId) ? correlationId!
                : _correlation?.Current?.Root.Value is { Length: > 0 } ambient ? ambient
                : CorrelationId.New(),
            Status = AgentTaskStatus.Pending
        };
        task.Events.Add(new AgentTaskEvent(AgentTaskEventType.Created, "Task created"));

        AgentTaskSnapshot snap;
        lock (_gate)
        {
            _tasks[task.Id] = task;
            EvictIfNeededLocked();
            snap = task.ToSnapshot();
        }
        Raise(TaskCreated, snap);
        return snap;
    }

    public void Start(AgentTaskId id, string? message = null) => Mutate(id, t =>
    {
        if (t.Status != AgentTaskStatus.Pending) return false;
        t.Status = AgentTaskStatus.Running;
        Append(t, AgentTaskEventType.Started, message ?? "Started");
        return true;
    });

    public void SetPhase(AgentTaskId id, string phase, string? message = null) => Mutate(id, t =>
    {
        if (t.IsTerminal) return false;
        t.Phase = phase;
        Append(t, AgentTaskEventType.PhaseChanged, message ?? phase);
        return true;
    });

    public void ReportProgress(AgentTaskId id, string message, double? percent = null) => Mutate(id, t =>
    {
        if (t.IsTerminal) return false;
        if (percent is { } p) t.ProgressPercent = Math.Clamp(p, 0, 100);
        Append(t, AgentTaskEventType.Progress, message, t.ProgressPercent);
        return true;
    });

    public void AddSource(AgentTaskId id, AgentTaskSource source) => Mutate(id, t =>
    {
        if (source is null) return false;
        t.Sources.Add(source);
        Append(t, AgentTaskEventType.SourceUsed, $"{source.Kind}: {source.Reference}");
        return true;
    });

    public void AddArtifact(AgentTaskId id, AgentTaskArtifactRef artifact) => Mutate(id, t =>
    {
        if (artifact is null) return false;
        t.Artifacts.Add(artifact);
        Append(t, AgentTaskEventType.ArtifactCreated, $"{artifact.Kind}: {artifact.Name}");
        return true;
    });

    public void ToolCalled(AgentTaskId id, string toolName, string? detail = null) => Mutate(id, t =>
    {
        if (t.IsTerminal) return false;
        Append(t, AgentTaskEventType.ToolCalled, detail is null ? toolName : $"{toolName} — {detail}");
        return true;
    });

    public void Warn(AgentTaskId id, string message) => Mutate(id, t =>
    {
        Append(t, AgentTaskEventType.Warning, message);
        return true;
    });

    public void MarkAwaitingApproval(AgentTaskId id, bool awaiting, string? message = null) => Mutate(id, t =>
    {
        if (t.IsTerminal) return false;
        if (awaiting)
        {
            if (t.Status == AgentTaskStatus.WaitingForApproval) return false;
            t.Status = AgentTaskStatus.WaitingForApproval;
            t.Phase = "Waiting for approval";
            Append(t, AgentTaskEventType.Warning, message ?? "Waiting for approval");
        }
        else
        {
            if (t.Status != AgentTaskStatus.WaitingForApproval) return false;
            t.Status = AgentTaskStatus.Running;
            t.Phase = null;
            Append(t, AgentTaskEventType.PhaseChanged, message ?? "Resumed");
        }
        return true;
    });

    public void Complete(AgentTaskId id, string? summary = null) => Mutate(id, t =>
    {
        if (t.IsTerminal) return false;
        t.Status = AgentTaskStatus.Succeeded;
        t.ProgressPercent = 100;
        t.Phase = null;
        if (!string.IsNullOrWhiteSpace(summary)) t.Summary = Trim(SecretRedactor.Redact(summary), 400);
        Append(t, AgentTaskEventType.Completed, t.Summary ?? "Completed");
        _cts.Remove(t.Id);
        return true;
    });

    public void Fail(AgentTaskId id, string message, string? detail = null) => Mutate(id, t =>
    {
        if (t.IsTerminal) return false;
        t.Status = AgentTaskStatus.Failed;
        t.Phase = null;
        t.Error = new AgentTaskError(Trim(SecretRedactor.Redact(message), 400), detail is null ? null : Trim(SecretRedactor.Redact(detail), 800));
        Append(t, AgentTaskEventType.Error, t.Error.Message);
        _cts.Remove(t.Id);
        return true;
    });

    public void Fail(AgentTaskId id, Exception exception)
        => Fail(id, exception?.Message ?? "Unknown error", exception?.GetType().Name);

    public void Cancel(AgentTaskId id, string? reason = null)
    {
        CancellationTokenSource? toCancel = null;
        AgentTaskSnapshot? snap = null;
        lock (_gate)
        {
            if (!_tasks.TryGetValue(id, out var t) || t.IsTerminal) return;

            var hasCts = _cts.TryGetValue(id, out toCancel);
            if (!hasCts && t.Status != AgentTaskStatus.Pending)
            {
                Append(t, AgentTaskEventType.Warning, "Cancellation is not supported for this task.");
                t.UpdatedAtUtc = DateTimeOffset.UtcNow;
                snap = t.ToSnapshot();
            }
            else
            {
                t.Status = AgentTaskStatus.Cancelled;
                t.Phase = null;
                Append(t, AgentTaskEventType.Cancelled, reason ?? "Cancelled");
                _cts.Remove(id);
                t.UpdatedAtUtc = DateTimeOffset.UtcNow;
                snap = t.ToSnapshot();
            }
        }
        if (toCancel is not null)
        {
            try { toCancel.Cancel(); } catch {                                  }
        }
        if (snap is not null) Raise(TaskUpdated, snap);
    }

    public void RegisterCancellation(AgentTaskId id, CancellationTokenSource cts)
    {
        if (cts is null) return;
        AgentTaskSnapshot? snap = null;
        lock (_gate)
        {
            if (!_tasks.TryGetValue(id, out var t) || t.IsTerminal) return;
            _cts[id] = cts;
            if (!t.IsCancellable) { t.IsCancellable = true; t.UpdatedAtUtc = DateTimeOffset.UtcNow; snap = t.ToSnapshot(); }
        }
        if (snap is not null) Raise(TaskUpdated, snap);
    }


    public void SetParent(AgentTaskId id, AgentTaskId parentId) => Mutate(id, t => { t.ParentTaskId = parentId; return true; });

    public void LinkAutomation(AgentTaskId id, string automationId, string? runId = null) => Mutate(id, t =>
    {
        if (!string.IsNullOrWhiteSpace(automationId)) t.AutomationId = automationId;
        if (!string.IsNullOrWhiteSpace(runId)) t.RunId = runId;
        return true;
    });

    public void LinkSubagent(AgentTaskId id, string subagentId) => Mutate(id, t =>
    {
        if (string.IsNullOrWhiteSpace(subagentId)) return false;
        t.SubagentId = subagentId;
        return true;
    });

    public void SetPlan(AgentTaskId id, string? summary, IReadOnlyList<AgentTaskPlanStep> steps)
    {
        Mutate(id, t =>
        {
            if (t.IsTerminal) return false;
            if (!string.IsNullOrWhiteSpace(summary)) t.PlanSummary = Trim(SecretRedactor.Redact(summary!), 400);
            t.PlanSteps.Clear();
            if (steps is not null)
                foreach (var s in steps) t.PlanSteps.Add(s with { Title = Trim(SecretRedactor.Redact(s.Title), 200) });
            Append(t, AgentTaskEventType.PhaseChanged, "Plan: " + (t.PlanSummary ?? $"{t.PlanSteps.Count} step(s)"));
            return true;
        });
        PublishPlan(id);
    }

    public void UpdatePlanStep(AgentTaskId id, int index, AgentTaskStepStatus status, string? detail = null)
    {
        Mutate(id, t =>
        {
            if (index < 0 || index >= t.PlanSteps.Count) return false;
            var step = t.PlanSteps[index];
            t.PlanSteps[index] = step with { Status = status, Detail = detail is null ? step.Detail : Trim(SecretRedactor.Redact(detail), 200) };
            Append(t, AgentTaskEventType.PhaseChanged, $"Plan step {index + 1}: {step.Title} → {status}");
            return true;
        });
        PublishPlan(id);
    }

    public void AttachCheckpoint(AgentTaskId id, AgentTaskCheckpointRef checkpoint)
    {
        if (checkpoint is null) return;
        Mutate(id, t =>
        {
            t.Checkpoints.Add(checkpoint with { Title = Trim(SecretRedactor.Redact(checkpoint.Title), 160) });
            Append(t, AgentTaskEventType.PhaseChanged, $"Checkpoint: {checkpoint.Kind} — {checkpoint.Title}");
            return true;
        });
        var snap = GetTask(id);
        if (snap is not null)
            Publish(new AgentTaskCheckpointAttachedEvent(snap.Kind.ToString()) { Source = "AgentTask", CorrelationId = snap.CorrelationId, TaskId = id.ToString() });
    }

    private void PublishPlan(AgentTaskId id)
    {
        var snap = GetTask(id);
        if (snap is not null)
            Publish(new AgentTaskPlanUpdatedEvent(snap.Kind.ToString(), snap.PlanSteps.Count) { Source = "AgentTask", CorrelationId = snap.CorrelationId, TaskId = id.ToString() });
    }

    private void Publish(IDomainEvent evt) { try { _bus?.Publish(evt); } catch {                                                     } }

    public IReadOnlyList<AgentTaskSnapshot> RecentTasks(int max = 100)
    {
        lock (_gate)
        {
            return _tasks.Values
                .OrderByDescending(t => t.UpdatedAtUtc)
                .Take(Math.Max(1, max))
                .Select(t => t.ToSnapshot())
                .ToArray();
        }
    }

    public AgentTaskSnapshot? GetTask(AgentTaskId id)
    {
        lock (_gate) return _tasks.TryGetValue(id, out var t) ? t.ToSnapshot() : null;
    }

    private void Mutate(AgentTaskId id, Func<AgentTask, bool> change)
    {
        AgentTaskSnapshot? snap = null;
        lock (_gate)
        {
            if (!_tasks.TryGetValue(id, out var t)) return;
            if (!change(t)) return;
            t.UpdatedAtUtc = DateTimeOffset.UtcNow;
            snap = t.ToSnapshot();
        }
        if (snap is not null) Raise(TaskUpdated, snap);
    }

    private static void Append(AgentTask t, AgentTaskEventType type, string message, double? percent = null)
    {
        t.Events.Add(new AgentTaskEvent(type, SecretRedactor.Redact(message), percent));
        if (t.Events.Count > MaxEventsPerTask) t.Events.RemoveRange(0, t.Events.Count - MaxEventsPerTask);
    }

    private void EvictIfNeededLocked()
    {
        if (_tasks.Count <= MaxTasks) return;
        var victim = _tasks.Values
            .OrderByDescending(t => t.IsTerminal)
            .ThenBy(t => t.UpdatedAtUtc)
            .FirstOrDefault();
        if (victim is not null)
        {
            _tasks.Remove(victim.Id);
            DisposeCtsLocked(victim.Id);
        }
    }

    private void DisposeCtsLocked(AgentTaskId id)
    {
        if (_cts.Remove(id, out var cts))
        {
            try { cts.Dispose(); } catch {              }
        }
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private static void Raise(Action<AgentTaskSnapshot>? handler, AgentTaskSnapshot snap)
    {
        try { handler?.Invoke(snap); } catch {                                                      }
    }
}
