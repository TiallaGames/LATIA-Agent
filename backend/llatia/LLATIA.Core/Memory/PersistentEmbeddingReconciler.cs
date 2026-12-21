
namespace LLATIA.Core.Memory;

public enum PersistentEmbeddingReconcileState
{
    SkippedNoStableSpace = 0,
    SkippedUnavailable = 1,
    AlreadyCurrent = 2,
    Reembedded = 3,
    Busy = 4,
}

public sealed record PersistentEmbeddingReconcileResult(
    PersistentEmbeddingReconcileState State,
    int Reembedded,
    int Failed,
    int Remaining,
    string ModelId);

public sealed class PersistentEmbeddingReconciler
{
    public const int DefaultBatchSize = 250;

    private readonly IEmbeddingProvider _embeddings;
    private readonly CorpusReembedder _reembedder;

    public PersistentEmbeddingReconciler(
        IEmbeddingProvider embeddings,
        CorpusReembedder reembedder)
    {
        _embeddings = embeddings ?? throw new ArgumentNullException(nameof(embeddings));
        _reembedder = reembedder ?? throw new ArgumentNullException(nameof(reembedder));
    }

    public async Task<PersistentEmbeddingReconcileResult> ReconcileAsync(
        int maxRecords = DefaultBatchSize,
        CancellationToken cancellationToken = default)
    {
        if (_embeddings is not IPersistentEmbeddingSpaceProvider persistent
            || !persistent.CanProvidePersistentSpace)
        {
            return Result(PersistentEmbeddingReconcileState.SkippedNoStableSpace);
        }

        if (_reembedder.IsRunning)
        {
            return Result(PersistentEmbeddingReconcileState.Busy);
        }

        float[]? probe;
        try
        {
            probe = await _embeddings
                .EmbedAsync("persistent embedding space probe", cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            probe = null;
        }

        if (probe is not { Length: > 0 } || !persistent.IsPersistentSpaceActive)
        {
            return Result(PersistentEmbeddingReconcileState.SkippedUnavailable);
        }

        var before = await _reembedder.GetCoverageAsync(cancellationToken).ConfigureAwait(false);
        if (!before.NeedsReembed)
        {
            return new PersistentEmbeddingReconcileResult(
                PersistentEmbeddingReconcileState.AlreadyCurrent,
                0,
                0,
                0,
                before.TargetModelId);
        }

        ReembedResult migrated;
        try
        {
            migrated = await _reembedder.ReembedCorpusAsync(
                force: false,
                progress: null,
                maxRecords: Math.Clamp(maxRecords, 1, 10_000),
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException) when (_reembedder.IsRunning)
        {
            return Result(PersistentEmbeddingReconcileState.Busy);
        }

        var after = await _reembedder.GetCoverageAsync(cancellationToken).ConfigureAwait(false);
        return new PersistentEmbeddingReconcileResult(
            PersistentEmbeddingReconcileState.Reembedded,
            migrated.Reembedded,
            migrated.Failed,
            Math.Max(0, after.Total - after.Current),
            after.TargetModelId);
    }

    private PersistentEmbeddingReconcileResult Result(PersistentEmbeddingReconcileState state) =>
        new(state, 0, 0, 0, _embeddings.ModelId);
}
