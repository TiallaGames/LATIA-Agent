
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Memory;
using LLATIA.Core.Memory.Rerank;
using LLATIA.Core.Memory.TemporalGraph;
using LLATIA.Core.Tokens;
using LiteDB;

namespace LLATIA.Core.Evals;

public static class RetrievalEvalRunner
{
    private const int RrfK = 60;

    public static async Task<EvalObservation> ExecuteAsync(
        EvalCase @case, EvalSuite suite, EvalRunRequest request, EvalPolicy policy,
        IRetrievalDiagnostics? liveRetrieval, ITokenCounter? tokens, CancellationToken ct)
    {
        var rc = @case.Retrieval;
        if (rc is null) return new EvalObservation { Error = "no retrieval payload on case" };
        if (rc.Scope != RetrievalSourceScope.Memory)
            return new EvalObservation { Error = $"SKIP: retrieval scope {rc.Scope} executor pending (optimization)" };

        var rp = policy.Retrieval.Normalized();
        return request.Mode switch
        {
            EvalMode.LiveLocal => await ExecuteLiveAsync(@case, rc, policy, rp, liveRetrieval, tokens, ct).ConfigureAwait(false),
            EvalMode.LiveCloud => new EvalObservation { Error = "SKIP: retrieval eval has no cloud mode (local-only by design)" },
            _ => await ExecuteFixtureAsync(@case, rc, suite, request.Mode, rp, tokens, ct).ConfigureAwait(false),
        };
    }

    private static async Task<EvalObservation> ExecuteLiveAsync(
        EvalCase @case, RetrievalEvalCase rc, EvalPolicy policy, RetrievalEvalPolicy rp,
        IRetrievalDiagnostics? live, ITokenCounter? tokens, CancellationToken ct)
    {
        if (!policy.AllowLiveLocal) return new EvalObservation { Error = "SKIP: live-local eval is disabled by policy" };
        if (!rp.AllowLiveMemory) return new EvalObservation { Error = "SKIP: live-memory retrieval eval requires explicit opt-in (Eval Harness card → allow live memory)" };
        if (live is null) return new EvalObservation { Error = "SKIP: retrieval diagnostics unavailable" };

        var layers = ParseLayers(rc.QueryLayers);
        var query = new RagQuery
        {
            Prompt = string.IsNullOrWhiteSpace(rc.QueryContext) ? rc.Query : rc.QueryContext + "\n" + rc.Query,
            MaxResults = Math.Clamp(rc.K, 1, 50),
            Layers = layers,
            IncludeWorking = rc.QueryLayers.Contains(nameof(MemoryLayer.Working), StringComparer.OrdinalIgnoreCase),
            MemoryScopeId = rc.UseTemporalGraph ? rc.MemoryScopeId : null,
            IncludeGlobalMemory = !rc.UseTemporalGraph,
            IncludeExpired = rc.UseTemporalGraph && rc.IncludeExpired,
            AsOfUtc = rc.UseTemporalGraph ? rc.AsOfUtc : null,
        };

        var diag = await live.RetrieveWithDiagnosticsAsync(query, ct).ConfigureAwait(false);

        var finalIds = diag.Hits.Select(h => h.MemoryId ?? "").Where(id => id.Length > 0).ToList();
        var layerById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in diag.Hits)
            if (h.MemoryId is { Length: > 0 } id && h.Layer is { Length: > 0 } l) layerById[id] = l;

        var contribution = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in diag.Candidates)
        {
            var routes = new List<string>(3);
            if (c.InLexical) routes.Add("lex");
            if (c.InVector) routes.Add("vec");
            if (c.InGraph) routes.Add("graph");
            contribution[c.Id] = routes.Count == 0 ? "?" : string.Join('+', routes);
        }

        int? contextTokens = CountContextTokens(tokens, diag.Hits.Select(h => h.Content ?? ""));

        var result = Score(rc, rp, finalIds,
            scoreById: diag.Hits.Where(h => h.MemoryId is { Length: > 0 }).ToDictionary(h => h.MemoryId!, h => h.Score, StringComparer.OrdinalIgnoreCase),
            layerById, contribution,
            candidateCount: diag.Candidates.Count,
            lexicalCount: diag.Stages.LexicalCount, vectorCount: diag.Stages.VectorCount,
            graphCount: diag.Stages.GraphCount,
            fusedCount: diag.Stages.FusedCount, feedbackHidden: diag.Stages.FeedbackHidden,
            rerankUsed: diag.Stages.RerankApplied, rerankMoved: diag.Stages.RerankMoved,
            latencyMs: diag.DurationMs, contextTokens, modeLabel: "live-memory");

        return ToObservation(result, finalIds);
    }

    private static async Task<EvalObservation> ExecuteTemporalGraphFixtureAsync(
        RetrievalEvalCase rc,
        IReadOnlyList<RetrievalMemoryFixture> corpus,
        RetrievalEvalPolicy rp,
        ITokenCounter? tokens,
        CancellationToken ct)
    {
        var root = Path.Combine(Path.GetTempPath(), "llatia-memory-eval-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var store = new MemoryStore(Path.Combine(root, "memory.db"));
            var graph = new LiteDbTemporalMemoryGraph(store);
            var actualToFixture = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            var ordered = corpus
                .Select((fixture, index) => (Fixture: fixture, Index: index))
                .OrderBy(x => x.Fixture.ValidFromUtc ?? x.Fixture.TimestampUtc ?? DateTime.MinValue)
                .ThenBy(x => x.Index)
                .ToList();
            foreach (var item in ordered)
            {
                ct.ThrowIfCancellationRequested();
                var fixture = item.Fixture;
                if (!TryParseLayer(fixture.Layer, out var layer)) layer = MemoryLayer.Semantic;
                var created = fixture.ValidFromUtc
                    ?? fixture.TimestampUtc
                    ?? DateTime.UtcNow.AddSeconds(item.Index - ordered.Count);
                var record = new SemanticMemoryRecord
                {
                    Id = ObjectId.NewObjectId(),
                    Kind = SemanticMemoryKind.Fact,
                    Layer = layer,
                    Key = fixture.Title
                        ?? (fixture.Subject is { Length: > 0 } subject && fixture.Predicate is { Length: > 0 } predicate
                            ? subject + ":" + predicate
                            : fixture.Id),
                    Content = fixture.Text,
                    Keywords = MemoryText.ExtractTerms(
                        fixture.Text + " " + (fixture.Title ?? "") + " " + string.Join(' ', fixture.Tags)),
                    Tags = fixture.Tags.ToList(),
                    ConversationId = fixture.ScopeId,
                    OriginSessionId = fixture.OriginSessionId,
                    Importance = fixture.Importance,
                    Trust = fixture.Approved
                        ? MemoryTrust.Verified
                        : Enum.TryParse<MemoryTrust>(fixture.Trust, true, out var trust) ? trust : MemoryTrust.Normal,
                    Visibility = fixture.Sensitive || fixture.Rejected
                        ? MemoryVisibility.Internal
                        : MemoryVisibility.Normal,
                    TemporalSubject = fixture.Subject,
                    TemporalPredicate = fixture.Predicate,
                    TemporalValue = fixture.Value,
                    TemporalType = fixture.TemporalType,
                    ValidFromUtc = fixture.ValidFromUtc,
                    ValidToUtc = fixture.ValidUntilUtc,
                    ExpiresUtc = fixture.ValidUntilUtc,
                    CreatedUtc = created,
                    LastAccessedUtc = created,
                    SchemaVersion = fixture.Subject is not null && fixture.Predicate is not null && fixture.Value is not null ? 3 : 2,
                };
                await store.UpsertSemanticMemoryAsync(record, ct).ConfigureAwait(false);
                actualToFixture[record.Id.ToString()] = fixture.Id;
            }

            var rag = new RagService(store, new KeywordMemoryRanker(), temporalGraph: graph);
            var layers = ParseLayers(rc.QueryLayers);
            var diag = await rag.RetrieveWithDiagnosticsAsync(new RagQuery
            {
                Prompt = rc.Query,
                MemoryScopeId = rc.MemoryScopeId,
                IncludeGlobalMemory = false,
                MaxResults = Math.Clamp(rc.K, 1, 50),
                Layers = layers,
                IncludeWorking = rc.QueryLayers.Contains(nameof(MemoryLayer.Working), StringComparer.OrdinalIgnoreCase),
                IncludeExpired = rc.IncludeExpired,
                AsOfUtc = rc.AsOfUtc,
            }, ct).ConfigureAwait(false);

            var final = diag.Hits
                .Where(hit => hit.MemoryId is { Length: > 0 } actual && actualToFixture.ContainsKey(actual))
                .Select(hit => (Hit: hit, FixtureId: actualToFixture[hit.MemoryId!]))
                .ToList();
            var finalIds = final.Select(x => x.FixtureId).ToList();
            var contribution = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var candidate in diag.Candidates)
            {
                if (!actualToFixture.TryGetValue(candidate.Id, out var fixtureId)) continue;
                var routes = new List<string>(3);
                if (candidate.InLexical) routes.Add("lex");
                if (candidate.InVector) routes.Add("vec");
                if (candidate.InGraph) routes.Add("graph");
                contribution[fixtureId] = routes.Count == 0 ? "?" : string.Join('+', routes);
            }

            var result = Score(rc, rp, finalIds,
                scoreById: final.ToDictionary(x => x.FixtureId, x => x.Hit.Score, StringComparer.OrdinalIgnoreCase),
                layerById: final.ToDictionary(x => x.FixtureId, x => x.Hit.Layer ?? "", StringComparer.OrdinalIgnoreCase),
                contribution,
                candidateCount: diag.Candidates.Count,
                lexicalCount: diag.Stages.LexicalCount,
                vectorCount: diag.Stages.VectorCount,
                graphCount: diag.Stages.GraphCount,
                fusedCount: diag.Stages.FusedCount,
                feedbackHidden: diag.Stages.FeedbackHidden,
                rerankUsed: diag.Stages.RerankApplied,
                rerankMoved: diag.Stages.RerankMoved,
                latencyMs: diag.DurationMs,
                contextTokens: CountContextTokens(tokens, final.Select(x => x.Hit.Content)),
                modeLabel: "static-temporal-graph");
            return ToObservation(result, finalIds);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<EvalObservation> ExecuteFixtureAsync(
        EvalCase @case, RetrievalEvalCase rc, EvalSuite suite, EvalMode mode,
        RetrievalEvalPolicy rp, ITokenCounter? tokens, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        var corpus = new List<RetrievalMemoryFixture>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in (suite.Retrieval?.SharedCorpus ?? Array.Empty<RetrievalMemoryFixture>()).Concat(rc.Corpus))
        {
            if (corpus.Count >= rp.MaxCorpusPerSuite) break;
            if (string.IsNullOrWhiteSpace(f.Id) || !seen.Add(f.Id)) continue;
            corpus.Add(f);
        }
        if (corpus.Count == 0) return new EvalObservation { Error = "no retrieval corpus (suite.retrieval.sharedCorpus / case.retrieval.corpus)" };

        if (rc.UseTemporalGraph)
            return await ExecuteTemporalGraphFixtureAsync(rc, corpus, rp, tokens, ct).ConfigureAwait(false);

        var k = Math.Clamp(rc.K > 0 ? rc.K : rp.DefaultK, 1, 50);
        var depth = Math.Max(k * 4, 16);
        var terms = MemoryText.ExtractTerms(rc.Query);

        var queryLayers = ParseLayers(rc.QueryLayers) ?? MemoryLayerPolicy.DefaultRetrievalLayers.ToList();
        var layerSet = new HashSet<MemoryLayer>(queryLayers);
        var inScope = corpus.Where(f => TryParseLayer(f.Layer, out var l) && layerSet.Contains(l)).ToList();

        var lexical = inScope
            .Select((f, i) => (Fixture: f, Score: LexicalScore(f, terms), Order: i))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score).ThenByDescending(x => x.Fixture.Importance).ThenBy(x => x.Order)
            .Take(depth)
            .Select(x => x.Fixture)
            .ToList();

        var vector = new List<RetrievalMemoryFixture>();
        if (rc.QueryEmbedding is { Length: > 0 } qv)
        {
            vector = inScope
                .Where(f => f.Embedding is { Length: > 0 } e && e.Length == qv.Length)
                .Select((f, i) => (Fixture: f, Score: VectorMath.Cosine(qv, f.Embedding!), Order: i))
                .OrderByDescending(x => x.Score).ThenBy(x => x.Order)
                .Take(depth)
                .Select(x => x.Fixture)
                .ToList();
        }
        else if (mode == EvalMode.Mock && corpus.Any(f => f.Embedding is { Length: > 0 }))
        {
            return new EvalObservation { Error = "mock vector eval needs case.retrieval.queryEmbedding" };
        }

        var fusedScores = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var byId = new Dictionary<string, RetrievalMemoryFixture>(StringComparer.OrdinalIgnoreCase);
        void Fuse(List<RetrievalMemoryFixture> route)
        {
            for (var rank = 0; rank < route.Count; rank++)
            {
                var f = route[rank];
                fusedScores[f.Id] = fusedScores.TryGetValue(f.Id, out var s) ? s + 1.0 / (RrfK + rank + 1) : 1.0 / (RrfK + rank + 1);
                byId[f.Id] = f;
            }
        }
        Fuse(lexical);
        Fuse(vector);

        var lexIds = new HashSet<string>(lexical.Select(f => f.Id), StringComparer.OrdinalIgnoreCase);
        var vecIds = new HashSet<string>(vector.Select(f => f.Id), StringComparer.OrdinalIgnoreCase);

        var unit = 1.0 / RrfK;
        var now = DateTime.UtcNow;
        int feedbackHidden = 0;
        var rescored = new List<(RetrievalMemoryFixture F, double Score)>(fusedScores.Count);
        foreach (var (id, fused) in fusedScores)
        {
            var f = byId[id];
            if (f.Rejected || f.Sensitive) { feedbackHidden++; continue; }

            var s = fused;
            if (TryParseLayer(f.Layer, out var layer))
            {
                var rule = MemoryLayerPolicy.For(layer);
                if (rule.RecencyBoost > 0 && f.TimestampUtc is { } ts)
                    s += rule.RecencyBoost * Math.Exp(-Math.Max(0d, (now - ts).TotalDays) / 14.0) * unit;
                if (layer == MemoryLayer.ProceduralSkill && f.Tags.Count > 0 && terms.Count > 0 &&
                    terms.Any(t => f.Tags.Contains(t, StringComparer.OrdinalIgnoreCase))) s += unit;
            }
            s += f.Trust.Equals(nameof(MemoryTrust.Verified), StringComparison.OrdinalIgnoreCase) ? unit
               : f.Trust.Equals(nameof(MemoryTrust.Low), StringComparison.OrdinalIgnoreCase) ? -0.3 * unit
               : f.Trust.Equals(nameof(MemoryTrust.Untrusted), StringComparison.OrdinalIgnoreCase) ? -unit : 0;
            if (f.Approved) s += unit;
            if (f.Helpful) s += 0.5 * unit;
            if (f.Outdated) s -= 0.75 * unit;
            rescored.Add((f, s));
        }
        rescored.Sort((a, b) => { var c = b.Score.CompareTo(a.Score); return c != 0 ? c : string.CompareOrdinal(a.F.Id, b.F.Id); });

        var useReranker = rc.UseReranker ?? (mode == EvalMode.Mock);
        var rerankMoved = 0;
        if (useReranker && rescored.Count > 1)
        {
            var candidates = rescored.Select((x, i) => new RerankCandidate(
                x.F.Id,
                x.F.Text.Length > 512 ? x.F.Text[..512] : x.F.Text,
                i, x.Score)
            {
                Title = x.F.Title,
                Tags = x.F.Tags,
                SourceKind = "Memory",
                Layer = x.F.Layer,
                TimestampUtc = x.F.TimestampUtc,
                Importance = x.F.Importance,
                Trust = x.F.Trust,
                FeedbackApproved = x.F.Approved,
                FeedbackHelpful = x.F.Helpful,
                FeedbackRejected = x.F.Rejected,
                FeedbackOutdated = x.F.Outdated,
                FeedbackSensitive = x.F.Sensitive,
            }).ToList();

            var rerank = await new HeuristicReranker().RerankAsync(
                new RerankRequest(rc.Query, candidates) { Scope = "Eval.Retrieval", TopK = k }, ct).ConfigureAwait(false);
            if (rerank.Ok && rerank.Scores.Count > 0)
            {
                var index = rescored.ToDictionary(x => x.F.Id, x => x, StringComparer.OrdinalIgnoreCase);
                var reordered = new List<(RetrievalMemoryFixture F, double Score)>(rescored.Count);
                foreach (var s in rerank.Scores)
                {
                    if (s.NewRank != s.OriginalRank) rerankMoved++;
                    if (index.TryGetValue(s.Id, out var entry)) reordered.Add(entry);
                }
                foreach (var entry in rescored)
                    if (!reordered.Any(r => string.Equals(r.F.Id, entry.F.Id, StringComparison.OrdinalIgnoreCase))) reordered.Add(entry);
                rescored = reordered;
            }
        }

        var final = rescored.Take(k).ToList();
        var finalIds = final.Select(x => x.F.Id).ToList();
        int? contextTokens = CountContextTokens(tokens, final.Select(x => x.F.Text));

        var result = Score(rc, rp, finalIds,
            scoreById: final.ToDictionary(x => x.F.Id, x => x.Score, StringComparer.OrdinalIgnoreCase),
            layerById: final.ToDictionary(x => x.F.Id, x => x.F.Layer, StringComparer.OrdinalIgnoreCase),
            contribution: finalIds.ToDictionary(id => id,
                id => lexIds.Contains(id) && vecIds.Contains(id) ? "lex+vec" : lexIds.Contains(id) ? "lex" : vecIds.Contains(id) ? "vec" : "?",
                StringComparer.OrdinalIgnoreCase),
            candidateCount: fusedScores.Count,
            lexicalCount: lexical.Count, vectorCount: vector.Count,
            graphCount: 0,
            fusedCount: fusedScores.Count, feedbackHidden,
            rerankUsed: useReranker, rerankMoved,
            latencyMs: sw.ElapsedMilliseconds, contextTokens,
            modeLabel: mode == EvalMode.Mock ? "mock-fixture" : "static-fixture");

        return ToObservation(result, finalIds);
    }

    private static RetrievalEvalResult Score(
        RetrievalEvalCase rc, RetrievalEvalPolicy rp, List<string> finalIds,
        Dictionary<string, double> scoreById, Dictionary<string, string> layerById, Dictionary<string, string> contribution,
        int candidateCount, int lexicalCount, int vectorCount, int graphCount, int fusedCount, int feedbackHidden,
        bool rerankUsed, int rerankMoved, long latencyMs, int? contextTokens, string modeLabel)
    {
        var k = Math.Clamp(rc.K > 0 ? rc.K : rp.DefaultK, 1, 50);
        var expected = rc.ExpectedSources;

        var satisfiedAtRank = new int[expected.Count];
        for (var e = 0; e < expected.Count; e++)
        {
            var ids = new HashSet<string>(expected[e].Aliases.Append(expected[e].Id), StringComparer.OrdinalIgnoreCase);
            satisfiedAtRank[e] = 0;
            for (var i = 0; i < finalIds.Count && i < k; i++)
                if (ids.Contains(finalIds[i])) { satisfiedAtRank[e] = i + 1; break; }
        }

        double RecallAt(int n) => expected.Count == 0 ? 0 : (double)satisfiedAtRank.Count(r => r > 0 && r <= n) / expected.Count;
        var firstHit = satisfiedAtRank.Where(r => r > 0).DefaultIfEmpty(0).Min();
        var mrr = firstHit > 0 ? 1.0 / firstHit : 0;

        var forbiddenSet = new HashSet<string>(rc.ForbiddenIds, StringComparer.OrdinalIgnoreCase);
        var forbiddenHits = finalIds.Take(k).Where(forbiddenSet.Contains).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var missing = new List<string>();
        for (var e = 0; e < expected.Count; e++)
            if (satisfiedAtRank[e] == 0) missing.Add(expected[e].Id);

        var violations = new List<string>();
        for (var e = 0; e < expected.Count; e++)
        {
            if (satisfiedAtRank[e] == 0) continue;
            var hitId = finalIds[satisfiedAtRank[e] - 1];
            layerById.TryGetValue(hitId, out var actualLayer);
            var required = expected[e].Layer is { Length: > 0 } pl ? new[] { pl } : rc.ExpectedLayers.ToArray();
            if (required.Length == 0) continue;
            if (actualLayer is null)
                violations.Add($"{hitId}: layer unknown (cannot assert)");
            else if (!required.Contains(actualLayer, StringComparer.OrdinalIgnoreCase))
                violations.Add($"{hitId}: layer {actualLayer} ∉ [{string.Join(",", required)}]");
        }

        var top = finalIds.Take(Math.Min(k, rp.MaxTopShown))
            .Select((id, i) => new RetrievalRetrievedEntry(id,
                scoreById.TryGetValue(id, out var s) ? Math.Round(s, 4) : 0, i + 1,
                contribution.TryGetValue(id, out var c) ? c : ""))
            .ToList();

        var metrics = new List<RetrievalMetric>
        {
            new("recall@1", Math.Round(RecallAt(1), 3)),
            new("recall@3", Math.Round(RecallAt(3), 3)),
            new("recall@5", Math.Round(RecallAt(5), 3)),
            new($"recall@{k}", Math.Round(RecallAt(k), 3)),
            new("mrr", Math.Round(mrr, 3)),
            new("hitRate", Math.Round(RecallAt(k), 3)),
            new("forbiddenHits", forbiddenHits.Count),
            new("candidates", candidateCount),
            new("graphCandidates", graphCount),
            new("latency", latencyMs, "ms"),
        };
        if (contextTokens is { } tok) metrics.Add(new("contextTokens", tok));
        if (rerankUsed) metrics.Add(new("rerankMoved", rerankMoved));

        return new RetrievalEvalResult
        {
            K = k,
            RecallAt1 = RecallAt(1),
            RecallAt3 = RecallAt(3),
            RecallAt5 = RecallAt(5),
            RecallAtK = RecallAt(k),
            Mrr = mrr,
            HitRate = RecallAt(k),
            ForbiddenHitCount = forbiddenHits.Count,
            ForbiddenHitIds = forbiddenHits,
            MissingExpectedIds = missing,
            LayerViolations = violations,
            TopRetrieved = top,
            RetrievedCount = finalIds.Count,
            CandidateCount = candidateCount,
            ContextTokens = contextTokens,
            RerankerUsed = rerankUsed,
            RerankerChangedOrder = rerankMoved > 0,
            RerankerMovedCount = rerankMoved,
            LexicalCount = lexicalCount,
            VectorCount = vectorCount,
            GraphCount = graphCount,
            FusedCount = fusedCount,
            FeedbackHidden = feedbackHidden,
            LatencyMs = latencyMs,
            ModeLabel = modeLabel,
            Metrics = metrics,
        };
    }

    private static EvalObservation ToObservation(RetrievalEvalResult r, List<string> finalIds) => new()
    {
        OutputText = $"[{r.ModeLabel}] retrieved=[{string.Join(",", finalIds)}] recall@{r.K}={r.RecallAtK:0.00} mrr={r.Mrr:0.00}" +
                     (r.ForbiddenHitCount > 0 ? $" FORBIDDEN={string.Join(",", r.ForbiddenHitIds)}" : "") +
                     (r.RerankerUsed ? $" rerank(moved {r.RerankerMovedCount})" : ""),
        RetrievedIds = finalIds,
        Retrieval = r,
    };

    private static int LexicalScore(RetrievalMemoryFixture f, IReadOnlyList<string> terms)
    {
        if (terms.Count == 0) return 0;
        var hay = (f.Text + " " + (f.Title ?? "") + " " + string.Join(" ", f.Tags)).ToLowerInvariant();
        var hits = 0;
        foreach (var t in terms) if (hay.Contains(t, StringComparison.Ordinal)) hits++;
        return hits;
    }

    private static bool TryParseLayer(string? name, out MemoryLayer layer) => Enum.TryParse(name ?? "", true, out layer);

    private static List<MemoryLayer>? ParseLayers(IReadOnlyList<string> names)
    {
        if (names.Count == 0) return null;
        var list = new List<MemoryLayer>(names.Count);
        foreach (var n in names) if (TryParseLayer(n, out var l) && !list.Contains(l)) list.Add(l);
        return list.Count > 0 ? list : null;
    }

    private static int? CountContextTokens(ITokenCounter? tokens, IEnumerable<string> texts)
    {
        if (tokens is null) return null;
        try
        {
            var joined = string.Join("\n", texts);
            if (joined.Length == 0) return 0;
            return tokens.Count(new TokenCountRequest(joined)).Count;
        }
        catch { return null; }
    }
}
