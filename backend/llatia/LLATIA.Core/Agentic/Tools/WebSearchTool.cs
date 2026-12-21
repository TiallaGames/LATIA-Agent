
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Permissions;
using LLATIA.Core.Web;

namespace LLATIA.Core.Agentic.Tools;

public sealed record WebSearchToolOptions
{
    public int MaxResults { get; init; } = 4;

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(4);

    public int MaxSnippetChars { get; init; } = 180;
}

public sealed class WebSearchTool : IAgenticTool
{
    private static readonly Regex HtmlTag = new("<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    private readonly WebScraperService _scraper;
    private readonly WebSearchToolOptions _options;
    private readonly Func<bool> _isEnabled;
    private readonly Func<bool> _isNetworkUp;
    private readonly IToolPermissionService? _permissions;

    public WebSearchTool(
        WebScraperService scraper,
        WebSearchToolOptions? options = null,
        Func<bool>? isEnabled = null,
        Func<bool>? networkProbe = null,
        IToolPermissionService? permissions = null)
    {
        _scraper = scraper ?? throw new ArgumentNullException(nameof(scraper));
        _options = options ?? new WebSearchToolOptions();
        _isEnabled = isEnabled ?? (static () => true);
        _isNetworkUp = networkProbe ?? NetworkInterface.GetIsNetworkAvailable;
        _permissions = permissions;
    }

    public string Name => "web_search";

    public ToolDefinition Definition => new(
        Name,
        "Search the live web (DuckDuckGo) for current, real-time information that is NOT in local memory or "
        + "the workspace — news, prices, recent events, or anything that changes over time. Returns the top "
        + "few results as 'Title | URL | Snippet'. Requires an internet connection; prefer local tools first.",
        new[]
        {
            new ToolParameter("query", "string", "The web search query (plain keywords or a question).", Required: true)
        });

    public async Task<string> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken = default)
    {
        var query = ToolArgs.GetString(arguments, "query").Trim();
        if (query.Length == 0) return "web_search: 'query' is required.";

        if (_permissions is not null)
        {
            var verdict = await _permissions.EvaluateAsync(ToolPermissionRequest.Create(
                ToolPermissionCategory.Network, "web_search", "Web search", "query",
                PermissionText.Clip(query, 80), ToolRiskLevel.Medium,
                reason: "Search the live web"), cancellationToken).ConfigureAwait(false);
            if (!verdict.IsAllowed)
                return $"Web search not permitted: {verdict.Reason}. Relying on local memory and workspace tools instead.";
        }

        if (!_isEnabled())
            return "Web search is disabled in Settings. Relying on local memory and workspace tools instead.";

        if (!IsNetworkAvailable())
            return "Network is currently disconnected. Web search is unavailable; please rely on local memory or workspace tools instead.";

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_options.Timeout);

        IReadOnlyList<SearchHit> hits;
        try
        {
            hits = await _scraper.SearchAsync(query, _options.MaxResults, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return TimedOutMessage();
        }
        catch (Exception ex)
        {
            return $"web_search failed: {Sanitize(ex.Message)}";
        }

        if (hits.Count == 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (cts.IsCancellationRequested) return TimedOutMessage();
            return $"No web results for \"{query}\". The source may be unreachable or blocking automated queries — try local tools.";
        }

        var sb = new StringBuilder();
        var shown = 0;
        foreach (var h in hits)
        {
            if (shown >= _options.MaxResults) break;
            var title = Sanitize(h.Title);
            if (title.Length == 0) continue;

            var url = CleanUrl(h.Url);
            var snippet = Truncate(Sanitize(h.Snippet), _options.MaxSnippetChars);

            sb.Append(++shown).Append(". Title: ").Append(title)
              .Append(" | URL: ").Append(url)
              .Append(" | Snippet: ").Append(snippet.Length == 0 ? "(no snippet)" : snippet)
              .Append('\n');
        }

        return shown == 0
            ? $"No usable web results for \"{query}\"."
            : sb.ToString().TrimEnd();
    }

    private string TimedOutMessage()
        => $"Web search timed out after {_options.Timeout.TotalSeconds:0}s. The network may be slow or unreachable; rely on local tools or try a narrower query.";


    private bool IsNetworkAvailable()
    {
        try { return _isNetworkUp(); }
        catch { return true; }
    }

    private static string Sanitize(string? s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        s = HtmlTag.Replace(s, " ");
        s = WebUtility.HtmlDecode(s);
        s = Whitespace.Replace(s, " ");
        return s.Trim();
    }

    private static string Truncate(string s, int maxChars)
    {
        if (maxChars <= 0 || s.Length <= maxChars) return s;
        return s[..maxChars].TrimEnd() + "…";
    }

    private static string CleanUrl(string? raw)
    {
        var url = (raw ?? string.Empty).Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;

        var basePart = uri.GetLeftPart(UriPartial.Path);
        if (string.IsNullOrEmpty(uri.Query)) return basePart;

        var kept = new List<string>();
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var key = pair.Split('=', 2)[0];
            if (!IsTrackingParam(key)) kept.Add(pair);
        }
        return kept.Count == 0 ? basePart : basePart + "?" + string.Join('&', kept);
    }

    private static bool IsTrackingParam(string key)
    {
        key = key.ToLowerInvariant();
        if (key.StartsWith("utm_", StringComparison.Ordinal)) return true;
        return key is "gclid" or "dclid" or "gbraid" or "wbraid" or "fbclid" or "msclkid" or "yclid"
            or "mc_eid" or "mc_cid" or "igshid" or "ref" or "ref_src" or "ref_url" or "spm"
            or "_hsenc" or "_hsmi" or "vero_id" or "oly_enc_id" or "icid" or "cmpid";
    }
}
