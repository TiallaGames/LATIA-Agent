using System.Diagnostics;
using System.Runtime.CompilerServices;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Providers;

namespace LLATIA.Agent.Routing;

public sealed class AdaptiveProviderRuntime : IProviderRuntime
{
    private readonly IReadOnlyList<AdaptiveProviderCandidate> _candidates;
    private readonly AdaptiveProviderRouter _router;
    private readonly LocalModelResourceScheduler _resources;
    private readonly AdaptiveRoutingPolicy _policy;
    private readonly int _attemptsPerRoute;
    private readonly object _gate = new();
    private AdaptiveRouteDecision? _decision;
    private string? _decisionTurnId;
    private int _routeIndex;
    private int _failuresOnRoute;
    private int _requiredContextTokens;
    private Stopwatch _attemptClock = Stopwatch.StartNew();

    public AdaptiveProviderRuntime(
        IReadOnlyList<AdaptiveProviderCandidate> candidates,
        AdaptiveProviderRouter router,
        LocalModelResourceScheduler resources,
        AdaptiveRoutingPolicy policy,
        int attemptsPerRoute)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        if (candidates.Count == 0) throw new ArgumentException("At least one route is required.", nameof(candidates));
        _candidates = candidates;
        _router = router ?? throw new ArgumentNullException(nameof(router));
        _resources = resources ?? throw new ArgumentNullException(nameof(resources));
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _attemptsPerRoute = Math.Max(1, attemptsPerRoute);
    }

    public IModelProvider Current
    {
        get
        {
            var candidate = CurrentCandidate;
            int requiredContextTokens;
            lock (_gate) requiredContextTokens = _requiredContextTokens;
            IModelProvider provider = new ModelOverrideProvider(
                candidate.Runtime.Current,
                candidate.Route.Model);
            return candidate.IsLocal
                ? new ResourceCoordinatedProvider(
                    provider,
                    candidate,
                    _resources,
                    _policy,
                    requiredContextTokens)
                : provider;
        }
    }

    public ProviderRuntimeRoute? CurrentRoute => CurrentCandidate.Route;

    public AdaptiveRouteDecision? LastRouteDecision
    {
        get { lock (_gate) return _decision; }
    }

    public ValueTask PrepareRouteAsync(
        ProviderRoutingInput input,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? turnOverride;
        lock (_gate)
        {
            turnOverride = string.Equals(_decisionTurnId, input.TurnId, StringComparison.Ordinal)
                ? _decision?.OverrideCandidateId : null;
        }
        var decision = _router.Decide(
            _candidates,
            input,
            _policy,
            candidate => _resources.Preview(
                candidate,
                _policy,
                input.EstimatedInputTokens + input.EstimatedOutputTokens),
            turnOverride);
        lock (_gate)
        {
            _decision = decision;
            _decisionTurnId = input.TurnId;
        }
        if (!decision.IsSatisfied)
        {
            throw new ProviderRoutingException(decision.Reason);
        }
        var index = FindCandidateIndex(decision.SelectedCandidateId);
        if (index < 0)
        {
            throw new ProviderRoutingException("The selected provider route no longer exists.");
        }
        lock (_gate)
        {
            _routeIndex = index;
            _failuresOnRoute = 0;
            _requiredContextTokens = Math.Clamp(
                input.EstimatedInputTokens + input.EstimatedOutputTokens,
                1,
                4_000_000);
            _attemptClock = Stopwatch.StartNew();
        }
        return ValueTask.CompletedTask;
    }

    public async ValueTask<bool> TryRotateCredentialAsync(
        ClassifiedAgentError error,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(error);
        cancellationToken.ThrowIfCancellationRequested();
        var current = CurrentCandidate;
        if (await current.Runtime.TryRotateCredentialAsync(error, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        _router.ReportFailure(
            current.Id,
            rateLimited: error.StatusCode == 429
                         || error.Reason is AgentFailureReason.RateLimit
                             or AgentFailureReason.UsageLimit,
            error.RetryAt);
        lock (_gate)
        {
            _failuresOnRoute++;
            if (_failuresOnRoute < _attemptsPerRoute && error.Retryable && !error.ShouldFallback)
            {
                return false;
            }
            var next = NextEligibleIndexUnsafe(current);
            if (next < 0)
            {
                return false;
            }
            _routeIndex = next;
            _failuresOnRoute = 0;
            _attemptClock = Stopwatch.StartNew();
            return true;
        }
    }

    public async ValueTask MarkSuccessAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var candidate = CurrentCandidate;
        await candidate.Runtime.MarkSuccessAsync(cancellationToken).ConfigureAwait(false);
        TimeSpan elapsed;
        lock (_gate)
        {
            _failuresOnRoute = 0;
            elapsed = _attemptClock.Elapsed;
        }
        _router.ReportSuccess(candidate.Id, elapsed);
    }

    private AdaptiveProviderCandidate CurrentCandidate
    {
        get { lock (_gate) return _candidates[_routeIndex]; }
    }

    private int NextEligibleIndexUnsafe(AdaptiveProviderCandidate current)
    {
        var ranked = _decision?.RankedCandidates ?? [];
        var currentRank = ranked.ToList().FindIndex(rank => rank.CandidateId == current.Id);
        foreach (var rank in ranked.Skip(currentRank + 1).Where(rank => rank.Eligible))
        {
            var index = FindCandidateIndex(rank.CandidateId);
            if (index < 0) continue;
            var next = _candidates[index];
            if (KimiEndpointPolicy.RequiresPreservedThinking(current.Route.Model)
                || KimiEndpointPolicy.RequiresPreservedThinking(next.Route.Model))
            {
                continue;
            }
            return index;
        }
        return -1;
    }

    private int FindCandidateIndex(string id)
    {
        for (var i = 0; i < _candidates.Count; i++)
        {
            if (string.Equals(_candidates[i].Id, id, StringComparison.Ordinal)) return i;
        }
        return -1;
    }

    private sealed class ResourceCoordinatedProvider :
        IModelProvider,
        IModelProviderStreamPolicy,
        INativeResponsesCompactionProvider
    {
        private readonly IModelProvider _inner;
        private readonly AdaptiveProviderCandidate _candidate;
        private readonly LocalModelResourceScheduler _resources;
        private readonly AdaptiveRoutingPolicy _policy;
        private readonly int _requiredContextTokens;

        public ResourceCoordinatedProvider(
            IModelProvider inner,
            AdaptiveProviderCandidate candidate,
            LocalModelResourceScheduler resources,
            AdaptiveRoutingPolicy policy,
            int requiredContextTokens)
        {
            _inner = inner;
            _candidate = candidate;
            _resources = resources;
            _policy = policy;
            _requiredContextTokens = requiredContextTokens;
        }

        public TimeSpan StaleTimeout => _inner is IModelProviderStreamPolicy policy
            ? policy.StaleTimeout
            : AgentEngineOptions.DefaultStaleTimeout;

        public ModelProviderApiMode ApiMode => _inner.ApiMode;

        public NativeResponsesCompactionRouteCapability? NativeResponsesCompactionCapability
            => (_inner as INativeResponsesCompactionProvider)?
                .NativeResponsesCompactionCapability;

        public async IAsyncEnumerable<ModelStreamEvent> StreamChatAsync(
            ModelChatRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await using var lease = await _resources.AcquireAsync(
                _candidate,
                _policy,
                cancellationToken,
                _requiredContextTokens).ConfigureAwait(false);
            await foreach (var item in _inner.StreamChatAsync(request, cancellationToken)
                               .WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                yield return item;
            }
        }
    }

    private sealed class ModelOverrideProvider :
        IModelProvider,
        IModelProviderStreamPolicy,
        INativeResponsesCompactionProvider
    {
        private readonly IModelProvider _inner;
        private readonly string _model;

        public ModelOverrideProvider(IModelProvider inner, string model)
        {
            _inner = inner;
            _model = model;
        }

        public TimeSpan StaleTimeout => _inner is IModelProviderStreamPolicy policy
            ? policy.StaleTimeout
            : AgentEngineOptions.DefaultStaleTimeout;

        public ModelProviderApiMode ApiMode => _inner.ApiMode;

        public NativeResponsesCompactionRouteCapability? NativeResponsesCompactionCapability
            => (_inner as INativeResponsesCompactionProvider)?
                .NativeResponsesCompactionCapability;

        public IAsyncEnumerable<ModelStreamEvent> StreamChatAsync(
            ModelChatRequest request,
            CancellationToken cancellationToken = default)
            => _inner.StreamChatAsync(new ModelChatRequest
            {
                Model = _model,
                Messages = request.Messages,
                Tools = request.Tools,
                ToolCatalogFingerprint = request.ToolCatalogFingerprint,
                MaxOutputTokens = request.MaxOutputTokens,
                Temperature = request.Temperature,
                Reasoning = request.Reasoning,
                FastMode = request.FastMode,
                ServiceTier = request.ServiceTier,
                BypassResponseCache = request.BypassResponseCache,
                NativeResponsesCompaction = request.NativeResponsesCompaction,
                AdditionalParameters = request.AdditionalParameters,
            }, cancellationToken);
    }
}

public sealed class ProviderRoutingException : Exception
{
    public ProviderRoutingException(string message) : base(message) { }
}
