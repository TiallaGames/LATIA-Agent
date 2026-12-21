
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Agents;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Events;

namespace LLATIA.Core.Checkpoints;

public sealed class CheckpointService : ICheckpointService
{
    private readonly IDomainEventBus? _bus;
    private readonly IArtifactStore? _artifacts;
    private readonly CheckpointRetentionConfig _config;
    private readonly Func<DateTimeOffset> _now;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _entries = new();

    public event Action? Changed;

    public CheckpointService(
        IDomainEventBus? bus = null,
        IArtifactStore? artifacts = null,
        CheckpointRetentionConfig? config = null,
        Func<DateTimeOffset>? clock = null)
    {
        _bus = bus;
        _artifacts = artifacts;
        _config = config ?? new CheckpointRetentionConfig();
        _now = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public CheckpointRecord? Create(CheckpointRequest request)
    {
        try
        {
            if (request?.Target is null) return null;
            if (request.PayloadSizeBytes > _config.MaxPayloadBytes) return null;

            var now = _now();
            var entry = new Entry
            {
                Id = CheckpointId.New(),
                CreatedUtc = now,
                Source = string.IsNullOrWhiteSpace(request.Source) ? "Host" : request.Source,
                CorrelationId = request.CorrelationId,
                TaskId = request.TaskId,
                Scope = request.Scope,
                Kind = request.Kind,
                Target = new CheckpointTarget(
                    Clip(request.Target.Type, 40),
                    Clip(request.Target.Id, 80),
                    Clip(SecretRedactor.Redact(request.Target.Summary) ?? "", 160)),
                Description = Clip(SecretRedactor.Redact(request.Description ?? "") ?? "", 300),
                Status = CheckpointStatus.Created,
                ExpiresUtc = now + (request.Ttl ?? _config.MaxAge),
                CanRollback = request.Rollback is not null,
                PayloadBytes = Math.Max(0, request.PayloadSizeBytes),
                Rollback = request.Rollback
            };

            CheckpointRecord record;
            lock (_gate) { _entries[entry.Id.Value] = entry; EnforceCaps(); record = entry.ToRecord(); }

            Publish(new CheckpointCreatedEvent(entry.Id.ToString(), entry.Kind.ToString(), entry.Target.Summary)
            { Source = "Checkpoints", TaskId = entry.TaskId, CorrelationId = entry.CorrelationId });
            RaiseChanged();
            return record;
        }
        catch { return null; }
    }

    public IReadOnlyList<CheckpointRecord> Recent(int max = 50)
    {
        var cap = Math.Clamp(max, 1, _config.MaxCheckpoints);
        lock (_gate) return _entries.Values.OrderByDescending(e => e.CreatedUtc).Take(cap).Select(e => e.ToRecord()).ToArray();
    }

    public CheckpointRecord? Get(CheckpointId id)
    {
        lock (_gate) return _entries.TryGetValue(id.Value, out var e) ? e.ToRecord() : null;
    }

    public async Task<RollbackResult> RollbackAsync(CheckpointId id, CancellationToken cancellationToken = default)
    {
        Entry? entry;
        lock (_gate) _entries.TryGetValue(id.Value, out entry);

        if (entry is null)
            return new RollbackResult { Outcome = RollbackOutcome.NotSupported, Message = "Checkpoint not found.", CheckpointId = id };
        if (entry.Rollback is null || !entry.CanRollback)
            return new RollbackResult { Outcome = RollbackOutcome.NotSupported, Message = "This checkpoint has no rollback.", CheckpointId = id };
        if (entry.Status == CheckpointStatus.RolledBack)
            return new RollbackResult { Outcome = RollbackOutcome.NotSupported, Message = "Already rolled back.", CheckpointId = id };

        Publish(new RollbackStartedEvent(id.ToString(), entry.Kind.ToString(), entry.Target.Summary)
        { Source = "Checkpoints", TaskId = entry.TaskId, CorrelationId = entry.CorrelationId });

        RollbackResult result;
        try { result = await entry.Rollback(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { result = RollbackResult.Fail("Rollback cancelled."); }
        catch (Exception ex) { result = RollbackResult.Fail("Rollback threw an exception.", ex.Message); }
        result = (result ?? RollbackResult.Fail("Rollback returned no result.")) with { CheckpointId = id };

        lock (_gate)
        {
            if (_entries.TryGetValue(id.Value, out var e2))
            {
                if (result.Succeeded) { e2.Status = CheckpointStatus.RolledBack; e2.RollbackError = null; }
                else if (result.Outcome == RollbackOutcome.Failed) { e2.Status = CheckpointStatus.RollbackFailed; e2.RollbackError = Clip(SecretRedactor.Redact(result.Message) ?? "", 200); }
                else e2.RollbackError = Clip(SecretRedactor.Redact(result.Message) ?? "", 200);
            }
        }

        TryWriteRollbackArtifact(entry, result);

        if (result.Succeeded)
            Publish(new RollbackCompletedEvent(id.ToString(), entry.Kind.ToString(), entry.Target.Summary, result.RequiresRestart)
            { Source = "Checkpoints", TaskId = entry.TaskId, CorrelationId = entry.CorrelationId });
        else
            Publish(new RollbackFailedEvent(id.ToString(), entry.Kind.ToString(), entry.Target.Summary, Clip(result.Message, 120))
            {
                Source = "Checkpoints", TaskId = entry.TaskId, CorrelationId = entry.CorrelationId,
                Severity = result.Outcome == RollbackOutcome.Failed ? DomainEventSeverity.Error : DomainEventSeverity.Warning
            });

        RaiseChanged();
        return result;
    }

    public void Commit(CheckpointId id, string? note = null)
    {
        Entry? e = null;
        lock (_gate)
        {
            if (_entries.TryGetValue(id.Value, out var x) && x.Status == CheckpointStatus.Created) { x.Status = CheckpointStatus.Committed; e = x; }
        }
        if (e is null) return;
        Publish(new CheckpointCommittedEvent(id.ToString(), e.Kind.ToString(), e.Target.Summary)
        { Source = "Checkpoints", TaskId = e.TaskId, CorrelationId = e.CorrelationId });
        RaiseChanged();
    }

    public void Expire(CheckpointId id)
    {
        lock (_gate) { if (_entries.TryGetValue(id.Value, out var e) && e.Status != CheckpointStatus.RolledBack) e.Status = CheckpointStatus.Expired; }
        RaiseChanged();
    }

    public void Fail(CheckpointId id, string message)
    {
        lock (_gate) { if (_entries.TryGetValue(id.Value, out var e)) { e.Status = CheckpointStatus.Failed; e.RollbackError = Clip(SecretRedactor.Redact(message) ?? "", 200); } }
        RaiseChanged();
    }

    public int Cleanup()
    {
        int removed;
        lock (_gate) { var before = _entries.Count; EnforceCaps(); removed = before - _entries.Count; }
        if (removed > 0) RaiseChanged();
        return removed;
    }

    private void EnforceCaps()
    {
        var now = _now();
        foreach (var e in _entries.Values.Where(e => e.ExpiresUtc is { } x && now > x).ToList())
            _entries.Remove(e.Id.Value);

        while (_entries.Count > _config.MaxCheckpoints || TotalBytes() > _config.MaxTotalBytes)
        {
            var victim = _entries.Values
                .OrderByDescending(e => EvictPriority(e.Status))
                .ThenBy(e => e.CreatedUtc)
                .FirstOrDefault();
            if (victim is null) break;
            _entries.Remove(victim.Id.Value);
        }
    }

    private long TotalBytes() { long t = 0; foreach (var e in _entries.Values) t += e.PayloadBytes; return t; }

    private static int EvictPriority(CheckpointStatus s) => s switch
    {
        CheckpointStatus.Created => 0,
        CheckpointStatus.Committed => 1,
        _ => 2
    };

    private void TryWriteRollbackArtifact(Entry entry, RollbackResult result)
    {
        if (_artifacts is null) return;
        try
        {
            var body =
                $"Checkpoint: {entry.Id}\n" +
                $"Scope/Kind: {entry.Scope} / {entry.Kind}\n" +
                $"Target: {entry.Target.Summary}\n" +
                $"Outcome: {result.Outcome}{(result.RequiresRestart ? " (restart required)" : "")}\n" +
                $"Result: {result.Message}";
            var art = _artifacts.CreateText(ArtifactKind.Report, $"Rollback {result.Outcome}: {entry.Target.Summary}", body,
                new ArtifactSource(ArtifactSourceType.Diagnostic, "checkpoints"), taskId: entry.TaskId, correlationId: entry.CorrelationId);
            if (art is not null)
            {
                lock (_gate) { if (_entries.TryGetValue(entry.Id.Value, out var e2)) e2.ArtifactRef = new CheckpointArtifactRef(art.Id, art.Kind.ToString(), art.Title); }
            }
        }
        catch {                                     }
    }

    private void Publish(IDomainEvent e) { try { _bus?.Publish(e); } catch { } }
    private void RaiseChanged() { try { Changed?.Invoke(); } catch { } }

    private static string Clip(string? s, int max) { s ??= ""; return s.Length <= max ? s : s[..max] + "…"; }

    private sealed class Entry
    {
        public CheckpointId Id;
        public DateTimeOffset CreatedUtc;
        public string Source = "Host";
        public string? CorrelationId;
        public string? TaskId;
        public CheckpointScope Scope;
        public CheckpointKind Kind;
        public CheckpointTarget Target = new("", "", "");
        public string Description = "";
        public CheckpointStatus Status = CheckpointStatus.Created;
        public DateTimeOffset? ExpiresUtc;
        public bool CanRollback;
        public string? RollbackError;
        public long PayloadBytes;
        public CheckpointArtifactRef? ArtifactRef;
        public Func<CancellationToken, Task<RollbackResult>>? Rollback;

        public CheckpointRecord ToRecord() => new(
            Id, CreatedUtc, Source, CorrelationId, TaskId, Scope, Kind, Target, Description,
            Status, ExpiresUtc, CanRollback, RollbackError, PayloadBytes, ArtifactRef);
    }
}
