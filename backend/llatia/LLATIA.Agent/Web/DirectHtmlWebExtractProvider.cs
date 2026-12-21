
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace LLATIA.Agent.Web;

public sealed class DirectHtmlWebExtractProvider : WebSearchProvider
{
    public const int MaximumResponseBytes = 2_000_000;
    public const int MaximumRedirects = 5;
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);

    private static readonly Regex HorizontalWhitespace = new(
        @"[\t\f\v ]+",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(100));

    private static readonly HashSet<string> BlockElements = new(
        [
            "address", "article", "aside", "blockquote", "div", "dl", "fieldset",
            "figcaption", "figure", "footer", "form", "h1", "h2", "h3", "h4",
            "h5", "h6", "header", "hr", "li", "main", "nav", "ol", "p", "pre",
            "section", "table", "td", "th", "tr", "ul",
        ],
        StringComparer.OrdinalIgnoreCase);

    private readonly HttpClient _httpClient;
    private readonly Func<Uri, CancellationToken, ValueTask<bool>> _safetyCheck;
    private readonly TimeSpan _requestTimeout;

    public DirectHtmlWebExtractProvider(
        HttpClient httpClient,
        Func<Uri, CancellationToken, ValueTask<bool>>? safetyCheck = null,
        TimeSpan? requestTimeout = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _safetyCheck = safetyCheck ?? new WebUrlSafetyPolicy().IsSafeAsync;
        _requestTimeout = requestTimeout ?? RequestTimeout;
        if (_requestTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(requestTimeout));
        }
    }

    public override string Name => "direct-http";

    public override string DisplayName => "Direct HTML";

    public override bool IsAvailable() => true;

    public override bool SupportsSearch => false;

    public override bool SupportsExtract => true;

    public override async Task<WebExtractProviderResponse> ExtractAsync(
        IReadOnlyList<string> urls,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(urls);
        var documents = new List<WebExtractDocument>(urls.Count);
        foreach (var url in urls)
        {
            cancellationToken.ThrowIfCancellationRequested();
            documents.Add(await ExtractOneAsync(url, cancellationToken).ConfigureAwait(false));
        }
        return new WebExtractProviderResponse(true, documents);
    }

    private async Task<WebExtractDocument> ExtractOneAsync(
        string originalUrl,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(originalUrl, UriKind.Absolute, out var current))
        {
            return Failed(originalUrl, "Invalid URL.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_requestTimeout);
        try
        {
            for (var redirect = 0; redirect <= MaximumRedirects; redirect++)
            {
                if (!await _safetyCheck(current, timeout.Token).ConfigureAwait(false))
                {
                    return Failed(originalUrl, "Blocked: URL targets a private or internal network address.");
                }

                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                request.Headers.Accept.ParseAdd("text/html, application/xhtml+xml;q=0.9");
                request.Headers.UserAgent.ParseAdd("LLATIA-Agent/1.0");
                using var response = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    timeout.Token).ConfigureAwait(false);
                if (IsRedirect(response.StatusCode))
                {
                    if (redirect == MaximumRedirects || response.Headers.Location is null)
                    {
                        return Failed(originalUrl, "Too many or invalid redirects.");
                    }
                    current = response.Headers.Location.IsAbsoluteUri
                        ? response.Headers.Location
                        : new Uri(current, response.Headers.Location);
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                {
                    return Failed(originalUrl, $"HTTP {(int)response.StatusCode} while fetching page.");
                }

                var mediaType = response.Content.Headers.ContentType?.MediaType;
                if (!IsHtml(mediaType))
                {
                    return Failed(originalUrl, "Rejected non-HTML response.");
                }
                if (response.Content.Headers.ContentLength is > MaximumResponseBytes)
                {
                    return Failed(originalUrl, $"HTML response exceeds {MaximumResponseBytes} bytes.");
                }

                var bytes = await ReadBoundedAsync(response.Content, timeout.Token).ConfigureAwait(false);
                if (bytes is null)
                {
                    return Failed(originalUrl, $"HTML response exceeds {MaximumResponseBytes} bytes.");
                }
                var html = Decode(bytes, response.Content.Headers.ContentType?.CharSet);
                var (title, content) = ExtractReadableText(html);
                if (string.IsNullOrWhiteSpace(content))
                {
                    return Failed(originalUrl, "Page did not contain readable HTML text.");
                }
                return new WebExtractDocument(
                    current.AbsoluteUri,
                    title,
                    content,
                    content,
                    new System.Text.Json.Nodes.JsonObject
                    {
                        ["sourceURL"] = current.AbsoluteUri,
                        ["contentType"] = mediaType,
                    });
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failed(originalUrl, $"Fetch timed out after {_requestTimeout.TotalSeconds:0.#}s.");
        }
        catch (HttpRequestException)
        {
            return Failed(originalUrl, "Could not fetch page.");
        }
        catch (InvalidOperationException)
        {
            return Failed(originalUrl, "Could not parse page response.");
        }

        return Failed(originalUrl, "Could not fetch page.");
    }

    private static async Task<byte[]?> ReadBoundedAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        await using var source = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var destination = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return destination.ToArray();
            }
            if (destination.Length + read > MaximumResponseBytes)
            {
                return null;
            }
            destination.Write(buffer, 0, read);
        }
    }

    private static (string Title, string Content) ExtractReadableText(string html)
    {
        var document = new HtmlDocument();
        document.LoadHtml(html);
        foreach (var node in document.DocumentNode.SelectNodes(
            "//script|//style|//noscript|//template|//svg|//canvas|//form|//nav|//header|//footer|//aside")
            ?? Enumerable.Empty<HtmlNode>())
        {
            node.Remove();
        }

        var title = NormalizeText(HtmlEntity.DeEntitize(
            document.DocumentNode.SelectSingleNode("//title")?.InnerText ?? string.Empty));
        var root = document.DocumentNode.SelectSingleNode("//article")
            ?? document.DocumentNode.SelectSingleNode("//main")
            ?? document.DocumentNode.SelectSingleNode("//body")
            ?? document.DocumentNode;
        var builder = new StringBuilder();
        AppendReadableText(root, builder);
        return (title, NormalizeText(builder.ToString()));
    }

    private static void AppendReadableText(HtmlNode node, StringBuilder builder)
    {
        if (node.NodeType == HtmlNodeType.Text)
        {
            builder.Append(HtmlEntity.DeEntitize(node.InnerText));
            return;
        }
        if (node.Name.Equals("br", StringComparison.OrdinalIgnoreCase))
        {
            builder.AppendLine();
            return;
        }
        var block = BlockElements.Contains(node.Name);
        if (block && builder.Length > 0)
        {
            builder.AppendLine();
        }
        foreach (var child in node.ChildNodes)
        {
            AppendReadableText(child, builder);
        }
        if (block)
        {
            builder.AppendLine();
        }
    }

    private static string NormalizeText(string value)
    {
        var normalized = value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = normalized.Split('\n')
            .Select(line => HorizontalWhitespace.Replace(line, " ").Trim())
            .Where(line => line.Length > 0);
        return string.Join('\n', lines).Trim();
    }

    private static string Decode(byte[] bytes, string? charset)
    {
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                return Encoding.GetEncoding(charset.Trim('"')).GetString(bytes);
            }
            catch (ArgumentException)
            {
            }
        }
        return Encoding.UTF8.GetString(bytes);
    }

    private static bool IsHtml(string? mediaType)
        => mediaType is not null
            && (mediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase)
                || mediaType.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase));

    private static bool IsRedirect(HttpStatusCode statusCode)
        => statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Redirect
            or HttpStatusCode.RedirectMethod
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static WebExtractDocument Failed(string url, string error)
        => new(url, string.Empty, string.Empty, string.Empty, Error: error);

}
