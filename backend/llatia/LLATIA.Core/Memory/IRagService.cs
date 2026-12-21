
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Memory.Feedback;
using LLATIA.Core.Memory.MemoryGraph;

namespace LLATIA.Core.Memory;

public sealed record RagQuery
{
    public required string Prompt { get; init; }

    public string? ConversationId { get; init; }

    public string? MemoryScopeId { get; init; }

    public bool IncludeGlobalMemory { get; init; } = true;

    public int MaxResults { get; init; } = 6;

    public double MinScore { get; init; } = 0d;

    public double MinSemanticSimilarity { get; init; } = 0.35d;

    public int CandidateCap { get; init; } = 200;


    public IReadOnlyList<MemoryLayer>? Layers { get; init; }

    public bool IncludeWorking { get; init; }

    public bool IncludeExpired { get; init; }

    public System.DateTime? AsOfUtc { get; init; }

    public bool IncludeFeedbackHidden { get; init; }
}

public sealed record MemoryHit
{
    public required string Content { get; init; }
    public required SemanticMemoryKind Kind { get; init; }
    public string? Key { get; init; }
    public double Score { get; init; }

    public string? MemoryId { get; init; }

    public FeedbackSummary? Feedback { get; init; }

    public string? Layer { get; init; }

    public MemoryProvenanceSummary? Provenance { get; init; }

    public MemoryEvidenceCitation? Citation { get; init; }
}

public interface IRagService
{
    Task<IReadOnlyList<MemoryHit>> RetrieveAsync(RagQuery query, CancellationToken cancellationToken = default);
}


public sealed record RankedMemory(SemanticMemoryRecord Memory, double Score);

public interface IMemoryRanker
{
    Task<IReadOnlyList<RankedMemory>> RankAsync(
        string queryText,
        IReadOnlyList<string> queryTerms,
        IReadOnlyList<SemanticMemoryRecord> candidates,
        CancellationToken cancellationToken = default);
}
