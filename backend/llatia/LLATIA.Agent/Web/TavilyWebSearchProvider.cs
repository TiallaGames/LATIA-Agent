
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LLATIA.Agent.Web;

public sealed class TavilyWebSearchProvider : WebSearchProvider
{
    public const string ApiKeyEnvironmentVariable = "TAVILY_API_KEY";
    public const string BaseUrlEnvironmentVariable = "TAVILY_BASE_URL";
    public const string DefaultBaseUrl = "https://api.tavily.com/";
    public const int MaximumResults = 20;
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);

    private readonly HttpClient _httpClient;
    private readonly Func<string, string?> _environmentLookup;
    private readonly Uri? _baseUriOverride;

    public TavilyWebSearchProvider(
        HttpClient httpClient,
        Func<string, string?> environmentLookup,
        Uri? baseUri = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _environmentLookup = environmentLookup ?? throw new ArgumentNullException(nameof(environmentLookup));
        _baseUriOverride = baseUri;
    }

    public override string Name => "tavily";

    public override string DisplayName => "Tavily";

    public override bool IsAvailable() => !string.IsNullOrWhiteSpace(ApiKey());

    public override bool SupportsExtract => true;

    public override async Task<WebSearchProviderResponse> SearchAsync(
        string query,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var maximumResults = Math.Clamp(limit, 1, MaximumResults);
        var payload = new JsonObject
        {
            ["query"] = query,
            ["max_results"] = maximumResults,
            ["include_raw_content"] = false,
            ["include_images"] = false,
        };
        var response = await PostAsync("search", payload, cancellationToken).ConfigureAwait(false);
        if (!response.Success || response.Json is null)
        {
            return WebSearchProviderResponse.Failure(response.Error!);
        }

        var results = new List<WebSearchResult>();
        if (response.Json.RootElement.TryGetProperty("results", out var rawResults)
            && rawResults.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in rawResults.EnumerateArray().Take(maximumResults))
            {
                results.Add(new WebSearchResult(
                    ReadString(item, "title"),
                    ReadString(item, "url"),
                    ReadString(item, "content"),
                    results.Count + 1));
            }
        }

        response.Json.Dispose();
        return new WebSearchProviderResponse(true, results);
    }

    public override async Task<WebExtractProviderResponse> ExtractAsync(
        IReadOnlyList<string> urls,
        CancellationToken cancellationToken = default)
    {
        var payload = new JsonObject
        {
            ["urls"] = new JsonArray(urls.Select(url => (JsonNode?)url).ToArray()),
            ["include_images"] = false,
        };
        var response = await PostAsync("extract", payload, cancellationToken).ConfigureAwait(false);
        if (!response.Success || response.Json is null)
        {
            return WebExtractProviderResponse.Failure(response.Error!);
        }

        var documents = new List<WebExtractDocument>();
        var fallbackUrl = urls.FirstOrDefault() ?? string.Empty;
        var root = response.Json.RootElement;
        if (root.TryGetProperty("results", out var results)
            && results.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in results.EnumerateArray())
            {
                var url = ReadString(item, "url");
                if (url.Length == 0)
                {
                    url = fallbackUrl;
                }
                var raw = ReadString(item, "raw_content");
                if (raw.Length == 0)
                {
                    raw = ReadString(item, "content");
                }
                var title = ReadString(item, "title");
                documents.Add(new WebExtractDocument(
                    url,
                    title,
                    raw,
                    raw,
                    new JsonObject { ["sourceURL"] = url, ["title"] = title }));
            }
        }

        AddFailures(root, "failed_results", fallbackUrl, documents);
        if (root.TryGetProperty("failed_urls", out var failedUrls)
            && failedUrls.ValueKind == JsonValueKind.Array)
        {
            foreach (var failedUrl in failedUrls.EnumerateArray())
            {
                var url = failedUrl.ValueKind == JsonValueKind.String
                    ? failedUrl.GetString() ?? string.Empty
                    : failedUrl.ToString();
                documents.Add(FailedDocument(url, "extraction failed"));
            }
        }

        response.Json.Dispose();
        return new WebExtractProviderResponse(true, documents);
    }

    private async Task<PostResponse> PostAsync(
        string endpoint,
        JsonObject payload,
        CancellationToken cancellationToken)
    {
        var apiKey = ApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return PostResponse.Failure($"{ApiKeyEnvironmentVariable} is not set.");
        }

        payload = (JsonObject)payload.DeepClone();
        payload["api_key"] = apiKey;
        var requestUri = new Uri(BaseUri(), endpoint.TrimStart('/'));
        using var request = new HttpRequestMessage(HttpMethod.Post, requestUri)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);

        try
        {
            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return PostResponse.Failure(
                    $"Tavily returned HTTP {(int)response.StatusCode}.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token)
                .ConfigureAwait(false);
            return new PostResponse(true, document, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return PostResponse.Failure("Tavily request timed out.");
        }
        catch (HttpRequestException)
        {
            return PostResponse.Failure("Could not reach Tavily.");
        }
        catch (JsonException)
        {
            return PostResponse.Failure("Could not parse Tavily response as JSON.");
        }
    }

    private Uri BaseUri()
    {
        if (_baseUriOverride is not null)
        {
            return EnsureTrailingSlash(_baseUriOverride);
        }

        var configured = _environmentLookup(BaseUrlEnvironmentVariable)?.Trim();
        return EnsureTrailingSlash(
            Uri.TryCreate(configured, UriKind.Absolute, out var parsed)
                ? parsed
                : new Uri(DefaultBaseUrl));
    }

    private string? ApiKey() => _environmentLookup(ApiKeyEnvironmentVariable)?.Trim();

    private static Uri EnsureTrailingSlash(Uri uri)
        => uri.AbsoluteUri.EndsWith("/", StringComparison.Ordinal)
            ? uri
            : new Uri(uri.AbsoluteUri + "/");

    private static string ReadString(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(property, out var value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static void AddFailures(
        JsonElement root,
        string property,
        string fallbackUrl,
        List<WebExtractDocument> documents)
    {
        if (!root.TryGetProperty(property, out var failures)
            || failures.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var item in failures.EnumerateArray())
        {
            var url = ReadString(item, "url");
            documents.Add(FailedDocument(
                url.Length == 0 ? fallbackUrl : url,
                ReadString(item, "error") is { Length: > 0 } error
                    ? error
                    : "extraction failed"));
        }
    }

    private static WebExtractDocument FailedDocument(string url, string error)
        => new(
            url,
            string.Empty,
            string.Empty,
            string.Empty,
            new JsonObject { ["sourceURL"] = url },
            error);

    private sealed record PostResponse(bool Success, JsonDocument? Json, string? Error)
    {
        public static PostResponse Failure(string error) => new(false, null, error);
    }
}
