using LLATIA.Agent.Providers;
using LLATIA.Agent.Routing;

namespace LLATIA.Agent.Engine;

public sealed record ProviderFallbackRoute(
    ProviderRuntimeRoute Metadata,
    IProviderRuntime Runtime);

public sealed class FallbackProviderRuntime : IProviderRuntime
{
    private readonly IReadOnlyList<ProviderFallbackRoute> _routes;
    private readonly int _attemptsPerRoute;
    private int _routeIndex;
    private int _failuresOnRoute;

    public FallbackProviderRuntime(
        IReadOnlyList<ProviderFallbackRoute> routes,
        int attemptsPerRoute)
    {
        ArgumentNullException.ThrowIfNull(routes);
        if (routes.Count == 0)
        {
            throw new ArgumentException("At least one provider route is required.", nameof(routes));
        }

        if (attemptsPerRoute <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(attemptsPerRoute));
        }

        _routes = routes;
        _attemptsPerRoute = attemptsPerRoute;
    }

    public IModelProvider Current
        => Wrap(_routes[_routeIndex].Runtime.Current, _routes[_routeIndex].Metadata.Model);

    public ProviderRuntimeRoute? CurrentRoute => _routes[_routeIndex].Metadata;

    public AdaptiveRouteDecision? LastRouteDecision => null;

    public int RouteCount => _routes.Count;

    public ValueTask PrepareRouteAsync(
        ProviderRoutingInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    public async ValueTask<bool> TryRotateCredentialAsync(
        ClassifiedAgentError error,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(error);
        cancellationToken.ThrowIfCancellationRequested();
        var route = _routes[_routeIndex];
        if (await route.Runtime.TryRotateCredentialAsync(error, cancellationToken)
                .ConfigureAwait(false))
        {
            return true;
        }

        _failuresOnRoute++;
        var routeExhausted = _failuresOnRoute >= _attemptsPerRoute;
        var advanceNow = error.ShouldFallback || !error.Retryable || routeExhausted;
        if (!advanceNow || _routeIndex >= _routes.Count - 1)
        {
            return false;
        }

        var nextRoute = _routes[_routeIndex + 1];
        if (KimiEndpointPolicy.RequiresPreservedThinking(route.Metadata.Model)
            || KimiEndpointPolicy.RequiresPreservedThinking(nextRoute.Metadata.Model))
        {
            return false;
        }

        _routeIndex++;
        _failuresOnRoute = 0;
        return true;
    }

    public async ValueTask MarkSuccessAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _failuresOnRoute = 0;
        await _routes[_routeIndex].Runtime.MarkSuccessAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private static IModelProvider Wrap(IModelProvider provider, string model)
        => new ModelOverrideProvider(provider, model);

    private sealed class ModelOverrideProvider :
        IModelProvider,
        IModelProviderStreamPolicy,
        INativeResponsesCompactionProvider
    {
        private readonly IModelProvider _inner;
        private readonly string _model;

        public ModelOverrideProvider(IModelProvider inner, string model)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            ArgumentException.ThrowIfNullOrWhiteSpace(model);
            _model = model.Trim();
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
        {
            ArgumentNullException.ThrowIfNull(request);
            return _inner.StreamChatAsync(CloneWithModel(request, _model), cancellationToken);
        }

        private static ModelChatRequest CloneWithModel(ModelChatRequest source, string model) => new()
        {
            Model = model,
            Messages = source.Messages,
            Tools = source.Tools,
            ToolCatalogFingerprint = source.ToolCatalogFingerprint,
            MaxOutputTokens = source.MaxOutputTokens,
            Temperature = source.Temperature,
            Reasoning = source.Reasoning,
            FastMode = source.FastMode,
            ServiceTier = source.ServiceTier,
            BypassResponseCache = source.BypassResponseCache,
            NativeResponsesCompaction = source.NativeResponsesCompaction,
            AdditionalParameters = source.AdditionalParameters,
        };
    }
}
