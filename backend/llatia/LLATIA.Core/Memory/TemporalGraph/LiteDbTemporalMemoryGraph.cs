
using System;
using System.Collections.Generic;
using System.Linq;
using LLATIA.Core.Events;
using LiteDB;

namespace LLATIA.Core.Memory.TemporalGraph;

public sealed class LiteDbTemporalMemoryGraph : ITemporalMemoryGraph
{
    private readonly MemoryStore _store;
    private readonly IDomainEventBus? _bus;

    public LiteDbTemporalMemoryGraph(MemoryStore store, IDomainEventBus? bus = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _bus = bus;
    }

    public Task<IReadOnlyList<TemporalGraphHit>> SearchAsync(
        TemporalGraphSearchRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var terms = MemoryText.ExtractTerms(request.Query);
        if (terms.Count == 0 || request.MaxResults <= 0)
            return Task.FromResult<IReadOnlyList<TemporalGraphHit>>(Array.Empty<TemporalGraphHit>());

        var termSet = new HashSet<string>(terms, StringComparer.Ordinal);
        var primaryScope = TemporalMemoryGraphStorage.ScopeOf(request.ScopeId);
        var scopes = new HashSet<string>(StringComparer.Ordinal) { primaryScope };
        if (request.IncludeGlobalMemory) scopes.Add(TemporalMemoryGraphStorage.GlobalScope);
        var candidateCap = Math.Clamp(request.CandidateCap, 16, 5_000);
        var maxResults = Math.Clamp(request.MaxResults, 1, 100);
        var asOf = TemporalMemoryValidity.AsUtc(request.AsOfUtc ?? DateTime.UtcNow);

        return _store.ReadAsync<IReadOnlyList<TemporalGraphHit>>(db =>
        {
            var nodes = db.GetCollection<TemporalMemoryNode>(TemporalMemoryGraphStorage.NodesCollection)
                .Query()
                .Where(x => scopes.Contains(x.ScopeId))
                .Limit(candidateCap * 4)
                .ToList();
            var matchingNodeIds = new HashSet<ObjectId>();
            var nodeMatchScores = new Dictionary<ObjectId, double>();
            foreach (var node in nodes)
            {
                var overlap = node.Terms.Count(termSet.Contains);
                if (overlap == 0) continue;
                matchingNodeIds.Add(node.Id);
                nodeMatchScores[node.Id] = (double)overlap / Math.Max(1, terms.Count);
            }

            var assertions = db.GetCollection<TemporalMemoryAssertionEdge>(TemporalMemoryGraphStorage.AssertionsCollection)
                .Query()
                .Where(x => scopes.Contains(x.ScopeId))
                .OrderByDescending(x => x.CreatedUtc)
                .Limit(candidateCap * 8)
                .ToList();
            var candidates = new Dictionary<ObjectId, Candidate>();
            var directIds = new HashSet<ObjectId>();
            var connectedNodes = new HashSet<ObjectId>();

            foreach (var edge in assertions)
            {
                var termOverlap = edge.Terms.Count(termSet.Contains);
                var subjectMatch = matchingNodeIds.Contains(edge.SubjectNodeId);
                var objectMatch = matchingNodeIds.Contains(edge.ObjectNodeId);
                if (!subjectMatch && !objectMatch && termOverlap == 0) continue;

                var score = 1d + (double)termOverlap / Math.Max(1, terms.Count);
                if (subjectMatch) score += nodeMatchScores.GetValueOrDefault(edge.SubjectNodeId);
                if (objectMatch) score += nodeMatchScores.GetValueOrDefault(edge.ObjectNodeId);
                AddCandidate(candidates, edge.SourceMemoryId, score, hops: 0, relation: null);
                directIds.Add(edge.SourceMemoryId);
                connectedNodes.Add(edge.SubjectNodeId);
                connectedNodes.Add(edge.ObjectNodeId);
            }

            foreach (var edge in assertions)
            {
                if (directIds.Contains(edge.SourceMemoryId)) continue;
                if (!connectedNodes.Contains(edge.SubjectNodeId) && !connectedNodes.Contains(edge.ObjectNodeId))
                    continue;
                AddCandidate(candidates, edge.SourceMemoryId, 0.6d, hops: 1, relation: null);
            }

            var evidence = db.GetCollection<TemporalMemoryEvidenceEdge>(TemporalMemoryGraphStorage.EvidenceCollection)
                .Query()
                .Where(x => scopes.Contains(x.ScopeId))
                .Limit(candidateCap * 8)
                .ToList();
            var seededIds = new HashSet<ObjectId>(candidates.Keys);
            foreach (var edge in evidence)
            {
                if (seededIds.Contains(edge.FromMemoryId))
                {
                    AddCandidate(candidates, edge.ToMemoryId, RelationScore(edge.Kind), 1, edge.Kind);
                }
                if (seededIds.Contains(edge.ToMemoryId))
                {
                    var reverseScore = edge.Kind == TemporalMemoryRelationKind.Supersedes ? 0.9d : RelationScore(edge.Kind);
                    AddCandidate(candidates, edge.FromMemoryId, reverseScore, 1, edge.Kind);
                }
            }

            var semantic = db.GetCollection<SemanticMemoryRecord>(MemoryStore.SemanticCollection);
            var hits = new List<TemporalGraphHit>(Math.Min(maxResults, candidates.Count));
            foreach (var candidate in candidates.Values.OrderByDescending(x => x.Score).ThenBy(x => x.Hops))
            {
                var memory = semantic.FindById(candidate.MemoryId);
                if (memory is null) continue;
                var memoryScope = TemporalMemoryGraphStorage.ScopeOf(memory.ConversationId);
                if (!scopes.Contains(memoryScope)) continue;
                if (!request.IncludeExpired)
                {
                    if (memory.Visibility == MemoryVisibility.Internal) continue;
                    if (!TemporalMemoryValidity.IsActiveAt(memory, asOf)) continue;
                }
                else if (request.AsOfUtc is not null && !TemporalMemoryValidity.IsActiveAt(memory, asOf))
                {
                    continue;
                }

                var currentBoost = TemporalMemoryValidity.IsActiveAt(memory, asOf) ? 0.2d : 0d;
                hits.Add(new TemporalGraphHit(
                    memory,
                    candidate.Score + currentBoost,
                    candidate.Hops,
                    candidate.Relations.OrderBy(x => x).ToArray()));
                if (hits.Count >= maxResults) break;
            }

            return hits;
        }, cancellationToken);
    }

    public Task<TemporalMemoryGraphSnapshot> GetSnapshotAsync(
        string scopeId,
        CancellationToken cancellationToken = default)
    {
        var scope = TemporalMemoryGraphStorage.ScopeOf(scopeId);
        return _store.ReadAsync(db => new TemporalMemoryGraphSnapshot(
            db.GetCollection<TemporalMemoryNode>(TemporalMemoryGraphStorage.NodesCollection)
                .Find(x => x.ScopeId == scope).ToList(),
            db.GetCollection<TemporalMemoryAssertionEdge>(TemporalMemoryGraphStorage.AssertionsCollection)
                .Find(x => x.ScopeId == scope).ToList(),
            db.GetCollection<TemporalMemoryEvidenceEdge>(TemporalMemoryGraphStorage.EvidenceCollection)
                .Find(x => x.ScopeId == scope).ToList()), cancellationToken);
    }

    public async Task RebuildScopeAsync(string scopeId, CancellationToken cancellationToken = default)
    {
        var scope = TemporalMemoryGraphStorage.ScopeOf(scopeId);
        var count = await _store.WriteAsync(
            db => TemporalMemoryGraphStorage.RebuildScopeLocked(db, scope),
            cancellationToken).ConfigureAwait(false);

        try
        {
            _bus?.Publish(new TemporalMemoryGraphRebuiltEvent(count)
            {
                Source = "Memory",
            });
        }
        catch { }
    }

    private static double RelationScore(TemporalMemoryRelationKind kind) => kind switch
    {
        TemporalMemoryRelationKind.Supersedes => 0.8d,
        TemporalMemoryRelationKind.Supports => 0.5d,
        _ => 0.25d,
    };

    private static void AddCandidate(
        Dictionary<ObjectId, Candidate> candidates,
        ObjectId memoryId,
        double score,
        int hops,
        TemporalMemoryRelationKind? relation)
    {
        if (!candidates.TryGetValue(memoryId, out var candidate))
        {
            candidate = new Candidate(memoryId);
            candidates.Add(memoryId, candidate);
        }
        candidate.Score += score;
        candidate.Hops = Math.Min(candidate.Hops, hops);
        if (relation is { } kind) candidate.Relations.Add(kind);
    }

    private sealed class Candidate(ObjectId memoryId)
    {
        public ObjectId MemoryId { get; } = memoryId;
        public double Score { get; set; }
        public int Hops { get; set; } = int.MaxValue;
        public HashSet<TemporalMemoryRelationKind> Relations { get; } = new();
    }
}

public sealed record TemporalMemoryGraphRebuiltEvent(int MemoriesProjected) : DomainEvent
{
    public override string EventName => "TemporalMemoryGraphRebuilt";
    public override string Summary => $"Temporal memory graph rebuilt from {MemoriesProjected} memory row(s)";
}
