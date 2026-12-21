
using System.Net.Http.Headers;
using System.Text;
using HtmlAgilityPack;

namespace LLATIA.Agent.Web;

public sealed class DuckDuckGoWebSearchProvider : WebSearchProvider
{
    public const string DefaultEndpoint = "https://html.duckduckgo.com/html/";
    public const int MaximumResults = 20;
    public const int MaximumResponseBytes = 2_000_000;
    public const int MaximumSnippetCharacters = 2_000;
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    private readonly HttpClient _httpClient;
    private readonly Uri _endpoint;

    public DuckDuckGoWebSearchProvider(HttpClient httpClient, Uri? endpoint = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _endpoint = endpoint ?? new Uri(DefaultEndpoint);
        if (!_endpoint.IsAbsoluteUri
            || (_endpoint.Scheme != Uri.UriSchemeHttp && _endpoint.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("DuckDuckGo endpoint must be an absolute HTTP(S) URL.", nameof(endpoint));
        }
    }

    public override string Name => "ddgs";

    public override string DisplayName => "DuckDuckGo";

    public override bool IsAvailable() => true;

    public override async Task<WebSearchProviderResponse> SearchAsync(
        string query,
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return WebSearchProviderResponse.Failure("A non-empty DuckDuckGo query is required.");
        }

        var count = Math.Clamp(limit, 1, MaximumResults);
        var separator = string.IsNullOrEmpty(_endpoint.Query) ? "?" : "&";
        var requestUri = new Uri(_endpoint.AbsoluteUri + separator + "q=" + Uri.EscapeDataString(query));
        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));
        request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (compatible; LLATIA-WebSearch/1.0)");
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
                    $"DuckDuckGo returned HTTP {(int)response.StatusCode}.");
            }

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (!string.IsNullOrWhiteSpace(mediaType)
                && !mediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase)
                && !mediaType.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase))
            {
                return WebSearchProviderResponse.Failure("DuckDuckGo returned a non-HTML response.");
            }

            var html = await ReadBoundedTextAsync(response.Content, timeout.Token).ConfigureAwait(false);
            if (html is null)
            {
                return WebSearchProviderResponse.Failure("DuckDuckGo response exceeded the size limit.");
            }

            return new WebSearchProviderResponse(true, ParseResults(html, count));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return WebSearchProviderResponse.Failure("DuckDuckGo request timed out.");
        }
        catch (HttpRequestException)
        {
            return WebSearchProviderResponse.Failure("Could not reach DuckDuckGo.");
        }
        catch (IOException)
        {
            return WebSearchProviderResponse.Failure("Could not read DuckDuckGo response.");
        }
    }

    private static IReadOnlyList<WebSearchResult> ParseResults(string html, int limit)
    {
        var document = new HtmlDocument();
        document.LoadHtml(html);
        var anchors = document.DocumentNode.SelectNodes(
            "//a[contains(concat(' ', normalize-space(@class), ' '), ' result__a ')]");
        if (anchors is null)
        {
            return Array.Empty<WebSearchResult>();
        }

        var results = new List<WebSearchResult>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var anchor in anchors)
        {
            var url = NormalizeResultUrl(anchor.GetAttributeValue("href", string.Empty));
            if (url.Length == 0 || !seen.Add(url))
            {
                continue;
            }

            var title = CleanText(anchor.InnerText);
            var container = anchor.Ancestors("div").FirstOrDefault(node =>
                node.GetClasses().Any(value => value.Equals("result", StringComparison.OrdinalIgnoreCase)));
            var snippetNode = container?.SelectSingleNode(
                ".//*[contains(concat(' ', normalize-space(@class), ' '), ' result__snippet ')]");
            var snippet = Clip(CleanText(snippetNode?.InnerText ?? string.Empty), MaximumSnippetCharacters);
            results.Add(new WebSearchResult(title, url, snippet, results.Count + 1));
            if (results.Count >= limit)
            {
                break;
            }
        }
        return results;
    }

    private static string NormalizeResultUrl(string href)
    {
        href = HtmlEntity.DeEntitize(href).Trim();
        if (href.StartsWith("//", StringComparison.Ordinal))
        {
            href = "https:" + href;
        }

        if (Uri.TryCreate(href, UriKind.Absolute, out var uri)
            && uri.Host.EndsWith("duckduckgo.com", StringComparison.OrdinalIgnoreCase))
        {
            var wrapped = ReadQueryValue(uri.Query, "uddg");
            if (!string.IsNullOrWhiteSpace(wrapped))
            {
                href = wrapped;
            }
        }

        if (!Uri.TryCreate(href, UriKind.Absolute, out uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return string.Empty;
        }
        return uri.AbsoluteUri;
    }

    private static string? ReadQueryValue(string query, string name)
    {
        foreach (var component in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = component.IndexOf('=');
            var rawName = separator < 0 ? component : component[..separator];
            if (!Uri.UnescapeDataString(rawName).Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            return separator < 0 ? string.Empty : Uri.UnescapeDataString(component[(separator + 1)..]);
        }
        return null;
    }

    private static async Task<string?> ReadBoundedTextAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > MaximumResponseBytes)
        {
            return null;
        }
        await using var source = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16_384];
        while (true)
        {
            var read = await source.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            if (buffer.Length + read > MaximumResponseBytes)
            {
                return null;
            }
            buffer.Write(chunk, 0, read);
        }

        var encoding = Encoding.UTF8;
        var charset = content.Headers.ContentType?.CharSet?.Trim('"');
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                encoding = Encoding.GetEncoding(charset);
            }
            catch (ArgumentException)
            {
            }
        }
        return encoding.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
    }

    private static string CleanText(string value)
        => string.Join(' ', HtmlEntity.DeEntitize(value)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Clip(string value, int maximum)
        => value.Length <= maximum ? value : value[..maximum];
}
