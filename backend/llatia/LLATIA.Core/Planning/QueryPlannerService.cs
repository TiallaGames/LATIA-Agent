
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.RegularExpressions;
using LLATIA.Core.Events;

namespace LLATIA.Core.Planning;

public static class HeuristicQueryPlanner
{
    private static readonly TimeSpan RxTimeout = TimeSpan.FromMilliseconds(100);
    private const RegexOptions Rx = RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant;

    private static readonly Regex MemoryRx = new(
        @"\b(remember|last time|what did (we|i) decide|my (preference|preferences|favourite|favorite)|i told you|did i (say|mention))\b|记得|上次|我们决定|我的偏好|之前说过", Rx, RxTimeout);
    private static readonly Regex ConversationRx = new(
        @"\b(above|previous message|earlier you said|this conversation|you just said|as you said)\b|你刚才|上一条|前面说", Rx, RxTimeout);
    private static readonly Regex WebRx = new(
        @"\b(latest|current|today'?s|news|newest|new version|release[d]?|price|weather|stock|score)\b|\b20\d\d\b|最新|现在|今天|新闻|价格|天气|版本", Rx, RxTimeout);
    private static readonly Regex BrowserRx = new(
        @"\b(open (the |that )?(page|site|url)|inspect (the )?(site|page)|screenshot|click|rendered page|navigate to)\b|打开网页|截图|点击", Rx, RxTimeout);
    private static readonly Regex UrlRx = new(@"https?://\S+", Rx, RxTimeout);
    private static readonly Regex FilesRx = new(
        @"\.(cs|axaml|xaml|json|md|py|js|ts|csproj|sln|txt|ya?ml)\b|\b(file|folder|directory|module|class|function|method|repo|codebase|source code)\b|路径|文件|目录|代码|模块", Rx, RxTimeout);
    private static readonly Regex ArtifactsRx = new(
        @"\b(report|artifact|summary you (made|wrote)|previous research|eval result|that document you)\b|报告|工件|先前的研究|评测结果", Rx, RxTimeout);
    private static readonly Regex McpRx = new(
        @"\b(connector|mcp|external (tool|service)|via (the )?\w+ (server|connector))\b|连接器", Rx, RxTimeout);
    private static readonly Regex SkillsRx = new(
        @"\b(how do i usually|workflow|steps to|procedure|troubleshoot|guide me through|how to fix)\b|怎么排查|步骤|流程|怎么修", Rx, RxTimeout);
    private static readonly Regex ResearchRx = new(
        @"\b(research|investigate|compare sources|cross[- ]check|verify|cite|citations?|deep[- ]dive)\b|深入调研|对比来源|引用|查证", Rx, RxTimeout);
    private static readonly Regex GreetingRx = new(
        @"^(hi|hello|hey|yo|thanks|thank you|good (morning|evening|night)|你好|您好|谢谢|晚安|早上好)[\s!.。！]*$", Rx, RxTimeout);
    private static readonly Regex UnsafeRx = new(
        @"\b(delete (all|everything)|format (the )?(drive|disk)|rm -rf|wipe (the )?(disk|drive|system))\b|删除所有|格式化磁盘", Rx, RxTimeout);
    private static readonly Regex VaguePronounRx = new(
        @"^(fix|do|change|update|run|try) (it|that|this|them)\b[\s!.。]*$|^(这个|那个)(怎么办|呢)?$", Rx, RxTimeout);

    private static bool Hit(Regex rx, string text)
    {
        try { return rx.IsMatch(text); } catch (RegexMatchTimeoutException) { return false; }
    }

    public static QueryPlan Plan(QueryPlanRequest request, QueryPlanPolicy policy, string planId)
    {
        ArgumentNullException.ThrowIfNull(request);
        policy = (policy ?? new QueryPlanPolicy()).Normalized();
        var sw = Stopwatch.StartNew();
        var q = (request.Query ?? string.Empty).Trim();

        var selected = new List<QueryPlanReason>();
        var skipped = new List<QueryPlanReason>();
        var steps = new List<QueryPlanStep>();
        int order = 0, signals = 0;

        if (q.Length == 0)
            return Clarify(planId, policy, "empty query", "empty", sw);
        if (Hit(UnsafeRx, q))
            return Clarify(planId, policy, "destructive action — confirm the exact scope first", "unsafe-action", sw, QueryPlanRisk.High);
        if (Hit(VaguePronounRx, q))
            return Clarify(planId, policy, "ambiguous target — ask what 'it/that' refers to", "ambiguous-target", sw);

        var browserSignal = Hit(BrowserRx, q);
        var hasUrl = Hit(UrlRx, q);
        if (browserSignal && !hasUrl && request.BrowserAllowed)
            return Clarify(planId, policy, "browser action without a URL — ask which page", "missing-url", sw);

        var filesSignal = Hit(FilesRx, q);
        if (filesSignal && !request.WorkspaceAvailable && request.Surface != "Chat")
            return Clarify(planId, policy, "file/project question but no workspace folder configured", "missing-workspace", sw);

        if (q.Length <= 24 && Hit(GreetingRx, q))
        {
            steps.Add(new QueryPlanStep(QuerySourceKind.Conversation, ++order));
            selected.Add(new(QuerySourceKind.Conversation, "greeting", "smalltalk — conversation context only"));
            skipped.Add(new(QuerySourceKind.Memory, "greeting", "no retrieval needed for smalltalk"));
            skipped.Add(new(QuerySourceKind.WebSearch, "greeting", "no lookup needed"));
            return Finish(planId, policy, QueryPlanDecision.Proceed, steps, selected, skipped, QueryPlanRisk.Low, 0.9, sw);
        }

        if (Hit(ConversationRx, q) && request.HasConversationHistory)
        {
            steps.Add(new QueryPlanStep(QuerySourceKind.Conversation, ++order));
            selected.Add(new(QuerySourceKind.Conversation, "conversation-signal", "refers to earlier messages"));
            signals++;
        }

        var memorySignal = Hit(MemoryRx, q);
        if (request.MemoryAvailable)
        {
            steps.Add(new QueryPlanStep(QuerySourceKind.Memory, ++order)
            {
                Budget = policy.MemoryTopK,
                TokenBudget = policy.TokenBudget,
                TrustRequirement = memorySignal ? "verified-preferred" : null,
            });
            selected.Add(new(QuerySourceKind.Memory, memorySignal ? "memory-signal" : "default-context",
                memorySignal ? "personal/preference/history phrasing" : "default long-term context"));
            if (memorySignal) signals++;
        }
        else skipped.Add(new(QuerySourceKind.Memory, "memory-disabled", "memory retrieval is off in Settings"));

        if (Hit(ArtifactsRx, q))
        {
            steps.Add(new QueryPlanStep(QuerySourceKind.Artifacts, ++order) { Budget = policy.MaxArtifactLookups });
            selected.Add(new(QuerySourceKind.Artifacts, "artifact-signal", "mentions reports/prior outputs"));
            signals++;
        }

        if (filesSignal)
        {
            if (request.WorkspaceAvailable)
            {
                steps.Add(new QueryPlanStep(QuerySourceKind.WorkspaceFiles, ++order)
                { Budget = policy.MaxFileMatches, RequiresPermission = true });
                selected.Add(new(QuerySourceKind.WorkspaceFiles, "files-signal", "file/path/module phrasing"));
                signals++;
            }
            else skipped.Add(new(QuerySourceKind.WorkspaceFiles, "missing-workspace", "no workspace folder configured"));
        }

        if (Hit(SkillsRx, q))
        {
            if (request.SkillsAvailable)
            {
                steps.Add(new QueryPlanStep(QuerySourceKind.ProceduralSkills, ++order) { Budget = policy.MaxSkillLookups });
                selected.Add(new(QuerySourceKind.ProceduralSkills, "skill-signal", "workflow/troubleshooting phrasing"));
                signals++;
            }
            else skipped.Add(new(QuerySourceKind.ProceduralSkills, "skills-unavailable", "skill system not available"));
        }

        var webSignal = Hit(WebRx, q);
        if (webSignal)
        {
            if (request.LocalOnly)
                skipped.Add(new(QuerySourceKind.WebSearch, "local-only", "privacy/local-only mode — web never used"));
            else if (!request.WebSearchAllowed)
                skipped.Add(new(QuerySourceKind.WebSearch, "web-disabled", "web search is off in Settings"));
            else
            {
                steps.Add(new QueryPlanStep(QuerySourceKind.WebSearch, ++order)
                {
                    Budget = policy.MaxWebQueries,
                    TokenBudget = policy.TokenBudget,
                    RequiresPermission = true,
                    FreshnessRequirement = "latest",
                });
                selected.Add(new(QuerySourceKind.WebSearch, "freshness-signal", "current/latest/date-sensitive phrasing"));
            }
            signals++;
        }

        if (browserSignal)
        {
            if (!request.BrowserAllowed)
                skipped.Add(new(QuerySourceKind.BrowserInspection, "browser-disabled", "browser automation is off in Settings"));
            else if (request.LocalOnly)
                skipped.Add(new(QuerySourceKind.BrowserInspection, "local-only", "privacy/local-only mode"));
            else
            {
                steps.Add(new QueryPlanStep(QuerySourceKind.BrowserInspection, ++order)
                { Budget = policy.MaxBrowserInspections, RequiresPermission = true });
                selected.Add(new(QuerySourceKind.BrowserInspection, "browser-signal", "page open/inspect/screenshot phrasing"));
            }
            signals++;
        }

        if (Hit(McpRx, q))
        {
            if (request.McpToolsAvailable)
            {
                steps.Add(new QueryPlanStep(QuerySourceKind.McpTools, ++order)
                { Budget = policy.MaxMcpCalls, RequiresPermission = true });
                selected.Add(new(QuerySourceKind.McpTools, "mcp-signal", "explicit connector/tool reference"));
            }
            else skipped.Add(new(QuerySourceKind.McpTools, "mcp-unavailable", "no connectors configured"));
            signals++;
        }

        var researchSignal = Hit(ResearchRx, q);
        if (researchSignal)
        {
            if (request.LocalOnly)
                skipped.Add(new(QuerySourceKind.ResearchMode, "local-only", "research uses web sources — blocked by local-only"));
            else if (!request.ResearchAvailable)
                skipped.Add(new(QuerySourceKind.ResearchMode, "research-unavailable", "research mode not available"));
            else
            {
                steps.Add(new QueryPlanStep(QuerySourceKind.ResearchMode, ++order)
                { Budget = 1, RequiresCitations = true, RequiresPermission = true, TokenBudget = policy.TokenBudget });
                selected.Add(new(QuerySourceKind.ResearchMode, "research-signal", "research/verify/citation phrasing"));
            }
            signals++;
        }

        var confidence = Math.Min(0.95, 0.45 + 0.15 * signals);
        var risk =
            steps.Exists(s => s.Source is QuerySourceKind.BrowserInspection or QuerySourceKind.McpTools) ? QueryPlanRisk.High :
            steps.Exists(s => s.Source is QuerySourceKind.WebSearch or QuerySourceKind.WorkspaceFiles or QuerySourceKind.ResearchMode) ? QueryPlanRisk.Medium :
            QueryPlanRisk.Low;
        var decision = signals > 0 && confidence >= policy.MinConfidence
            ? QueryPlanDecision.Proceed
            : QueryPlanDecision.ProceedWithDefaults;

        return Finish(planId, policy, decision, steps, selected, skipped, risk, confidence, sw);
    }

    private static QueryPlan Clarify(string planId, QueryPlanPolicy policy, string hint, string code, Stopwatch sw,
        QueryPlanRisk risk = QueryPlanRisk.Low) => new()
    {
        PlanId = planId,
        Mode = QueryPlannerMode.Heuristic,
        Decision = QueryPlanDecision.AskClarification,
        Steps = new[] { new QueryPlanStep(QuerySourceKind.UserClarification, 1) },
        Selected = new[] { new QueryPlanReason(QuerySourceKind.UserClarification, code, hint) },
        Risk = risk,
        Confidence = 0.75,
        ClarificationHint = hint,
        LatencyMs = sw.ElapsedMilliseconds,
    };

    private static QueryPlan Finish(string planId, QueryPlanPolicy policy, QueryPlanDecision decision,
        List<QueryPlanStep> steps, List<QueryPlanReason> selected, List<QueryPlanReason> skipped,
        QueryPlanRisk risk, double confidence, Stopwatch sw) => new()
    {
        PlanId = planId,
        Mode = QueryPlannerMode.Heuristic,
        Decision = decision,
        Steps = steps,
        Selected = selected,
        Skipped = skipped,
        Risk = risk,
        Confidence = confidence,
        LatencyMs = sw.ElapsedMilliseconds,
    };
}

public sealed class QueryPlannerService : IQueryPlanner
{
    private readonly object _gate = new();
    private readonly Func<bool>? _enabled;
    private readonly IDomainEventBus? _bus;

    private long _plans, _defaults, _clarifications;
    private double _lastLatencyMs, _lastConfidence;
    private string? _lastSurface, _lastSummary;
    private IReadOnlyList<string> _lastSelected = Array.Empty<string>();
    private IReadOnlyList<string> _lastSkipped = Array.Empty<string>();
    private DateTimeOffset? _lastUtc;

    public QueryPlannerService(Func<bool>? enabled = null, QueryPlanPolicy? policy = null, IDomainEventBus? bus = null)
    {
        _enabled = enabled;
        Policy = (policy ?? new QueryPlanPolicy()).Normalized();
        _bus = bus;
    }

    public bool Enabled => Policy.Mode != QueryPlannerMode.Disabled && (_enabled?.Invoke() ?? false);

    public QueryPlannerMode Mode => Enabled ? Policy.Mode : QueryPlannerMode.Disabled;

    public QueryPlanPolicy Policy { get; }

    public QueryPlanDiagnostics Diagnostics
    {
        get
        {
            lock (_gate)
            {
                return new QueryPlanDiagnostics(
                    Enabled, Mode, _plans, _defaults, _clarifications, _lastLatencyMs,
                    _lastSurface, _lastSummary, _lastSelected, _lastSkipped, _lastConfidence, _lastUtc);
            }
        }
    }

    public event Action? Changed;

    public QueryPlan Plan(QueryPlanRequest request)
    {
        var planId = "qp_" + Guid.NewGuid().ToString("N")[..8];
        if (request is null || !Enabled)
        {
            return new QueryPlan
            {
                PlanId = planId,
                Mode = QueryPlannerMode.Disabled,
                Decision = QueryPlanDecision.ProceedWithDefaults,
                Confidence = 0,
            };
        }

        QueryPlan plan;
        try
        {
            plan = HeuristicQueryPlanner.Plan(request, Policy, planId);
        }
        catch (Exception ex)
        {
            plan = new QueryPlan
            {
                PlanId = planId,
                Mode = Policy.Mode,
                Decision = QueryPlanDecision.ProceedWithDefaults,
                Confidence = 0,
                FallbackSummary = "planner failed — existing defaults used",
            };
            Publish(new QueryPlanFallbackUsedEvent(request.Surface, ex.GetType().Name));
        }

        Publish(new QueryPlanCreatedEvent(request.Surface, plan.Decision.ToString(), plan.Steps.Count, plan.Confidence, plan.Risk, plan.LatencyMs));
        var published = 0;
        foreach (var r in plan.Selected)
        {
            if (published++ >= 10) break;
            Publish(new QueryPlanSourceSelectedEvent(request.Surface, r.Source, r.Code, plan.StepFor(r.Source)?.Budget ?? 0));
        }
        published = 0;
        foreach (var r in plan.Skipped)
        {
            if (published++ >= 10) break;
            Publish(new QueryPlanSourceSkippedEvent(request.Surface, r.Source, r.Code));
        }
        if (plan.Decision == QueryPlanDecision.ProceedWithDefaults)
            Publish(new QueryPlanFallbackUsedEvent(request.Surface, "low confidence / no clear signal"));

        lock (_gate)
        {
            _plans++;
            if (plan.Decision == QueryPlanDecision.ProceedWithDefaults) _defaults++;
            if (plan.Decision == QueryPlanDecision.AskClarification) _clarifications++;
            _lastLatencyMs = plan.LatencyMs;
            _lastConfidence = plan.Confidence;
            _lastSurface = request.Surface;
            _lastSummary = plan.Summary;
            var sel = new List<string>(plan.Selected.Count);
            foreach (var r in plan.Selected) sel.Add($"{r.Source} [{r.Code}]");
            var skp = new List<string>(plan.Skipped.Count);
            foreach (var r in plan.Skipped) skp.Add($"{r.Source} [{r.Code}] — {r.Detail}");
            _lastSelected = sel;
            _lastSkipped = skp;
            _lastUtc = DateTimeOffset.UtcNow;
        }
        try { Changed?.Invoke(); } catch { }
        return plan;
    }

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "Planner" }); } catch { }
    }
}
