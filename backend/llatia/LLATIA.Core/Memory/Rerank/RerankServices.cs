using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Events;

namespace LLATIA.Core.Memory.Rerank
{

    public sealed class HeuristicReranker : IReranker
    {
        public RerankProviderKind Kind => RerankProviderKind.Heuristic;

        private static readonly IReadOnlyDictionary<string, double> DefaultSourceWeights =
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                ["Memory"] = 1.0,
                ["File"] = 0.95,
                ["Research"] = 0.95,
                ["Web"] = 0.9,
                ["Tool"] = 0.9,
            };

        private readonly RerankPolicy _policy;

        public HeuristicReranker(RerankPolicy? policy = null) => _policy = policy ?? new RerankPolicy();

        public Task<RerankResult> RerankAsync(RerankRequest request, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            var sw = Stopwatch.StartNew();
            var w = _policy.Weights;
            var now = DateTime.UtcNow;

            var queryLower = (request.Query ?? string.Empty).Trim().ToLowerInvariant();
            var terms = MemoryText.ExtractTerms(request.Query);

            var seenContent = new HashSet<string>(StringComparer.Ordinal);

            var scored = new List<RerankScore>(request.Candidates.Count);
            var raw = new List<(RerankCandidate Cand, double Score)>(request.Candidates.Count);

            foreach (var cand in request.Candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var contentLower = (cand.Content ?? string.Empty).ToLowerInvariant();
                double score = 0;

                score += w.OriginalRankPrior / (1.0 + 0.1 * Math.Max(0, cand.OriginalRank));

                if (terms.Count > 0)
                {
                    int hit = 0;
                    foreach (var t in terms) { if (contentLower.Contains(t, StringComparison.Ordinal)) hit++; }
                    score += w.TermCoverage * ((double)hit / terms.Count);
                }

                if (queryLower.Length >= 6 && contentLower.Contains(queryLower, StringComparison.Ordinal))
                    score += w.ExactPhrase;

                if (terms.Count > 0)
                {
                    var titleLower = cand.Title?.ToLowerInvariant();
                    int hit = 0;
                    foreach (var t in terms)
                    {
                        if (titleLower is not null && titleLower.Contains(t, StringComparison.Ordinal)) { hit++; continue; }
                        if (cand.Tags is { Count: > 0 })
                        {
                            foreach (var tag in cand.Tags)
                            {
                                if (tag is not null && tag.Contains(t, StringComparison.OrdinalIgnoreCase)) { hit++; break; }
                            }
                        }
                    }
                    if (hit > 0) score += w.TitleTagMatch * Math.Min(1.0, (double)hit / terms.Count);
                }

                bool recencySensitive =
                    string.Equals(cand.SourceKind, "Web", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(cand.Layer, nameof(MemoryLayer.Episodic), StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(cand.Layer, nameof(MemoryLayer.Working), StringComparison.OrdinalIgnoreCase);
                if (recencySensitive && cand.TimestampUtc is { } ts)
                {
                    var ageDays = Math.Max(0d, (now - ts).TotalDays);
                    score += w.Recency * Math.Exp(-ageDays / 14.0);
                }

                score += w.Importance * Math.Clamp(cand.Importance, 0d, 1d);

                if (cand.FeedbackApproved) score += w.FeedbackBoost;
                if (cand.FeedbackHelpful) score += 0.5 * w.FeedbackBoost;
                if (cand.FeedbackRejected) score -= w.FeedbackPenalty;
                if (cand.FeedbackOutdated) score -= 0.75 * w.FeedbackPenalty;
                if (cand.FeedbackSensitive) score -= 0.5 * w.FeedbackPenalty;

                if (string.Equals(cand.Trust, nameof(MemoryTrust.Verified), StringComparison.OrdinalIgnoreCase)) score += w.TrustVerified;
                else if (string.Equals(cand.Trust, nameof(MemoryTrust.Low), StringComparison.OrdinalIgnoreCase)) score -= w.TrustLow;
                else if (string.Equals(cand.Trust, nameof(MemoryTrust.Untrusted), StringComparison.OrdinalIgnoreCase)) score -= w.TrustUntrusted;

                score *= SourceWeight(cand.SourceKind);
                if (cand.Layer is { Length: > 0 } layer && _policy.LayerWeights is { } lw &&
                    lw.TryGetValue(layer, out var lmul)) score *= lmul;

                var key = NormalizeForDup(contentLower);
                if (key.Length > 0 && !seenContent.Add(key)) score -= w.DuplicatePenalty;

                if (string.Equals(cand.SourceKind, "Web", StringComparison.OrdinalIgnoreCase) &&
                    cand.TimestampUtc is { } wts && (now - wts).TotalDays > _policy.StaleWebDays)
                    score -= w.StaleWebPenalty;

                raw.Add((cand, score));
            }

            raw.Sort(static (a, b) =>
            {
                var c = b.Score.CompareTo(a.Score);
                return c != 0 ? c : a.Cand.OriginalRank.CompareTo(b.Cand.OriginalRank);
            });
            for (int i = 0; i < raw.Count; i++)
                scored.Add(new RerankScore(raw[i].Cand.Id, raw[i].Score, raw[i].Cand.OriginalRank, i));

            return Task.FromResult(new RerankResult(true, Kind, scored, sw.Elapsed.TotalMilliseconds));
        }

        private double SourceWeight(string sourceKind)
        {
            var map = _policy.SourceKindWeights ?? DefaultSourceWeights;
            return map.TryGetValue(sourceKind ?? "Memory", out var v) ? v : 1.0;
        }

        private static string NormalizeForDup(string contentLower)
        {
            if (string.IsNullOrWhiteSpace(contentLower)) return string.Empty;
            var sb = new System.Text.StringBuilder(Math.Min(contentLower.Length, 256));
            bool lastWs = false;
            foreach (var ch in contentLower)
            {
                if (char.IsWhiteSpace(ch))
                {
                    if (!lastWs) { sb.Append(' '); lastWs = true; }
                }
                else { sb.Append(ch); lastWs = false; }
                if (sb.Length >= 256) break;
            }
            return sb.ToString().Trim();
        }
    }

    public sealed class RerankerProvider : IRerankerProvider, IDisposable
    {
        private readonly object _gate = new();
        private readonly Func<bool>? _enabled;
        private readonly IDomainEventBus? _bus;
        private readonly IReranker _heuristic;
        private readonly IReranker? _custom;

        private long _requests, _fallbacks, _failures;
        private int _lastCandidates, _lastMoved;
        private double _lastDurationMs;
        private DateTimeOffset? _lastUsedUtc;
        private string? _lastError;
        private bool _disposed;

        public RerankerProvider(
            Func<bool>? enabled = null,
            RerankPolicy? policy = null,
            IDomainEventBus? bus = null,
            IReranker? customReranker = null)
        {
            _enabled = enabled;
            Policy = policy ?? new RerankPolicy();
            _bus = bus;
            _custom = customReranker;
            _heuristic = new HeuristicReranker(Policy);
        }

        public bool Enabled => !_disposed && Policy.Provider != RerankProviderKind.Disabled && (_enabled?.Invoke() ?? false);

        public RerankPolicy Policy { get; }

        public RerankDiagnostics Diagnostics
        {
            get
            {
                lock (_gate)
                {
                    return new RerankDiagnostics(
                        Enabled, Policy.Provider, _requests, _fallbacks, _failures,
                        _lastCandidates, _lastMoved, _lastDurationMs, _lastUsedUtc, _lastError);
                }
            }
        }

        public event Action? Changed;

        public async Task<IReadOnlyList<RerankScore>?> TryRerankAsync(
            RerankRequest request, CancellationToken cancellationToken = default)
        {
            if (request is null || request.Candidates.Count <= 1) return null;
            if (!Enabled) return null;

            var (reranker, fallbackReason) = Resolve(request);
            if (reranker is null) return null;

            IReadOnlyList<RerankCandidate> capped = request.Candidates;
            if (capped.Count > Policy.MaxCandidates)
            {
                var head = new List<RerankCandidate>(Policy.MaxCandidates);
                for (int i = 0; i < Policy.MaxCandidates; i++) head.Add(request.Candidates[i]);
                capped = head;
            }
            var prepared = new List<RerankCandidate>(capped.Count);
            foreach (var c in capped)
            {
                var content = c.Content ?? string.Empty;
                if (content.Length > Policy.MaxSnippetChars) content = content[..Policy.MaxSnippetChars];
                var title = c.Title;
                if (title is { Length: > 128 }) title = title[..128];
                prepared.Add(c with { Content = content, Title = title });
            }
            var effective = request with { Candidates = prepared };

            _bus?.Publish(new RerankStartedEvent(request.Scope, prepared.Count) { Source = "Memory" });
            if (fallbackReason is not null)
                _bus?.Publish(new RerankFallbackUsedEvent(request.Scope, fallbackReason) { Source = "Memory" });

            var sw = Stopwatch.StartNew();
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(Policy.Timeout);

                var result = await reranker.RerankAsync(effective, cts.Token).ConfigureAwait(false);
                if (!result.Ok || result.Scores.Count == 0)
                {
                    RecordFallback(prepared.Count, sw.Elapsed.TotalMilliseconds, result.Error ?? "provider returned no order");
                    _bus?.Publish(new RerankFallbackUsedEvent(request.Scope, result.Error ?? "no order") { Source = "Memory" });
                    return null;
                }

                int moved = 0;
                foreach (var s in result.Scores) { if (s.NewRank != s.OriginalRank) moved++; }
                lock (_gate)
                {
                    _requests++;
                    if (fallbackReason is not null) _fallbacks++;
                    _lastCandidates = prepared.Count;
                    _lastMoved = moved;
                    _lastDurationMs = sw.Elapsed.TotalMilliseconds;
                    _lastUsedUtc = DateTimeOffset.UtcNow;
                    _lastError = null;
                }
                _bus?.Publish(new RerankCompletedEvent(
                    request.Scope, prepared.Count, moved, sw.Elapsed.TotalMilliseconds, reranker.Kind) { Source = "Memory" });
                Changed?.Invoke();
                return result.Scores;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                RecordFallback(prepared.Count, sw.Elapsed.TotalMilliseconds, "timeout");
                _bus?.Publish(new RerankFallbackUsedEvent(request.Scope, $"timeout after {Policy.Timeout.TotalMilliseconds:0} ms") { Source = "Memory" });
                Changed?.Invoke();
                return null;
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    _requests++;
                    _failures++;
                    _lastCandidates = prepared.Count;
                    _lastDurationMs = sw.Elapsed.TotalMilliseconds;
                    _lastUsedUtc = DateTimeOffset.UtcNow;
                    _lastError = ex.GetType().Name;
                }
                _bus?.Publish(new RerankFailedEvent(request.Scope, ex.GetType().Name) { Source = "Memory" });
                Changed?.Invoke();
                return null;
            }
        }

        private (IReranker? Reranker, string? FallbackReason) Resolve(RerankRequest request)
        {
            switch (Policy.Provider)
            {
                case RerankProviderKind.Disabled:
                    return (null, null);

                case RerankProviderKind.Heuristic:
                    return (_heuristic, null);

                case RerankProviderKind.CustomProvider when _custom is not null:
                    return (_custom, null);

                case RerankProviderKind.CloudProvider when request.ContainsSensitive || !request.AllowCloud:
                    return (_heuristic, "cloud rerank blocked (sensitive/local-only) → heuristic");

                default:
                    return (_heuristic, $"{Policy.Provider} unavailable → heuristic");
            }
        }

        private void RecordFallback(int candidates, double durationMs, string error)
        {
            lock (_gate)
            {
                _requests++;
                _fallbacks++;
                _lastCandidates = candidates;
                _lastDurationMs = durationMs;
                _lastUsedUtc = DateTimeOffset.UtcNow;
                _lastError = error;
            }
        }

        public void Dispose() => _disposed = true;
    }
}
