using System.Collections.Concurrent;

namespace LLATIA.Agent.Routing;

public sealed class AdaptiveProviderRouter
{
    private const int MaximumRecentDecisions = 100;
    private const double IneligibleRouteScore = 0d;
    private readonly ConcurrentDictionary<string, MutableHealth> _health =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _feedbackBias =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _oneShotOverrides =
        new(StringComparer.Ordinal);
    private readonly object _decisionGate = new();
    private readonly Queue<AdaptiveRouteDecision> _recent = new();
    private readonly AdaptiveRoutingReceiptStore? _receipts;

    public AdaptiveProviderRouter(AdaptiveRoutingReceiptStore? receipts = null)
    {
        _receipts = receipts;
        foreach (var decision in receipts?.RecentDecisions.Reverse()
                 ?? Array.Empty<AdaptiveRouteDecision>())
        {
            _recent.Enqueue(decision);
            while (_recent.Count > MaximumRecentDecisions) _recent.Dequeue();
        }
        foreach (var feedback in receipts?.Feedback ?? Array.Empty<AdaptiveRouteFeedback>())
        {
            ApplyFeedbackBias(feedback);
        }
    }

    public event Action? Changed;

    public IReadOnlyList<AdaptiveRouteDecision> RecentDecisions
    {
        get
        {
            lock (_decisionGate)
            {
                return _recent.Reverse().ToArray();
            }
        }
    }

    public string ReceiptHealth => _receipts?.Health ?? "memory-only";

    public bool RequestOneShotOverride(string sessionId, string providerId, string model)
    {
        if (string.IsNullOrWhiteSpace(sessionId)
            || string.IsNullOrWhiteSpace(providerId)
            || string.IsNullOrWhiteSpace(model))
        {
            return false;
        }
        _oneShotOverrides[sessionId] = $"{providerId.Trim()}::{model.Trim()}";
        RaiseChanged();
        return true;
    }

    public string? GetOneShotOverride(string sessionId)
        => _oneShotOverrides.TryGetValue(sessionId, out var candidate) ? candidate : null;

    public void CancelOneShotOverride(string sessionId)
    {
        if (_oneShotOverrides.TryRemove(sessionId, out _)) RaiseChanged();
    }

    public bool RecordFeedback(
        string decisionId,
        AdaptiveRouteFeedbackKind kind,
        string? replacementCandidateId = null)
    {
        AdaptiveRouteDecision? decision;
        lock (_decisionGate)
        {
            decision = _recent.LastOrDefault(item => string.Equals(
                item.DecisionId,
                decisionId,
                StringComparison.Ordinal));
        }
        if (decision is null || string.IsNullOrWhiteSpace(decision.SelectedCandidateId))
        {
            return false;
        }

        var feedback = new AdaptiveRouteFeedback(
            $"feedback_{Guid.NewGuid():N}",
            decision.DecisionId,
            decision.SelectedCandidateId,
            kind,
            replacementCandidateId?.Trim() ?? string.Empty,
            DateTimeOffset.UtcNow);
        ApplyFeedbackBias(feedback);
        _receipts?.RecordFeedback(feedback);
        RaiseChanged();
        return true;
    }

    public AdaptiveRouteDecision Decide(
        IReadOnlyList<AdaptiveProviderCandidate> candidates,
        ProviderRoutingInput input,
        AdaptiveRoutingPolicy policy,
        Func<AdaptiveProviderCandidate, LocalModelAdmission>? localAdmission = null,
        string? turnOverride = null)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(policy);

        if (candidates.Count == 0)
        {
            return Remember(new AdaptiveRouteDecision
            {
                DecisionId = NewDecisionId(input),
                Reason = "No configured provider route is available.",
            }, input);
        }

        var localOnly = policy.RequireLocalOnly
                        || policy.Objective == AdaptiveRoutingObjective.PrivacyLock
                        || input.Sensitivity == ProviderDataSensitivity.Confidential;
        var ranks = new List<AdaptiveRouteRank>(candidates.Count);
        var costs = new Dictionary<string, decimal?>(StringComparer.Ordinal);
        var latencies = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var candidate in candidates)
        {
            var health = Snapshot(candidate.Id);
            var cost = EstimateCost(candidate, input);
            var latency = EstimateLatency(candidate, health);
            var admission = candidate.IsLocal && localAdmission is not null
                ? localAdmission(candidate)
                : null;
            var rejection = Eligibility(candidate, input, policy, localOnly, admission);
            if (rejection is null && health.RetryAfter > DateTimeOffset.UtcNow)
            {
                rejection = $"provider health cooldown until {health.RetryAfter:O}";
            }
            if (rejection is null && policy.Objective == AdaptiveRoutingObjective.CostCap
                                  && policy.CostCapUsd is { } cap)
            {
                if (!candidate.IsLocal && cost is null)
                {
                    rejection = "cloud price is unknown under cost-cap policy";
                }
                else if (cost > cap)
                {
                    rejection = $"estimated cost ${cost.Value:0.####} exceeds ${cap:0.####} cap";
                }
            }
            costs[candidate.Id] = cost;
            latencies[candidate.Id] = latency;
            if (rejection is not null)
            {
                ranks.Add(new AdaptiveRouteRank(
                    candidate.Id,
                    candidate.Route.ProviderId,
                    candidate.Route.Model,
                    Eligible: false,
                    Score: IneligibleRouteScore,
                    rejection));
                continue;
            }

            var feedbackBias = FeedbackAdjustment(candidate.Id);
            var score = Score(
                candidate,
                input,
                policy,
                health,
                cost,
                latency,
                admission?.IsWarm == true)
                + (admission?.ScoreAdjustment ?? 0)
                + feedbackBias;
            score = double.IsFinite(score) ? score : IneligibleRouteScore;
            ranks.Add(new AdaptiveRouteRank(
                candidate.Id,
                candidate.Route.ProviderId,
                candidate.Route.Model,
                Eligible: true,
                score,
                ExplainScore(
                    candidate,
                    input,
                    policy,
                    health,
                    cost,
                    latency,
                    feedbackBias,
                    admission)));
        }

        var requestedOverride = turnOverride;
        if (string.IsNullOrWhiteSpace(requestedOverride))
            _oneShotOverrides.TryRemove(input.SessionId, out requestedOverride);
        var overrideRank = string.IsNullOrWhiteSpace(requestedOverride)
            ? null
            : ranks.FirstOrDefault(rank => CandidateMatches(
                candidates,
                rank.CandidateId,
                requestedOverride));
        var overrideApplied = overrideRank?.Eligible == true;
        var selectedRank = overrideApplied
            ? overrideRank
            : policy.Enabled
            ? ranks.Where(rank => rank.Eligible)
                .OrderByDescending(rank => rank.Score)
                .ThenBy(rank => candidates.ToList().FindIndex(candidate => candidate.Id == rank.CandidateId))
                .FirstOrDefault()
            : ranks.FirstOrDefault(rank => rank.Eligible);
        var ranked = ranks
            .OrderByDescending(rank => rank.Eligible)
            .ThenByDescending(rank => rank.Score)
            .ThenBy(rank => candidates.ToList().FindIndex(candidate => candidate.Id == rank.CandidateId))
            .ToArray();
        if (selectedRank is null)
        {
            var rejected = string.Join("; ", ranks.Select(rank =>
                $"{rank.ProviderId}/{rank.Model}: {rank.Reason}"));
            return Remember(new AdaptiveRouteDecision
            {
                DecisionId = NewDecisionId(input),
                OverrideCandidateId = requestedOverride ?? string.Empty,
                Reason = Clip(
                    $"No route satisfied privacy, capability, budget, health, and local-resource policy. {rejected}",
                    900),
                RankedCandidates = ranked,
            }, input);
        }

        var selected = candidates.First(candidate => candidate.Id == selectedRank.CandidateId);
        var cloudFallback = !selected.IsLocal && !selected.IsPrimary;
        var mode = policy.Enabled ? policy.Objective.ToString() : "configured order";
        var overrideExplanation = string.IsNullOrWhiteSpace(requestedOverride)
            ? string.Empty
            : overrideApplied
                ? $"one-shot user override {requestedOverride}; "
                : $"requested override {requestedOverride} was blocked or unavailable; ";
        return Remember(new AdaptiveRouteDecision
        {
            DecisionId = NewDecisionId(input),
            IsSatisfied = true,
            SelectedCandidateId = selected.Id,
            ProviderId = selected.Route.ProviderId,
            Model = selected.Route.Model,
            DataBoundary = selected.IsLocal ? "local-only model transport" : "cloud provider transport",
            EstimatedCostUsd = costs[selected.Id],
            EstimatedLatencyMilliseconds = latencies[selected.Id],
            CloudFallbackUsed = cloudFallback,
            UserOverrideApplied = overrideApplied,
            OverrideCandidateId = requestedOverride ?? string.Empty,
            Reason = Clip(
                $"{overrideExplanation}{mode}; task={input.TaskKind}; sensitivity={input.Sensitivity}; chose "
                + $"{selected.Route.ProviderId}/{selected.Route.Model}; {selectedRank.Reason}",
                900),
            RankedCandidates = ranked,
        }, input);
    }

    public void ReportSuccess(string candidateId, TimeSpan elapsed)
    {
        var state = _health.GetOrAdd(candidateId, _ => new MutableHealth());
        lock (state)
        {
            state.Successes++;
            state.ConsecutiveFailures = 0;
            state.AverageLatencyMs = state.AverageLatencyMs <= 0
                ? elapsed.TotalMilliseconds
                : (state.AverageLatencyMs * 0.8) + (elapsed.TotalMilliseconds * 0.2);
            state.RetryAfter = null;
        }
        RaiseChanged();
    }

    public void ReportFailure(string candidateId, bool rateLimited, DateTimeOffset? retryAfter = null)
    {
        var state = _health.GetOrAdd(candidateId, _ => new MutableHealth());
        lock (state)
        {
            state.Failures++;
            state.ConsecutiveFailures++;
            state.RetryAfter = retryAfter
                               ?? (rateLimited ? DateTimeOffset.UtcNow.AddMinutes(1) : state.RetryAfter);
        }
        RaiseChanged();
    }

    public ProviderHealthSnapshot Snapshot(string candidateId)
    {
        if (!_health.TryGetValue(candidateId, out var state))
        {
            return new ProviderHealthSnapshot(candidateId, 1, 0, 0, null);
        }

        lock (state)
        {
            var total = state.Successes + state.Failures;
            return new ProviderHealthSnapshot(
                candidateId,
                total == 0 ? 1 : (double)state.Successes / total,
                state.ConsecutiveFailures,
                state.AverageLatencyMs,
                state.RetryAfter);
        }
    }

    private static string? Eligibility(
        AdaptiveProviderCandidate candidate,
        ProviderRoutingInput input,
        AdaptiveRoutingPolicy policy,
        bool localOnly,
        LocalModelAdmission? localAdmission)
    {
        if (localOnly && !candidate.IsLocal)
        {
            return "blocked by local-only/privacy policy";
        }
        if (!string.IsNullOrWhiteSpace(candidate.PolicyBlockReason))
        {
            return candidate.PolicyBlockReason;
        }
        if (!candidate.IsLocal && !candidate.IsPrimary
                               && (!policy.AllowCloudFallback || !policy.CloudFallbackWasExplicitlyAuthorized))
        {
            return "cloud fallback has not been explicitly authorized";
        }
        if (input.RequiresTools && !candidate.Metadata.SupportsTools)
        {
            return "model does not support tools";
        }
        if (input.RequiresVision && !candidate.Metadata.SupportsVision)
        {
            return "model does not support vision";
        }
        if (input.RequiresReasoning && policy.Objective == AdaptiveRoutingObjective.QualityMax
                                    && !candidate.Metadata.SupportsReasoning)
        {
            return "quality-max requires reasoning support for this task";
        }
        if (candidate.Runtime.CurrentRoute is null)
        {
            return "provider route metadata is unavailable";
        }
        if (candidate.IsLocal && localAdmission is not null)
        {
            if (!localAdmission.Allowed)
            {
                return localAdmission.Reason;
            }
        }
        return null;
    }

    private static double Score(
        AdaptiveProviderCandidate candidate,
        ProviderRoutingInput input,
        AdaptiveRoutingPolicy policy,
        ProviderHealthSnapshot health,
        decimal? cost,
        int latency,
        bool isWarm)
    {
        var score = candidate.IsPrimary ? 15d : 0d;
        score += health.SuccessRate * 40;
        score -= health.ConsecutiveFailures * 25;
        if (health.RetryAfter > DateTimeOffset.UtcNow)
        {
            score -= 1_000;
        }
        if (candidate.Metadata.SupportsReasoning && input.RequiresReasoning)
        {
            score += 18;
        }
        if (candidate.Metadata.SupportsVision && input.RequiresVision)
        {
            score += 20;
        }
        if (isWarm)
        {
            score += 15;
        }
        score += Math.Min(20, Math.Log2(Math.Max(1, candidate.Metadata.ContextWindow / 4096d)) * 3);

        switch (policy.Objective)
        {
            case AdaptiveRoutingObjective.LocalFirst:
            case AdaptiveRoutingObjective.PrivacyLock:
                score += candidate.IsLocal ? 70 : -70;
                break;
            case AdaptiveRoutingObjective.CostCap:
                score += candidate.IsLocal ? 50 : -(double)(cost ?? 5m) * 100;
                break;
            case AdaptiveRoutingObjective.QualityMax:
                score += candidate.Metadata.SupportsReasoning ? 35 : 0;
                score += candidate.Metadata.SupportsVision ? 10 : 0;
                break;
            case AdaptiveRoutingObjective.Deadline:
                score -= latency / 100d;
                if (latency <= policy.DeadlineMilliseconds)
                {
                    score += 35;
                }
                break;
            default:
                score += candidate.IsLocal ? 8 : 0;
                score -= latency / 500d;
                score -= (double)(cost ?? 0m) * 20;
                break;
        }
        return score;
    }

    private static decimal? EstimateCost(AdaptiveProviderCandidate candidate, ProviderRoutingInput input)
    {
        if (candidate.IsLocal)
        {
            return 0m;
        }
        var pricing = candidate.Metadata.Pricing;
        if (pricing?.InputCostPerMillion is null || pricing.OutputCostPerMillion is null)
        {
            return null;
        }
        return ((decimal)input.EstimatedInputTokens / 1_000_000m * pricing.InputCostPerMillion.Value)
               + ((decimal)input.EstimatedOutputTokens / 1_000_000m * pricing.OutputCostPerMillion.Value);
    }

    private static int EstimateLatency(AdaptiveProviderCandidate candidate, ProviderHealthSnapshot health)
    {
        if (health.AverageLatencyMilliseconds > 0)
        {
            return (int)Math.Clamp(health.AverageLatencyMilliseconds, 1, int.MaxValue);
        }
        return candidate.IsLocal ? 900 : 1_800;
    }

    private static string ExplainScore(
        AdaptiveProviderCandidate candidate,
        ProviderRoutingInput input,
        AdaptiveRoutingPolicy policy,
        ProviderHealthSnapshot health,
        decimal? cost,
        int latency,
        int feedbackBias,
        LocalModelAdmission? admission)
    {
        var costText = cost is null ? "cost unknown" : $"estimated ${cost.Value:0.####}";
        var feedbackText = feedbackBias == 0 ? string.Empty : $"; feedback {feedbackBias:+#;-#;0}";
        var warmText = admission?.IsWarm == true ? "; warm cache" : string.Empty;
        var resourceText = admission is null
            ? string.Empty
            : $"; resource {admission.ResourceProfile}: {admission.Reason}"
              + (admission.WillQueue ? "; queued" : string.Empty);
        return $"{(candidate.IsLocal ? "local" : "cloud")}; {costText}; ~{latency} ms; "
               + $"health {health.SuccessRate:P0}; context {candidate.Metadata.ContextWindow:N0}; "
               + $"objective {policy.Objective}; task {input.TaskKind}{warmText}{resourceText}{feedbackText}";
    }

    private AdaptiveRouteDecision Remember(
        AdaptiveRouteDecision decision,
        ProviderRoutingInput input)
    {
        decision = decision with
        {
            SessionFingerprint = AdaptiveRoutingReceiptStore.Fingerprint(input.SessionId),
            TurnFingerprint = AdaptiveRoutingReceiptStore.Fingerprint(input.TurnId),
        };
        lock (_decisionGate)
        {
            _recent.Enqueue(decision);
            while (_recent.Count > MaximumRecentDecisions)
            {
                _recent.Dequeue();
            }
        }
        _receipts?.RecordDecision(decision);
        RaiseChanged();
        return decision;
    }

    private int FeedbackAdjustment(string candidateId)
        => _feedbackBias.TryGetValue(candidateId, out var adjustment)
            ? Math.Clamp(adjustment, -60, 60)
            : 0;

    private void ApplyFeedbackBias(AdaptiveRouteFeedback feedback)
    {
        var selectedDelta = feedback.Kind == AdaptiveRouteFeedbackKind.Helpful ? 8 : -18;
        _feedbackBias.AddOrUpdate(
            feedback.SelectedCandidateId,
            selectedDelta,
            (_, current) => Math.Clamp(current + selectedDelta, -60, 60));
        if (!string.IsNullOrWhiteSpace(feedback.ReplacementCandidateId))
        {
            _feedbackBias.AddOrUpdate(
                feedback.ReplacementCandidateId,
                20,
                (_, current) => Math.Clamp(current + 20, -60, 60));
        }
    }

    private static bool CandidateMatches(
        IReadOnlyList<AdaptiveProviderCandidate> candidates,
        string candidateId,
        string requested)
    {
        var candidate = candidates.FirstOrDefault(item => string.Equals(
            item.Id,
            candidateId,
            StringComparison.Ordinal));
        return candidate is not null
               && (string.Equals(candidate.Id, requested, StringComparison.OrdinalIgnoreCase)
                   || string.Equals(
                       $"{candidate.Route.ProviderId}::{candidate.Route.Model}",
                       requested,
                       StringComparison.OrdinalIgnoreCase));
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); } catch { }
    }

    private static string NewDecisionId(ProviderRoutingInput input)
        => $"route_{AdaptiveRoutingReceiptStore.Fingerprint(input.SessionId)}_"
           + $"{AdaptiveRoutingReceiptStore.Fingerprint(input.TurnId)}_{Guid.NewGuid():N}";

    private static string Clip(string value, int max)
        => value.Length <= max ? value : value[..max] + "…";

    private sealed class MutableHealth
    {
        public long Successes;
        public long Failures;
        public int ConsecutiveFailures;
        public double AverageLatencyMs;
        public DateTimeOffset? RetryAfter;
    }
}
