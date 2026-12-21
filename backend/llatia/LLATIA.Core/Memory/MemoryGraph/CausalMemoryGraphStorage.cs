using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using LiteDB;

namespace LLATIA.Core.Memory.MemoryGraph;

internal static class CausalMemoryGraphStorage
{
    internal const string EdgesCollection = "memory_causal_edges_v1";
    private const int MaxPropagationNodes = 4096;

    internal static void EnsureIndexes(LiteDatabase db)
    {
        var edges = db.GetCollection<CausalMemoryEdge>(EdgesCollection);
        edges.EnsureIndex(x => x.IdentityKey, unique: true);
        edges.EnsureIndex(x => x.ScopeId);
        edges.EnsureIndex(x => x.FromMemoryId);
        edges.EnsureIndex(x => x.ToMemoryId);
        edges.EnsureIndex(x => x.Kind);
    }

    internal static void NormalizeRecord(SemanticMemoryRecord record)
    {
        record.Confidence = Math.Clamp(record.Confidence, 0d, 1d);
        record.SourceTurnId ??= record.SourceMessageId?.ToString()
                            ?? record.SourceMessageIds?.FirstOrDefault();

        var provenance = MemoryProvenanceWriter.ProvenanceOrLegacy(record);
        record.SourceHash ??= provenance.Sources
            .Select(static x => x.ContentHash)
            .FirstOrDefault(static x => !string.IsNullOrWhiteSpace(x));
        record.SourceHash ??= ReferenceHash(record);

        if (record.EpistemicKind == MemoryEpistemicKind.Unknown)
        {
            record.EpistemicKind = provenance.CreatedBy is MemorySourceKind.UserCorrection
                or MemorySourceKind.UserFeedback or MemorySourceKind.ManualEntry
                ? MemoryEpistemicKind.ExplicitUserFact
                : provenance.CreatedBy is MemorySourceKind.WebUrl or MemorySourceKind.ResearchEvidence
                    or MemorySourceKind.BrowserSnapshot or MemorySourceKind.Artifact
                    ? MemoryEpistemicKind.ExternalEvidence
                    : MemoryEpistemicKind.ModelInference;
        }

        if (record.Sensitivity == MemorySensitivity.Normal
            && record.Tags.Any(static x => x.Contains("sensitive", StringComparison.OrdinalIgnoreCase)))
            record.Sensitivity = MemorySensitivity.Sensitive;

        record.SchemaVersion = Math.Max(record.SchemaVersion, 4);
        record.CausalParentMemoryIds = record.CausalParentMemoryIds
            .Where(static x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(64)
            .ToList();
    }

    internal static void ProjectLocked(LiteDatabase db, SemanticMemoryRecord record)
    {
        var edges = db.GetCollection<CausalMemoryEdge>(EdgesCollection);
        edges.DeleteMany(x => x.FromMemoryId == record.Id);

        if (record.LifecycleState == MemoryLifecycleState.Invalidated
            || record.Visibility == MemoryVisibility.Internal
            || record.Trust == MemoryTrust.Untrusted
            || record.Sensitivity >= MemorySensitivity.Sensitive)
            return;

        var semantic = db.GetCollection<SemanticMemoryRecord>(MemoryStore.SemanticCollection);
        var scope = ScopeOf(record.ConversationId);

        foreach (var parentText in record.CausalParentMemoryIds)
            if (TryId(parentText, out var parentId) && parentId != record.Id)
                AddEdgeIfSameScope(semantic, edges, scope, record.Id, parentId,
                    CausalMemoryRelationKind.DerivedFrom, record.Confidence, record.CreatedUtc);

        var provenance = MemoryProvenanceWriter.ProvenanceOrLegacy(record);
        foreach (var source in provenance.Sources)
            if (TryId(source.SourceId, out var sourceId) && sourceId != record.Id)
                AddEdgeIfSameScope(semantic, edges, scope, record.Id, sourceId,
                    CausalMemoryRelationKind.DerivedFrom, record.Confidence, record.CreatedUtc);

        foreach (var evidence in provenance.Evidence)
            if (TryId(evidence.RefId, out var evidenceId) && evidenceId != record.Id)
                AddEdgeIfSameScope(semantic, edges, scope, record.Id, evidenceId,
                    evidence.Supports ? CausalMemoryRelationKind.Supports : CausalMemoryRelationKind.Conflicts,
                    record.Confidence, evidence.AddedUtc);

        if (!string.IsNullOrWhiteSpace(record.ConflictGroupId))
        {
            foreach (var other in semantic.Find(x => x.ConflictGroupId == record.ConflictGroupId))
                if (other.Id != record.Id)
                    AddEdgeIfSameScope(semantic, edges, scope, record.Id, other.Id,
                        CausalMemoryRelationKind.Conflicts, Math.Min(record.Confidence, other.Confidence), record.CreatedUtc);
        }

        if (TryId(record.SupersededByMemoryId, out var supersedingId))
            AddEdgeIfSameScope(semantic, edges, scope, supersedingId, record.Id,
                CausalMemoryRelationKind.Supersedes, 1d, record.SupersededUtc ?? DateTime.UtcNow);

        foreach (var older in semantic.Find(x => x.SupersededByMemoryId == record.Id.ToString()))
            AddEdgeIfSameScope(semantic, edges, scope, record.Id, older.Id,
                CausalMemoryRelationKind.Supersedes, 1d, older.SupersededUtc ?? record.CreatedUtc);
    }

    internal static int PropagateSourceUnavailableLocked(
        LiteDatabase db,
        ObjectId sourceId,
        string reason,
        bool removeEdges)
    {
        var semantic = db.GetCollection<SemanticMemoryRecord>(MemoryStore.SemanticCollection);
        var edges = db.GetCollection<CausalMemoryEdge>(EdgesCollection);
        var queue = new Queue<ObjectId>();
        var visited = new HashSet<ObjectId> { sourceId };
        queue.Enqueue(sourceId);
        var changed = 0;

        while (queue.Count > 0 && visited.Count <= MaxPropagationNodes)
        {
            var unavailable = queue.Dequeue();
            var children = edges.Find(x => x.ToMemoryId == unavailable
                                            && x.Kind == CausalMemoryRelationKind.DerivedFrom)
                .Select(x => x.FromMemoryId)
                .Distinct()
                .ToList();

            foreach (var childId in children)
            {
                if (!visited.Add(childId)) continue;
                var child = semantic.FindById(childId);
                if (child is null) continue;

                var parents = edges.Find(x => x.FromMemoryId == childId
                                               && x.Kind == CausalMemoryRelationKind.DerivedFrom)
                    .Select(x => x.ToMemoryId)
                    .Where(x => x != unavailable)
                    .Distinct()
                    .ToList();
                var activeParents = parents
                    .Select(parentId => semantic.FindById(parentId))
                    .Where(static x => x is not null
                        && x.LifecycleState != MemoryLifecycleState.Invalidated
                        && !x.IsExpired
                        && x.Visibility != MemoryVisibility.Internal)
                    .Cast<SemanticMemoryRecord>()
                    .ToList();

                var oldState = child.LifecycleState;
                if (activeParents.Count == 0)
                {
                    child.LifecycleState = MemoryLifecycleState.Invalidated;
                    child.InvalidatedUtc = DateTime.UtcNow;
                    child.InvalidationReason = Clip(reason, 160);
                    child.Confidence = 0d;
                    child.Visibility = MemoryVisibility.Internal;
                    child.Trust = MemoryTrust.Untrusted;
                }
                else
                {
                    child.LifecycleState = MemoryLifecycleState.Degraded;
                    child.InvalidatedUtc = null;
                    child.InvalidationReason = Clip(reason + "; surviving evidence retained", 160);
                    child.Confidence = Math.Min(child.Confidence,
                        activeParents.Average(static x => x.Confidence) * 0.65d);
                    if (child.Trust == MemoryTrust.Normal) child.Trust = MemoryTrust.Low;
                }

                if (oldState != child.LifecycleState || child.LifecycleState == MemoryLifecycleState.Degraded)
                {
                    AddTag(child, child.LifecycleState == MemoryLifecycleState.Invalidated
                        ? "graph:invalidated" : "graph:degraded");
                    MemoryProvenanceWriter.Revise(child, MemorySourceKind.UnknownLegacy, sourceId.ToString(),
                        "source-retracted", "confidence,lifecycle,visibility", checkpointId: null);
                    semantic.Update(child);
                    TemporalGraph.TemporalMemoryGraphStorage.ProjectLocked(db, child);
                    changed++;
                }
                queue.Enqueue(childId);
            }
        }

        if (removeEdges)
            edges.DeleteMany(x => x.FromMemoryId == sourceId || x.ToMemoryId == sourceId);
        return changed;
    }

    internal static int RetractExternalSourceLocked(
        LiteDatabase db,
        MemorySourceKind kind,
        string? sourceId,
        string? sourceHash)
    {
        var semantic = db.GetCollection<SemanticMemoryRecord>(MemoryStore.SemanticCollection);
        var roots = semantic.FindAll().Where(record =>
        {
            var p = MemoryProvenanceWriter.ProvenanceOrLegacy(record);
            return p.Sources.Any(source => source.Kind == kind
                && (string.IsNullOrWhiteSpace(sourceId)
                    || string.Equals(source.SourceId, sourceId, StringComparison.Ordinal))
                && (string.IsNullOrWhiteSpace(sourceHash)
                    || string.Equals(source.ContentHash, sourceHash, StringComparison.OrdinalIgnoreCase)));
        }).ToList();

        var changed = 0;
        foreach (var root in roots)
        {
            if (root.IsFrozen)
                AddTag(root, "graph:frozen-source-retracted");
            root.LifecycleState = MemoryLifecycleState.Invalidated;
            root.InvalidatedUtc = DateTime.UtcNow;
            root.InvalidationReason = "external source retracted";
            root.Confidence = 0d;
            root.Visibility = MemoryVisibility.Internal;
            root.Trust = MemoryTrust.Untrusted;
            MemoryProvenanceWriter.Revise(root, kind, sourceId, "source-retracted",
                "confidence,lifecycle,visibility");
            semantic.Update(root);
            TemporalGraph.TemporalMemoryGraphStorage.ProjectLocked(db, root);
            changed++;
            changed += PropagateSourceUnavailableLocked(db, root.Id, "upstream external source retracted", false);
        }
        return changed;
    }

    internal static void RemoveMemoryLocked(LiteDatabase db, ObjectId memoryId, bool propagate = true)
    {
        if (propagate)
            PropagateSourceUnavailableLocked(db, memoryId, "source memory forgotten", true);
        else
            db.GetCollection<CausalMemoryEdge>(EdgesCollection)
                .DeleteMany(x => x.FromMemoryId == memoryId || x.ToMemoryId == memoryId);
    }

    internal static void RemoveScopeLocked(LiteDatabase db, string? scopeId) =>
        db.GetCollection<CausalMemoryEdge>(EdgesCollection)
            .DeleteMany(x => x.ScopeId == ScopeOf(scopeId));

    internal static void ClearAllLocked(LiteDatabase db) =>
        db.GetCollection<CausalMemoryEdge>(EdgesCollection).DeleteAll();

    internal static void RebuildScopeLocked(LiteDatabase db, string? scopeId)
    {
        var scope = ScopeOf(scopeId);
        RemoveScopeLocked(db, scope);
        var semantic = db.GetCollection<SemanticMemoryRecord>(MemoryStore.SemanticCollection);
        var records = scope == TemporalGraph.TemporalMemoryGraphStorage.GlobalScope
            ? semantic.Find(x => x.ConversationId == null).OrderBy(x => x.CreatedUtc).ToList()
            : semantic.Find(x => x.ConversationId == scope).OrderBy(x => x.CreatedUtc).ToList();
        foreach (var record in records) ProjectLocked(db, record);
    }

    internal static CausalMemoryGraphSnapshot? DescribeLocked(LiteDatabase db, ObjectId id)
    {
        var record = db.GetCollection<SemanticMemoryRecord>(MemoryStore.SemanticCollection).FindById(id);
        if (record is null) return null;
        var edges = db.GetCollection<CausalMemoryEdge>(EdgesCollection);
        var outgoing = edges.Find(x => x.FromMemoryId == id).ToList();
        var incoming = edges.Find(x => x.ToMemoryId == id).ToList();
        static IReadOnlyList<string> Ids(IEnumerable<ObjectId> ids) => ids.Distinct().Select(x => x.ToString()).ToList();
        return new CausalMemoryGraphSnapshot(
            id.ToString(),
            Ids(outgoing.Where(x => x.Kind == CausalMemoryRelationKind.DerivedFrom).Select(x => x.ToMemoryId)),
            Ids(incoming.Where(x => x.Kind == CausalMemoryRelationKind.DerivedFrom).Select(x => x.FromMemoryId)),
            Ids(outgoing.Where(x => x.Kind == CausalMemoryRelationKind.Supports).Select(x => x.ToMemoryId)
                .Concat(incoming.Where(x => x.Kind == CausalMemoryRelationKind.Supports).Select(x => x.FromMemoryId))),
            Ids(outgoing.Where(x => x.Kind == CausalMemoryRelationKind.Conflicts).Select(x => x.ToMemoryId)
                .Concat(incoming.Where(x => x.Kind == CausalMemoryRelationKind.Conflicts).Select(x => x.FromMemoryId))),
            Ids(outgoing.Where(x => x.Kind == CausalMemoryRelationKind.Supersedes).Select(x => x.ToMemoryId)),
            record.LifecycleState, record.IsFrozen, record.InvalidationReason);
    }

    internal static string ScopeOf(string? scope) =>
        string.IsNullOrWhiteSpace(scope) ? TemporalGraph.TemporalMemoryGraphStorage.GlobalScope : scope.Trim();

    private static void AddEdgeIfSameScope(
        ILiteCollection<SemanticMemoryRecord> semantic,
        ILiteCollection<CausalMemoryEdge> edges,
        string scope,
        ObjectId from,
        ObjectId to,
        CausalMemoryRelationKind kind,
        double confidence,
        DateTime createdUtc)
    {
        var fromMemory = semantic.FindById(from);
        var toMemory = semantic.FindById(to);
        if (fromMemory is null || toMemory is null) return;
        if (!string.Equals(ScopeOf(fromMemory.ConversationId), scope, StringComparison.Ordinal)
            || !string.Equals(ScopeOf(toMemory.ConversationId), scope, StringComparison.Ordinal)) return;

        var key = $"{scope}|{from}|{to}|{(int)kind}";
        var existing = edges.FindOne(x => x.IdentityKey == key);
        var edge = existing ?? new CausalMemoryEdge { IdentityKey = key };
        edge.ScopeId = scope;
        edge.FromMemoryId = from;
        edge.ToMemoryId = to;
        edge.Kind = kind;
        edge.Confidence = Math.Clamp(confidence, 0d, 1d);
        edge.CreatedUtc = createdUtc;
        edges.Upsert(edge);
    }

    private static string ReferenceHash(SemanticMemoryRecord record)
    {
        var refs = string.Join("|", new[]
        {
            record.OriginSessionId,
            record.SourceTurnId,
            record.SourceMessageId?.ToString(),
            record.SourceUrl,
            record.SourceTraceId,
            record.SourceArtifactId,
        }.Where(static x => !string.IsNullOrWhiteSpace(x)));
        if (refs.Length == 0) refs = "memory:" + record.Id;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(refs))).ToLowerInvariant();
    }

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

    private static void AddTag(SemanticMemoryRecord record, string tag)
    {
        if (!record.Tags.Any(x => string.Equals(x, tag, StringComparison.OrdinalIgnoreCase)))
            record.Tags.Add(tag);
    }

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];
}
