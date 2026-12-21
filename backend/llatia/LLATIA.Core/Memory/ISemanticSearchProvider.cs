
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Memory;

public sealed record ScoredMemory(SemanticMemoryRecord Memory, double Similarity);

public interface ISemanticSearchProvider
{
    Task<IReadOnlyList<ScoredMemory>> SearchAsync(
        float[] queryVector,
        string embeddingModelId,
        string? conversationId,
        int topN,
        bool includeGlobal = true,
        CancellationToken cancellationToken = default);
}
