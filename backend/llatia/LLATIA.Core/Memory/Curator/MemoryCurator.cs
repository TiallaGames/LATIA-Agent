
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using LLATIA.Core.Agents;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Checkpoints;
using LLATIA.Core.Events;
using LLATIA.Core.Memory.Feedback;
using LLATIA.Core.Memory.MemoryGraph;
using LLATIA.Core.Permissions;

namespace LLATIA.Core.Memory.Curator;

public sealed class MemoryCurator : IMemoryCurator
{
    private readonly MemoryStore _store;
    private readonly MemoryCurationPolicy _policy;
    private readonly IDomainEventBus? _bus;
    private readonly ICheckpointService? _checkpoints;
    private readonly IToolPermissionService? _permissions;
    private readonly IAgentTaskService? _tasks;
    private readonly IArtifactStore? _artifacts;
    private readonly IUserFeedbackService? _feedback;

    private readonly object _gate = new();
    private readonly Dictionary<string, MemoryCurationProposal> _proposals = new();
    private readonly LinkedList<string> _order = new();
    private readonly List<MemoryCurationResult> _runs = new();

    private const int MaxRetainedProposals = 500;
    private const int MaxRetainedRuns = 20;

    private static readonly IReadOnlyDictionary<MemoryCurationProposalType, int> EmptyByType =
        new Dictionary<MemoryCurationProposalType, int>();

    public event Action? Changed;

    public MemoryCurator(
        MemoryStore store,
        MemoryCurationPolicy? policy = null,
        IDomainEventBus? bus = null,
        ICheckpointService? checkpoints = null,
        IToolPermissionService? permissions = null,
        IAgentTaskService? tasks = null,
        IArtifactStore? artifacts = null,
        IUserFeedbackService? feedback = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _policy = policy ?? MemoryCurationPolicy.Default;
        _bus = bus;
        _checkpoints = checkpoints;
        _permissions = permissions;
        _tasks = tasks;
        _artifacts = artifacts;
        _feedback = feedback;
    }

    public async Task<MemoryCurationResult> ScanAsync(MemoryCurationRequest request, CancellationToken ct = default)
    {
        var req = request ?? MemoryCurationRequest.DryRunDefault;
        var runId = Guid.NewGuid().ToString("N");
        var started = DateTimeOffset.UtcNow;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var correlation = req.CorrelationId ?? runId;

        AgentTaskId? taskId = null;
        if (_tasks is not null)
        {
            var snap = _tasks.CreateTask(AgentTaskKind.MemoryMaintenance, "Memory curation", req.Source ?? "MemoryCurator", correlation);
            taskId = snap.Id;
            _tasks.Start(taskId.Value, req.DryRun ? "Scanning (dry-run)" : "Scanning");
        }

        void Phase(string phase, string? msg = null) { if (_tasks is not null && taskId is { } t) _tasks.SetPhase(t, phase, msg); }
        void Progress(string msg, double? pct = null) { if (_tasks is not null && taskId is { } t) _tasks.ReportProgress(t, msg, pct); }

        Publish(new MemoryCurationStartedEvent(runId, req.DryRun) { Source = "MemoryCurator", CorrelationId = correlation });

        try
        {
            ct.ThrowIfCancellationRequested();
            Phase("scanning");
            var all = await _store.GetAllSemanticMemoriesAsync(ct).ConfigureAwait(false);
            var eligible = all.Where(static record => !record.IsFrozen
                && record.LifecycleState != MemoryLifecycleState.Invalidated).ToList();
            var records = eligible.Count > req.MaxScan ? eligible.Take(req.MaxScan).ToList() : eligible;
            Progress($"Scanned {records.Count} memories", 10);

            var fresh = new List<MemoryCurationProposal>();

            ct.ThrowIfCancellationRequested();
            Phase("duplicate detection");
            fresh.AddRange(DetectDuplicates(records, runId, correlation, taskId));
            Progress("Duplicate detection complete", 35);

            ct.ThrowIfCancellationRequested();
            Phase("staleness detection");
            fresh.AddRange(DetectStale(records, runId, correlation, taskId));
            Progress("Staleness detection complete", 55);

            ct.ThrowIfCancellationRequested();
            Phase("conflict detection");
            fresh.AddRange(DetectConflicts(records, runId, correlation, taskId));
            Progress("Conflict detection complete", 75);

            ct.ThrowIfCancellationRequested();
            Phase("layer + confidence review");
            fresh.AddRange(DetectPromotions(records, runId, correlation, taskId));
            fresh.AddRange(DetectLowConfidence(records, runId, correlation, taskId, req.IncludeDestructive));
            Progress("Proposal generation complete", 90);

            var created = RegisterProposals(FilterByFeedback(fresh), req.MaxProposals);

            var byType = created.GroupBy(p => p.Type).ToDictionary(g => g.Key, g => g.Count());
            foreach (var p in created)
                Publish(new MemoryCurationProposalCreatedEvent(p.Id, p.Type.ToString(), p.Layer.ToString(), p.Risk.ToString())
                { Source = "MemoryCurator", CorrelationId = correlation });

            sw.Stop();
            var summary = BuildSummary(records.Count, created, byType);
            var result = new MemoryCurationResult(runId, started, records.Count, created.Count, byType, sw.ElapsedMilliseconds, summary);
            RecordRun(result);
            WriteSummaryArtifact(result, req, correlation, taskId);

            Publish(new MemoryCurationCompletedEvent(runId, created.Count) { Source = "MemoryCurator", CorrelationId = correlation });
            if (_tasks is not null && taskId is { } tc) _tasks.Complete(tc, summary);
            Changed?.Invoke();
            return result;
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            if (_tasks is not null && taskId is { } tx) _tasks.Fail(tx, "Curation cancelled.");
            Publish(new MemoryCurationFailedEvent(runId, "cancelled") { Source = "MemoryCurator", CorrelationId = correlation });
            var r = new MemoryCurationResult(runId, started, 0, 0, EmptyByType, sw.ElapsedMilliseconds, "Cancelled.", "cancelled");
            RecordRun(r);
            Changed?.Invoke();
            return r;
        }
        catch (Exception ex)
        {
            sw.Stop();
            var msg = SecretRedactor.Redact(ex.Message) ?? "error";
            if (_tasks is not null && taskId is { } tf) _tasks.Fail(tf, "Curation failed.", msg);
            Publish(new MemoryCurationFailedEvent(runId, Clip(msg, 120)) { Source = "MemoryCurator", CorrelationId = correlation });
            var r = new MemoryCurationResult(runId, started, 0, 0, EmptyByType, sw.ElapsedMilliseconds, "Failed.", Clip(msg, 200));
            RecordRun(r);
            Changed?.Invoke();
            return r;
        }
    }

    private List<MemoryCurationProposal> FilterByFeedback(List<MemoryCurationProposal> fresh)
    {
        if (_feedback is null || fresh.Count == 0) return fresh;

        static bool IsProtectable(MemoryCurationProposalType t) => t is
            MemoryCurationProposalType.MarkStale or MemoryCurationProposalType.ExpireMemory or
            MemoryCurationProposalType.DeleteMemory or MemoryCurationProposalType.ReduceConfidence or
            MemoryCurationProposalType.DemoteLayer or MemoryCurationProposalType.MarkDuplicate;

        var ids = fresh.Where(p => IsProtectable(p.Type)).SelectMany(p => p.MemoryIds)
                       .Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0) return fresh;

        IReadOnlyDictionary<string, FeedbackSummary> summaries;
        try { summaries = _feedback.SummarizeMemories(ids); } catch { return fresh; }

        bool Protected(string id) => summaries.TryGetValue(id, out var s) && (s.Approved || s.Important);

        var kept = new List<MemoryCurationProposal>(fresh.Count);
        foreach (var p in fresh)
        {
            if (IsProtectable(p.Type) && p.MemoryIds.Any(Protected)) continue;
            kept.Add(p);
        }
        return kept;
    }


    private IEnumerable<MemoryCurationProposal> DetectDuplicates(List<SemanticMemoryRecord> records, string runId, string? corr, AgentTaskId? task)
    {
        var outp = new List<MemoryCurationProposal>();

        foreach (var g in records.Where(r => !string.IsNullOrWhiteSpace(r.Content))
                                  .GroupBy(r => (r.Layer, Text: Norm(r.Content)))
                                  .Where(g => g.Count() > 1))
        {
            if (outp.Count >= _policy.MaxProposalsPerType) break;
            var ordered = g.OrderByDescending(r => r.Importance).ThenBy(r => r.CreatedUtc).ToList();
            var keep = ordered[0];
            var dups = ordered.Skip(1).ToList();
            var mixedTrust = ordered.Select(r => r.Trust).Distinct().Count() > 1;
            outp.Add(new MemoryCurationProposal
            {
                Type = MemoryCurationProposalType.MarkDuplicate,
                MemoryIds = dups.Select(Sid).ToList(),
                KeepId = Sid(keep),
                Layer = keep.Layer,
                Reason = $"{dups.Count} exact duplicate(s) of the same {keep.Layer} memory.",
                Confidence = 0.95,
                Risk = mixedTrust ? MemoryCurationRisk.Medium : MemoryCurationRisk.Low,
                BeforeSummary = Preview(keep) + $"  (+{dups.Count} identical)",
                AfterSummary = "Keep one; hide the duplicate(s).",
                RunId = runId, CorrelationId = corr, TaskId = task?.ToString()
            });
        }

        var embedded = records.Where(r => r.Embedding is { Length: > 0 } && !string.IsNullOrEmpty(r.EmbeddingModelId)).ToList();
        foreach (var bucket in BucketForNearDup(embedded))
        {
            if (outp.Count >= _policy.MaxProposalsPerType) break;
            for (int i = 0; i < bucket.Count && outp.Count < _policy.MaxProposalsPerType; i++)
                for (int j = i + 1; j < bucket.Count; j++)
                {
                    var a = bucket[i];
                    var b = bucket[j];
                    if (a.Layer != b.Layer || a.EmbeddingModelId != b.EmbeddingModelId) continue;
                    if (Norm(a.Content) == Norm(b.Content)) continue;
                    var cos = VectorMath.Cosine(a.Embedding, b.Embedding);
                    if (cos < _policy.DuplicateCosineThreshold) continue;
                    var keep = a.Importance >= b.Importance ? a : b;
                    var drop = ReferenceEquals(keep, a) ? b : a;
                    outp.Add(new MemoryCurationProposal
                    {
                        Type = MemoryCurationProposalType.MarkDuplicate,
                        MemoryIds = new List<string> { Sid(drop) },
                        KeepId = Sid(keep),
                        Layer = keep.Layer,
                        Reason = $"Near-duplicate (similarity {cos:0.00}).",
                        Confidence = Math.Min(0.9, cos),
                        Risk = MemoryCurationRisk.Low,
                        BeforeSummary = Preview(drop),
                        AfterSummary = "Hide as a near-duplicate; keep the higher-importance copy.",
                        RunId = runId, CorrelationId = corr, TaskId = task?.ToString()
                    });
                    if (outp.Count >= _policy.MaxProposalsPerType) break;
                }
        }
        return outp;
    }

    private IEnumerable<MemoryCurationProposal> DetectStale(List<SemanticMemoryRecord> records, string runId, string? corr, AgentTaskId? task)
    {
        var outp = new List<MemoryCurationProposal>();
        var now = DateTime.UtcNow;
        foreach (var r in records)
        {
            if (outp.Count >= _policy.MaxProposalsPerType) break;
            if (r.Visibility == MemoryVisibility.Internal) continue;

            if (r.ExpiresUtc is { } exp && exp <= now)
            {
                outp.Add(Make(MemoryCurationProposalType.MarkStale, r, runId, corr, task,
                    reason: "Expired but still visible.", confidence: 0.85, risk: MemoryCurationRisk.Low,
                    after: "Soft-hide (excluded from default retrieval)."));
                continue;
            }

            var ageDays = (now - r.LastAccessedUtc).TotalDays;
            var transient = r.Layer is MemoryLayer.Working or MemoryLayer.Episodic;
            if (transient && ageDays >= _policy.StaleAgeDays && r.Importance < 1.0)
                outp.Add(Make(MemoryCurationProposalType.MarkStale, r, runId, corr, task,
                    reason: $"Not accessed in {ageDays:0}d and low importance.", confidence: 0.6, risk: MemoryCurationRisk.Low,
                    after: "Soft-hide as stale; retained but out of default retrieval."));
        }
        return outp;
    }

    private IEnumerable<MemoryCurationProposal> DetectConflicts(List<SemanticMemoryRecord> records, string runId, string? corr, AgentTaskId? task)
    {
        var outp = new List<MemoryCurationProposal>();
        var groups = records
            .Where(r => !string.IsNullOrWhiteSpace(r.Key) && r.Visibility != MemoryVisibility.Internal)
            .Where(r => r.Kind is SemanticMemoryKind.Fact or SemanticMemoryKind.Preference or SemanticMemoryKind.Entity)
            .GroupBy(r => (r.Kind, Key: r.Key.Trim().ToLowerInvariant()));

        foreach (var g in groups)
        {
            if (outp.Count >= _policy.MaxProposalsPerType) break;
            if (g.Select(r => Norm(r.Content)).Distinct().Count() < 2) continue;
            var members = g.ToList();
            var isPreference = g.Key.Kind == SemanticMemoryKind.Preference;
            outp.Add(new MemoryCurationProposal
            {
                Type = MemoryCurationProposalType.MarkConflict,
                MemoryIds = members.Select(Sid).ToList(),
                ConflictGroupId = "conflict:" + Guid.NewGuid().ToString("N")[..8],
                Layer = members[0].Layer,
                Reason = $"{members.Count} memories share '{Clip(g.Key.Key, 40)}' but assert different values.",
                Confidence = 0.55,
                Risk = isPreference ? MemoryCurationRisk.High : MemoryCurationRisk.Medium,
                BeforeSummary = string.Join("  |  ", members.Take(3).Select(Preview)),
                AfterSummary = "Tag as a conflict group for review (not auto-resolved).",
                RunId = runId, CorrelationId = corr, TaskId = task?.ToString()
            });
        }
        return outp;
    }

    private IEnumerable<MemoryCurationProposal> DetectPromotions(List<SemanticMemoryRecord> records, string runId, string? corr, AgentTaskId? task)
    {
        var outp = new List<MemoryCurationProposal>();
        foreach (var r in records)
        {
            if (outp.Count >= _policy.MaxProposalsPerType) break;
            if (r.Visibility == MemoryVisibility.Internal) continue;

            if (r.Layer == MemoryLayer.Episodic && r.Importance >= _policy.PromoteEpisodicImportance && r.Confidence >= 0.7)
                outp.Add(Make(MemoryCurationProposalType.PromoteLayer, r, runId, corr, task,
                    reason: $"High-importance ({r.Importance:0.0}) episodic memory looks durable.",
                    confidence: 0.6, risk: MemoryCurationRisk.Medium,
                    after: "Promote to durable Semantic (clears TTL).", targetLayer: MemoryLayer.Semantic));
            else if (r.Layer == MemoryLayer.Semantic && r.Confidence < _policy.LowConfidenceThreshold
                     && string.IsNullOrEmpty(r.OriginSessionId) && (r.Keywords is null || r.Keywords.Count == 0))
                outp.Add(Make(MemoryCurationProposalType.DemoteLayer, r, runId, corr, task,
                    reason: "Low-confidence, source-less semantic memory; better as episodic.",
                    confidence: 0.5, risk: MemoryCurationRisk.Medium,
                    after: "Demote to Episodic.", targetLayer: MemoryLayer.Episodic));
        }
        return outp;
    }

    private IEnumerable<MemoryCurationProposal> DetectLowConfidence(
        List<SemanticMemoryRecord> records, string runId, string? corr, AgentTaskId? task, bool includeDestructive)
    {
        var outp = new List<MemoryCurationProposal>();
        foreach (var r in records)
        {
            if (outp.Count >= _policy.MaxProposalsPerType) break;
            if (r.Visibility == MemoryVisibility.Internal) continue;

            if (r.Trust == MemoryTrust.Untrusted && r.Confidence > 0.3)
            {
                outp.Add(Make(MemoryCurationProposalType.ReduceConfidence, r, runId, corr, task,
                    reason: "Untrusted memory carries elevated confidence.", confidence: 0.7, risk: MemoryCurationRisk.Low,
                    after: "Reduce confidence to 0.30.", targetConfidence: 0.3));
                continue;
            }

            var alreadyFlagged = r.Tags?.Contains("review-needed") ?? false;
            if (r.Layer == MemoryLayer.Semantic && r.Confidence < _policy.LowConfidenceThreshold && !alreadyFlagged)
            {
                var tags = new List<string>(r.Tags ?? new List<string>());
                tags.Add("review-needed");
                outp.Add(Make(MemoryCurationProposalType.UpdateTags, r, runId, corr, task,
                    reason: $"Low confidence ({r.Confidence:0.00}); flag for review.", confidence: 0.55, risk: MemoryCurationRisk.Low,
                    after: "Add 'review-needed' tag.", targetTags: tags));
            }
        }

        if (includeDestructive)
            foreach (var r in records)
            {
                if (outp.Count >= _policy.MaxProposalsPerType) break;
                var empty = string.IsNullOrWhiteSpace(r.Content) && (r.Keywords is null || r.Keywords.Count == 0);
                if (empty)
                    outp.Add(Make(MemoryCurationProposalType.DeleteMemory, r, runId, corr, task,
                        reason: "Empty / contentless memory.", confidence: 0.8, risk: MemoryCurationRisk.High,
                        after: "Delete (requires approval + permission)."));
            }

        return outp;
    }

    public void Decide(string proposalId, bool approve)
    {
        MemoryCurationProposal? p;
        lock (_gate) { _proposals.TryGetValue(proposalId, out p); }
        if (p is null || p.IsResolved) return;

        p.DecidedUtc = DateTimeOffset.UtcNow;
        if (approve)
        {
            p.Decision = MemoryCurationDecision.Approved;
        }
        else
        {
            p.Decision = MemoryCurationDecision.Rejected;
            Publish(new MemoryCurationProposalRejectedEvent(p.Id, p.Type.ToString()) { Source = "MemoryCurator", CorrelationId = p.CorrelationId });
        }
        Changed?.Invoke();
    }

    public async Task<bool> ApplyAsync(string proposalId, CancellationToken ct = default)
    {
        MemoryCurationProposal? p;
        lock (_gate) { _proposals.TryGetValue(proposalId, out p); }
        if (p is null || p.Decision != MemoryCurationDecision.Approved) return false;

        if (p.IsDestructive && !await RequestDeletePermissionAsync(p, ct).ConfigureAwait(false))
        {
            Fail(p, "Delete not permitted.");
            return false;
        }

        var ids = p.MemoryIds.Select(TryParseId).Where(x => x is not null).Select(x => x!).ToList();

        List<SemanticMemoryRecord> snapshot;
        try { snapshot = await _store.GetByIdsAsync(ids, ct).ConfigureAwait(false); }
        catch { snapshot = new List<SemanticMemoryRecord>(); }
        if (snapshot.Any(static record => record.IsFrozen))
        {
            Fail(p, "A user-frozen memory cannot be changed by automatic curation.");
            return false;
        }

        var checkpointId = CreateCheckpoint(p, snapshot);

        try
        {
            ct.ThrowIfCancellationRequested();
            var affected = await ApplyMutationAsync(p, ids, ct).ConfigureAwait(false);
            p.Decision = MemoryCurationDecision.Applied;
            p.DecidedUtc = DateTimeOffset.UtcNow;
            if (checkpointId is { } okId) _checkpoints?.Commit(okId, "curation applied");

            foreach (var id in ids)
            {
                try
                {
                    await _store.MutateSemanticMemoryAsync(id, r =>
                    {
                        MemoryProvenanceWriter.Revise(r, MemorySourceKind.MemoryCurationProposal, p.Id,
                            action: "curation:" + p.Type,
                            changedFields: p.Type.ToString(),
                            previousSummary: p.BeforeSummary,
                            newSummary: string.IsNullOrEmpty(p.AfterSummary) ? p.Reason : p.AfterSummary,
                            checkpointId: checkpointId?.ToString());
                        MemoryProvenanceWriter.LinkSource(r, new MemorySourceRef
                        {
                            Kind = MemorySourceKind.MemoryCurationProposal,
                            SourceId = p.Id,
                            Title = "curation: " + p.Type + (string.IsNullOrEmpty(p.Reason) ? "" : " — " + p.Reason),
                        });
                    }, ct).ConfigureAwait(false);
                }
                catch {                   }
            }
            Publish(new MemoryRevisionRecordedEvent("curation:" + p.Type, nameof(MemorySourceKind.MemoryCurationProposal)) { Source = "MemoryCurator", CorrelationId = p.CorrelationId });
            Publish(new MemorySourceLinkedEvent(nameof(MemorySourceKind.MemoryCurationProposal)) { Source = "MemoryCurator", CorrelationId = p.CorrelationId });

            Publish(new MemoryCurationProposalAppliedEvent(p.Id, p.Type.ToString(), affected) { Source = "MemoryCurator", CorrelationId = p.CorrelationId });
            Changed?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            if (checkpointId is { } failId) _checkpoints?.Fail(failId, "curation apply failed");
            Fail(p, SecretRedactor.Redact(ex.Message) ?? "apply failed");
            return false;
        }
    }

    private async Task<int> ApplyMutationAsync(MemoryCurationProposal p, List<ObjectId> ids, CancellationToken ct)
    {
        switch (p.Type)
        {
            case MemoryCurationProposalType.MarkDuplicate:
            case MemoryCurationProposalType.MarkStale:
            case MemoryCurationProposalType.MergeDuplicates:
            {
                var n = 0;
                foreach (var id in ids)
                    if (await _store.MutateSemanticMemoryAsync(id, r => r.Visibility = MemoryVisibility.Internal, ct).ConfigureAwait(false)) n++;

                if (p.Type == MemoryCurationProposalType.MergeDuplicates && TryParseId(p.KeepId ?? "") is { } keepId)
                {
                    var hidden = await _store.GetByIdsAsync(ids, ct).ConfigureAwait(false);
                    var addTags = hidden.SelectMany(h => h.Tags ?? new List<string>()).Distinct().ToList();
                    await _store.MutateSemanticMemoryAsync(keepId, r =>
                    {
                        foreach (var t in addTags) if (!r.Tags.Contains(t)) r.Tags.Add(t);
                        r.Importance = Math.Max(r.Importance, 1.0) + 0.1 * ids.Count;
                    }, ct).ConfigureAwait(false);
                }
                return n;
            }
            case MemoryCurationProposalType.ExpireMemory:
            {
                var now = DateTime.UtcNow;
                var n = 0;
                foreach (var id in ids)
                    if (await _store.MutateSemanticMemoryAsync(id, r => r.ExpiresUtc = now, ct).ConfigureAwait(false)) n++;
                return n;
            }
            case MemoryCurationProposalType.ReduceConfidence:
            case MemoryCurationProposalType.IncreaseConfidence:
            {
                var target = Math.Clamp(p.TargetConfidence ?? (p.Type == MemoryCurationProposalType.ReduceConfidence ? 0.3 : 1.0), 0, 1);
                var n = 0;
                foreach (var id in ids)
                    if (await _store.MutateSemanticMemoryAsync(id, r => r.Confidence = target, ct).ConfigureAwait(false)) n++;
                return n;
            }
            case MemoryCurationProposalType.UpdateTags:
            {
                var tags = p.TargetTags ?? new List<string>();
                var n = 0;
                foreach (var id in ids)
                    if (await _store.MutateSemanticMemoryAsync(id, r => r.Tags = new List<string>(tags), ct).ConfigureAwait(false)) n++;
                return n;
            }
            case MemoryCurationProposalType.MarkConflict:
            {
                var gid = p.ConflictGroupId ?? ("conflict:" + Guid.NewGuid().ToString("N")[..8]);
                var n = 0;
                foreach (var id in ids)
                    if (await _store.MutateSemanticMemoryAsync(id, r => r.ConflictGroupId = gid, ct).ConfigureAwait(false)) n++;
                return n;
            }
            case MemoryCurationProposalType.ResolveConflict:
            {
                var n = 0;
                foreach (var id in ids)
                    if (await _store.MutateSemanticMemoryAsync(id, r => r.Visibility = MemoryVisibility.Internal, ct).ConfigureAwait(false)) n++;
                if (TryParseId(p.KeepId ?? "") is { } keepId)
                    await _store.MutateSemanticMemoryAsync(keepId, r => { r.Visibility = MemoryVisibility.Normal; r.ConflictGroupId = null; }, ct).ConfigureAwait(false);
                return n;
            }
            case MemoryCurationProposalType.PromoteLayer:
            case MemoryCurationProposalType.DemoteLayer:
            {
                var target = p.TargetLayer ?? (p.Type == MemoryCurationProposalType.PromoteLayer ? MemoryLayer.Semantic : MemoryLayer.Episodic);
                var n = 0;
                foreach (var id in ids) { await _store.PromoteAsync(id, target, ct).ConfigureAwait(false); n++; }
                return n;
            }
            case MemoryCurationProposalType.DeleteMemory:
                return await _store.DeleteByIdsAsync(ids, ct).ConfigureAwait(false);

            case MemoryCurationProposalType.CreateMemory:
                return await CreateMemoryAsync(p, ct).ConfigureAwait(false);

            default:
                return 0;
        }
    }

    private async Task<int> CreateMemoryAsync(MemoryCurationProposal p, CancellationToken ct)
    {
        var content = p.TargetContent?.Trim();
        if (string.IsNullOrWhiteSpace(content)) return 0;

        var now = DateTime.UtcNow;
        var tags = p.TargetTags is { Count: > 0 }
            ? p.TargetTags.Select(t => t.Trim().ToLowerInvariant())
                .Where(t => t.Length > 0).Distinct().Take(12).ToList()
            : new List<string>();
        if (!tags.Contains("dreaming")) tags.Add("dreaming");
        if (!tags.Contains("synthesized")) tags.Add("synthesized");

        var record = new SemanticMemoryRecord
        {
            Kind = p.TargetKind ?? SemanticMemoryKind.Fact,
            Layer = p.TargetLayer ?? p.Layer,
            Key = p.TargetKey ?? string.Empty,
            Content = content,
            Keywords = MemoryText.ExtractTerms((p.TargetKey ?? string.Empty) + " " + content),
            ConversationId = p.TargetConversationId,
            OriginSessionId = p.CorrelationId,
            Importance = Math.Clamp(p.TargetImportance ?? 1.0, 0.0, 3.0),
            Confidence = Math.Clamp(p.TargetConfidence ?? p.Confidence, 0.0, 1.0),
            Trust = p.TargetTrust ?? MemoryTrust.Normal,
            Visibility = MemoryVisibility.Normal,
            Tags = tags,
            SchemaVersion = 2,
            ExtractionVersion = "memory-synthesizer.v1",
            ExpiresUtc = p.TargetExpiresUtc,
            CreatedUtc = now,
            LastAccessedUtc = now,
            EpistemicKind = MemoryEpistemicKind.ModelInference,
            CausalParentMemoryIds = p.MemoryIds
                .Where(static id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(64)
                .ToList(),
        };

        MemoryProvenanceWriter.Attach(record, new MemoryProvenance
        {
            CreatedBy = MemorySourceKind.MemoryCurationProposal,
            UpdatedBy = MemorySourceKind.MemoryCurationProposal,
            CorrelationId = p.CorrelationId,
            TaskId = p.TaskId,
            Sources =
            {
                new MemorySourceRef
                {
                    Kind = MemorySourceKind.MemoryCurationProposal,
                    SourceId = p.Id,
                    Title = "dreaming synthesis proposal",
                    SourceTimestampUtc = now,
                },
            },
            Extraction = new MemoryExtractionInfo
            {
                CapturedAtUtc = now,
                ExtractedAtUtc = now,
                SchemaVersion = 2,
                ExtractionVersion = "memory-synthesizer.v1",
                ExtractorProvider = "local",
                Confidence = record.Confidence,
            },
        });
        MemoryProvenanceWriter.Revise(record, MemorySourceKind.MemoryCurationProposal, p.Id, "create",
            changedFields: "Content,Keywords,Layer", newSummary: record.Content);

        await _store.UpsertSemanticMemoryAsync(record, ct).ConfigureAwait(false);
        p.MemoryIds.Add(record.Id.ToString());
        return 1;
    }

    private CheckpointId? CreateCheckpoint(MemoryCurationProposal p, List<SemanticMemoryRecord> snapshot)
    {
        if (_checkpoints is null) return null;
        var captured = snapshot;
        var req = new CheckpointRequest
        {
            Scope = CheckpointScope.Other,
            Kind = CheckpointKind.Other,
            Target = CheckpointTarget.For("memory-curation", $"{p.Type} ({captured.Count} item(s))"),
            Source = "MemoryCurator",
            Description = SecretRedactor.Redact(p.Reason),
            CorrelationId = p.CorrelationId,
            TaskId = p.TaskId,
            PayloadSizeBytes = Math.Max(1, captured.Count) * 512L,
            Rollback = async cancel =>
            {
                try { await _store.RestoreRecordsAsync(captured, cancel).ConfigureAwait(false); return RollbackResult.Ok("Memory restored."); }
                catch (Exception ex) { return RollbackResult.Fail("Restore failed.", SecretRedactor.Redact(ex.Message)); }
            }
        };
        try { return _checkpoints.Create(req)?.Id; } catch { return null; }
    }

    private async Task<bool> RequestDeletePermissionAsync(MemoryCurationProposal p, CancellationToken ct)
    {
        if (_permissions is null) return false;
        var request = ToolPermissionRequest.Create(
            ToolPermissionCategory.Memory,
            actionName: "memory_delete",
            actionTitle: "Delete memory",
            resourceKind: "memory",
            resourceDisplay: $"{p.MemoryIds.Count} memory record(s)",
            risk: ToolRiskLevel.High,
            reason: "Memory Curator: apply approved delete proposal.",
            correlationId: p.CorrelationId);
        try { return (await _permissions.EvaluateAsync(request, ct).ConfigureAwait(false)).IsAllowed; }
        catch { return false; }
    }

    private void Fail(MemoryCurationProposal p, string error)
    {
        p.Decision = MemoryCurationDecision.Failed;
        p.Error = Clip(error, 200);
        p.DecidedUtc = DateTimeOffset.UtcNow;
        Changed?.Invoke();
    }

    public IReadOnlyList<MemoryCurationProposal> Proposals(int max = 200)
    {
        lock (_gate) return _proposals.Values.OrderByDescending(p => p.CreatedUtc).Take(Math.Max(0, max)).ToList();
    }

    public IReadOnlyList<MemoryCurationProposal> PendingProposals(int max = 200)
    {
        lock (_gate) return _proposals.Values.Where(p => p.Decision == MemoryCurationDecision.Pending)
                                             .OrderByDescending(p => p.CreatedUtc).Take(Math.Max(0, max)).ToList();
    }

    public MemoryCurationProposal? Get(string proposalId)
    {
        lock (_gate) { _proposals.TryGetValue(proposalId, out var p); return p; }
    }

    public IReadOnlyList<MemoryCurationProposal> RegisterExternalProposals(
        IReadOnlyList<MemoryCurationProposal> proposals,
        int maxNew = 200)
    {
        if (proposals is null || proposals.Count == 0) return Array.Empty<MemoryCurationProposal>();
        var created = RegisterProposals(
            proposals.Where(p => p is not null && p.Decision == MemoryCurationDecision.Pending).ToList(),
            Math.Clamp(maxNew, 1, _policy.MaxProposals));

        foreach (var p in created)
            Publish(new MemoryCurationProposalCreatedEvent(p.Id, p.Type.ToString(), p.Layer.ToString(), p.Risk.ToString())
            { Source = "MemoryCurator", CorrelationId = p.CorrelationId });

        if (created.Count > 0) Changed?.Invoke();
        return created;
    }

    public int ClearResolved()
    {
        int removed;
        lock (_gate)
        {
            var resolved = _proposals.Values.Where(p => p.IsResolved).Select(p => p.Id).ToList();
            foreach (var id in resolved)
            {
                _proposals.Remove(id);
                var node = _order.Find(id);
                if (node is not null) _order.Remove(node);
            }
            removed = resolved.Count;
        }
        if (removed > 0) Changed?.Invoke();
        return removed;
    }

    public IReadOnlyList<MemoryCurationResult> RecentRuns(int max = 20)
    {
        lock (_gate) return _runs.OrderByDescending(r => r.StartedUtc).Take(Math.Max(0, max)).ToList();
    }

    private List<MemoryCurationProposal> RegisterProposals(List<MemoryCurationProposal> fresh, int maxNew)
    {
        var created = new List<MemoryCurationProposal>();
        lock (_gate)
        {
            var pendingSigs = new HashSet<string>(
                _proposals.Values.Where(p => p.Decision == MemoryCurationDecision.Pending).Select(p => p.Signature()));
            foreach (var p in fresh)
            {
                if (created.Count >= maxNew) break;
                if (!pendingSigs.Add(p.Signature())) continue;
                _proposals[p.Id] = p;
                _order.AddLast(p.Id);
                created.Add(p);
            }
            while (_proposals.Count > MaxRetainedProposals && _order.First is { } first)
            {
                _order.RemoveFirst();
                _proposals.Remove(first.Value);
            }
        }
        return created;
    }

    private void RecordRun(MemoryCurationResult r)
    {
        lock (_gate) { _runs.Add(r); while (_runs.Count > MaxRetainedRuns) _runs.RemoveAt(0); }
    }

    private void WriteSummaryArtifact(MemoryCurationResult result, MemoryCurationRequest req, string? corr, AgentTaskId? task)
    {
        if (_artifacts is null) return;
        try
        {
            var lines = new List<string>
            {
                $"# Memory Curation Run {result.RunId[..8]}",
                $"- Mode: {(req.DryRun ? "dry-run (proposal-only)" : "apply")}",
                $"- Scanned: {result.Scanned}",
                $"- Proposals created: {result.ProposalsCreated}",
                $"- Elapsed: {result.ElapsedMs} ms",
                ""
            };
            foreach (var kv in result.ByType.OrderByDescending(k => k.Value))
                lines.Add($"- {kv.Key}: {kv.Value}");

            _artifacts.CreateText(
                ArtifactKind.MemoryCurationSummary,
                $"Memory curation {result.RunId[..8]}",
                string.Join("\n", lines),
                new ArtifactSource(ArtifactSourceType.Task, task?.ToString()),
                taskId: task?.ToString(),
                correlationId: corr,
                description: "Memory curation run summary (counts only).",
                tags: new[] { "memory", "curation" });
        }
        catch {                                                                 }
    }

    private MemoryCurationProposal Make(
        MemoryCurationProposalType type, SemanticMemoryRecord r, string runId, string? corr, AgentTaskId? task,
        string reason, double confidence, MemoryCurationRisk risk, string after,
        MemoryLayer? targetLayer = null, double? targetConfidence = null, List<string>? targetTags = null, string? keepId = null)
        => new()
        {
            Type = type,
            MemoryIds = new List<string> { Sid(r) },
            Layer = r.Layer,
            Reason = reason,
            Confidence = confidence,
            Risk = risk,
            BeforeSummary = Preview(r),
            AfterSummary = after,
            TargetLayer = targetLayer,
            TargetConfidence = targetConfidence,
            TargetTags = targetTags,
            KeepId = keepId,
            RunId = runId,
            CorrelationId = corr,
            TaskId = task?.ToString()
        };

    private static IEnumerable<List<SemanticMemoryRecord>> BucketForNearDup(List<SemanticMemoryRecord> embedded)
        => embedded
            .GroupBy(r => !string.IsNullOrEmpty(r.Key) ? "k:" + r.Key.ToLowerInvariant()
                          : (r.Keywords is { Count: > 0 } ? "w:" + r.Keywords[0].ToLowerInvariant() : "_"))
            .Where(g => g.Key != "_" && g.Count() > 1 && g.Count() <= 50)
            .Select(g => g.ToList());

    private static ObjectId? TryParseId(string s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        try { return new ObjectId(s); } catch { return null; }
    }

    private static string Sid(SemanticMemoryRecord r) => r.Id.ToString();

    private static string Norm(string? s)
        => string.IsNullOrWhiteSpace(s) ? "" : System.Text.RegularExpressions.Regex.Replace(s.Trim(), "\\s+", " ").ToLowerInvariant();

    private static string Preview(SemanticMemoryRecord r)
    {
        var s = Clip(SecretRedactor.Redact(r.Content) ?? "", 80);
        return string.IsNullOrEmpty(s) ? $"[{r.Kind}]" : s;
    }

    private static string Clip(string s, int n) => string.IsNullOrEmpty(s) ? "" : (s.Length <= n ? s : s[..n] + "…");

    private static string BuildSummary(int scanned, List<MemoryCurationProposal> created, IReadOnlyDictionary<MemoryCurationProposalType, int> byType)
    {
        if (created.Count == 0) return $"Scanned {scanned} memories — no proposals.";
        var top = string.Join(", ", byType.OrderByDescending(k => k.Value).Take(4).Select(k => $"{k.Value} {k.Key}"));
        return $"Scanned {scanned} memories — {created.Count} proposal(s): {top}.";
    }

    private void Publish(IDomainEvent e) { try { _bus?.Publish(e); } catch {                                                 } }
}
