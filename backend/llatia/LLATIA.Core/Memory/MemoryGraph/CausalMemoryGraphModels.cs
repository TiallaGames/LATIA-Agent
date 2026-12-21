using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;

namespace LLATIA.Core.Memory.MemoryGraph;

public enum MemoryEpistemicKind
{
    Unknown = 0,
    ExplicitUserFact = 1,
    ModelInference = 2,
    ExternalEvidence = 3,
}

public enum MemorySensitivity
{
    Normal = 0,
    Personal = 1,
    Sensitive = 2,
    SecretBlocked = 3,
}

public enum MemoryLifecycleState
{
    Active = 0,
    Degraded = 1,
    Invalidated = 2,
}

public enum CausalMemoryRelationKind
{
    DerivedFrom = 0,
    Supports = 1,
    Conflicts = 2,
    Supersedes = 3,
}

public sealed class CausalMemoryEdge
{
    public ObjectId Id { get; set; } = ObjectId.NewObjectId();
    public string IdentityKey { get; set; } = string.Empty;
    public string ScopeId { get; set; } = string.Empty;
    public ObjectId FromMemoryId { get; set; } = ObjectId.Empty;
    public ObjectId ToMemoryId { get; set; } = ObjectId.Empty;
    public CausalMemoryRelationKind Kind { get; set; }
    public double Confidence { get; set; } = 1d;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

public sealed record MemoryEvidenceCitation
{
    public required string MemoryId { get; init; }
    public string Scope { get; init; } = "global";
    public string SourceKind { get; init; } = "UnknownLegacy";
    public string? SourceId { get; init; }
    public string? SourceHash { get; init; }
    public double Confidence { get; init; } = 1d;
    public bool IsModelInference { get; init; }
    public bool HasConflict { get; init; }

    public string RenderForPrompt()
    {
        static string Short(string? value) => string.IsNullOrWhiteSpace(value)
            ? "?"
            : value!.Length <= 12 ? value : value[..12];

        return $"memory:{Short(MemoryId)}; source:{SourceKind}/{Short(SourceId)}; "
             + $"hash:{Short(SourceHash)}; confidence:{Math.Clamp(Confidence, 0d, 1d):0.00}"
             + (IsModelInference ? "; inference" : "; fact")
             + (HasConflict ? "; conflict" : string.Empty);
    }
}

public sealed record CausalMemoryGraphSnapshot(
    string MemoryId,
    IReadOnlyList<string> ParentMemoryIds,
    IReadOnlyList<string> DerivedMemoryIds,
    IReadOnlyList<string> SupportingMemoryIds,
    IReadOnlyList<string> ConflictingMemoryIds,
    IReadOnlyList<string> SupersededMemoryIds,
    MemoryLifecycleState State,
    bool IsFrozen,
    string? InvalidationReason)
{
    public int RelationshipCount => ParentMemoryIds.Count + DerivedMemoryIds.Count
                                  + SupportingMemoryIds.Count + ConflictingMemoryIds.Count
                                  + SupersededMemoryIds.Count;
}

public sealed record CausalMemorySearchRequest
{
    public required string Query { get; init; }
    public string? ScopeId { get; init; }
    public bool IncludeGlobalMemory { get; init; } = true;
    public int MaxResults { get; init; } = 24;
    public int CandidateCap { get; init; } = 500;
    public int MaxHops { get; init; } = 2;
}

public interface ICausalMemoryGraph
{
    Task<IReadOnlyList<SemanticMemoryRecord>> SearchAsync(
        CausalMemorySearchRequest request,
        CancellationToken cancellationToken = default);

    Task<CausalMemoryGraphSnapshot?> DescribeAsync(
        string memoryId,
        CancellationToken cancellationToken = default);

    Task<bool> SetFrozenAsync(
        string memoryId,
        bool frozen,
        CancellationToken cancellationToken = default);

    Task<int> MergeConflictGroupAsync(
        string canonicalMemoryId,
        CancellationToken cancellationToken = default);

    Task<int> RetractSourceAsync(
        MemorySourceKind kind,
        string? sourceId,
        string? sourceHash,
        CancellationToken cancellationToken = default);
}
