
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Events;
using LLATIA.Core.Learning;
using LLATIA.Core.Memory.Feedback;
using LLATIA.Core.Memory.MemoryGraph;
using LLATIA.Core.Memory.TemporalGraph;

namespace LLATIA.Core.Memory;

public static class MemoryText
{
    private static readonly HashSet<string> Stopwords = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "are", "but", "not", "you", "your", "yours", "with", "this",
        "that", "these", "those", "have", "has", "had", "was", "were", "will", "would",
        "could", "should", "what", "when", "where", "who", "whom", "why", "how", "can",
        "cant", "did", "does", "doing", "done", "from", "into", "onto", "about", "there",
        "here", "their", "them", "they", "then", "than", "its",
        "been", "being", "just", "like", "some", "such", "very", "much", "more", "most",
        "also", "only", "over", "under", "again", "still", "out", "off", "now", "got"
    };

    private static readonly HashSet<string> CjkStopBigrams = new(StringComparer.Ordinal)
    {
        "什么", "这个", "那个", "一下", "可以", "怎么", "如何", "帮我", "你们", "他们",
    };

    public static List<string> ExtractTerms(string? text)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return result;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var word = new StringBuilder(16);
        var cjk = new StringBuilder(16);
        foreach (var ch in text)
        {
            if (IsCjk(ch))
            {
                FlushToken(word, seen, result);
                cjk.Append(ch);
            }
            else
            {
                FlushCjk(cjk, seen, result);
                if (char.IsLetterOrDigit(ch)) word.Append(char.ToLowerInvariant(ch));
                else FlushToken(word, seen, result);
            }
        }
        FlushToken(word, seen, result);
        FlushCjk(cjk, seen, result);
        return result;
    }

    public static bool ContainsCjk(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var ch in text)
            if (IsCjk(ch)) return true;
        return false;
    }

    private static void FlushToken(StringBuilder sb, HashSet<string> seen, List<string> result)
    {
        if (sb.Length == 0) return;
        var token = sb.ToString();
        sb.Clear();
        if (token.Length < 3) return;
        if (Stopwords.Contains(token)) return;
        if (seen.Add(token)) result.Add(token);
    }

    private static void FlushCjk(StringBuilder sb, HashSet<string> seen, List<string> result)
    {
        if (sb.Length == 0) return;
        if (sb.Length == 1)
        {
            var unigram = sb.ToString();
            if (seen.Add(unigram)) result.Add(unigram);
            sb.Clear();
            return;
        }

        for (var index = 0; index < sb.Length - 1; index++)
        {
            var bigram = string.Concat(sb[index], sb[index + 1]);
            if (!CjkStopBigrams.Contains(bigram) && seen.Add(bigram))
                result.Add(bigram);
        }
        sb.Clear();
    }

    private static bool IsCjk(char value) =>
        value is >= '\u3400' and <= '\u4DBF'
        or >= '\u4E00' and <= '\u9FFF'
        or >= '\uF900' and <= '\uFAFF'
        or >= '\u3040' and <= '\u30FF'
        or >= '\uAC00' and <= '\uD7AF';
}

public sealed class KeywordMemoryRanker : IMemoryRanker
{
    public double ImportanceWeight { get; init; } = 0.25;
    public double RecencyWeight { get; init; } = 0.25;
    public double ImportanceScale { get; init; } = 3.0;
    public double RecencyHalfLifeDays { get; init; } = 14.0;

    public Task<IReadOnlyList<RankedMemory>> RankAsync(
        string queryText,
        IReadOnlyList<string> queryTerms,
        IReadOnlyList<SemanticMemoryRecord> candidates,
        CancellationToken cancellationToken = default)
    {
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

            var score = overlap
                        + ImportanceWeight * importance
                        + RecencyWeight * recency;

            ranked.Add(new RankedMemory(c, score));
        }

        ranked.Sort(static (a, b) => b.Score.CompareTo(a.Score));
        return Task.FromResult<IReadOnlyList<RankedMemory>>(ranked);
    }
}

public sealed class RagService : IRagService, IRetrievalDiagnostics
{
    private readonly MemoryStore _store;
    private readonly IMemoryRanker _ranker;
    private readonly IEmbeddingProvider? _embeddings;
    private readonly ISemanticSearchProvider? _semanticSearch;
    private readonly IDomainEventBus? _eventBus;
    private readonly IUserFeedbackService? _feedback;
    private readonly Rerank.IRerankerProvider? _reranker;
    private readonly IAgentLearningService? _learning;
    private readonly ITemporalMemoryGraph? _temporalGraph;
    private readonly ICausalMemoryGraph? _causalGraph;

    private const int RrfK = 60;

    public RagService(
        MemoryStore store,
        IMemoryRanker ranker,
        IEmbeddingProvider? embeddings = null,
        ISemanticSearchProvider? semanticSearch = null,
        IDomainEventBus? eventBus = null,
        IUserFeedbackService? feedback = null,
        Rerank.IRerankerProvider? reranker = null,
        IAgentLearningService? learning = null,
        ITemporalMemoryGraph? temporalGraph = null,
        ICausalMemoryGraph? causalGraph = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _ranker = ranker ?? throw new ArgumentNullException(nameof(ranker));
        _embeddings = embeddings;
        _semanticSearch = semanticSearch;
        _eventBus = eventBus;
        _feedback = feedback;
        _reranker = reranker;
        _learning = learning;
        _temporalGraph = temporalGraph;
        _causalGraph = causalGraph;
    }

    public Task<IReadOnlyList<MemoryHit>> RetrieveAsync(
        RagQuery query, CancellationToken cancellationToken = default)
        => RetrieveCoreAsync(query, capture: null, cancellationToken);

    public async Task<RetrievalDiagnosticsResult> RetrieveWithDiagnosticsAsync(
        RagQuery query, CancellationToken cancellationToken = default)
    {
        var capture = new RetrievalCapture();
        var hits = await RetrieveCoreAsync(query, capture, cancellationToken).ConfigureAwait(false);
        return new RetrievalDiagnosticsResult(
            hits,
            capture.Candidates,
            new RetrievalStageSnapshot(
                capture.LexicalCount, capture.VectorCount, capture.GraphCount, capture.FusedCount,
                capture.FeedbackBoosted, capture.FeedbackDownranked, capture.FeedbackHidden,
                capture.RerankApplied, capture.RerankMoved),
            capture.DurationMs);
    }

    private sealed class RetrievalCapture
    {
        public int LexicalCount, VectorCount, GraphCount, FusedCount, FeedbackBoosted, FeedbackDownranked, FeedbackHidden;
        public bool RerankApplied;
        public int RerankMoved;
        public long DurationMs;
        public HashSet<string> LexIds = new(StringComparer.Ordinal);
        public HashSet<string> SemIds = new(StringComparer.Ordinal);
        public HashSet<string> GraphIds = new(StringComparer.Ordinal);
        public List<RetrievalCandidateSnapshot> Candidates = new();
    }

    private async Task<IReadOnlyList<MemoryHit>> RetrieveCoreAsync(
        RagQuery query, RetrievalCapture? capture, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var sw = Stopwatch.StartNew();

        var terms = MemoryText.ExtractTerms(query.Prompt);

        var depth = Math.Max(query.MaxResults * 4, 16);

        var now = TemporalMemoryValidity.AsUtc(query.AsOfUtc ?? DateTime.UtcNow);
        var layerList = query.Layers is { Count: > 0 }
            ? new List<MemoryLayer>(query.Layers)
            : new List<MemoryLayer>(MemoryLayerPolicy.DefaultRetrievalLayers);
        if (query.IncludeWorking && !layerList.Contains(MemoryLayer.Working)) layerList.Add(MemoryLayer.Working);
        var layers = new HashSet<MemoryLayer>(layerList);

        var lexicalTask = RetrieveLexicalAsync(query, terms, depth, cancellationToken);
        var semanticTask = RetrieveSemanticAsync(query, depth, cancellationToken);
        var graphTask = RetrieveGraphAsync(query, depth, cancellationToken);
        var causalTask = RetrieveCausalGraphAsync(query, depth, cancellationToken);
        await Task.WhenAll(lexicalTask, semanticTask, graphTask, causalTask).ConfigureAwait(false);

        var lex = FilterLayers(lexicalTask.Result, layers, query.IncludeExpired, now, query.AsOfUtc is not null);
        var sem = FilterLayers(semanticTask.Result, layers, query.IncludeExpired, now, query.AsOfUtc is not null);
        var graph = FilterLayers(graphTask.Result, layers, query.IncludeExpired, now, query.AsOfUtc is not null);
        var causal = FilterLayers(causalTask.Result, layers, query.IncludeExpired, now, query.AsOfUtc is not null);

        var fused = FuseByRrf(RrfK, lex, sem, graph, causal);

        if (capture is not null)
        {
            capture.LexicalCount = lex.Count;
            capture.VectorCount = sem.Count;
            capture.GraphCount = graph.Count + causal.Count;
            capture.FusedCount = fused.Count;
            foreach (var r in lex) capture.LexIds.Add(r.Id.ToString());
            foreach (var r in sem) capture.SemIds.Add(r.Id.ToString());
            foreach (var r in graph) capture.GraphIds.Add(r.Id.ToString());
            foreach (var r in causal) capture.GraphIds.Add(r.Id.ToString());
        }

        var unit = 1.0 / RrfK;
        IReadOnlyDictionary<string, FeedbackSummary>? feedback = null;
        if (_feedback is not null && fused.Count > 0)
        {
            var ids = new List<string>(fused.Count);
            foreach (var f in fused) ids.Add(f.Record.Id.ToString());
            try { feedback = _feedback.SummarizeMemories(ids); } catch { feedback = null; }
        }

        var rescored = new List<(SemanticMemoryRecord Record, double Score, FeedbackSummary? Fb)>(fused.Count);
        int fbBoosted = 0, fbDownranked = 0, fbHidden = 0;
        foreach (var (rec, score) in fused)
        {
            FeedbackSummary? fb = null;
            feedback?.TryGetValue(rec.Id.ToString(), out fb);

            if (fb is { HiddenByDefault: true } && !query.IncludeFeedbackHidden) { fbHidden++; continue; }

            var s = score + LayerBoost(rec, terms, now);
            if (fb is { HasFeedback: true } && fb.Score != 0d)
            {
                s += fb.Score * unit;
                if (fb.Score > 0) fbBoosted++; else fbDownranked++;
            }
            rescored.Add((rec, s, fb));
        }
        rescored.Sort(static (a, b) => b.Score.CompareTo(a.Score));

        if (_reranker is { Enabled: true } && rescored.Count > 1)
        {
            List<string>? orderBefore = null;
            if (capture is not null)
            {
                orderBefore = new List<string>(rescored.Count);
                foreach (var r in rescored) orderBefore.Add(r.Record.Id.ToString());
            }
            rescored = await ApplyRerankAsync(rescored, query, cancellationToken).ConfigureAwait(false);
            if (capture is not null && orderBefore is not null)
            {
                capture.RerankApplied = true;
                for (var i = 0; i < rescored.Count && i < orderBefore.Count; i++)
                    if (!string.Equals(orderBefore[i], rescored[i].Record.Id.ToString(), StringComparison.Ordinal))
                        capture.RerankMoved++;
            }
        }

        if (capture is not null)
        {
            capture.FeedbackBoosted = fbBoosted;
            capture.FeedbackDownranked = fbDownranked;
            capture.FeedbackHidden = fbHidden;
            for (var i = 0; i < rescored.Count; i++)
            {
                var id = rescored[i].Record.Id.ToString();
                capture.Candidates.Add(new RetrievalCandidateSnapshot(
                    id, rescored[i].Score, i + 1,
                    capture.LexIds.Contains(id), capture.SemIds.Contains(id), capture.GraphIds.Contains(id)));
            }
        }

        var hits = new List<MemoryHit>(Math.Min(query.MaxResults, rescored.Count));
        foreach (var (record, score, fb) in rescored)
        {
            if (score <= query.MinScore) continue;
            hits.Add(new MemoryHit
            {
                Content = record.Content,
                Kind = record.Kind,
                Key = string.IsNullOrEmpty(record.Key) ? null : record.Key,
                Score = score,
                MemoryId = record.Id.ToString(),
                Feedback = fb is { HasFeedback: true } ? fb : null,
                Layer = record.Layer.ToString(),
                Provenance = MemoryProvenanceWriter.Summarize(record),
                Citation = BuildCitation(record),
            });
            if (hits.Count >= query.MaxResults) break;
        }

        _eventBus?.Publish(new RagRetrievalCompletedEvent(
            hits.Count, fused.Count, hits.Count > 0 ? hits[0].Score : 0d, sw.ElapsedMilliseconds) { Source = "Memory" });
        _eventBus?.Publish(new MemoryRetrievedEvent(hits.Count, string.Join("+", layerList)) { Source = "Memory" });
        if (_feedback is not null && (fbBoosted + fbDownranked + fbHidden) > 0)
            _eventBus?.Publish(new RetrievalFeedbackAppliedEvent(fbBoosted, fbDownranked, fbHidden) { Source = "Memory" });
        RecordLearningUsage(hits, query);

        if (capture is not null) capture.DurationMs = sw.ElapsedMilliseconds;
        return hits;
    }

    private void RecordLearningUsage(IReadOnlyList<MemoryHit> hits, RagQuery query)
    {
        if (_learning is null || hits.Count == 0) return;
        _ = Task.Run(async () =>
        {
            foreach (var hit in hits.Take(8))
            {
                if (string.IsNullOrWhiteSpace(hit.MemoryId)) continue;
                try
                {
                    await _learning.RecordAppliedRefUsageAsync(
                        hit.MemoryId!, "memory", "retrieved", Math.Clamp(hit.Score, 0.0, 1.0) * 0.05,
                        correlationId: query.ConversationId).ConfigureAwait(false);
                }
                catch { }
            }
        });
    }


    private async Task<List<(SemanticMemoryRecord Record, double Score, FeedbackSummary? Fb)>> ApplyRerankAsync(
        List<(SemanticMemoryRecord Record, double Score, FeedbackSummary? Fb)> rescored,
        RagQuery query, CancellationToken ct)
    {
        try
        {
            var candidates = new List<Rerank.RerankCandidate>(rescored.Count);
            bool anySensitive = false;
            for (int i = 0; i < rescored.Count; i++)
            {
                var (rec, score, fb) = rescored[i];
                if (fb is { Sensitive: true }) anySensitive = true;
                candidates.Add(new Rerank.RerankCandidate(rec.Id.ToString(), rec.Content, i, score)
                {
                    Title = string.IsNullOrEmpty(rec.Key) ? null : rec.Key,
                    Tags = rec.Tags,
                    SourceKind = "Memory",
                    Layer = rec.Layer.ToString(),
                    TimestampUtc = rec.LastAccessedUtc,
                    Importance = rec.Importance,
                    Trust = rec.Trust.ToString(),
                    FeedbackApproved = fb is { Approved: true },
                    FeedbackHelpful = fb is { HelpfulCount: > 0 },
                    FeedbackRejected = fb is { Rejected: true },
                    FeedbackOutdated = fb is { Outdated: true },
                    FeedbackSensitive = fb is { Sensitive: true },
                });
            }

            var order = await _reranker!.TryRerankAsync(new Rerank.RerankRequest(query.Prompt, candidates)
            {
                Scope = "Memory.Rag",
                TopK = query.MaxResults,
                AllowCloud = false,
                ContainsSensitive = anySensitive,
            }, ct).ConfigureAwait(false);
            if (order is null || order.Count == 0) return rescored;

            var byId = new Dictionary<string, int>(rescored.Count, StringComparer.Ordinal);
            for (int i = 0; i < rescored.Count; i++) byId[rescored[i].Record.Id.ToString()] = i;

            var reordered = new List<(SemanticMemoryRecord Record, double Score, FeedbackSummary? Fb)>(rescored.Count);
            var used = new bool[rescored.Count];
            foreach (var s in order)
            {
                if (byId.TryGetValue(s.Id, out var idx) && !used[idx]) { reordered.Add(rescored[idx]); used[idx] = true; }
            }
            for (int i = 0; i < rescored.Count; i++)
                if (!used[i]) reordered.Add(rescored[i]);
            return reordered;
        }
        catch (OperationCanceledException) { throw; }
        catch { return rescored; }
    }


    private static List<SemanticMemoryRecord> FilterLayers(
        List<SemanticMemoryRecord> records,
        HashSet<MemoryLayer> layers,
        bool includeExpired,
        DateTime asOfUtc,
        bool historicalPointRequested)
    {
        var result = new List<SemanticMemoryRecord>(records.Count);
        foreach (var r in records)
        {
            if (!layers.Contains(r.Layer)) continue;
            if (r.LifecycleState == MemoryLifecycleState.Invalidated) continue;
            if (r.Sensitivity >= MemorySensitivity.Sensitive) continue;
            if (!includeExpired && r.Visibility == MemoryVisibility.Internal) continue;
            if (!includeExpired && !TemporalMemoryValidity.IsActiveAt(r, asOfUtc)) continue;
            if (includeExpired && historicalPointRequested && !TemporalMemoryValidity.IsActiveAt(r, asOfUtc)) continue;
            result.Add(r);
        }
        return result;
    }

    private double LayerBoost(SemanticMemoryRecord r, IReadOnlyList<string> terms, DateTime now)
    {
        var unit = 1.0 / RrfK;
        var rule = MemoryLayerPolicy.For(r.Layer);
        double boost = 0;

        if (rule.RecencyBoost > 0)
        {
            var ageDays = Math.Max(0d, (now - r.LastAccessedUtc).TotalDays);
            boost += rule.RecencyBoost * Math.Exp(-ageDays / 14.0) * unit;
        }

        if (r.Layer == MemoryLayer.ProceduralSkill && r.Tags is { Count: > 0 } && terms.Count > 0)
        {
            var tagset = new HashSet<string>(r.Tags, StringComparer.OrdinalIgnoreCase);
            if (terms.Any(tagset.Contains)) boost += unit;
        }

        if (r.Trust == MemoryTrust.Untrusted) boost -= unit;
        else if (r.Trust == MemoryTrust.Low) boost -= 0.3 * unit;
        else if (r.Trust == MemoryTrust.Verified) boost += unit;

        if (!string.IsNullOrEmpty(r.ConflictGroupId)) boost -= unit;
        if (r.LifecycleState == MemoryLifecycleState.Degraded) boost -= 0.75d * unit;
        if (r.EpistemicKind == MemoryEpistemicKind.ExplicitUserFact) boost += 0.5d * unit;
        else if (r.EpistemicKind == MemoryEpistemicKind.ModelInference) boost -= 0.2d * unit;

        return boost;
    }

    private async Task<List<SemanticMemoryRecord>> RetrieveLexicalAsync(
        RagQuery query, IReadOnlyList<string> terms, int depth, CancellationToken ct)
    {
        if (terms.Count == 0) return new List<SemanticMemoryRecord>();

        var scope = query.MemoryScopeId ?? query.ConversationId;
        var candidates = await _store
            .FindSemanticCandidatesAsync(terms, scope, query.CandidateCap, ct, query.IncludeGlobalMemory)
            .ConfigureAwait(false);
        if (candidates.Count == 0) return new List<SemanticMemoryRecord>();

        var ranked = await _ranker.RankAsync(query.Prompt, terms, candidates, ct).ConfigureAwait(false);

        var ordered = new List<SemanticMemoryRecord>(Math.Min(depth, ranked.Count));
        foreach (var r in ranked)
        {
            ordered.Add(r.Memory);
            if (ordered.Count >= depth) break;
        }
        return ordered;
    }

    private async Task<List<SemanticMemoryRecord>> RetrieveSemanticAsync(
        RagQuery query, int depth, CancellationToken ct)
    {
        if (_embeddings is null || _semanticSearch is null) return new List<SemanticMemoryRecord>();

        float[]? queryVec;
        try { queryVec = await _embeddings.EmbedAsync(query.Prompt, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch { queryVec = null; }
        if (queryVec is null) return new List<SemanticMemoryRecord>();

        var hits = await _semanticSearch
            .SearchAsync(queryVec, _embeddings.ModelId, query.MemoryScopeId ?? query.ConversationId, depth, query.IncludeGlobalMemory, ct)
            .ConfigureAwait(false);

        var ordered = new List<SemanticMemoryRecord>(hits.Count);
        var minSimilarity = Math.Clamp(query.MinSemanticSimilarity, -1d, 1d);
        foreach (var h in hits)
        {
            if (h.Similarity >= minSimilarity)
                ordered.Add(h.Memory);
        }
        return ordered;
    }

    private async Task<List<SemanticMemoryRecord>> RetrieveGraphAsync(
        RagQuery query, int depth, CancellationToken ct)
    {
        if (_temporalGraph is null) return new List<SemanticMemoryRecord>();
        IReadOnlyList<TemporalGraphHit> hits;
        try
        {
            hits = await _temporalGraph.SearchAsync(new TemporalGraphSearchRequest
            {
                Query = query.Prompt,
                ScopeId = query.MemoryScopeId ?? query.ConversationId,
                IncludeGlobalMemory = query.IncludeGlobalMemory,
                MaxResults = depth,
                CandidateCap = query.CandidateCap,
                AsOfUtc = query.AsOfUtc,
                IncludeExpired = query.IncludeExpired,
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch { return new List<SemanticMemoryRecord>(); }

        return hits.OrderByDescending(x => x.Score).Take(depth).Select(x => x.Memory).ToList();
    }

    private async Task<List<SemanticMemoryRecord>> RetrieveCausalGraphAsync(
        RagQuery query, int depth, CancellationToken ct)
    {
        if (_causalGraph is null) return new List<SemanticMemoryRecord>();
        try
        {
            var hits = await _causalGraph.SearchAsync(new CausalMemorySearchRequest
            {
                Query = query.Prompt,
                ScopeId = query.MemoryScopeId ?? query.ConversationId,
                IncludeGlobalMemory = query.IncludeGlobalMemory,
                MaxResults = depth,
                CandidateCap = query.CandidateCap,
                MaxHops = 2,
            }, ct).ConfigureAwait(false);
            return hits.ToList();
        }
        catch (OperationCanceledException) { throw; }
        catch { return new List<SemanticMemoryRecord>(); }
    }

    private static MemoryEvidenceCitation BuildCitation(SemanticMemoryRecord record)
    {
        var provenance = MemoryProvenanceWriter.ProvenanceOrLegacy(record);
        var first = provenance.Sources.FirstOrDefault();
        return new MemoryEvidenceCitation
        {
            MemoryId = record.Id.ToString(),
            Scope = record.MemoryScope,
            SourceKind = (first?.Kind ?? provenance.CreatedBy).ToString(),
            SourceId = first?.SourceId ?? record.SourceTurnId ?? record.OriginSessionId,
            SourceHash = first?.ContentHash ?? record.SourceHash,
            Confidence = record.Confidence,
            IsModelInference = record.EpistemicKind == MemoryEpistemicKind.ModelInference,
            HasConflict = !string.IsNullOrWhiteSpace(record.ConflictGroupId),
        };
    }

    private static List<(SemanticMemoryRecord Record, double Score)> FuseByRrf(
        int k, params IReadOnlyList<SemanticMemoryRecord>[] routes)
    {
        var scores = new Dictionary<string, double>();
        var byId = new Dictionary<string, SemanticMemoryRecord>();

        void Accumulate(IReadOnlyList<SemanticMemoryRecord> route)
        {
            for (var rank = 0; rank < route.Count; rank++)
            {
                var rec = route[rank];
                var id = rec.Id.ToString();
                byId[id] = rec;
                scores.TryGetValue(id, out var s);
                scores[id] = s + 1.0 / (k + rank + 1);
            }
        }

        foreach (var route in routes) Accumulate(route);

        var fused = new List<(SemanticMemoryRecord, double)>(byId.Count);
        foreach (var kv in scores) fused.Add((byId[kv.Key], kv.Value));
        fused.Sort(static (a, b) => b.Item2.CompareTo(a.Item2));
        return fused;
    }
}
