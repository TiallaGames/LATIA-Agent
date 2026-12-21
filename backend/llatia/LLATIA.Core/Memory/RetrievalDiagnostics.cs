
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Memory;

public sealed record RetrievalStageSnapshot(
    int LexicalCount,
    int VectorCount,
    int GraphCount,
    int FusedCount,
    int FeedbackBoosted,
    int FeedbackDownranked,
    int FeedbackHidden,
    bool RerankApplied,
    int RerankMoved);

public sealed record RetrievalCandidateSnapshot(
    string Id,
    double Score,
    int Rank,
    bool InLexical,
    bool InVector,
    bool InGraph);

public sealed record RetrievalDiagnosticsResult(
    IReadOnlyList<MemoryHit> Hits,
    IReadOnlyList<RetrievalCandidateSnapshot> Candidates,
    RetrievalStageSnapshot Stages,
    long DurationMs);

public interface IRetrievalDiagnostics
{
    Task<RetrievalDiagnosticsResult> RetrieveWithDiagnosticsAsync(RagQuery query, CancellationToken cancellationToken = default);
}
