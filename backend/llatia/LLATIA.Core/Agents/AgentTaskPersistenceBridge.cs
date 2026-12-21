
using System;
using System.Collections.Generic;
using System.Linq;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Checkpoints;
using LLATIA.Core.Events;

namespace LLATIA.Core.Agents;

public sealed class AgentTaskPersistenceBridge : IDisposable
{
    private readonly IAgentTaskService _tasks;
    private readonly IAgentTaskStore _store;
    private readonly IDomainEventBus? _bus;
    private readonly IArtifactStore? _artifacts;
    private readonly ICheckpointService? _checkpoints;

    private int _degraded;
    private bool _disposed;

    public AgentTaskPersistenceBridge(
        IAgentTaskService tasks,
        IAgentTaskStore store,
        IDomainEventBus? bus = null,
        IArtifactStore? artifacts = null,
        ICheckpointService? checkpoints = null)
    {
        _tasks = tasks ?? throw new ArgumentNullException(nameof(tasks));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _bus = bus;
        _artifacts = artifacts;
        _checkpoints = checkpoints;

        try
        {
            var interrupted = _store.ReconcileInterrupted();
            Publish(new AgentTaskRestoredEvent(_store.Count(), interrupted) { Source = "AgentTask" });
        }
        catch (Exception ex) { Degrade(ex.Message); }

        _tasks.TaskCreated += OnCreated;
        _tasks.TaskUpdated += OnUpdated;
    }

    private void OnCreated(AgentTaskSnapshot s)
    {
        if (!Persist(s, active: true)) return;
    }

    private void OnUpdated(AgentTaskSnapshot s)
    {
        if (!s.IsTerminal) return;
        var enriched = Enrich(s);
        if (Persist(enriched, active: false))
            Publish(new AgentTaskPersistedEvent(s.Kind.ToString(), s.Status.ToString())
            { Source = "AgentTask", CorrelationId = s.CorrelationId, TaskId = s.Id.ToString() });
    }

    private AgentTaskSnapshot Enrich(AgentTaskSnapshot s)
    {
        var taskId = s.Id.ToString();

        var arts = new List<AgentTaskArtifactRef>(s.Artifacts);
        if (_artifacts is not null)
        {
            try
            {
                foreach (var a in _artifacts.ByTask(taskId))
                    if (!arts.Any(x => string.Equals(x.Location, a.Id, StringComparison.Ordinal)))
                        arts.Add(new AgentTaskArtifactRef(a.Kind.ToString(), a.Title, a.Id, a.ContentType));
            }
            catch { }
        }

        var cps = new List<AgentTaskCheckpointRef>(s.Checkpoints);
        if (_checkpoints is not null)
        {
            try
            {
                foreach (var c in _checkpoints.Recent(200))
                    if (string.Equals(c.TaskId, taskId, StringComparison.Ordinal)
                        && !cps.Any(x => string.Equals(x.CheckpointId, c.Id.ToString(), StringComparison.Ordinal)))
                        cps.Add(new AgentTaskCheckpointRef(c.Id.ToString(), c.Kind.ToString(), c.Target?.Summary ?? c.Description));
            }
            catch { }
        }

        return s with { Artifacts = arts, Checkpoints = cps };
    }

    private bool Persist(AgentTaskSnapshot s, bool active)
    {
        if (_disposed) return false;
        var ok = _store.Upsert(s, active);
        if (!ok) Degrade("durable upsert failed");
        return ok;
    }

    private void Degrade(string reason)
    {
        if (System.Threading.Interlocked.Exchange(ref _degraded, 1) == 0)
            Publish(new AgentTaskPersistenceDegradedEvent(SecretRedactor.Redact(reason)) { Source = "AgentTask", Severity = DomainEventSeverity.Warning });
    }

    private void Publish(IDomainEvent evt) { try { _bus?.Publish(evt); } catch { } }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _tasks.TaskCreated -= OnCreated; } catch { }
        try { _tasks.TaskUpdated -= OnUpdated; } catch { }
    }
}
