using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Events;

namespace LLATIA.Core.Memory.Vector
{
    public sealed class BruteForceInMemoryVectorIndex : IVectorIndex
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, VectorIndexDocument> _docs = new(StringComparer.Ordinal);
        private (string ModelId, int Dimension)? _space;

        public VectorIndexBackend Backend => VectorIndexBackend.BruteForceInMemory;

        public int Count { get { lock (_gate) return _docs.Count; } }

        public (string ModelId, int Dimension)? Space { get { lock (_gate) return _space; } }

        public void Upsert(VectorIndexDocument document)
        {
            if (document is null || document.Vector is not { Length: > 0 } || string.IsNullOrEmpty(document.MemoryId)) return;
            lock (_gate)
            {
                if (_space is { } space && (space.ModelId != document.EmbeddingModelId || space.Dimension != document.Dimension))
                    return;
                _space ??= (document.EmbeddingModelId, document.Dimension);
                _docs[document.MemoryId] = document;
            }
        }

        public void Delete(string memoryId)
        {
            if (string.IsNullOrEmpty(memoryId)) return;
            lock (_gate) _docs.Remove(memoryId);
        }

        public IReadOnlyList<VectorIndexResult> Query(VectorIndexQuery query)
        {
            if (query?.Vector is not { Length: > 0 } || query.TopK <= 0) return Array.Empty<VectorIndexResult>();
            List<VectorIndexDocument> snapshot;
            lock (_gate)
            {
                if (_space is not { } space || space.ModelId != query.EmbeddingModelId || space.Dimension != query.Vector.Length)
                    return Array.Empty<VectorIndexResult>();
                snapshot = _docs.Values.ToList();
            }

            var scored = new List<VectorIndexResult>(snapshot.Count);
            foreach (var doc in snapshot)
            {
                if (query.ConversationId is not null && doc.ConversationId is null && !query.IncludeGlobal)
                    continue;
                if (query.ConversationId is not null
                    && doc.ConversationId is not null
                    && !string.Equals(doc.ConversationId, query.ConversationId, StringComparison.Ordinal)) continue;
                if (query.ConversationId is null && doc.ConversationId is null && !query.IncludeGlobal)
                    continue;
                scored.Add(new VectorIndexResult(doc.MemoryId, VectorMath.Cosine(query.Vector, doc.Vector)));
            }
            scored.Sort(static (a, b) => b.Score.CompareTo(a.Score));
            return scored.Count <= query.TopK ? scored : scored.GetRange(0, query.TopK);
        }

        public void Clear()
        {
            lock (_gate) { _docs.Clear(); _space = null; }
        }
    }

    public sealed class VectorIndexProvider : IVectorIndexProvider
    {
        private readonly object _gate = new();
        private readonly MemoryStore _store;
        private readonly VectorIndexPolicy _policy;
        private readonly IDomainEventBus? _bus;
        private readonly BruteForceInMemoryVectorIndex _index = new();
        private readonly SemaphoreSlim _rebuildGate = new(1, 1);
        private VectorIndexBuildStatus _status = VectorIndexBuildStatus.NotBuilt;
        private DateTimeOffset? _builtAt;
        private long _builtRevision = -1;
        private double _lastQueryMs;
        private long _queryCount, _fallbackCount;

        public VectorIndexProvider(MemoryStore store, VectorIndexPolicy? policy = null, IDomainEventBus? bus = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _policy = policy ?? new VectorIndexPolicy();
            _bus = bus;
        }

        public event Action? Changed;

        public VectorIndexBuildStatus Status { get { lock (_gate) return _status; } }

        public VectorIndexStats Stats()
        {
            EnsureCorpusRevision();
            lock (_gate)
            {
                var space = _index.Space;
                return new VectorIndexStats(_index.Backend, _status, _index.Count,
                    space?.ModelId, space?.Dimension ?? 0, _builtAt,
                    _status is VectorIndexBuildStatus.Stale or VectorIndexBuildStatus.Degraded,
                    _policy.SchemaVersion, _lastQueryMs, _queryCount, _fallbackCount);
            }
        }

        public bool CanServe(string embeddingModelId, int dimension)
        {
            if (!EnsureCorpusRevision()) return false;
            lock (_gate)
            {
                if (_status != VectorIndexBuildStatus.Ready) return false;
                return _index.Space is { } space && space.ModelId == embeddingModelId && space.Dimension == dimension;
            }
        }

        public IReadOnlyList<VectorIndexResult>? TryQuery(VectorIndexQuery query)
        {
            try
            {
                if (query is null) return null;
                var topK = Math.Min(Math.Max(1, query.TopK), _policy.MaxTopK);
                if (!CanServe(query.EmbeddingModelId, query.Vector.Length))
                {
                    lock (_gate) _fallbackCount++;
                    var space = _index.Space;
                    if (space is { } s && s.ModelId != query.EmbeddingModelId)
                        Publish(new VectorIndexModelMismatch(s.ModelId, query.EmbeddingModelId) { Severity = DomainEventSeverity.Warning });
                    return null;
                }

                var sw = Stopwatch.StartNew();
                var results = _index.Query(query with { TopK = topK });
                sw.Stop();
                lock (_gate) { _lastQueryMs = sw.Elapsed.TotalMilliseconds; _queryCount++; }
                Publish(new VectorIndexQueryCompleted(topK, results.Count, sw.Elapsed.TotalMilliseconds));
                NotifyChanged();
                return results;
            }
            catch (Exception ex)
            {
                MarkStale($"query failed ({ex.GetType().Name})");
                lock (_gate) _fallbackCount++;
                return null;
            }
        }

        public async Task<bool> RebuildAsync(CancellationToken ct = default)
        {
            if (!await _rebuildGate.WaitAsync(0, ct).ConfigureAwait(false)) return false;
            var sw = Stopwatch.StartNew();
            try
            {
                lock (_gate) _status = VectorIndexBuildStatus.Building;
                NotifyChanged();

                var sourceRevision = _store.SemanticRevision;

                var rows = await _store.GetSemanticForScopeAsync(null, _policy.MaxIndexedRows, ct).ConfigureAwait(false);
                Publish(new VectorIndexRebuildStarted(_index.Backend, rows.Count));

                _index.Clear();
                var indexed = 0;
                for (var i = 0; i < rows.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var r = rows[i];
                    if (r.Embedding is not { Length: > 0 } || string.IsNullOrEmpty(r.EmbeddingModelId)) continue;
                    _index.Upsert(new VectorIndexDocument(
                        r.Id.ToString(), r.Embedding, r.EmbeddingModelId!, r.ConversationId, DateTimeOffset.UtcNow));
                    indexed++;
                    if (indexed % _policy.RebuildBatchSize == 0)
                    {
                        Publish(new VectorIndexRebuildProgress(indexed, rows.Count));
                        await Task.Yield();
                    }
                }

                sw.Stop();
                var currentRevision = _store.SemanticRevision;
                var fresh = sourceRevision == currentRevision;
                lock (_gate)
                {
                    _builtRevision = sourceRevision;
                    _status = fresh ? VectorIndexBuildStatus.Ready : VectorIndexBuildStatus.Stale;
                    _builtAt = DateTimeOffset.UtcNow;
                }
                Publish(new VectorIndexRebuildCompleted(indexed, sw.Elapsed.TotalMilliseconds, fresh));
                if (!fresh)
                    Publish(new VectorIndexDegraded("corpus changed during rebuild") { Severity = DomainEventSeverity.Warning });
                NotifyChanged();
                return fresh;
            }
            catch (OperationCanceledException)
            {
                lock (_gate) _status = VectorIndexBuildStatus.Stale;
                Publish(new VectorIndexRebuildCompleted(0, sw.Elapsed.TotalMilliseconds, false));
                NotifyChanged();
                throw;
            }
            catch (Exception ex)
            {
                lock (_gate) _status = VectorIndexBuildStatus.Degraded;
                Publish(new VectorIndexRebuildCompleted(0, sw.Elapsed.TotalMilliseconds, false));
                Publish(new VectorIndexDegraded($"rebuild failed ({ex.GetType().Name})") { Severity = DomainEventSeverity.Warning });
                NotifyChanged();
                return false;
            }
            finally { _rebuildGate.Release(); }
        }

        public void MarkStale(string reason)
        {
            lock (_gate)
            {
                if (_status == VectorIndexBuildStatus.Stale) return;
                _status = VectorIndexBuildStatus.Stale;
            }
            Publish(new VectorIndexDegraded(reason) { Severity = DomainEventSeverity.Warning });
            NotifyChanged();
        }

        private bool EnsureCorpusRevision()
        {
            var current = _store.SemanticRevision;
            bool stale;
            lock (_gate)
            {
                stale = _status == VectorIndexBuildStatus.Ready && _builtRevision != current;
            }

            if (stale)
            {
                MarkStale("semantic corpus revision changed");
                return false;
            }

            return true;
        }

        private void Publish(DomainEvent evt)
        {
            try { _bus?.Publish(evt with { Source = "VectorIndex" }); } catch {                   }
        }

        private void NotifyChanged()
        {
            try { Changed?.Invoke(); } catch { }
        }
    }

    public sealed class VectorIndexedSemanticSearchProvider : ISemanticSearchProvider
    {
        private readonly IVectorIndexProvider _provider;
        private readonly MemoryStore _store;
        private readonly ISemanticSearchProvider _fallback;

        public VectorIndexedSemanticSearchProvider(IVectorIndexProvider provider, MemoryStore store, ISemanticSearchProvider fallback)
        {
            _provider = provider ?? throw new ArgumentNullException(nameof(provider));
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _fallback = fallback ?? throw new ArgumentNullException(nameof(fallback));
        }

        public async Task<IReadOnlyList<ScoredMemory>> SearchAsync(
            float[] queryVector, string embeddingModelId, string? conversationId, int topN,
            bool includeGlobal = true,
            CancellationToken cancellationToken = default)
        {
            try
            {
                var hits = _provider.TryQuery(new VectorIndexQuery(queryVector, embeddingModelId, topN)
                { ConversationId = conversationId, IncludeGlobal = includeGlobal });
                if (hits is null)
                    return await _fallback.SearchAsync(queryVector, embeddingModelId, conversationId, topN, includeGlobal, cancellationToken).ConfigureAwait(false);
                if (hits.Count == 0) return Array.Empty<ScoredMemory>();

                var ids = new List<LiteDB.ObjectId>(hits.Count);
                foreach (var h in hits)
                {
                    try { ids.Add(new LiteDB.ObjectId(h.MemoryId)); }
                    catch {                          }
                }
                var records = await _store.GetByIdsAsync(ids, cancellationToken).ConfigureAwait(false);
                var byId = records.ToDictionary(r => r.Id.ToString(), r => r, StringComparer.Ordinal);

                var results = new List<ScoredMemory>(hits.Count);
                foreach (var h in hits)
                {
                    if (!byId.TryGetValue(h.MemoryId, out var record)) continue;
                    if (record.Embedding is not { Length: > 0 }) continue;
                    if (!string.Equals(record.EmbeddingModelId, embeddingModelId, StringComparison.Ordinal)) continue;
                    results.Add(new ScoredMemory(record, h.Score));
                }
                return results;
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                return await _fallback.SearchAsync(queryVector, embeddingModelId, conversationId, topN, includeGlobal, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
