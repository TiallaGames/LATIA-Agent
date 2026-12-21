
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LLATIA.Agent.Web;

public sealed class SearXngWebSearchProvider : WebSearchProvider
{
    public const string UrlConfigurationKey = "web.searxng_url";
    public const string UrlEnvironmentVariable = "SEARXNG_URL";
    public const int MaximumResults = 20;
    public const int MaximumResponseBytes = 2_000_000;
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private readonly HttpClient _httpClient;
    private readonly Func<string, string?> _configurationLookup;
    private readonly Uri? _baseUriOverride;

    public SearXngWebSearchProvider(
        HttpClient httpClient,
        Func<string, string?> configurationLookup,
        Uri? baseUri = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _configurationLookup = configurationLookup ?? throw new ArgumentNullException(nameof(configurationLookup));
        _baseUriOverride = baseUri;
    }

    public override string Name => "searxng";

    public override string DisplayName => "SearXNG";

    public override bool IsAvailable() => TryBaseUri(out _);

    public override async Task<WebSearchProviderResponse> SearchAsync(
        string query,
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (!TryBaseUri(out var baseUri))
        {
            return WebSearchProviderResponse.Failure(
                $"{UrlEnvironmentVariable} or {UrlConfigurationKey} is not configured.");
        }

        var count = Math.Clamp(limit, 1, MaximumResults);
        var endpoint = new Uri(EnsureTrailingSlash(baseUri), "search");
        var separator = string.IsNullOrEmpty(endpoint.Query) ? "?" : "&";
        var requestUri = new Uri(
            endpoint.AbsoluteUri + separator
            + "q=" + Uri.EscapeDataString(query)
            + "&format=json&pageno=1");
        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.UserAgent.ParseAdd("LLATIA-WebSearch/1.0");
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
                    $"SearXNG returned HTTP {(int)response.StatusCode}.");
            }
            if (response.Content.Headers.ContentLength is > MaximumResponseBytes)
            {
                return WebSearchProviderResponse.Failure("SearXNG response exceeded the size limit.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[16_384];
            while (true)
            {
                var read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }
                if (buffer.Length + read > MaximumResponseBytes)
                {
                    return WebSearchProviderResponse.Failure("SearXNG response exceeded the size limit.");
                }
                buffer.Write(chunk, 0, read);
            }
            buffer.Position = 0;
            using var document = await JsonDocument.ParseAsync(buffer, cancellationToken: timeout.Token)
                .ConfigureAwait(false);
            return new WebSearchProviderResponse(true, ParseResults(document.RootElement, count));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return WebSearchProviderResponse.Failure("SearXNG request timed out.");
        }
        catch (HttpRequestException)
        {
            return WebSearchProviderResponse.Failure("Could not reach SearXNG.");
        }
        catch (IOException)
        {
            return WebSearchProviderResponse.Failure("Could not read SearXNG response.");
        }
        catch (JsonException)
        {
            return WebSearchProviderResponse.Failure("Could not parse SearXNG response as JSON.");
        }
    }

    private static IReadOnlyList<WebSearchResult> ParseResults(JsonElement root, int limit)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("results", out var rawResults)
            || rawResults.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<WebSearchResult>();
        }

        var ranked = rawResults.EnumerateArray()
            .Select((item, index) => new RankedResult(item.Clone(), ReadScore(item), index))
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Index);
        var results = new List<WebSearchResult>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rankedResult in ranked)
        {
            var item = rankedResult.Item;
            var url = ReadString(item, "url");
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                || !seen.Add(uri.AbsoluteUri))
            {
                continue;
            }
            results.Add(new WebSearchResult(
                ReadString(item, "title"),
                uri.AbsoluteUri,
                ReadString(item, "content"),
                results.Count + 1));
            if (results.Count >= limit)
            {
                break;
            }
        }
        return results;
    }

    private bool TryBaseUri(out Uri baseUri)
    {
        var configured = _baseUriOverride?.AbsoluteUri
            ?? _configurationLookup(UrlConfigurationKey)
            ?? _configurationLookup(UrlEnvironmentVariable);
        if (Uri.TryCreate(configured?.Trim(), UriKind.Absolute, out var parsed)
            && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps)
            && string.IsNullOrEmpty(parsed.UserInfo))
        {
            baseUri = parsed;
            return true;
        }
        baseUri = null!;
        return false;
    }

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

    private static double ReadScore(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty("score", out var score))
        {
            return 0;
        }
        if (score.ValueKind == JsonValueKind.Number && score.TryGetDouble(out var numeric))
        {
            return numeric;
        }
        return score.ValueKind == JsonValueKind.String
               && double.TryParse(score.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out numeric)
            ? numeric
            : 0;
    }

    private sealed record RankedResult(JsonElement Item, double Score, int Index);
}
