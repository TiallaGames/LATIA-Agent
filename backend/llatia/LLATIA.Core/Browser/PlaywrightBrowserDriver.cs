
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using HtmlAgilityPack;

namespace LLATIA.Core.Browser;

public sealed class PlaywrightBrowserDriver : IBrowserDriver
{
    public const string SetupGuidance =
        "Rendered browsing needs Microsoft.Playwright. Add the NuGet package to LLATIA.Core and run " +
        "`playwright install chromium` once. It is not bundled and nothing is installed automatically.";

    private readonly ConcurrentDictionary<BrowserSessionId, PlaywrightInterop.Session> _sessions = new();

    public string Name => "Rendered (Playwright/Chromium)";
    public bool SupportsInteraction => true;
    public BrowserDriverKind Kind => BrowserDriverKind.Rendered;
    public BrowserDriverCapabilities Capabilities => BrowserDriverCapabilities.Rendered;

    public Task<bool> IsAvailableAsync(CancellationToken ct) => Task.FromResult(PlaywrightInterop.IsPackagePresent);

    public async Task OpenAsync(BrowserSessionId session, string url, BrowserAutomationPolicy policy, CancellationToken ct)
    {
        if (!PlaywrightInterop.IsPackagePresent) throw new NotSupportedException(SetupGuidance);
        if (_sessions.TryGetValue(session, out var existing))
        {
            await PlaywrightInterop.GotoAsync(existing, url).ConfigureAwait(false);
            return;
        }
        PlaywrightInterop.Session s;
        try { s = await PlaywrightInterop.LaunchAsync(url, ct).ConfigureAwait(false); }
        catch (Exception ex) { throw new InvalidOperationException("Rendered browser launch failed. " + SetupGuidance + " (" + ex.Message + ")", ex); }
        _sessions[session] = s;
    }

    public async Task<(string? Title, string? Url)> GetPageInfoAsync(BrowserSessionId session, CancellationToken ct)
    {
        var (u, t) = await PlaywrightInterop.PageInfoAsync(Get(session)).ConfigureAwait(false);
        return (t, u);
    }

    public async Task<string> ExtractTextAsync(BrowserSessionId session, int maxChars, CancellationToken ct)
    {
        var raw = await PlaywrightInterop.InnerTextAsync(Get(session)).ConfigureAwait(false);
        var text = System.Text.RegularExpressions.Regex.Replace(raw ?? "", @"\s+", " ").Trim();
        if (maxChars > 0 && text.Length > maxChars) text = text[..maxChars] + "…";
        return text;
    }

    public async Task<IReadOnlyList<BrowserAutomationElement>> InspectElementsAsync(BrowserSessionId session, string? selector, int max, CancellationToken ct)
    {
        var html = await PlaywrightInterop.ContentAsync(Get(session)).ConfigureAwait(false);
        var doc = new HtmlDocument();
        doc.LoadHtml(html ?? "");
        var xpath = string.IsNullOrWhiteSpace(selector)
            ? "//h1|//h2|//h3|//a|//button|//input|//label|//nav|//form"
            : XPathFromSimpleSelector(selector!);
        var nodes = doc.DocumentNode.SelectNodes(xpath)?.Take(Math.Clamp(max, 1, 100)) ?? Enumerable.Empty<HtmlNode>();
        var list = nodes.Select(n => new BrowserAutomationElement(
            n.Name,
            EmptyToNull(n.GetAttributeValue("id", "")),
            EmptyToNull(n.GetAttributeValue("class", "")),
            Clip(WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(n.InnerText ?? "", @"\s+", " ").Trim()), 120))).ToList();
        return list;
    }

    public async Task<BrowserAutomationScreenshot> ScreenshotAsync(BrowserSessionId session, BrowserAutomationPolicy policy, CancellationToken ct)
    {
        var s = Get(session);
        var bytes = await PlaywrightInterop.ScreenshotAsync(s).ConfigureAwait(false) ?? Array.Empty<byte>();
        var (url, _) = await PlaywrightInterop.PageInfoAsync(s).ConfigureAwait(false);
        return new BrowserAutomationScreenshot { SessionId = session, Data = bytes, ContentType = "image/png", Url = url, IsPlaceholder = false };
    }

    public Task ClickAsync(BrowserSessionId session, string selector, CancellationToken ct) => PlaywrightInterop.ClickAsync(Get(session), selector);
    public Task TypeAsync(BrowserSessionId session, string selector, string text, CancellationToken ct) => PlaywrightInterop.FillAsync(Get(session), selector, text);
    public Task PressKeyAsync(BrowserSessionId session, string key, CancellationToken ct) => PlaywrightInterop.PressKeyAsync(Get(session), key);
    public Task WaitForSelectorAsync(BrowserSessionId session, string selector, int timeoutMs, CancellationToken ct) => PlaywrightInterop.WaitForSelectorAsync(Get(session), selector);

    public async Task CloseAsync(BrowserSessionId session)
    {
        if (_sessions.TryRemove(session, out var s)) await PlaywrightInterop.CloseAsync(s).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var kv in _sessions.ToArray())
        {
            _sessions.TryRemove(kv.Key, out _);
            try { await PlaywrightInterop.CloseAsync(kv.Value).ConfigureAwait(false); } catch { }
        }
    }

    private PlaywrightInterop.Session Get(BrowserSessionId session)
        => _sessions.TryGetValue(session, out var s) ? s : throw new InvalidOperationException("No rendered page is open in this session — call open_url first.");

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
}

internal static class PlaywrightInterop
{
    private const string Asm = "Microsoft.Playwright";
    private static readonly Lazy<Type?> PlaywrightType = new(() => Type.GetType($"Microsoft.Playwright.Playwright, {Asm}"));

    public static bool IsPackagePresent => PlaywrightType.Value is not null;

    public sealed class Session
    {
        public object? Playwright;
        public object? Browser;
        public object? Context;
        public object? Page;
    }

    public static async Task<Session> LaunchAsync(string url, CancellationToken ct)
    {
        var pwType = PlaywrightType.Value ?? throw new InvalidOperationException("Microsoft.Playwright is not installed.");
        var createMethod = pwType.GetMethod("CreateAsync", BindingFlags.Public | BindingFlags.Static)
            ?? throw new MissingMethodException(pwType.FullName, "CreateAsync");
        var pw = await Await(createMethod.Invoke(null, Array.Empty<object>())).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Playwright.CreateAsync returned null.");

        var chromium = GetProp(pw, "Chromium") ?? throw new InvalidOperationException("Playwright.Chromium not found.");
        var browser = await Await(Call(chromium, "LaunchAsync")).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Chromium.LaunchAsync returned null (browser binaries installed?).");
        var context = await Await(Call(browser, "NewContextAsync")).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Browser.NewContextAsync returned null.");
        var page = await Await(Call(context, "NewPageAsync")).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Context.NewPageAsync returned null.");

        var s = new Session { Playwright = pw, Browser = browser, Context = context, Page = page };
        await GotoAsync(s, url).ConfigureAwait(false);
        return s;
    }

    public static Task GotoAsync(Session s, string url) => Await(Call(Page(s), "GotoAsync", url));

    public static async Task<(string Url, string Title)> PageInfoAsync(Session s)
    {
        var url = GetProp(Page(s), "Url") as string ?? "";
        var title = await Await(Call(Page(s), "TitleAsync")).ConfigureAwait(false) as string ?? "";
        return (url, title);
    }

    public static async Task<string> InnerTextAsync(Session s)
        => await Await(Call(Page(s), "InnerTextAsync", "body")).ConfigureAwait(false) as string ?? "";

    public static async Task<string> ContentAsync(Session s)
        => await Await(Call(Page(s), "ContentAsync")).ConfigureAwait(false) as string ?? "";

    public static async Task<byte[]?> ScreenshotAsync(Session s)
        => await Await(Call(Page(s), "ScreenshotAsync")).ConfigureAwait(false) as byte[];

    public static Task ClickAsync(Session s, string selector) => Await(Call(Page(s), "ClickAsync", selector));
    public static Task FillAsync(Session s, string selector, string text) => Await(Call(Page(s), "FillAsync", selector, text));
    public static Task WaitForSelectorAsync(Session s, string selector) => Await(Call(Page(s), "WaitForSelectorAsync", selector));

    public static Task PressKeyAsync(Session s, string key)
    {
        var kb = GetProp(Page(s), "Keyboard") ?? throw new InvalidOperationException("Page.Keyboard not found.");
        return Await(Call(kb, "PressAsync", key));
    }

    public static async Task CloseAsync(Session s)
    {
        try { if (s.Context is not null) await Await(Call(s.Context, "CloseAsync")).ConfigureAwait(false); } catch { }
        try { if (s.Browser is not null) await Await(Call(s.Browser, "CloseAsync")).ConfigureAwait(false); } catch { }
        try { (s.Playwright as IDisposable)?.Dispose(); } catch { }
        s.Page = s.Context = s.Browser = s.Playwright = null;
    }

    private static object Page(Session s) => s.Page ?? throw new InvalidOperationException("Page is not open.");

    private static object? Call(object target, string name, params object?[] required)
    {
        var methods = AllMethods(target.GetType(), name);
        var m = methods.FirstOrDefault(x => x.GetParameters().Length == required.Length)
             ?? methods.Where(x => x.GetParameters().Length > required.Length).OrderBy(x => x.GetParameters().Length).FirstOrDefault()
             ?? throw new MissingMethodException(target.GetType().FullName, name);
        var ps = m.GetParameters();
        var args = new object?[ps.Length];
        for (var i = 0; i < ps.Length; i++) args[i] = i < required.Length ? required[i] : null;
        return m.Invoke(target, args);
    }

    private static IEnumerable<MethodInfo> AllMethods(Type type, string name)
    {
        foreach (var t in new[] { type }.Concat(type.GetInterfaces()))
            foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                if (m.Name == name) yield return m;
    }

    private static object? GetProp(object target, string name)
    {
        foreach (var t in new[] { target.GetType() }.Concat(target.GetType().GetInterfaces()))
        {
            var p = t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            if (p is not null) return p.GetValue(target);
        }
        return null;
    }

    private static async Task<object?> Await(object? taskObj)
    {
        if (taskObj is not Task task) return null;
        await task.ConfigureAwait(false);
        var rt = task.GetType();
        return rt.IsGenericType ? rt.GetProperty("Result")?.GetValue(task) : null;
    }
}
