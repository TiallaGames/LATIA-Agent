
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HtmlAgilityPack;

namespace LLATIA.Core.Browser;

public interface IBrowserDriver : IAsyncDisposable
{
    string Name { get; }

    bool SupportsInteraction { get; }

    BrowserDriverKind Kind { get; }

    BrowserDriverCapabilities Capabilities { get; }

    Task<bool> IsAvailableAsync(CancellationToken ct);

    Task OpenAsync(BrowserSessionId session, string url, BrowserAutomationPolicy policy, CancellationToken ct);
    Task<(string? Title, string? Url)> GetPageInfoAsync(BrowserSessionId session, CancellationToken ct);
    Task<string> ExtractTextAsync(BrowserSessionId session, int maxChars, CancellationToken ct);
    Task<IReadOnlyList<BrowserAutomationElement>> InspectElementsAsync(BrowserSessionId session, string? selector, int max, CancellationToken ct);
    Task<BrowserAutomationScreenshot> ScreenshotAsync(BrowserSessionId session, BrowserAutomationPolicy policy, CancellationToken ct);
    Task ClickAsync(BrowserSessionId session, string selector, CancellationToken ct);
    Task TypeAsync(BrowserSessionId session, string selector, string text, CancellationToken ct);
    Task PressKeyAsync(BrowserSessionId session, string key, CancellationToken ct);
    Task WaitForSelectorAsync(BrowserSessionId session, string selector, int timeoutMs, CancellationToken ct);
    Task CloseAsync(BrowserSessionId session);
}

public sealed class HttpFetchBrowserDriver : IBrowserDriver
{
    private static readonly byte[] PlaceholderPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<BrowserSessionId, PageState> _pages = new();

    public HttpFetchBrowserDriver()
    {
        var handler = new HttpClientHandler { UseCookies = false, AllowAutoRedirect = true, MaxAutomaticRedirections = 5 };
        _http = new HttpClient(handler);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("LLATIA-BrowserInspect/1.0");
    }

    public string Name => "Text/DOM (HttpFetch)";
    public bool SupportsInteraction => false;
    public BrowserDriverKind Kind => BrowserDriverKind.TextDom;
    public BrowserDriverCapabilities Capabilities => BrowserDriverCapabilities.TextDom;
    public Task<bool> IsAvailableAsync(CancellationToken ct) => Task.FromResult(true);

    public async Task OpenAsync(BrowserSessionId session, string url, BrowserAutomationPolicy policy, CancellationToken ct)
    {
        var uri = new Uri(url);
        string html;
        if (uri.Scheme == Uri.UriSchemeFile)
        {
            var path = uri.LocalPath;
            if (!File.Exists(path)) throw new FileNotFoundException("File not found.", path);
            html = ReadBounded(path, 512 * 1024);
        }
        else
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Math.Max(2000, policy.PageLoadTimeoutMs));
            using var resp = await _http.GetAsync(uri, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            html = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (html.Length > 1024 * 1024) html = html[..(1024 * 1024)];
        }

        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        var title = WebUtility.HtmlDecode(doc.DocumentNode.SelectSingleNode("//title")?.InnerText?.Trim() ?? "") ?? "";
        _pages[session] = new PageState { Url = url, Title = string.IsNullOrWhiteSpace(title) ? uri.Host : title, Doc = doc };
    }

    public Task<(string? Title, string? Url)> GetPageInfoAsync(BrowserSessionId session, CancellationToken ct)
    {
        var p = Get(session);
        return Task.FromResult<(string?, string?)>((p.Title, p.Url));
    }

    public Task<string> ExtractTextAsync(BrowserSessionId session, int maxChars, CancellationToken ct)
    {
        var p = Get(session);
        foreach (var n in p.Doc.DocumentNode.SelectNodes("//script|//style|//noscript")?.ToList() ?? new List<HtmlNode>())
            n.Remove();
        var raw = WebUtility.HtmlDecode(p.Doc.DocumentNode.InnerText ?? "");
        var text = System.Text.RegularExpressions.Regex.Replace(raw, @"\s+", " ").Trim();
        if (maxChars > 0 && text.Length > maxChars) text = text[..maxChars] + "…";
        return Task.FromResult(text);
    }

    public Task<IReadOnlyList<BrowserAutomationElement>> InspectElementsAsync(BrowserSessionId session, string? selector, int max, CancellationToken ct)
    {
        var p = Get(session);
        var xpath = string.IsNullOrWhiteSpace(selector)
            ? "//h1|//h2|//h3|//a|//button|//input|//label|//nav|//form"
            : XPathFromSimpleSelector(selector!);
        var nodes = p.Doc.DocumentNode.SelectNodes(xpath)?.Take(Math.Clamp(max, 1, 100)) ?? Enumerable.Empty<HtmlNode>();
        var list = nodes.Select(n => new BrowserAutomationElement(
            n.Name,
            EmptyToNull(n.GetAttributeValue("id", "")),
            EmptyToNull(n.GetAttributeValue("class", "")),
            Clip(WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(n.InnerText ?? "", @"\s+", " ").Trim()), 120))).ToList();
        return Task.FromResult<IReadOnlyList<BrowserAutomationElement>>(list);
    }

    public Task<BrowserAutomationScreenshot> ScreenshotAsync(BrowserSessionId session, BrowserAutomationPolicy policy, CancellationToken ct)
    {
        var p = Get(session);
        return Task.FromResult(new BrowserAutomationScreenshot
        {
            SessionId = session,
            Data = PlaceholderPng,
            ContentType = "image/png",
            Url = p.Url,
            IsPlaceholder = true
        });
    }

    public Task ClickAsync(BrowserSessionId session, string selector, CancellationToken ct) => throw Unsupported("click");
    public Task TypeAsync(BrowserSessionId session, string selector, string text, CancellationToken ct) => throw Unsupported("type");
    public Task PressKeyAsync(BrowserSessionId session, string key, CancellationToken ct) => throw Unsupported("press key");
    public Task WaitForSelectorAsync(BrowserSessionId session, string selector, int timeoutMs, CancellationToken ct) => throw Unsupported("wait for selector");

    public Task CloseAsync(BrowserSessionId session)
    {
        _pages.TryRemove(session, out _);
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _pages.Clear();
        _http.Dispose();
        return ValueTask.CompletedTask;
    }

    private PageState Get(BrowserSessionId session)
        => _pages.TryGetValue(session, out var p) ? p : throw new InvalidOperationException("No page is open in this session — call open_url first.");

    private static NotSupportedException Unsupported(string verb)
        => new($"Cannot {verb}: the built-in browser driver is text/DOM-only. Install a rendering driver (e.g. Playwright) for interactive automation.");

    private static string ReadBounded(string path, int maxBytes)
    {
        var info = new FileInfo(path);
        if (info.Length <= maxBytes) return File.ReadAllText(path);
        var buf = new byte[maxBytes];
        using var fs = File.OpenRead(path);
        var n = fs.Read(buf, 0, buf.Length);
        return Encoding.UTF8.GetString(buf, 0, n);
    }

    private static string XPathFromSimpleSelector(string selector)
    {
        selector = selector.Trim();
        if (selector.StartsWith("#", StringComparison.Ordinal)) return $"//*[@id='{Escape(selector[1..])}']";
        if (selector.StartsWith(".", StringComparison.Ordinal)) return $"//*[contains(concat(' ', normalize-space(@class), ' '), ' {Escape(selector[1..])} ')]";
        return "//" + Escape(selector);
    }

    private static string Escape(string s) => s.Replace("'", "").Replace("\"", "").Trim();
    private static string? EmptyToNull(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private sealed class PageState
    {
        public string Url = "";
        public string Title = "";
        public HtmlDocument Doc = new();
    }
}
