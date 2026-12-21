
using System;
using System.Collections.Generic;
using System.Linq;
using LiteDB;

namespace LLATIA.Core.Agents;

public sealed record AgentTaskRetentionConfig
{
    public int MaxTasks { get; init; } = 500;
    public int MaxEventsPerTask { get; init; } = 200;
    public TimeSpan MaxAge { get; init; } = TimeSpan.FromDays(30);
    public bool CleanupOnStartup { get; init; } = true;
}

public interface IAgentTaskStore
{
    bool Upsert(AgentTaskSnapshot snapshot, bool active, bool pinned = false);

    void SetPinned(string taskId, bool pinned);

    int ReconcileInterrupted(string reason = "Interrupted by app shutdown.");

    AgentTaskSnapshot? Get(string taskId);
    IReadOnlyList<AgentTaskSnapshot> Recent(int max = 100);
    IReadOnlyList<AgentTaskSnapshot> ByCorrelation(string correlationId, int max = 100);
    IReadOnlyList<AgentTaskSnapshot> ByStatus(AgentTaskStatus status, int max = 100);
    IReadOnlyList<AgentTaskSnapshot> ByKind(AgentTaskKind kind, int max = 100);
    IReadOnlyList<AgentTaskSnapshot> BySource(string origin, int max = 100);

    int Count();

    int Cleanup();

    event Action? Changed;
}

internal sealed class DurableTaskRecord
{
    public string Id { get; set; } = "";
    public int Kind { get; set; }
    public string Title { get; set; } = "";
    public string Origin { get; set; } = "";
    public string CorrelationId { get; set; } = "";
    public int Status { get; set; }
    public string? Phase { get; set; }
    public double? ProgressPercent { get; set; }
    public string? Summary { get; set; }
    public string? ErrorMessage { get; set; }
    public string? ErrorDetail { get; set; }
    public bool IsCancellable { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    public DateTime PersistedUtc { get; set; }
    public string? ParentTaskId { get; set; }
    public string? SubagentId { get; set; }
    public string? AutomationId { get; set; }
    public string? RunId { get; set; }
    public string? PlanSummary { get; set; }
    public int SchemaVersion { get; set; } = 2;
    public bool Active { get; set; }
    public bool Pinned { get; set; }
    public List<DurableEvent> Events { get; set; } = new();
    public List<DurableStep> PlanSteps { get; set; } = new();
    public List<DurableRef> Sources { get; set; } = new();
    public List<DurableRef> Artifacts { get; set; } = new();
    public List<DurableRef> Checkpoints { get; set; } = new();
}

internal sealed class DurableEvent { public int Type { get; set; } public string Message { get; set; } = ""; public double? Percent { get; set; } public DateTime TimeUtc { get; set; } }
internal sealed class DurableStep { public string Title { get; set; } = ""; public int Status { get; set; } public string? Detail { get; set; } }
internal sealed class DurableRef { public string A { get; set; } = ""; public string B { get; set; } = ""; public string? C { get; set; } }

public sealed class LiteDbAgentTaskStore : IAgentTaskStore, IDisposable
{
    private const string Collection = "agent_tasks";

    private readonly object _gate = new();
    private readonly LiteDatabase _db;
    private readonly ILiteCollection<DurableTaskRecord> _col;
    private readonly AgentTaskRetentionConfig _config;
    private bool _disposed;

    public event Action? Changed;

    public LiteDbAgentTaskStore(string databasePath, AgentTaskRetentionConfig? config = null)
    {
        if (string.IsNullOrWhiteSpace(databasePath)) throw new ArgumentException("Database path is required.", nameof(databasePath));
        _config = config ?? new AgentTaskRetentionConfig();

        var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(databasePath));
        if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);

        _db = new LiteDatabase(new ConnectionString { Filename = databasePath, Connection = ConnectionType.Shared, Upgrade = true });
        _col = _db.GetCollection<DurableTaskRecord>(Collection);
        _col.EnsureIndex(x => x.CorrelationId);
        _col.EnsureIndex(x => x.Status);
        _col.EnsureIndex(x => x.Kind);
        _col.EnsureIndex(x => x.Origin);
        _col.EnsureIndex(x => x.UpdatedAtUtc);
        _col.EnsureIndex(x => x.Active);
        if (_config.CleanupOnStartup) { try { Cleanup(); } catch { } }
    }

    public bool Upsert(AgentTaskSnapshot snapshot, bool active, bool pinned = false)
    {
        if (snapshot is null) return false;
        try
        {
            var rec = ToRecord(snapshot, active);
            lock (_gate)
            {
                if (_disposed) return false;
                if (!pinned)
                {
                    var existing = _col.FindById(rec.Id);
                    if (existing is not null) rec.Pinned = existing.Pinned;
                }
                else rec.Pinned = true;
                _col.Upsert(rec);
            }
            RaiseChanged();
            return true;
        }
        catch { return false; }
    }

    public void SetPinned(string taskId, bool pinned)
    {
        if (string.IsNullOrWhiteSpace(taskId)) return;
        lock (_gate)
        {
            if (_disposed) return;
            try
            {
                var rec = _col.FindById(taskId);
                if (rec is null) return;
                rec.Pinned = pinned;
                _col.Update(rec);
            }
            catch { return; }
        }
        RaiseChanged();
    }

    public int ReconcileInterrupted(string reason = "Interrupted by app shutdown.")
    {
        var n = 0;
        lock (_gate)
        {
            if (_disposed) return 0;
            try
            {
                var active = _col.Find(x => x.Active).ToList();
                foreach (var rec in active)
                {
                    rec.Active = false;
                    if (rec.Status is (int)AgentTaskStatus.Pending or (int)AgentTaskStatus.Running or (int)AgentTaskStatus.WaitingForApproval)
                    {
                        rec.Status = (int)AgentTaskStatus.Interrupted;
                        rec.Phase = null;
                        rec.ErrorMessage ??= reason;
                        rec.Events.Add(new DurableEvent { Type = (int)AgentTaskEventType.Warning, Message = reason, TimeUtc = DateTime.UtcNow });
                        BoundEvents(rec);
                        n++;
                    }
                    _col.Update(rec);
                }
            }
            catch { return n; }
        }
        if (n > 0) RaiseChanged();
        return n;
    }

    public AgentTaskSnapshot? Get(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId)) return null;
        lock (_gate)
        {
            if (_disposed) return null;
            try { var r = _col.FindById(taskId); return r is null ? null : ToSnapshot(r); }
            catch { return null; }
        }
    }

    public IReadOnlyList<AgentTaskSnapshot> Recent(int max = 100) => Query(null, max);
    public IReadOnlyList<AgentTaskSnapshot> ByCorrelation(string correlationId, int max = 100) => Query(x => x.CorrelationId == correlationId, max);
    public IReadOnlyList<AgentTaskSnapshot> ByStatus(AgentTaskStatus status, int max = 100) => Query(x => x.Status == (int)status, max);
    public IReadOnlyList<AgentTaskSnapshot> ByKind(AgentTaskKind kind, int max = 100) => Query(x => x.Kind == (int)kind, max);
    public IReadOnlyList<AgentTaskSnapshot> BySource(string origin, int max = 100) => Query(x => x.Origin == origin, max);

    private IReadOnlyList<AgentTaskSnapshot> Query(System.Linq.Expressions.Expression<Func<DurableTaskRecord, bool>>? predicate, int max)
    {
        lock (_gate)
        {
            if (_disposed) return Array.Empty<AgentTaskSnapshot>();
            try
            {
                var q = predicate is null ? _col.Query() : _col.Query().Where(predicate);
                return q.OrderByDescending(x => x.UpdatedAtUtc).Limit(Math.Max(1, max)).ToList().Select(ToSnapshot).ToArray();
            }
            catch { return Array.Empty<AgentTaskSnapshot>(); }
        }
    }

    public int Count()
    {
        lock (_gate)
        {
            if (_disposed) return 0;
            try { return _col.Count(); } catch { return 0; }
        }
    }

    public int Cleanup()
    {
        var deleted = 0;
        lock (_gate)
        {
            if (_disposed) return 0;
            try
            {
                var all = _col.FindAll().ToList();
                var now = DateTime.UtcNow;

                foreach (var r in all.Where(r => !r.Pinned && IsTerminalStatus(r.Status) && (now - r.UpdatedAtUtc) > _config.MaxAge).ToList())
                    if (_col.Delete(r.Id)) { deleted++; all.Remove(r); }

                var over = all.Count - _config.MaxTasks;
                if (over > 0)
                {
                    var victims = all.Where(r => !r.Pinned)
                                     .OrderByDescending(r => IsTerminalStatus(r.Status))
                                     .ThenBy(r => r.UpdatedAtUtc)
                                     .Take(over).ToList();
                    foreach (var v in victims) if (_col.Delete(v.Id)) deleted++;
                }
            }
            catch { return deleted; }
        }
        if (deleted > 0) RaiseChanged();
        return deleted;
    }

    private DurableTaskRecord ToRecord(AgentTaskSnapshot s, bool active)
    {
        var rec = new DurableTaskRecord
        {
            Id = s.Id.ToString(),
            Kind = (int)s.Kind,
            Title = Clip(SecretRedactor.Redact(s.Title), 200),
            Origin = s.Origin ?? "",
            CorrelationId = s.CorrelationId ?? "",
            Status = (int)s.Status,
            Phase = Clip(SecretRedactor.Redact(s.Phase ?? ""), 120) is { Length: > 0 } p ? p : null,
            ProgressPercent = s.ProgressPercent,
            Summary = string.IsNullOrEmpty(s.Summary) ? null : Clip(SecretRedactor.Redact(s.Summary!), 600),
            ErrorMessage = s.Error is null ? null : Clip(SecretRedactor.Redact(s.Error.Message), 400),
            ErrorDetail = s.Error?.Detail is null ? null : Clip(SecretRedactor.Redact(s.Error.Detail!), 800),
            IsCancellable = s.IsCancellable,
            CreatedAtUtc = s.CreatedAtUtc.UtcDateTime,
            UpdatedAtUtc = s.UpdatedAtUtc.UtcDateTime,
            PersistedUtc = DateTime.UtcNow,
            ParentTaskId = s.ParentTaskId?.ToString(),
            SubagentId = s.SubagentId,
            AutomationId = s.AutomationId,
            RunId = s.RunId,
            PlanSummary = string.IsNullOrEmpty(s.PlanSummary) ? null : Clip(SecretRedactor.Redact(s.PlanSummary!), 600),
            SchemaVersion = s.SchemaVersion,
            Active = active && !s.IsTerminal
        };
        foreach (var e in s.Events.Skip(Math.Max(0, s.Events.Count - _config.MaxEventsPerTask)))
            rec.Events.Add(new DurableEvent { Type = (int)e.Type, Message = Clip(SecretRedactor.Redact(e.Message), 400), Percent = e.Percent, TimeUtc = e.TimeUtc.UtcDateTime });
        foreach (var st in s.PlanSteps)
            rec.PlanSteps.Add(new DurableStep { Title = Clip(SecretRedactor.Redact(st.Title), 200), Status = (int)st.Status, Detail = st.Detail is null ? null : Clip(SecretRedactor.Redact(st.Detail), 200) });
        foreach (var so in s.Sources)
            rec.Sources.Add(new DurableRef { A = so.Kind, B = Clip(SecretRedactor.Redact(so.Reference), 200), C = so.Detail });
        foreach (var a in s.Artifacts)
            rec.Artifacts.Add(new DurableRef { A = a.Kind, B = Clip(a.Name, 200), C = a.Location });
        foreach (var c in s.Checkpoints)
            rec.Checkpoints.Add(new DurableRef { A = c.CheckpointId, B = c.Kind, C = Clip(SecretRedactor.Redact(c.Title), 160) });
        return rec;
    }

    private static AgentTaskSnapshot ToSnapshot(DurableTaskRecord r)
    {
        var id = Guid.TryParse(r.Id, out var g) ? new AgentTaskId(g) : AgentTaskId.New();
        var kind = (AgentTaskKind)r.Kind;
        return new AgentTaskSnapshot
        {
            Id = id,
            Kind = kind,
            Title = r.Title,
            Origin = r.Origin,
            CorrelationId = r.CorrelationId,
            Status = (AgentTaskStatus)r.Status,
            Phase = r.Phase,
            ProgressPercent = r.ProgressPercent,
            Summary = r.Summary,
            Error = r.ErrorMessage is null ? null : new AgentTaskError(r.ErrorMessage, r.ErrorDetail),
            IsCancellable = false,
            CreatedAtUtc = new DateTimeOffset(DateTime.SpecifyKind(r.CreatedAtUtc, DateTimeKind.Utc)),
            UpdatedAtUtc = new DateTimeOffset(DateTime.SpecifyKind(r.UpdatedAtUtc, DateTimeKind.Utc)),
            Events = r.Events.Select(e => new AgentTaskEvent((AgentTaskEventType)e.Type, e.Message, e.Percent) { TimeUtc = new DateTimeOffset(DateTime.SpecifyKind(e.TimeUtc, DateTimeKind.Utc)) }).ToArray(),
            Sources = r.Sources.Select(x => new AgentTaskSource(x.A, x.B, x.C)).ToArray(),
            Artifacts = r.Artifacts.Select(x => new AgentTaskArtifactRef(x.A, x.B, x.C)).ToArray(),
            PlanSteps = r.PlanSteps.Select(x => new AgentTaskPlanStep(x.Title, (AgentTaskStepStatus)x.Status, x.Detail)).ToArray(),
            Checkpoints = r.Checkpoints.Select(x => new AgentTaskCheckpointRef(x.A, x.B, x.C ?? "")).ToArray(),
            ParentTaskId = Guid.TryParse(r.ParentTaskId, out var pg) ? new AgentTaskId(pg) : null,
            SubagentId = r.SubagentId,
            AutomationId = r.AutomationId,
            RunId = r.RunId,
            PlanSummary = r.PlanSummary,
            Resume = AgentTaskResumePolicy.For(kind),
            SchemaVersion = r.SchemaVersion,
            IsHistorical = true
        };
    }

    private void BoundEvents(DurableTaskRecord rec)
    {
        if (rec.Events.Count > _config.MaxEventsPerTask)
            rec.Events.RemoveRange(0, rec.Events.Count - _config.MaxEventsPerTask);
    }

    private static bool IsTerminalStatus(int s) => s is (int)AgentTaskStatus.Succeeded or (int)AgentTaskStatus.Failed or (int)AgentTaskStatus.Cancelled or (int)AgentTaskStatus.Interrupted;
    private static string Clip(string? s, int max) { s ??= ""; return s.Length <= max ? s : s[..max] + "…"; }
    private void RaiseChanged() { try { Changed?.Invoke(); } catch { } }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { _db.Dispose(); } catch { }
        }
    }
}
