
using LLATIA.Agent.Credentials;
using LLATIA.Agent.Providers;
using LLATIA.Agent.Routing;

namespace LLATIA.Agent.Engine;

public sealed record ProviderRuntimeRoute(
    string ProviderId,
    string Model,
    string BaseUrl,
    ModelProviderApiMode ApiMode,
    int? ContextWindow = null,
    int? MaxOutputTokens = null,
    ReasoningConfiguration? Reasoning = null,
    bool? PromptCaching = null,
    string CredentialScope = "",
    string RequestedProvider = "")
{
    public string RouteIdentity => !string.IsNullOrWhiteSpace(CredentialScope)
        ? CredentialScope
        : !string.IsNullOrWhiteSpace(RequestedProvider)
            ? RequestedProvider
            : ProviderId;
}

public interface IProviderRuntime
{
    IModelProvider Current { get; }

    ProviderRuntimeRoute? CurrentRoute { get; }

    AdaptiveRouteDecision? LastRouteDecision { get; }

    ValueTask PrepareRouteAsync(
        ProviderRoutingInput input,
        CancellationToken cancellationToken = default);

    ValueTask<bool> TryRotateCredentialAsync(
        ClassifiedAgentError error,
        CancellationToken cancellationToken = default);

    ValueTask MarkSuccessAsync(CancellationToken cancellationToken = default);
}

public sealed class FixedProviderRuntime : IProviderRuntime
{
    public FixedProviderRuntime(
        IModelProvider provider,
        ProviderRuntimeRoute? route = null)
    {
        Current = provider ?? throw new ArgumentNullException(nameof(provider));
        CurrentRoute = route;
    }

    public IModelProvider Current { get; }

    public ProviderRuntimeRoute? CurrentRoute { get; }

    public AdaptiveRouteDecision? LastRouteDecision => null;

    public ValueTask PrepareRouteAsync(
        ProviderRoutingInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    public ValueTask<bool> TryRotateCredentialAsync(
        ClassifiedAgentError error,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(error);
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(false);
    }

    public ValueTask MarkSuccessAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }
}

public sealed class CredentialPoolProviderRuntime : IProviderRuntime
{
    private readonly CredentialPool _pool;
    private readonly Func<PooledCredential, IModelProvider> _providerFactory;
    private readonly ICredentialFailureClassifier _failureClassifier;
    private readonly CredentialPoolStore? _store;
    private readonly ProviderRuntimeRoute? _route;
    private PooledCredential _currentCredential;

    public CredentialPoolProviderRuntime(
        CredentialPool pool,
        Func<PooledCredential, IModelProvider> providerFactory,
        ICredentialFailureClassifier? failureClassifier = null,
        CredentialPoolStore? store = null,
        ProviderRuntimeRoute? route = null)
    {
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        _providerFactory = providerFactory ?? throw new ArgumentNullException(nameof(providerFactory));
        _failureClassifier = failureClassifier ?? new ProviderCredentialFailureClassifier();
        _store = store;
        _route = route;
        _currentCredential = _pool.Select();
        Current = CreateProvider(_currentCredential);
    }

    public IModelProvider Current { get; private set; }

    public ProviderRuntimeRoute? CurrentRoute => _route;

    public AdaptiveRouteDecision? LastRouteDecision => null;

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
        if (!error.ShouldRotateCredential)
        {
            return false;
        }

        PooledCredential next;
        try
        {
            var failure = error.Reason switch
            {
                AgentFailureReason.UsageLimit or AgentFailureReason.Billing
                    => new CredentialFailure(
                        CredentialFailureKind.BillingOrQuota,
                        error.StatusCode,
                        error.RetryAt),
                AgentFailureReason.RateLimit
                    => new CredentialFailure(
                        CredentialFailureKind.RateLimited,
                        error.StatusCode,
                        error.RetryAt),
                _ => _failureClassifier.Classify(
                    error.StatusCode,
                    retryAt: error.RetryAt),
            };
            next = _pool.MarkFailureAndRotate(_currentCredential.Id, failure);
        }
        catch (CredentialPoolExhaustedException)
        {
            if (_store is not null)
            {
                await _store.PersistRuntimeStateAsync(_pool, cancellationToken).ConfigureAwait(false);
            }

            return false;
        }

        _currentCredential = next;
        Current = CreateProvider(next);
        if (_store is not null)
        {
            await _store.PersistRuntimeStateAsync(_pool, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    public async ValueTask MarkSuccessAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _pool.MarkSuccess(_currentCredential.Id);
        if (_store is not null)
        {
            await _store.PersistRuntimeStateAsync(_pool, cancellationToken).ConfigureAwait(false);
        }
    }

    private IModelProvider CreateProvider(PooledCredential credential)
    {
        return _providerFactory(credential)
            ?? throw new InvalidOperationException("The provider factory returned null.");
    }
}
