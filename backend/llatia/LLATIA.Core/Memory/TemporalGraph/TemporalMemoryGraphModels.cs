
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using LiteDB;
using LLATIA.Core.Memory.MemoryGraph;

namespace LLATIA.Core.Memory.TemporalGraph;

public enum TemporalMemoryRelationKind
{
    Supports = 0,
    Conflicts = 1,
    Supersedes = 2,
}

public sealed class TemporalMemoryNode
{
    public ObjectId Id { get; set; } = ObjectId.NewObjectId();
    public string ScopeId { get; set; } = string.Empty;
    public string IdentityKey { get; set; } = string.Empty;
    public string CanonicalKey { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public List<string> Terms { get; set; } = new();
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

public sealed class TemporalMemoryAssertionEdge
{
    public ObjectId Id { get; set; } = ObjectId.NewObjectId();
    public string ScopeId { get; set; } = string.Empty;
    public string ProjectionKey { get; set; } = string.Empty;
    public ObjectId SubjectNodeId { get; set; } = ObjectId.Empty;
    public ObjectId ObjectNodeId { get; set; } = ObjectId.Empty;
    public string SubjectKey { get; set; } = string.Empty;
    public string Predicate { get; set; } = string.Empty;
    public string PredicateKey { get; set; } = string.Empty;
    public string ObjectKey { get; set; } = string.Empty;
    public List<string> Terms { get; set; } = new();
    public ObjectId SourceMemoryId { get; set; } = ObjectId.Empty;
    public string TemporalType { get; set; } = "stable";
    public DateTime? ValidFromUtc { get; set; }
    public DateTime? ValidToUtc { get; set; }
    public double Confidence { get; set; } = 1d;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

public sealed class TemporalMemoryEvidenceEdge
{
    public ObjectId Id { get; set; } = ObjectId.NewObjectId();
    public string ScopeId { get; set; } = string.Empty;
    public string IdentityKey { get; set; } = string.Empty;
    public ObjectId FromMemoryId { get; set; } = ObjectId.Empty;
    public ObjectId ToMemoryId { get; set; } = ObjectId.Empty;
    public TemporalMemoryRelationKind Kind { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

public sealed record TemporalGraphSearchRequest
{
    public required string Query { get; init; }
    public string? ScopeId { get; init; }
    public bool IncludeGlobalMemory { get; init; }
    public int MaxResults { get; init; } = 24;
    public int CandidateCap { get; init; } = 500;
    public DateTime? AsOfUtc { get; init; }
    public bool IncludeExpired { get; init; }
}

public sealed record TemporalGraphHit(
    SemanticMemoryRecord Memory,
    double Score,
    int Hops,
    IReadOnlyList<TemporalMemoryRelationKind> Relations);

public sealed record TemporalMemoryGraphSnapshot(
    IReadOnlyList<TemporalMemoryNode> Nodes,
    IReadOnlyList<TemporalMemoryAssertionEdge> Assertions,
    IReadOnlyList<TemporalMemoryEvidenceEdge> EvidenceEdges);

public interface ITemporalMemoryGraph
{
    Task<IReadOnlyList<TemporalGraphHit>> SearchAsync(
        TemporalGraphSearchRequest request,
        CancellationToken cancellationToken = default);

    Task<TemporalMemoryGraphSnapshot> GetSnapshotAsync(
        string scopeId,
        CancellationToken cancellationToken = default);

    Task RebuildScopeAsync(string scopeId, CancellationToken cancellationToken = default);
}

public static class TemporalMemoryValidity
{
    public static bool IsActiveAt(SemanticMemoryRecord record, DateTime asOfUtc)
    {
        var asOf = AsUtc(asOfUtc);
        var temporalType = record.TemporalType?.Trim().ToLowerInvariant();
        var until = Earliest(record.ValidToUtc, record.ExpiresUtc, record.SupersededUtc);

        if (temporalType is "historical" or "future_event")
            return until is null || asOf < AsUtc(until.Value);

        if (record.ValidFromUtc is { } from && asOf < AsUtc(from)) return false;
        if (until is { } to && asOf >= AsUtc(to)) return false;
        return true;
    }

    private static DateTime? Earliest(params DateTime?[] values)
    {
        DateTime? earliest = null;
        foreach (var value in values)
        {
            if (value is null) continue;
            var utc = AsUtc(value.Value);
            if (earliest is null || utc < earliest.Value) earliest = utc;
        }
        return earliest;
    }

    internal static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}

internal static class TemporalMemoryGraphStorage
{
    internal const string NodesCollection = "temporal_memory_nodes";
    internal const string AssertionsCollection = "temporal_memory_assertions";
    internal const string EvidenceCollection = "temporal_memory_evidence";
    internal const string GlobalScope = "__llatia_global_memory__";

    internal static void EnsureIndexes(LiteDatabase db)
    {
        var nodes = db.GetCollection<TemporalMemoryNode>(NodesCollection);
        nodes.EnsureIndex(x => x.IdentityKey, unique: true);
        nodes.EnsureIndex(x => x.ScopeId);
        nodes.EnsureIndex(x => x.Terms);

        var assertions = db.GetCollection<TemporalMemoryAssertionEdge>(AssertionsCollection);
        assertions.EnsureIndex(x => x.ProjectionKey, unique: true);
        assertions.EnsureIndex(x => x.ScopeId);
        assertions.EnsureIndex(x => x.SourceMemoryId);
        assertions.EnsureIndex(x => x.SubjectKey);
        assertions.EnsureIndex(x => x.PredicateKey);
        assertions.EnsureIndex(x => x.Terms);

        var evidence = db.GetCollection<TemporalMemoryEvidenceEdge>(EvidenceCollection);
        evidence.EnsureIndex(x => x.IdentityKey, unique: true);
        evidence.EnsureIndex(x => x.ScopeId);
        evidence.EnsureIndex(x => x.FromMemoryId);
        evidence.EnsureIndex(x => x.ToMemoryId);
        evidence.EnsureIndex(x => x.Kind);
    }

    internal static bool HasProjection(SemanticMemoryRecord record) =>
        !string.IsNullOrWhiteSpace(record.TemporalSubject)
        && !string.IsNullOrWhiteSpace(record.TemporalPredicate)
        && !string.IsNullOrWhiteSpace(record.TemporalValue);

    internal static void ProjectLocked(LiteDatabase db, SemanticMemoryRecord record)
    {
        var scope = ScopeOf(record.ConversationId);
        RemoveMemoryLocked(db, record.Id, pruneNodes: false);

        if (!HasProjection(record)
            || record.Layer == MemoryLayer.Working
            || record.Visibility == MemoryVisibility.Internal
            || record.Trust == MemoryTrust.Untrusted
            || record.LifecycleState == MemoryLifecycleState.Invalidated
            || record.Sensitivity >= MemorySensitivity.Sensitive)
        {
            PruneNodesLocked(db, scope);
            return;
        }

        var subjectLabel = Clip(record.TemporalSubject!, 256);
        var predicate = Clip(record.TemporalPredicate!, 128);
        var objectLabel = Clip(record.TemporalValue!, 512);
        var subjectKey = Normalize(subjectLabel);
        var predicateKey = Normalize(predicate.Replace('_', ' ').Replace('-', ' '));
        var objectKey = Normalize(objectLabel);
        if (subjectKey.Length == 0 || predicateKey.Length == 0 || objectKey.Length == 0)
        {
            PruneNodesLocked(db, scope);
            return;
        }

        var subject = GetOrCreateNodeLocked(db, scope, subjectKey, subjectLabel, record.CreatedUtc);
        var @object = GetOrCreateNodeLocked(db, scope, objectKey, objectLabel, record.CreatedUtc);
        var assertions = db.GetCollection<TemporalMemoryAssertionEdge>(AssertionsCollection);
        var semantic = db.GetCollection<SemanticMemoryRecord>(MemoryStore.SemanticCollection);
        var existing = assertions.Query()
            .Where(x => x.ScopeId == scope && x.SubjectKey == subjectKey && x.PredicateKey == predicateKey)
            .OrderByDescending(x => x.CreatedUtc)
            .Limit(64)
            .ToList();

        var assertion = new TemporalMemoryAssertionEdge
        {
            ScopeId = scope,
            ProjectionKey = ProjectionKey(scope, record.Id),
            SubjectNodeId = subject.Id,
            ObjectNodeId = @object.Id,
            SubjectKey = subjectKey,
            Predicate = predicate,
            PredicateKey = predicateKey,
            ObjectKey = objectKey,
            Terms = MemoryText.ExtractTerms(subjectLabel + " " + predicate + " " + objectLabel),
            SourceMemoryId = record.Id,
            TemporalType = NormalizeTemporalType(record.TemporalType),
            ValidFromUtc = record.ValidFromUtc,
            ValidToUtc = record.ValidToUtc,
            Confidence = Math.Clamp(record.Confidence, 0d, 1d),
            CreatedUtc = record.CreatedUtc,
        };
        assertions.Upsert(assertion);

        string? conflictGroup = null;
        var transition = TemporalMemoryValidity.AsUtc(record.ValidFromUtc ?? record.CreatedUtc);
        foreach (var priorEdge in existing)
        {
            if (priorEdge.SourceMemoryId == record.Id) continue;
            var prior = semantic.FindById(priorEdge.SourceMemoryId);
            if (prior is null)
            {
                RemoveMemoryLocked(db, priorEdge.SourceMemoryId, pruneNodes: false);
                continue;
            }

            var sameValue = string.Equals(priorEdge.ObjectKey, objectKey, StringComparison.Ordinal);
            AddEvidenceLocked(
                db,
                scope,
                record.Id,
                prior.Id,
                sameValue ? TemporalMemoryRelationKind.Supports : TemporalMemoryRelationKind.Conflicts,
                record.CreatedUtc);

            if (!sameValue)
            {
                conflictGroup ??= ConflictGroup(scope, subjectKey, predicateKey);
                prior.ConflictGroupId = conflictGroup;
                record.ConflictGroupId = conflictGroup;
            }

            if (!IsNewer(record, priorEdge)) continue;
            if (!sameValue && !(IsStateful(assertion.TemporalType) && IsStateful(priorEdge.TemporalType)))
                continue;

            AddEvidenceLocked(
                db,
                scope,
                record.Id,
                prior.Id,
                TemporalMemoryRelationKind.Supersedes,
                record.CreatedUtc);
            ClosePrior(
                prior,
                transition,
                record.Id,
                sameValue ? "graph:corroborated" : "graph:superseded");
            priorEdge.ValidToUtc = Earlier(priorEdge.ValidToUtc, transition);
            assertions.Update(priorEdge);
            semantic.Update(prior);
        }

        if (conflictGroup is not null) semantic.Update(record);
        PruneNodesLocked(db, scope);
    }

    internal static void RemoveMemoryLocked(
        LiteDatabase db,
        ObjectId memoryId,
        bool pruneNodes = true,
        bool restoreSuperseded = false)
    {
        var assertions = db.GetCollection<TemporalMemoryAssertionEdge>(AssertionsCollection);
        var scopes = assertions.Find(x => x.SourceMemoryId == memoryId)
            .Select(x => x.ScopeId)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        assertions.DeleteMany(x => x.SourceMemoryId == memoryId);
        var evidence = db.GetCollection<TemporalMemoryEvidenceEdge>(EvidenceCollection);
        var outgoing = evidence.Find(x => x.FromMemoryId == memoryId).ToList();
        var affected = outgoing.Select(x => x.ToMemoryId)
            .Concat(evidence.Find(x => x.ToMemoryId == memoryId).Select(x => x.FromMemoryId))
            .Distinct()
            .ToList();
        evidence.DeleteMany(x => x.FromMemoryId == memoryId || x.ToMemoryId == memoryId);

        var semantic = db.GetCollection<SemanticMemoryRecord>(MemoryStore.SemanticCollection);
        foreach (var targetId in affected)
        {
            var target = semantic.FindById(targetId);
            if (target is null) continue;

            if (restoreSuperseded)
            {
                var removedSupersede = outgoing
                    .Where(x => x.ToMemoryId == targetId && x.Kind == TemporalMemoryRelationKind.Supersedes)
                    .OrderBy(x => x.CreatedUtc)
                    .FirstOrDefault();
                if (removedSupersede is not null)
                {
                    var remaining = evidence.Find(x =>
                            x.ToMemoryId == targetId && x.Kind == TemporalMemoryRelationKind.Supersedes)
                        .OrderBy(x => x.CreatedUtc)
                        .FirstOrDefault();
                    if (remaining is null)
                    {
                        target.SupersededUtc = null;
                        target.SupersededByMemoryId = null;
                        target.Tags.RemoveAll(static tag =>
                            tag.Equals("graph:superseded", StringComparison.OrdinalIgnoreCase)
                            || tag.Equals("graph:corroborated", StringComparison.OrdinalIgnoreCase));
                    }
                    else
                    {
                        target.SupersededUtc = remaining.CreatedUtc;
                        target.SupersededByMemoryId = remaining.FromMemoryId.ToString();
                    }
                }
            }

            var stillConflicted = evidence.Exists(x =>
                x.Kind == TemporalMemoryRelationKind.Conflicts
                && (x.FromMemoryId == targetId || x.ToMemoryId == targetId));
            if (!stillConflicted) target.ConflictGroupId = null;
            semantic.Update(target);
        }
        if (pruneNodes)
            foreach (var scope in scopes) PruneNodesLocked(db, scope);
    }

    internal static void RemoveScopeLocked(LiteDatabase db, string? scopeId)
    {
        var scope = ScopeOf(scopeId);
        db.GetCollection<TemporalMemoryEvidenceEdge>(EvidenceCollection).DeleteMany(x => x.ScopeId == scope);
        db.GetCollection<TemporalMemoryAssertionEdge>(AssertionsCollection).DeleteMany(x => x.ScopeId == scope);
        db.GetCollection<TemporalMemoryNode>(NodesCollection).DeleteMany(x => x.ScopeId == scope);
    }

    internal static void ClearAllLocked(LiteDatabase db)
    {
        db.GetCollection<TemporalMemoryEvidenceEdge>(EvidenceCollection).DeleteAll();
        db.GetCollection<TemporalMemoryAssertionEdge>(AssertionsCollection).DeleteAll();
        db.GetCollection<TemporalMemoryNode>(NodesCollection).DeleteAll();
    }

    internal static int RebuildScopeLocked(LiteDatabase db, string? scopeId)
    {
        var scope = ScopeOf(scopeId);
        RemoveScopeLocked(db, scope);
        var semantic = db.GetCollection<SemanticMemoryRecord>(MemoryStore.SemanticCollection);
        var records = scope == GlobalScope
            ? semantic.Query().Where(x => x.ConversationId == null).OrderBy(x => x.CreatedUtc).ToList()
            : semantic.Query().Where(x => x.ConversationId == scope).OrderBy(x => x.CreatedUtc).ToList();

        foreach (var record in records)
        {
            record.SupersededUtc = null;
            record.SupersededByMemoryId = null;
            record.Tags.RemoveAll(static tag =>
                tag.Equals("graph:superseded", StringComparison.OrdinalIgnoreCase)
                || tag.Equals("graph:corroborated", StringComparison.OrdinalIgnoreCase));
            if (record.ConflictGroupId?.StartsWith("graph:", StringComparison.Ordinal) == true)
                record.ConflictGroupId = null;
            semantic.Update(record);
        }
        foreach (var record in records) ProjectLocked(db, record);
        return records.Count;
    }

    internal static string ScopeOf(string? scopeId) =>
        string.IsNullOrWhiteSpace(scopeId) ? GlobalScope : scopeId.Trim();

    private static TemporalMemoryNode GetOrCreateNodeLocked(
        LiteDatabase db,
        string scope,
        string canonical,
        string label,
        DateTime createdUtc)
    {
        var nodes = db.GetCollection<TemporalMemoryNode>(NodesCollection);
        var identity = scope + "\u001f" + canonical;
        var node = nodes.FindOne(x => x.IdentityKey == identity);
        if (node is null)
        {
            node = new TemporalMemoryNode
            {
                ScopeId = scope,
                IdentityKey = identity,
                CanonicalKey = canonical,
                Label = label,
                Terms = MemoryText.ExtractTerms(label),
                CreatedUtc = createdUtc,
                UpdatedUtc = createdUtc,
            };
            nodes.Insert(node);
            return node;
        }

        node.Label = label;
        node.Terms = MemoryText.ExtractTerms(label);
        node.UpdatedUtc = createdUtc;
        nodes.Update(node);
        return node;
    }

    private static void AddEvidenceLocked(
        LiteDatabase db,
        string scope,
        ObjectId from,
        ObjectId to,
        TemporalMemoryRelationKind kind,
        DateTime createdUtc)
    {
        if (from == to) return;
        var identity = string.Join("\u001f", scope, kind.ToString(), from.ToString(), to.ToString());
        db.GetCollection<TemporalMemoryEvidenceEdge>(EvidenceCollection).Upsert(new TemporalMemoryEvidenceEdge
        {
            ScopeId = scope,
            IdentityKey = identity,
            FromMemoryId = from,
            ToMemoryId = to,
            Kind = kind,
            CreatedUtc = createdUtc,
        });
    }

    private static void ClosePrior(
        SemanticMemoryRecord prior,
        DateTime transitionUtc,
        ObjectId supersededBy,
        string tag)
    {
        if (prior.SupersededUtc is null
            || TemporalMemoryValidity.AsUtc(prior.SupersededUtc.Value) > transitionUtc)
        {
            prior.SupersededUtc = transitionUtc;
            prior.SupersededByMemoryId = supersededBy.ToString();
        }
        if (!prior.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)) prior.Tags.Add(tag);
    }

    private static DateTime? Earlier(DateTime? current, DateTime candidate) =>
        current is null || TemporalMemoryValidity.AsUtc(current.Value) > candidate
            ? candidate
            : current;

    private static bool IsNewer(SemanticMemoryRecord record, TemporalMemoryAssertionEdge prior)
    {
        var currentStart = TemporalMemoryValidity.AsUtc(record.ValidFromUtc ?? record.CreatedUtc);
        var priorStart = TemporalMemoryValidity.AsUtc(prior.ValidFromUtc ?? prior.CreatedUtc);
        return currentStart >= priorStart;
    }

    private static bool IsStateful(string? temporalType) =>
        NormalizeTemporalType(temporalType) is "stable" or "current_state" or "expires";

    private static string NormalizeTemporalType(string? temporalType) =>
        temporalType?.Trim().ToLowerInvariant() switch
        {
            "current_state" => "current_state",
            "future_event" => "future_event",
            "historical" => "historical",
            "expires" => "expires",
            _ => "stable",
        };

    private static string ProjectionKey(string scope, ObjectId memoryId) =>
        scope + "\u001f" + memoryId;

    private static string ConflictGroup(string scope, string subject, string predicate)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(scope + "\u001f" + subject + "\u001f" + predicate));
        return "graph:" + Convert.ToHexString(bytes.AsSpan(0, 8)).ToLowerInvariant();
    }

    private static string Normalize(string value)
    {
        var pieces = value.Trim().ToLowerInvariant()
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return Clip(string.Join(' ', pieces), 512);
    }

    private static string Clip(string value, int max) =>
        value.Length <= max ? value : value[..max];

    private static void PruneNodesLocked(LiteDatabase db, string scope)
    {
        var assertions = db.GetCollection<TemporalMemoryAssertionEdge>(AssertionsCollection)
            .Find(x => x.ScopeId == scope)
            .ToList();
        var used = new HashSet<ObjectId>();
        foreach (var edge in assertions)
        {
            used.Add(edge.SubjectNodeId);
            used.Add(edge.ObjectNodeId);
        }

        var nodes = db.GetCollection<TemporalMemoryNode>(NodesCollection);
        foreach (var node in nodes.Find(x => x.ScopeId == scope).ToList())
            if (!used.Contains(node.Id)) nodes.Delete(node.Id);
    }
}
