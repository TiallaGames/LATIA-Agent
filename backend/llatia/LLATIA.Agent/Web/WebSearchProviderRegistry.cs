
using LLATIA.Agent.Config;

namespace LLATIA.Agent.Web;

public sealed class WebSearchProviderRegistry
{
    private static readonly string[] LegacyPreference =
    [
        "firecrawl", "parallel", "tavily", "exa", "searxng", "brave-free", "ddgs",
    ];

    private readonly object _gate = new();
    private readonly Dictionary<string, WebSearchProvider> _providers =
        new(StringComparer.Ordinal);
    private readonly Func<string, string?> _configurationLookup;

    public WebSearchProviderRegistry(Func<string, string?>? configurationLookup = null)
    {
        _configurationLookup = configurationLookup ?? (_ => null);
    }

    public void Register(WebSearchProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var name = NormalizeName(provider.Name);
        if (!string.Equals(name, provider.Name, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Web provider names must be trimmed lowercase identifiers.",
                nameof(provider));
        }

        lock (_gate)
        {
            _providers[name] = provider;
        }
    }

    public WebSearchProvider? Get(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        lock (_gate)
        {
            return _providers.TryGetValue(NormalizeName(name), out var provider)
                ? provider
                : null;
        }
    }

    public IReadOnlyList<WebSearchProvider> List()
    {
        lock (_gate)
        {
            return _providers.Values.OrderBy(provider => provider.Name, StringComparer.Ordinal).ToArray();
        }
    }

    public WebSearchProvider? Resolve(WebProviderCapability capability)
    {
        var capabilityName = capability == WebProviderCapability.Search ? "search" : "extract";
        var configured = _configurationLookup($"web.{capabilityName}_backend");
        if (string.IsNullOrWhiteSpace(configured))
        {
            configured = _configurationLookup("web.backend");
        }

        return Resolve(configured, capability);
    }

    public WebSearchProvider? Resolve(
        string? configured,
        WebProviderCapability capability)
    {
        Dictionary<string, WebSearchProvider> snapshot;
        lock (_gate)
        {
            snapshot = new Dictionary<string, WebSearchProvider>(_providers, StringComparer.Ordinal);
        }

        if (!string.IsNullOrWhiteSpace(configured)
            && snapshot.TryGetValue(NormalizeName(configured), out var explicitProvider)
            && Supports(explicitProvider, capability))
        {
            return explicitProvider;
        }

        var eligible = snapshot.Values
            .Where(provider => Supports(provider, capability) && IsAvailable(provider))
            .ToArray();
        if (eligible.Length == 1)
        {
            return eligible[0];
        }

        foreach (var name in LegacyPreference)
        {
            if (snapshot.TryGetValue(name, out var provider)
                && Supports(provider, capability)
                && IsAvailable(provider))
            {
                return provider;
            }
        }

        return null;
    }

    public static WebSearchProviderRegistry CreateBuiltIns(
        HttpClient searchHttpClient,
        HttpClient extractHttpClient,
        AgentConfigSnapshot configuration,
        Func<Uri, CancellationToken, ValueTask<bool>>? directUrlSafetyCheck = null)
    {
        ArgumentNullException.ThrowIfNull(searchHttpClient);
        ArgumentNullException.ThrowIfNull(extractHttpClient);
        ArgumentNullException.ThrowIfNull(configuration);

        string? Config(string key) => configuration.Resolve<string>(key);
        string? EnvironmentValue(string name) =>
            configuration.Environment.TryGetValue(name, out var value) ? value : null;
        string? SearXngValue(string name) => name == SearXngWebSearchProvider.UrlConfigurationKey
            ? configuration.Resolve<string>(SearXngWebSearchProvider.UrlConfigurationKey)
            : EnvironmentValue(name);

        var registry = new WebSearchProviderRegistry(Config);
        registry.Register(new SearXngWebSearchProvider(searchHttpClient, SearXngValue));
        registry.Register(new BraveFreeWebSearchProvider(searchHttpClient, EnvironmentValue));
        registry.Register(new TavilyWebSearchProvider(searchHttpClient, EnvironmentValue));
        registry.Register(new DuckDuckGoWebSearchProvider(searchHttpClient));
        registry.Register(new DirectHtmlWebExtractProvider(extractHttpClient, directUrlSafetyCheck));
        return registry;
    }

    private static bool Supports(WebSearchProvider provider, WebProviderCapability capability)
        => capability == WebProviderCapability.Search
            ? provider.SupportsSearch
            : provider.SupportsExtract;

    private static bool IsAvailable(WebSearchProvider provider)
    {
        try
        {
            return provider.IsAvailable();
        }
        catch
        {
            return false;
        }
    }

    private static string NormalizeName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return name.Trim().ToLowerInvariant();
    }
}
