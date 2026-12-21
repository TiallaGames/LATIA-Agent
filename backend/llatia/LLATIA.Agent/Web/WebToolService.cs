
using System.Text.Json.Nodes;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Tools;

namespace LLATIA.Agent.Web;

public sealed class WebToolService
{
    public const int MinimumLimit = 1;
    public const int MaximumLimit = 100;
    public const int MaximumQueryCharacters = 4_096;
    public const int MaximumResultCharacters = 100_000;
    public const int MaximumTitleCharacters = 2_000;
    public const int MaximumUrlCharacters = 8_192;
    public const int MaximumDescriptionCharacters = 20_000;

    private readonly WebSearchProviderRegistry _providers;
    private readonly Func<bool> _isEnabled;
    private readonly WebResultCache? _cache;

    public WebToolService(
        WebSearchProviderRegistry providers,
        Func<bool>? isEnabled = null,
        WebResultCache? cache = null)
    {
        _providers = providers ?? throw new ArgumentNullException(nameof(providers));
        _isEnabled = isEnabled ?? (() => true);
        _cache = cache;
    }

    public void Register(ToolRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.Register(new ToolEntry(
            "web_search",
            "web",
            CreateSearchSchema(),
            HandleSearchAsync,
            Check: _ => IsEnabled() && _providers.Resolve(WebProviderCapability.Search) is not null,
            IsAsync: true,
            RequiresEnvironment:
            [
                BraveFreeWebSearchProvider.ApiKeyEnvironmentVariable,
                TavilyWebSearchProvider.ApiKeyEnvironmentVariable,
            ],
            Description: "Search the web for titles, URLs, and descriptions.",
            Emoji: "🔍",
            MaxResultSizeCharacters: MaximumResultCharacters,
            Parallelism: ToolParallelismKind.ParallelSafe));
    }

    private async ValueTask<ToolResult> HandleSearchAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        _ = context;
        if (!IsEnabled())
        {
            return Error("Web access is disabled by the AllowWebSearch setting.");
        }
        if (!TryReadString(call.Arguments["query"], out var query)
            || string.IsNullOrWhiteSpace(query))
        {
            return Error("A non-empty search query is required.");
        }
        query = query.Trim();
        if (query.Length > MaximumQueryCharacters)
        {
            return Error($"Search query exceeds {MaximumQueryCharacters} characters.");
        }

        var limit = ReadLimit(call.Arguments["limit"]);
        var provider = _providers.Resolve(WebProviderCapability.Search);
        if (provider is null)
        {
            return Error("No web search provider is configured.");
        }

        var response = _cache is null
            ? await provider.SearchAsync(query, limit, cancellationToken).ConfigureAwait(false)
            : await _cache.SearchAsync(provider, query, limit, cancellationToken)
                .ConfigureAwait(false);
        return Serialize(provider.Name, response);
    }

    internal static JsonObject CreateSearchSchema() => new()
    {
        ["name"] = "web_search",
        ["description"] = "Search the web for information. Returns titles, URLs, and descriptions. Backend-supported operators such as site:, filetype:, intitle:, -term, and exact phrases may work.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["query"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "The web search query.",
                    ["maxLength"] = MaximumQueryCharacters,
                },
                ["limit"] = new JsonObject
                {
                    ["type"] = "integer",
                    ["description"] = "Maximum number of results (default 5).",
                    ["minimum"] = MinimumLimit,
                    ["maximum"] = MaximumLimit,
                    ["default"] = 5,
                },
            },
            ["required"] = new JsonArray("query"),
        },
    };

    private static ToolResult Serialize(
        string provider,
        WebSearchProviderResponse response)
    {
        if (!response.Success)
        {
            return Error(Clip(response.Error ?? "Web search failed.", 500, out _));
        }

        var web = new JsonArray();
        var truncated = false;
        foreach (var result in response.Results)
        {
            var title = Clip(result.Title ?? string.Empty, MaximumTitleCharacters, out var titleClipped);
            var url = Clip(result.Url ?? string.Empty, MaximumUrlCharacters, out var urlClipped);
            var description = Clip(
                result.Description ?? string.Empty,
                MaximumDescriptionCharacters,
                out var descriptionClipped);
            truncated |= titleClipped || urlClipped || descriptionClipped;
            var item = new JsonObject
            {
                ["title"] = title,
                ["url"] = url,
                ["description"] = description,
                ["position"] = result.Position > 0 ? result.Position : web.Count + 1,
            };
            web.Add(item);
            var candidate = BuildSuccess(web, truncated, response.IsCached).ToJsonString();
            if (candidate.Length <= MaximumResultCharacters)
            {
                continue;
            }

            web.RemoveAt(web.Count - 1);
            truncated = true;
            break;
        }

        if (web.Count < response.Results.Count)
        {
            truncated = true;
        }

        var payload = BuildSuccess(web, truncated, response.IsCached);
        var content = payload.ToJsonString();
        var eventPayload = new JsonObject
        {
            ["provider"] = provider,
            ["results_count"] = web.Count,
            ["truncated"] = truncated,
            ["cache_hit"] = response.IsCached,
            ["untrusted_source"] = true,
        };
        return new ToolResult(content, EventPayload: eventPayload);
    }

    private static JsonObject BuildSuccess(JsonArray web, bool truncated, bool cached)
    {
        var payload = new JsonObject
        {
            ["success"] = true,
            ["data"] = new JsonObject { ["web"] = web.DeepClone() },
        };
        if (truncated)
        {
            payload["truncated"] = true;
        }
        if (cached)
        {
            payload["cached"] = true;
        }
        return payload;
    }

    private static int ReadLimit(JsonNode? node)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<int>(out var integer))
            {
                return Math.Clamp(integer, MinimumLimit, MaximumLimit);
            }
            if (value.TryGetValue<long>(out var longValue))
            {
                return (int)Math.Clamp(longValue, MinimumLimit, MaximumLimit);
            }
        }
        return 5;
    }

    private static bool TryReadString(JsonNode? node, out string value)
    {
        value = string.Empty;
        return node is JsonValue json
            && json.TryGetValue<string>(out value!);
    }

    private static string Clip(string value, int maximum, out bool clipped)
    {
        clipped = value.Length > maximum;
        if (!clipped)
        {
            return value;
        }

        const string marker = "…[truncated]";
        return value[..(maximum - marker.Length)] + marker;
    }

    private static ToolResult Error(string message)
    {
        var payload = new JsonObject
        {
            ["success"] = false,
            ["error"] = LLATIA.Trust.SecretRedactor.Redact(message),
        };
        return new ToolResult(payload.ToJsonString(), IsError: true);
    }

    private bool IsEnabled()
    {
        try
        {
            return _isEnabled();
        }
        catch
        {
            return false;
        }
    }
}
