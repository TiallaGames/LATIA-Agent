
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Agentic;

namespace LLATIA.Core.Browser;

internal sealed class BrowserTool : IAgenticTool
{
    private readonly IBrowserAutomationService _service;
    private readonly BrowserAutomationActionType _action;

    public ToolDefinition Definition { get; }
    public string Name => Definition.Name;

    public BrowserTool(IBrowserAutomationService service, BrowserAutomationActionType action, ToolDefinition definition)
    {
        _service = service;
        _action = action;
        Definition = definition;
    }

    public async Task<string> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken = default)
    {
        BrowserSessionId? session = null;
        var sid = ToolArgs.GetString(arguments, "session_id");
        if (!string.IsNullOrWhiteSpace(sid) && Guid.TryParse(sid, out var g)) session = new BrowserSessionId(g);

        var maxChars = ToolArgs.GetInt(arguments, "max_chars", -1);
        var waitMs = ToolArgs.GetInt(arguments, "wait_ms", -1);
        var target = new BrowserAutomationTarget
        {
            Url = NullIfEmpty(ToolArgs.GetString(arguments, "url")),
            Selector = NullIfEmpty(ToolArgs.GetString(arguments, "selector")),
            Text = NullIfEmpty(ToolArgs.GetString(arguments, "text")),
            Key = NullIfEmpty(ToolArgs.GetString(arguments, "key")),
            MaxChars = maxChars > 0 ? maxChars : null,
            WaitTimeoutMs = waitMs > 0 ? waitMs : null,
        };

        var result = await _service.ExecuteAsync(BrowserAutomationRequest.For(_action, session, target), cancellationToken).ConfigureAwait(false);

        if (_action == BrowserAutomationActionType.OpenUrl && result.Success)
            return $"{result.ToToolObservation()}\n(session_id: {result.SessionId})";
        return result.ToToolObservation();
    }

    private static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s;
}

internal static class BrowserTools
{
    private static readonly ToolParameter SessionParam = new("session_id", "string", "The browser session id (from open_url).", Required: true);

    public static IReadOnlyList<IAgenticTool> CreateAll(IBrowserAutomationService service) => new IAgenticTool[]
    {
        new BrowserTool(service, BrowserAutomationActionType.OpenUrl, new ToolDefinition(
            "browser.open_url",
            "Open a URL in an isolated, cookieless browser session for inspection. Allowed: localhost / file previews / configured domains; PUBLIC pages require approval. Returns the page title + a session_id to reuse.",
            new[]
            {
                new ToolParameter("url", "string", "Absolute URL to open (http/https/file).", Required: true),
                new ToolParameter("session_id", "string", "Reuse an existing session instead of opening a new one (optional)."),
            })),

        new BrowserTool(service, BrowserAutomationActionType.GetPageInfo, new ToolDefinition(
            "browser.get_page_info", "Get the current page's title and URL for a session.", new[] { SessionParam })),

        new BrowserTool(service, BrowserAutomationActionType.ExtractText, new ToolDefinition(
            "browser.extract_text", "Extract the visible page text (bounded) for a session.",
            new[] { SessionParam, new ToolParameter("max_chars", "integer", "Max characters to return (bounded by policy).") })),

        new BrowserTool(service, BrowserAutomationActionType.InspectElements, new ToolDefinition(
            "browser.inspect_elements", "List a bounded set of visible DOM elements (tag/id/class/text) for a session.",
            new[] { SessionParam, new ToolParameter("selector", "string", "Optional simple selector: tag, #id, or .class.") })),

        new BrowserTool(service, BrowserAutomationActionType.Screenshot, new ToolDefinition(
            "browser.screenshot", "Capture a screenshot of the current page (stored as a bounded artifact).", new[] { SessionParam })),

        new BrowserTool(service, BrowserAutomationActionType.Click, new ToolDefinition(
            "browser.click", "Click an element (REQUIRES approval; needs a full rendering driver).",
            new[] { SessionParam, new ToolParameter("selector", "string", "Element selector to click.", Required: true) })),

        new BrowserTool(service, BrowserAutomationActionType.TypeText, new ToolDefinition(
            "browser.type_text", "Type text into an input (REQUIRES approval; needs a full rendering driver).",
            new[]
            {
                SessionParam,
                new ToolParameter("selector", "string", "Input element selector.", Required: true),
                new ToolParameter("text", "string", "Text to type.", Required: true),
            })),

        new BrowserTool(service, BrowserAutomationActionType.PressKey, new ToolDefinition(
            "browser.press_key", "Press a keyboard key (e.g. Enter, Tab, ArrowDown) — REQUIRES approval; needs a rendering driver.",
            new[] { SessionParam, new ToolParameter("key", "string", "Key name to press (e.g. Enter).", Required: true) })),

        new BrowserTool(service, BrowserAutomationActionType.WaitForSelector, new ToolDefinition(
            "browser.wait_for_selector", "Wait until an element matching a selector appears (bounded by the policy timeout; needs a rendering driver).",
            new[]
            {
                SessionParam,
                new ToolParameter("selector", "string", "Selector to wait for.", Required: true),
                new ToolParameter("wait_ms", "integer", "Max time to wait in ms (bounded by policy)."),
            })),

        new BrowserTool(service, BrowserAutomationActionType.CloseSession, new ToolDefinition(
            "browser.close_session", "Close a browser session and free its resources.", new[] { SessionParam })),
    };
}
