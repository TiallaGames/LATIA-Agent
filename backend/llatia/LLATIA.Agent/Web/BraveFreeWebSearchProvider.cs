
using System.Net.Http.Headers;
using System.Text.Json;

namespace LLATIA.Agent.Web;

public sealed class BraveFreeWebSearchProvider : WebSearchProvider
{
    public const string ApiKeyEnvironmentVariable = "BRAVE_SEARCH_API_KEY";
    public const string DefaultEndpoint = "https://api.search.brave.com/res/v1/web/search";
    public const int MaximumCount = 20;
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private readonly HttpClient _httpClient;
    private readonly Func<string, string?> _environmentLookup;
    private readonly Uri _endpoint;

    public BraveFreeWebSearchProvider(
        HttpClient httpClient,
        Func<string, string?> environmentLookup,
        Uri? endpoint = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _environmentLookup = environmentLookup ?? throw new ArgumentNullException(nameof(environmentLookup));
        _endpoint = endpoint ?? new Uri(DefaultEndpoint);
    }

    public override string Name => "brave-free";

    public override string DisplayName => "Brave Search (Free)";

    public override bool IsAvailable() => !string.IsNullOrWhiteSpace(ApiKey());

    public override bool SupportsExtract => false;

    public override async Task<WebSearchProviderResponse> SearchAsync(
        string query,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var apiKey = ApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return WebSearchProviderResponse.Failure(
                $"{ApiKeyEnvironmentVariable} is not set.");
        }

        var count = Math.Clamp(limit, 1, MaximumCount);
        var separator = string.IsNullOrEmpty(_endpoint.Query) ? "?" : "&";
        var requestUri = new Uri(
            _endpoint.AbsoluteUri + separator + "q=" + Uri.EscapeDataString(query) + "&count=" + count);
        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        request.Headers.TryAddWithoutValidation("X-Subscription-Token", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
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
                return WebSearchProviderResponse.Failure(
                    $"Brave Search returned HTTP {(int)response.StatusCode}.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token)
                .ConfigureAwait(false);
            var results = new List<WebSearchResult>();
            if (document.RootElement.TryGetProperty("web", out var web)
                && web.ValueKind == JsonValueKind.Object
                && web.TryGetProperty("results", out var rawResults)
                && rawResults.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in rawResults.EnumerateArray().Take(count))
                {
                    results.Add(new WebSearchResult(
                        ReadString(item, "title"),
                        ReadString(item, "url"),
                        ReadString(item, "description"),
                        results.Count + 1));
                }
            }

            return new WebSearchProviderResponse(true, results);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return WebSearchProviderResponse.Failure("Brave Search timed out.");
        }
        catch (HttpRequestException)
        {
            return WebSearchProviderResponse.Failure("Could not reach Brave Search.");
        }
        catch (JsonException)
        {
            return WebSearchProviderResponse.Failure(
                "Could not parse Brave Search response as JSON.");
        }
    }

    private string? ApiKey() => _environmentLookup(ApiKeyEnvironmentVariable)?.Trim();

    private static string ReadString(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(property, out var value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
}
