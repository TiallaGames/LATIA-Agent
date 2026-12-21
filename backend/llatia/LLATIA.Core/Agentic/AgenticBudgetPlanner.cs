
using System;
using System.Collections.Generic;
using System.Linq;
using LLATIA.Core.Ai;

namespace LLATIA.Core.Agentic;

public enum AgenticBudgetProfile
{
    Quick = 0,
    MemoryLookup = 1,
    WorkspaceInvestigation = 2,
    Research = 3,
    DeepResearch = 4,
}

public sealed record AgenticRunBudget(
    AgenticBudgetProfile Profile,
    int MaxToolCalls,
    int MaxToolResultChars,
    int StepMaxTokens,
    int FinalMaxTokens,
    string Reason);

public static class AgenticBudgetPlanner
{
    private static readonly string[] MemorySignals =
    {
        "remember", "memory", "previous", "earlier", "conversation", "chat history",
        "recall", "what did i", "we discussed", "before",
        "记得", "记忆", "之前", "上次", "刚才", "历史", "聊过"
    };

    private static readonly string[] WorkspaceSignals =
    {
        "repo", "repository", "project", "workspace", "file", "files", "code", "source",
        "class", "method", "function", "build", "compile", "error", "exception", "stack trace",
        "debug", "bug", "implement", "refactor", "test", "commit", "branch",
        "项目", "文件", "代码", "源码", "类", "方法", "函数", "构建", "编译", "报错", "异常",
        "排查", "修复", "实现", "测试", "提交", "分支"
    };

    private static readonly string[] ResearchSignals =
    {
        "latest", "current", "today", "recent", "news", "search", "web", "internet", "source",
        "cite", "citation", "verify", "compare", "benchmark", "official", "documentation",
        "最新", "今天", "最近", "新闻", "搜索", "联网", "网页", "来源", "引用", "核对", "验证",
        "对比", "基准", "官方", "文档"
    };

    private static readonly string[] DeepSignals =
    {
        "architecture", "design", "audit", "review", "risk", "root cause", "migration",
        "end-to-end", "comprehensive", "thorough", "all modules", "full project",
        "架构", "设计", "审查", "风险", "根因", "迁移", "完整", "全面", "所有模块"
    };

    public static AgenticRunBudget Plan(AiChatRequest request, AgenticSearchOptions options, bool workspaceToolsAvailable)
    {
        ArgumentNullException.ThrowIfNull(request);
        options ??= new AgenticSearchOptions();

        var text = LastUserText(request);
        var normalized = text.ToLowerInvariant();
        var chars = text.Length;
        var estimatedTokens = Math.Max(1, chars / 4);

        var wantsMemory = ContainsAny(normalized, MemorySignals);
        var wantsWorkspace = workspaceToolsAvailable && ContainsAny(normalized, WorkspaceSignals);
        var wantsResearch = ContainsAny(normalized, ResearchSignals);
        var wantsDeep = chars > 1200 || estimatedTokens > 300 || ContainsAny(normalized, DeepSignals)
                        || (wantsWorkspace && wantsResearch);

        AgenticBudgetProfile profile;
        string reason;
        if (wantsDeep)
        {
            profile = AgenticBudgetProfile.DeepResearch;
            reason = "deep or mixed-source request";
        }
        else if (wantsWorkspace)
        {
            profile = AgenticBudgetProfile.WorkspaceInvestigation;
            reason = "workspace/code signals";
        }
        else if (wantsResearch)
        {
            profile = AgenticBudgetProfile.Research;
            reason = "freshness/source-verification signals";
        }
        else if (wantsMemory)
        {
            profile = AgenticBudgetProfile.MemoryLookup;
            reason = "memory-recall signals";
        }
        else
        {
            profile = AgenticBudgetProfile.Quick;
            reason = "short or direct request";
        }

        var dynamicMax = Math.Clamp(options.MaxDynamicIterations, 1, 8);
        var standardCalls = Math.Clamp(options.MaxIterations, 1, dynamicMax);
        var quickCalls = Math.Clamp(options.QuickMaxIterations, 1, dynamicMax);
        var deepCalls = Math.Clamp(Math.Max(options.DeepMaxIterations, options.MaxIterations), 1, dynamicMax);

        var maxCalls = profile switch
        {
            AgenticBudgetProfile.Quick => quickCalls,
            AgenticBudgetProfile.MemoryLookup => Math.Min(dynamicMax, Math.Max(2, standardCalls)),
            AgenticBudgetProfile.WorkspaceInvestigation => Math.Min(dynamicMax, Math.Max(4, standardCalls)),
            AgenticBudgetProfile.Research => Math.Min(dynamicMax, Math.Max(4, standardCalls)),
            AgenticBudgetProfile.DeepResearch => deepCalls,
            _ => standardCalls
        };

        var resultChars = profile switch
        {
            AgenticBudgetProfile.Quick => Math.Min(SafePositive(options.MaxToolResultChars, 2400), SafePositive(options.QuickToolResultChars, 1200)),
            AgenticBudgetProfile.DeepResearch or AgenticBudgetProfile.WorkspaceInvestigation or AgenticBudgetProfile.Research =>
                Math.Max(SafePositive(options.MaxToolResultChars, 2400), SafePositive(options.DeepToolResultChars, 3600)),
            _ => SafePositive(options.MaxToolResultChars, 2400),
        };

        var stepTokens = profile switch
        {
            AgenticBudgetProfile.Quick => SafePositive(options.QuickStepMaxTokens, 256),
            AgenticBudgetProfile.DeepResearch or AgenticBudgetProfile.WorkspaceInvestigation or AgenticBudgetProfile.Research =>
                Math.Max(SafePositive(options.StepMaxTokens, 512), SafePositive(options.DeepStepMaxTokens, 640)),
            _ => SafePositive(options.StepMaxTokens, 512),
        };

        var finalTokens = profile switch
        {
            AgenticBudgetProfile.Quick => SafePositive(options.QuickFinalMaxTokens, 512),
            AgenticBudgetProfile.DeepResearch or AgenticBudgetProfile.WorkspaceInvestigation or AgenticBudgetProfile.Research =>
                Math.Max(SafePositive(options.FinalMaxTokens, 1024), SafePositive(options.DeepFinalMaxTokens, 1536)),
            _ => SafePositive(options.FinalMaxTokens, 1024),
        };

        return new AgenticRunBudget(profile, maxCalls, resultChars, stepTokens, finalTokens,
            $"{profile}: {reason}; estimated user tokens ~{estimatedTokens}");
    }

    private static string LastUserText(AiChatRequest request)
    {
        var parts = request.Messages
            .Where(m => m.Role == ChatRole.User && !string.IsNullOrWhiteSpace(m.Content))
            .TakeLast(3)
            .Select(m => m.Content.Trim());
        return string.Join("\n", parts);
    }

    private static bool ContainsAny(string text, IEnumerable<string> needles)
    {
        foreach (var n in needles)
            if (!string.IsNullOrWhiteSpace(n) && text.Contains(n, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private static int SafePositive(int value, int fallback) => value > 0 ? value : fallback;
}
