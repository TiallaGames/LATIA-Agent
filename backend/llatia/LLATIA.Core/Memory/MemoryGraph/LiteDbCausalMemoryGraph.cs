using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using LLATIA.Core.Events;

namespace LLATIA.Core.Memory.MemoryGraph;

public sealed class LiteDbCausalMemoryGraph : ICausalMemoryGraph
{
    private readonly MemoryStore _store;
    private readonly IDomainEventBus? _bus;

    public LiteDbCausalMemoryGraph(MemoryStore store, IDomainEventBus? bus = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _bus = bus;
    }

    public Task<IReadOnlyList<SemanticMemoryRecord>> SearchAsync(
        CausalMemorySearchRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _store.ReadAsync<IReadOnlyList<SemanticMemoryRecord>>(db =>
        {
            var primary = CausalMemoryGraphStorage.ScopeOf(request.ScopeId);
            var scopes = new HashSet<string>(StringComparer.Ordinal) { primary };
            if (request.IncludeGlobalMemory)
                scopes.Add(TemporalGraph.TemporalMemoryGraphStorage.GlobalScope);
            var terms = MemoryText.ExtractTerms(request.Query);
            if (terms.Count == 0) return Array.Empty<SemanticMemoryRecord>();

            var semantic = db.GetCollection<SemanticMemoryRecord>(MemoryStore.SemanticCollection);
            var anchors = new Dictionary<ObjectId, SemanticMemoryRecord>();
            foreach (var term in terms)
            {
                foreach (var record in semantic.Find(x => x.Keywords.Contains(term)))
                {
                    if (!Eligible(record, scopes)) continue;
                    anchors[record.Id] = record;
                    if (anchors.Count >= Math.Clamp(request.CandidateCap, 1, 5000)) break;
                }
                if (anchors.Count >= request.CandidateCap) break;
            }
            if (anchors.Count == 0) return Array.Empty<SemanticMemoryRecord>();

            var result = new Dictionary<ObjectId, (SemanticMemoryRecord Record, double Score)>();
            var frontier = new Dictionary<ObjectId, double>();
            foreach (var anchor in anchors.Values)
            {
                result[anchor.Id] = (anchor, 1d);
                frontier[anchor.Id] = 1d;
            }

            var edges = db.GetCollection<CausalMemoryEdge>(CausalMemoryGraphStorage.EdgesCollection);
            var maxHops = Math.Clamp(request.MaxHops, 1, 4);
            for (var hop = 0; hop < maxHops && frontier.Count > 0; hop++)
            {
                var next = new Dictionary<ObjectId, double>();
                foreach (var (id, baseScore) in frontier)
                {
                    var related = edges.Find(x => x.FromMemoryId == id || x.ToMemoryId == id).ToList();
                    foreach (var edge in related)
                    {
                        var target = edge.FromMemoryId == id ? edge.ToMemoryId : edge.FromMemoryId;
                        var record = semantic.FindById(target);
                        if (record is null || !Eligible(record, scopes)) continue;
                        var relation = edge.Kind switch
                        {
                            CausalMemoryRelationKind.Supports => 0.9d,
                            CausalMemoryRelationKind.DerivedFrom => 0.8d,
                            CausalMemoryRelationKind.Supersedes => 0.7d,
                            _ => 0.45d,
                        };
                        var score = baseScore * relation * 0.75d;
                        if (!result.TryGetValue(target, out var seen) || score > seen.Score)
                        {
                            result[target] = (record, score);
                            next[target] = score;
                        }
                    }
                }
                frontier = next;
            }

            return result.Values.OrderByDescending(x => x.Score)
                .Take(Math.Clamp(request.MaxResults, 1, 500))
                .Select(x => x.Record)
                .ToList();
        }, cancellationToken);
    }

    public Task<CausalMemoryGraphSnapshot?> DescribeAsync(
        string memoryId,
        CancellationToken cancellationToken = default)
    {
        if (!TryId(memoryId, out var id)) return Task.FromResult<CausalMemoryGraphSnapshot?>(null);
        return _store.ReadAsync(db => CausalMemoryGraphStorage.DescribeLocked(db, id), cancellationToken);
    }

    public async Task<bool> SetFrozenAsync(
        string memoryId,
        bool frozen,
        CancellationToken cancellationToken = default)
    {
        if (!TryId(memoryId, out var id)) return false;
        var changed = await _store.MutateSemanticMemoryAsync(id, record =>
        {
            record.IsFrozen = frozen;
            record.Tags.RemoveAll(static x => x.Equals("graph:frozen", StringComparison.OrdinalIgnoreCase));
            if (frozen) record.Tags.Add("graph:frozen");
            MemoryProvenanceWriter.Revise(record, MemorySourceKind.UserFeedback, null,
                frozen ? "freeze" : "unfreeze", "isFrozen");
        }, cancellationToken).ConfigureAwait(false);
        if (changed) Publish(new CausalMemoryGraphChangedEvent(frozen ? "freeze" : "unfreeze", 1));
        return changed;
    }

    public async Task<int> MergeConflictGroupAsync(
        string canonicalMemoryId,
        CancellationToken cancellationToken = default)
    {
        if (!TryId(canonicalMemoryId, out var canonicalId)) return 0;
        var merged = await _store.WriteAsync(db =>
        {
            var semantic = db.GetCollection<SemanticMemoryRecord>(MemoryStore.SemanticCollection);
            var canonical = semantic.FindById(canonicalId);
            if (canonical is null || string.IsNullOrWhiteSpace(canonical.ConflictGroupId)) return 0;
            var group = canonical.ConflictGroupId;
            var others = semantic.Find(x => x.ConflictGroupId == group && x.Id != canonicalId)
                .Where(x => x.LifecycleState != MemoryLifecycleState.Invalidated)
                .ToList();
            if (others.Count == 0) return 0;

            var owns = db.BeginTrans();
            try
            {
                var now = DateTime.UtcNow;
                foreach (var other in others)
                {
                    other.SupersededUtc = now;
                    other.SupersededByMemoryId = canonicalId.ToString();
                    other.LifecycleState = MemoryLifecycleState.Invalidated;
                    other.InvalidatedUtc = now;
                    other.InvalidationReason = "merged into user-selected conflict winner";
                    other.Visibility = MemoryVisibility.Internal;
                    other.Confidence = 0d;
                    if (!other.Tags.Any(x => x.Equals("graph:merged", StringComparison.OrdinalIgnoreCase)))
                        other.Tags.Add("graph:merged");
                    MemoryProvenanceWriter.Revise(other, MemorySourceKind.UserCorrection, canonicalId.ToString(),
                        "merge-conflict", "superseded,lifecycle,visibility,confidence");
                    semantic.Update(other);
                }

                canonical.ConflictGroupId = null;
                canonical.IsFrozen = true;
                canonical.Trust = MemoryTrust.Verified;
                canonical.EpistemicKind = MemoryEpistemicKind.ExplicitUserFact;
                if (!canonical.Tags.Any(x => x.Equals("graph:frozen", StringComparison.OrdinalIgnoreCase)))
                    canonical.Tags.Add("graph:frozen");
                MemoryProvenanceWriter.Revise(canonical, MemorySourceKind.UserCorrection, null,
                    "merge-conflict-winner", "conflictGroup,isFrozen,trust,epistemicKind");
                semantic.Update(canonical);

                var scope = CausalMemoryGraphStorage.ScopeOf(canonical.ConversationId);
                TemporalGraph.TemporalMemoryGraphStorage.RebuildScopeLocked(db, scope);
                CausalMemoryGraphStorage.RebuildScopeLocked(db, scope);
                if (owns) db.Commit();
                return others.Count;
            }
            catch
            {
                if (owns) db.Rollback();
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);
        if (merged > 0)
        {
            _store.NotifySemanticGraphMutation();
            Publish(new CausalMemoryGraphChangedEvent("merge-conflict", merged + 1));
        }
        return merged;
    }

    public async Task<int> RetractSourceAsync(
        MemorySourceKind kind,
        string? sourceId,
        string? sourceHash,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceId) && string.IsNullOrWhiteSpace(sourceHash)) return 0;
        var changed = await _store.WriteAsync(db =>
        {
            var owns = db.BeginTrans();
            try
            {
                var count = CausalMemoryGraphStorage.RetractExternalSourceLocked(db, kind, sourceId, sourceHash);
                if (owns) db.Commit();
                return count;
            }
            catch
            {
                if (owns) db.Rollback();
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);
        if (changed > 0)
        {
            _store.NotifySemanticGraphMutation();
            Publish(new CausalMemoryGraphChangedEvent("retract-source", changed));
        }
        return changed;
    }

    private static bool Eligible(SemanticMemoryRecord record, HashSet<string> scopes) =>
        scopes.Contains(CausalMemoryGraphStorage.ScopeOf(record.ConversationId))
        && record.LifecycleState != MemoryLifecycleState.Invalidated
        && record.Visibility != MemoryVisibility.Internal
        && record.Trust != MemoryTrust.Untrusted
        && record.Sensitivity < MemorySensitivity.Sensitive
        && !record.IsExpired;

    private static bool TryId(string? value, out ObjectId id)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(value)) { id = new ObjectId(value); return true; }
        }
        catch { }
        id = ObjectId.Empty;
        return false;
    }

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "MemoryGraph" }); } catch { }
    }
}

public sealed record CausalMemoryGraphChangedEvent(string Action, int MemoriesAffected) : DomainEvent
{
    public override string EventName => "CausalMemoryGraphChanged";
    public override string Summary => $"Causal memory graph {Action} affected {MemoriesAffected} memory row(s)";
}
