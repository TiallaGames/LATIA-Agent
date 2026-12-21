
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Memory;

public sealed class BruteForceSemanticSearchProvider : ISemanticSearchProvider
{
    private readonly MemoryStore _store;

    public int ScanCap { get; init; } = 5000;

    public BruteForceSemanticSearchProvider(MemoryStore store)
        => _store = store ?? throw new ArgumentNullException(nameof(store));

    public async Task<IReadOnlyList<ScoredMemory>> SearchAsync(
        float[] queryVector, string embeddingModelId, string? conversationId, int topN,
        bool includeGlobal = true,
        CancellationToken cancellationToken = default)
    {
        if (queryVector is not { Length: > 0 } || topN <= 0 || string.IsNullOrEmpty(embeddingModelId))
            return Array.Empty<ScoredMemory>();

        var scoped = await _store
            .GetSemanticForScopeAsync(conversationId, ScanCap, cancellationToken, includeGlobal)
            .ConfigureAwait(false);
        if (scoped.Count == 0) return Array.Empty<ScoredMemory>();

        var scored = new List<ScoredMemory>(scoped.Count);
        foreach (var r in scoped)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (r.Embedding is not { Length: > 0 }) continue;
            if (!string.Equals(r.EmbeddingModelId, embeddingModelId, StringComparison.Ordinal)) continue;
            scored.Add(new ScoredMemory(r, VectorMath.Cosine(queryVector, r.Embedding)));
        }

        scored.Sort(static (a, b) => b.Similarity.CompareTo(a.Similarity));
        return scored.Count <= topN ? scored : scored.GetRange(0, topN);
    }
}
