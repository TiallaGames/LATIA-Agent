using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Events;

namespace LLATIA.Core.Memory.Vector
{

    public enum VectorIndexBackend
    {
        BruteForceInMemory = 0,
        LiteDbScan = 1,
        HnswLocal = 2,
        SqliteVss = 3,
        QdrantLocal = 4,
    }

    public enum VectorIndexBuildStatus { NotBuilt = 0, Building = 1, Ready = 2, Stale = 3, Degraded = 4 }

    public sealed record VectorIndexDocument(
        string MemoryId,
        float[] Vector,
        string EmbeddingModelId,
        string? ConversationId,
        DateTimeOffset UpdatedAtUtc)
    {
        public int Dimension => Vector.Length;
        public string? Layer { get; init; }
        public IReadOnlyList<string>? Tags { get; init; }
    }

    public sealed record VectorIndexQuery(
        float[] Vector,
        string EmbeddingModelId,
        int TopK)
    {
        public string? ConversationId { get; init; }

        public bool IncludeGlobal { get; init; } = true;
    }

    public sealed record VectorIndexResult(string MemoryId, double Score);

    public sealed record VectorIndexStats(
        VectorIndexBackend Backend,
        VectorIndexBuildStatus Status,
        int IndexedCount,
        string? EmbeddingModelId,
        int Dimension,
        DateTimeOffset? BuiltAtUtc,
        bool Stale,
        int SchemaVersion,
        double LastQueryMs,
        long QueryCount,
        long FallbackCount);

    public sealed record VectorIndexPolicy
    {
        public VectorIndexBackend Backend { get; init; } = VectorIndexBackend.BruteForceInMemory;
        public int MaxIndexedRows { get; init; } = 50_000;
        public int RebuildBatchSize { get; init; } = 500;
        public int MaxTopK { get; init; } = 64;
        public int SchemaVersion { get; init; } = 1;
    }

    public interface IVectorIndex
    {
        VectorIndexBackend Backend { get; }
        void Upsert(VectorIndexDocument document);
        void Delete(string memoryId);
        IReadOnlyList<VectorIndexResult> Query(VectorIndexQuery query);
        void Clear();
        int Count { get; }
        (string ModelId, int Dimension)? Space { get; }
    }

    public interface IVectorIndexProvider
    {
        VectorIndexBuildStatus Status { get; }
        VectorIndexStats Stats();

        bool CanServe(string embeddingModelId, int dimension);

        IReadOnlyList<VectorIndexResult>? TryQuery(VectorIndexQuery query);

        Task<bool> RebuildAsync(CancellationToken ct = default);

        void MarkStale(string reason);

        event Action? Changed;
    }


    public sealed record VectorIndexRebuildStarted(VectorIndexBackend Backend, int CandidateRows) : DomainEvent
    {
        public override string EventName => "vectorindex.rebuild.started";
        public override string Summary => $"Vector index rebuild started ({Backend}; {CandidateRows} candidate row(s))";
    }

    public sealed record VectorIndexRebuildProgress(int Indexed, int Total) : DomainEvent
    {
        public override string EventName => "vectorindex.rebuild.progress";
        public override string Summary => $"Vector index rebuild: {Indexed}/{Total}";
    }

    public sealed record VectorIndexRebuildCompleted(int Indexed, double DurationMs, bool Success) : DomainEvent
    {
        public override string EventName => "vectorindex.rebuild.completed";
        public override string Summary => Success
            ? $"Vector index rebuilt: {Indexed} vector(s) in {DurationMs:0} ms"
            : "Vector index rebuild FAILED (scan fallback in effect)";
    }

    public sealed record VectorIndexQueryCompleted(int TopK, int Results, double DurationMs) : DomainEvent
    {
        public override string EventName => "vectorindex.query.completed";
        public override string Summary => $"Vector index query: top{TopK} → {Results} in {DurationMs:0.0} ms";
    }

    public sealed record VectorIndexDegraded(string Reason) : DomainEvent
    {
        public override string EventName => "vectorindex.degraded";
        public override string Summary => $"Vector index degraded → scan fallback ({Reason})";
    }

    public sealed record VectorIndexModelMismatch(string IndexModelId, string QueryModelId) : DomainEvent
    {
        public override string EventName => "vectorindex.model.mismatch";
        public override string Summary => $"Vector index space mismatch (index: {IndexModelId}, query: {QueryModelId}) → scan fallback";
    }
}
