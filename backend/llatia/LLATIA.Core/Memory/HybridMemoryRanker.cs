
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Memory;

public static class VectorMath
{
    public static double Cosine(float[]? a, float[]? b)
    {
        if (a is null || b is null || a.Length == 0 || a.Length != b.Length) return 0d;

        double dot = 0d, na = 0d, nb = 0d;
        for (var i = 0; i < a.Length; i++)
        {
            dot += (double)a[i] * b[i];
            na  += (double)a[i] * a[i];
            nb  += (double)b[i] * b[i];
        }
        if (na <= 0d || nb <= 0d) return 0d;
        return dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }
}

public sealed class HybridMemoryRanker : IMemoryRanker
{
    private readonly IEmbeddingProvider? _embeddings;

    public double ImportanceWeight { get; init; } = 0.25;
    public double RecencyWeight { get; init; } = 0.25;

    public double VectorWeight { get; init; } = 0.60;

    public double ImportanceScale { get; init; } = 3.0;
    public double RecencyHalfLifeDays { get; init; } = 14.0;

    public HybridMemoryRanker(IEmbeddingProvider? embeddings = null) => _embeddings = embeddings;

    public async Task<IReadOnlyList<RankedMemory>> RankAsync(
        string queryText,
        IReadOnlyList<string> queryTerms,
        IReadOnlyList<SemanticMemoryRecord> candidates,
        CancellationToken cancellationToken = default)
    {
        float[]? queryVec = null;
        if (_embeddings is not null)
        {
            try { queryVec = await _embeddings.EmbedAsync(queryText, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch { queryVec = null; }
        }

        var now = DateTime.UtcNow;
        var termSet = new HashSet<string>(queryTerms, StringComparer.OrdinalIgnoreCase);
        var ranked = new List<RankedMemory>(candidates.Count);

        foreach (var c in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var matched = 0;
            if (c.Keywords is { Count: > 0 })
                foreach (var kw in c.Keywords)
                    if (termSet.Contains(kw)) matched++;
            var overlap = queryTerms.Count == 0 ? 0d : (double)matched / queryTerms.Count;

            var importance = Math.Clamp(c.Importance / ImportanceScale, 0d, 1d);
            var ageDays = Math.Max(0d, (now - c.LastAccessedUtc).TotalDays);
            var recency = Math.Exp(-ageDays / Math.Max(0.0001, RecencyHalfLifeDays));

            var similarity = 0d;
            if (queryVec is not null && c.Embedding is { Length: > 0 })
                similarity = Math.Clamp(VectorMath.Cosine(queryVec, c.Embedding), 0d, 1d);

            var score = overlap
                        + ImportanceWeight * importance
                        + RecencyWeight * recency
                        + VectorWeight * similarity;

            ranked.Add(new RankedMemory(c, score));
        }

        ranked.Sort(static (a, b) => b.Score.CompareTo(a.Score));
        return ranked;
    }
}
