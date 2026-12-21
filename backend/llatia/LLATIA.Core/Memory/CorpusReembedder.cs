
using System;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Memory;

public sealed record ReembedProgress(int Processed, int Total, int Reembedded, int Skipped, int Failed);

public sealed record ReembedResult(int Total, int Reembedded, int Skipped, int Failed);

public sealed record CorpusEmbeddingCoverage(
    int Total,
    int Current,
    int Missing,
    int Stale,
    string TargetModelId)
{
    public double CurrentRatio => Total <= 0 ? 1d : (double)Current / Total;
    public bool NeedsReembed => Total > 0 && Current < Total;
}

public sealed class CorpusReembedder
{
    private readonly MemoryStore _store;
    private readonly IEmbeddingProvider _embeddings;
    private int _running;
    private ReembedProgress? _lastProgress;
    private ReembedResult? _lastResult;

    public CorpusReembedder(MemoryStore store, IEmbeddingProvider embeddings)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _embeddings = embeddings ?? throw new ArgumentNullException(nameof(embeddings));
    }

    public bool IsRunning => Volatile.Read(ref _running) == 1;

    public ReembedProgress? LastProgress => Volatile.Read(ref _lastProgress);
    public ReembedResult? LastResult => Volatile.Read(ref _lastResult);

    public async Task<CorpusEmbeddingCoverage> GetCoverageAsync(CancellationToken cancellationToken = default)
    {
        var targetModelId = _embeddings.IsAvailable ? _embeddings.ModelId : "(unavailable)";
        var all = await _store.GetAllSemanticMemoriesAsync(cancellationToken).ConfigureAwait(false);
        var current = 0;
        var missing = 0;
        var stale = 0;
        foreach (var rec in all)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rec.Embedding is not { Length: > 0 } || string.IsNullOrEmpty(rec.EmbeddingModelId)) { missing++; continue; }
            if (_embeddings.IsAvailable && string.Equals(rec.EmbeddingModelId, targetModelId, StringComparison.Ordinal)) current++;
            else stale++;
        }
        return new CorpusEmbeddingCoverage(all.Count, current, missing, stale, targetModelId);
    }

    public async Task<ReembedResult> ReembedCorpusAsync(
        bool force = false,
        IProgress<ReembedProgress>? progress = null,
        int maxRecords = int.MaxValue,
        CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            throw new InvalidOperationException("A re-embed pass is already running.");

        try
        {
            if (!_embeddings.IsAvailable)
                throw new InvalidOperationException("No embedding model is available to re-embed against.");

            float[]? warm;
            try { warm = await _embeddings.EmbedAsync("warmup", cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch { warm = null; }
            if (warm is null)
                throw new InvalidOperationException("The embedding model produced no vector; aborting re-embed.");

            var targetModelId = _embeddings.ModelId;

            var all = await _store.GetAllSemanticMemoriesAsync(cancellationToken).ConfigureAwait(false);
            if (maxRecords < int.MaxValue)
            {
                maxRecords = Math.Clamp(maxRecords, 1, 10_000);
                all = all
                    .Where(rec => force
                        || rec.Embedding is not { Length: > 0 }
                        || !string.Equals(rec.EmbeddingModelId, targetModelId, StringComparison.Ordinal))
                    .Take(maxRecords)
                    .ToList();
            }
            int total = all.Count, processed = 0, reembedded = 0, skipped = 0, failed = 0;
            Report(progress, new ReembedProgress(processed, total, reembedded, skipped, failed));

            foreach (var rec in all)
            {
                cancellationToken.ThrowIfCancellationRequested();
                processed++;

                if (!force
                    && rec.Embedding is { Length: > 0 }
                    && string.Equals(rec.EmbeddingModelId, targetModelId, StringComparison.Ordinal))
                {
                    skipped++;
                    Report(progress, new ReembedProgress(processed, total, reembedded, skipped, failed));
                    continue;
                }

                var text = string.IsNullOrEmpty(rec.Key) ? rec.Content : $"{rec.Key}: {rec.Content}";

                float[]? vec;
                try { vec = await _embeddings.EmbedAsync(text, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch { vec = null; }

                if (vec is null)
                {
                    failed++;
                    Report(progress, new ReembedProgress(processed, total, reembedded, skipped, failed));
                    continue;
                }

                await _store.UpdateEmbeddingAsync(rec.Id, vec, targetModelId, cancellationToken).ConfigureAwait(false);
                reembedded++;
                Report(progress, new ReembedProgress(processed, total, reembedded, skipped, failed));
            }

            var result = new ReembedResult(total, reembedded, skipped, failed);
            Volatile.Write(ref _lastResult, result);
            return result;
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    private void Report(IProgress<ReembedProgress>? progress, ReembedProgress value)
    {
        Volatile.Write(ref _lastProgress, value);
        progress?.Report(value);
    }
}
