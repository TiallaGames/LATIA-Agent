
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HtmlAgilityPack;

namespace LLATIA.Core.Web;

public sealed record SearchHit(string Title, string Url, string Snippet);

public sealed record ScrapedPage(string Url, string Title, string Text);

public sealed record SearchDiagnostics(int StatusCode, string ReasonPhrase, int ResultCount, IReadOnlyList<SearchHit> Hits);

public sealed record WebScraperOptions
{
    public string SearchEndpoint { get; init; } = "https://html.duckduckgo.com/html/";

    public TimeSpan PerRequestTimeout { get; init; } = TimeSpan.FromSeconds(8);

    public long MaxContentBytes { get; init; } = 2_000_000;

    public string UserAgent { get; init; } =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36";

    public int MaxSnippetLength { get; init; } = 400;
}

public sealed class WebScraperService : IDisposable
{
    private static readonly string[] JunkHints =
    {
        "nav", "navbar", "menu", "sidebar", "side-bar", "footer", "header", "masthead",
        "advert", "-ad-", "ad-slot", "adbox", "adsbygoogle", "doubleclick", "sponsor",
        "promo", "banner", "cookie", "consent", "gdpr", "popup", "modal", "subscribe",
        "newsletter", "social", "share", "sharing", "comment", "disqus", "related",
        "recirc", "breadcrumb", "pagination", "pager", "skip-link"
    };

    private static readonly Regex MultiSpace = new(@"[ \t\f\v]{2,}", RegexOptions.Compiled);

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly WebScraperOptions _options;

    public WebScraperService(HttpClient? http = null, WebScraperOptions? options = null)
    {
        _options = options ?? new WebScraperOptions();
        if (http is null)
        {
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 5
            };
            _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            _ownsHttp = true;
        }
        else
        {
            _http = http;
            _ownsHttp = false;
        }
    }

    public async Task<IReadOnlyList<SearchHit>> SearchAsync(
        string query, int maxResults, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query) || maxResults <= 0) return Array.Empty<SearchHit>();

        var url = _options.SearchEndpoint + "?q=" + Uri.EscapeDataString(query);
        var html = await FetchStringAsync(url, null, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(html)) return Array.Empty<SearchHit>();

        return ParseDuckDuckGoResults(html!, maxResults);
    }

    public async Task<SearchDiagnostics> SearchDiagnosticAsync(
        string query, int maxResults, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query) || maxResults <= 0)
            return new SearchDiagnostics(0, "No query", 0, Array.Empty<SearchHit>());

        var url = _options.SearchEndpoint + "?q=" + Uri.EscapeDataString(query);
        var (status, reason, body) = await FetchDiagnosticAsync(url, cancellationToken).ConfigureAwait(false);

        IReadOnlyList<SearchHit> hits = string.IsNullOrEmpty(body)
            ? Array.Empty<SearchHit>()
            : ParseDuckDuckGoResults(body!, maxResults);

        return new SearchDiagnostics(status, reason, hits.Count, hits);
    }

    private IReadOnlyList<SearchHit> ParseDuckDuckGoResults(string html, int maxResults)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        var anchors = doc.DocumentNode.SelectNodes("//a[contains(@class,'result__a')]");
        if (anchors is null) return Array.Empty<SearchHit>();

        var hits = new List<SearchHit>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var a in anchors)
        {
            if (hits.Count >= maxResults) break;

            var url = ResolveResultUrl(a.GetAttributeValue("href", string.Empty));
            if (url is null || !seen.Add(url)) continue;

            var title = Clean(DeEntitize(a.InnerText));
            if (string.IsNullOrEmpty(title)) continue;

            var container = a.Ancestors("div").FirstOrDefault(d =>
                d.GetAttributeValue("class", string.Empty).Contains("result", StringComparison.OrdinalIgnoreCase));
            var snippetNode = container?.SelectSingleNode(".//*[contains(@class,'result__snippet')]");
            var snippet = Clean(DeEntitize(snippetNode?.InnerText));
            if (snippet.Length > _options.MaxSnippetLength)
                snippet = snippet.Substring(0, _options.MaxSnippetLength);

            hits.Add(new SearchHit(title, url, snippet));
        }
        return hits;
    }

    private static string? ResolveResultUrl(string href)
    {
        if (string.IsNullOrWhiteSpace(href)) return null;

        var idx = href.IndexOf("uddg=", StringComparison.Ordinal);
        if (idx >= 0)
        {
            var enc = href.Substring(idx + 5);
            var amp = enc.IndexOf('&');
            if (amp >= 0) enc = enc.Substring(0, amp);
            href = Uri.UnescapeDataString(enc);
        }
        else if (href.StartsWith("//", StringComparison.Ordinal))
        {
            href = "https:" + href;
        }

        if (!Uri.TryCreate(href, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
        if (uri.Host.Contains("duckduckgo.com", StringComparison.OrdinalIgnoreCase)) return null;
        return uri.AbsoluteUri;
    }

    public async Task<ScrapedPage?> FetchCleanTextAsync(string url, CancellationToken cancellationToken = default)
    {
        var html = await FetchStringAsync(url, null, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(html)) return null;

        try { return ExtractCleanText(url, html!); }
        catch { return null; }
    }

    private ScrapedPage ExtractCleanText(string url, string html)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        var root = doc.DocumentNode;

        var title = Clean(DeEntitize(root.SelectSingleNode("//title")?.InnerText));
        if (string.IsNullOrEmpty(title)) title = url;

        RemoveNodes(root,
            "//script|//style|//noscript|//template|//svg|//canvas|//iframe|//object|//embed" +
            "|//form|//input|//select|//textarea|//button|//nav|//header|//footer|//aside|//figure");

        RemoveJunkByAttributes(root);

        var main = root.SelectSingleNode("//main")
                   ?? root.SelectSingleNode("//article")
                   ?? root.SelectSingleNode("//*[@role='main']")
                   ?? PickDensestParagraphBlock(root)
                   ?? root.SelectSingleNode("//body")
                   ?? root;

        var blocks = main.SelectNodes(".//p|.//li|.//h1|.//h2|.//h3|.//h4|.//h5|.//h6|.//blockquote|.//pre|.//td");
        string text;
        if (blocks is { Count: > 0 })
        {
            var sb = new StringBuilder();
            foreach (var b in blocks)
            {
                var line = Clean(DeEntitize(b.InnerText));
                if (line.Length > 0) sb.Append(line).Append('\n');
            }
            text = sb.ToString();
        }
        else
        {
            text = Clean(DeEntitize(main.InnerText));
        }

        return new ScrapedPage(url, title.Trim(), text.Trim());
    }

    private static void RemoveNodes(HtmlNode root, string xpath)
    {
        var nodes = root.SelectNodes(xpath);
        if (nodes is null) return;
        foreach (var n in nodes.ToList())
            if (n.ParentNode is not null) n.Remove();
    }

    private static void RemoveJunkByAttributes(HtmlNode root)
    {
        var nodes = root.SelectNodes("//*[@class or @id]");
        if (nodes is null) return;
        foreach (var n in nodes.ToList())
        {
            if (n.ParentNode is null) continue;
            var attr = (n.GetAttributeValue("class", string.Empty) + " " +
                        n.GetAttributeValue("id", string.Empty)).ToLowerInvariant();
            if (attr.Length == 0) continue;
            foreach (var hint in JunkHints)
            {
                if (attr.Contains(hint, StringComparison.Ordinal))
                {
                    n.Remove();
                    break;
                }
            }
        }
    }

    private static HtmlNode? PickDensestParagraphBlock(HtmlNode root)
    {
        var paras = root.SelectNodes("//p");
        if (paras is null) return null;

        var byParent = new Dictionary<HtmlNode, int>();
        foreach (var p in paras)
        {
            var parent = p.ParentNode;
            if (parent is null) continue;
            var len = (p.InnerText ?? string.Empty).Trim().Length;
            byParent.TryGetValue(parent, out var cur);
            byParent[parent] = cur + len;
        }

        HtmlNode? best = null;
        var bestLen = 0;
        foreach (var kv in byParent)
            if (kv.Value > bestLen) { bestLen = kv.Value; best = kv.Key; }

        return bestLen >= 200 ? best : null;
    }

    private async Task<string?> FetchStringAsync(string url, HttpContent? postContent, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return null;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_options.PerRequestTimeout);

        try
        {
            using var req = new HttpRequestMessage(postContent is null ? HttpMethod.Get : HttpMethod.Post, uri);
            if (postContent is not null) req.Content = postContent;
            req.Headers.TryAddWithoutValidation("User-Agent", _options.UserAgent);
            req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
            req.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");

            using var resp = await _http
                .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode) return null;

            var mediaType = resp.Content.Headers.ContentType?.MediaType;
            if (mediaType is not null &&
                !mediaType.Contains("html", StringComparison.OrdinalIgnoreCase) &&
                !mediaType.Contains("text", StringComparison.OrdinalIgnoreCase) &&
                !mediaType.Contains("xml", StringComparison.OrdinalIgnoreCase))
                return null;

            if (resp.Content.Headers.ContentLength is { } len && len > _options.MaxContentBytes)
                return null;

            return await ReadCappedStringAsync(resp, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return null; }
        catch (HttpRequestException) { return null; }
        catch (IOException) { return null; }
        catch (Exception) { return null; }
    }

    private async Task<(int Status, string Reason, string? Body)> FetchDiagnosticAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("Invalid URL: " + url, nameof(url));

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_options.PerRequestTimeout);

        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.TryAddWithoutValidation("User-Agent", _options.UserAgent);
        req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        req.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");

        using var resp = await _http
            .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token)
            .ConfigureAwait(false);

        var status = (int)resp.StatusCode;
        var reason = resp.ReasonPhrase ?? resp.StatusCode.ToString();
        var body = resp.IsSuccessStatusCode
            ? await ReadCappedStringAsync(resp, cts.Token).ConfigureAwait(false)
            : null;
        return (status, reason, body);
    }

    private async Task<string?> ReadCappedStringAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
        {
            ms.Write(buffer, 0, read);
            if (ms.Length > _options.MaxContentBytes) break;
        }
        if (ms.Length == 0) return null;

        var enc = ResolveEncoding(resp);
        return enc.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static Encoding ResolveEncoding(HttpResponseMessage resp)
    {
        var charset = resp.Content.Headers.ContentType?.CharSet;
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try { return Encoding.GetEncoding(charset.Trim('"', '\'', ' ')); }
            catch {                             }
        }
        return Encoding.UTF8;
    }

    private static string? DeEntitize(string? s) => s is null ? null : HtmlEntity.DeEntitize(s);

    private static string Clean(string? s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        s = s.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        s = MultiSpace.Replace(s, " ");
        return s.Trim();
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
