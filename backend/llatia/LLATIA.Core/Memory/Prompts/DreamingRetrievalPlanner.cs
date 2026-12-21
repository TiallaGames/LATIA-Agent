using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace LLATIA.Core.Memory.Prompts;

public static class DreamingRetrievalPlanner
{
    private static readonly Regex WordRx = new(@"[\p{L}\p{N}_]+", RegexOptions.Compiled);

    private static readonly string[] StrongMemoryTerms =
    {
        "remember", "memory", "memories", "recall", "previous", "earlier", "last time",
        "i'", "preference", "prefer",
        "project", "repo", "codebase", "persona", "companion", "companion",
        "记得", "记忆", "上次", "之前", "以前", "我的", "我们", "偏好", "项目", "人格", "伴侣"
    };

    private static readonly string[] GenericOnlyStarts =
    {
        "what is ", "who is ", "when is ", "where is ", "why is ", "how to ",
        "explain ", "define ", "translate ", "summarize this", "write a ",
        "什么是", "解释", "定义", "翻译", "写一段", "帮我写一段"
    };

    public static bool ShouldRetrieve(string? userMessage)
    {
        var text = (userMessage ?? string.Empty).Trim();
        if (text.Length < 3) return false;
        var lower = text.ToLowerInvariant();

        var words = WordRx.Matches(lower).Select(m => m.Value).Take(16).ToList();
        if (StrongMemoryTerms.Any(t => lower.Contains(t, StringComparison.OrdinalIgnoreCase)))
            return true;
        if (words.Any(w => w is "i" or "me" or "my" or "mine" or "we" or "our" or "ours"))
            return true;

        if (GenericOnlyStarts.Any(t => lower.StartsWith(t, StringComparison.OrdinalIgnoreCase)))
            return false;

        if (words.Count <= 2) return false;

        return lower.Contains("llatia", StringComparison.OrdinalIgnoreCase)
               || lower.Contains("litedb", StringComparison.OrdinalIgnoreCase)
               || lower.Contains("avalonia", StringComparison.OrdinalIgnoreCase)
               || lower.Contains("llamasharp", StringComparison.OrdinalIgnoreCase);
    }
}
