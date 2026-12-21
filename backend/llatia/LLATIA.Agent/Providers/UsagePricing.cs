
namespace LLATIA.Agent.Providers;

public sealed record UsageCostResult(
    decimal? AmountUsd,
    string Status,
    string Source,
    string? PricingVersion = null,
    string? BillingMode = null,
    string? BillingProvider = null,
    string? BillingBaseUrl = null)
{
    public static UsageCostResult Unknown { get; } = new(
        null,
        "unknown",
        "none");

    public static UsageCostResult Included { get; } = new(
        0m,
        "included",
        "none",
        "included-route",
        "subscription_included");
}

public interface IUsageCostEstimator
{
    ValueTask<UsageCostResult> EstimateAsync(
        string providerId,
        string model,
        string? baseUrl,
        ModelProviderApiMode apiMode,
        ModelUsage usage,
        CancellationToken cancellationToken = default);
}

public sealed class UnknownUsageCostEstimator : IUsageCostEstimator
{
    public static UnknownUsageCostEstimator Instance { get; } = new();

    private UnknownUsageCostEstimator()
    {
    }

    public ValueTask<UsageCostResult> EstimateAsync(
        string providerId,
        string model,
        string? baseUrl,
        ModelProviderApiMode apiMode,
        ModelUsage usage,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(UsageCostResult.Unknown);
    }
}

public sealed class ModelMetadataUsageCostEstimator : IUsageCostEstimator
{
    private const decimal TokensPerMillion = 1_000_000m;
    private readonly ModelMetadataCatalog _catalog;

    public ModelMetadataUsageCostEstimator(ModelMetadataCatalog catalog)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    }

    public async ValueTask<UsageCostResult> EstimateAsync(
        string providerId,
        string model,
        string? baseUrl,
        ModelProviderApiMode apiMode,
        ModelUsage usage,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentNullException.ThrowIfNull(usage);
        cancellationToken.ThrowIfCancellationRequested();

        if (IsIncludedRoute(providerId, baseUrl, apiMode))
        {
            return UsageCostResult.Included with
            {
                BillingProvider = providerId,
                BillingBaseUrl = baseUrl,
            };
        }

        var metadata = await _catalog.ResolveAsync(providerId, model, cancellationToken)
            .ConfigureAwait(false);
        var pricing = metadata.Pricing;
        if (pricing is null)
        {
            return UsageCostResult.Unknown with
            {
                BillingMode = "metered",
                BillingProvider = providerId,
                BillingBaseUrl = baseUrl,
            };
        }

        if (MissingUsedRate(usage.InputTokens, pricing.InputCostPerMillion)
            || MissingUsedRate(usage.OutputTokens, pricing.OutputCostPerMillion)
            || MissingUsedRate(usage.CacheReadTokens, pricing.CacheReadCostPerMillion)
            || MissingUsedRate(usage.CacheWriteTokens, pricing.CacheWriteCostPerMillion))
        {
            return new UsageCostResult(
                null,
                "unknown",
                pricing.Source,
                pricing.PricingVersion,
                "metered",
                providerId,
                baseUrl);
        }

        var amount = Cost(usage.InputTokens, pricing.InputCostPerMillion)
            + Cost(usage.OutputTokens, pricing.OutputCostPerMillion)
            + Cost(usage.CacheReadTokens, pricing.CacheReadCostPerMillion)
            + Cost(usage.CacheWriteTokens, pricing.CacheWriteCostPerMillion);
        return new UsageCostResult(
            amount,
            "estimated",
            pricing.Source,
            pricing.PricingVersion,
            "metered",
            providerId,
            baseUrl);
    }

    private static bool MissingUsedRate(long? tokens, decimal? rate)
        => tokens is > 0 && rate is null;

    private static decimal Cost(long? tokens, decimal? rate)
        => (tokens ?? 0) * (rate ?? 0m) / TokensPerMillion;

    private static bool IsIncludedRoute(
        string providerId,
        string? baseUrl,
        ModelProviderApiMode apiMode)
    {
        var provider = providerId.Trim().ToLowerInvariant();
        if (provider is "local" or "llatia-desktop" or "copilot" or "github-copilot"
            || LocalLlamaRoute.IsPreset(provider))
        {
            return true;
        }

        return provider == "openai-codex"
            && apiMode == ModelProviderApiMode.CodexResponses
            && ResponsesRouteClassifier.TryClassify(baseUrl, out var route)
            && route.IsCodexBackend;
    }
}
