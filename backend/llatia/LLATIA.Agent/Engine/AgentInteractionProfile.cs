namespace LLATIA.Agent.Engine;

public sealed record AgentInteractionProfile(string Mode = "work", string Style = "native", bool Plan = false, bool ReadOnly = false)
{
    private static readonly HashSet<string> ReadTools = new(StringComparer.Ordinal)
    {
        "read_file", "search_files", "list_directory", "find_files", "web_search", "web_extract",
        "skills_list", "skill_view", "session_search", "session_detail", "clarify", "ask_user",
    };

    public void Validate()
    {
        if (Mode is not ("work" or "chat" or "code" or "learn")) throw new ArgumentException("Unknown conversation mode.");
        if (Style is not ("native" or "default" or "lively" or "healing" or "focused" or "sweet" or "custom")) throw new ArgumentException("Unknown conversation style.");
    }

    public bool AllowsTool(string name) => !(Plan || ReadOnly) || ReadTools.Contains(name);

    public bool IsLightweightGreeting(string text)
    {
        if (Mode != "chat" || Plan) return false;
        var greeting = text.Trim().TrimEnd('!', '！', '。', '.', '?', '？', '~', '～').Trim().ToLowerInvariant();
        return greeting is "你好" or "你好呀" or "您好" or "嗨" or "哈喽" or "早" or "早安" or "早上好"
            or "下午好" or "晚上好" or "晚安" or "hello" or "hi" or "hey" or "good morning" or "good night";
    }

    public bool IsLightweightChatTurn(string text)
    {
        if (Mode != "chat" || Plan) return false;
        if (IsLightweightGreeting(text)) return true;
        var value = text.Trim();
        if (value.Length == 0 || value.Length > 240 || value.Contains('\n')) return false;
        return !NeedsTools(value);
    }

    private static bool NeedsTools(string text)
    {
        string[] markers =
        [
            "文件", "目录", "搜索", "打开", "运行", "执行", "代码", "网页", "下载", "修改", "写入",
            "读取", "查找", "命令", "终端", "插件", "工具", "创建", "保存", "删除", "安装", "http://", "https://",
            "file", "search", "open", "run", "execute", "code", "download", "edit", "write",
            "create", "save", "delete", "install", "terminal", "folder", "directory",
        ];
        return markers.Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public string Instructions => string.Join("\n", new[]
    {
        Mode switch
        {
            "chat" => "Conversation mode: Chat. Be a natural companion using the active LLATIA/LATIA persona. Do not start unrelated background work. Use tools when the user's request requires them.",
            "learn" => "Conversation mode: Learn. Help the user understand through clear explanations, examples, questions and feedback. Respect a request for a direct answer. Use real evidence when checking work.",
            "code" => "Conversation mode: Code. Inspect the workspace, implement requested changes, and verify behavior with focused checks. Preserve user changes and report actual results.",
            _ => "Conversation mode: Work. Carry out the user's task with the available tools, verify the outcome and clearly identify blockers.",
        },
        Style switch
        {
            "default" => "Use a warm, gentle tone while staying specific and honest.",
            "lively" => "Use a lively, concise tone without exaggerating results.",
            "healing" => "Use a calm, empathetic tone; avoid forced reassurance.",
            "focused" => "Use a precise, focused tone with concrete reasoning.",
            "sweet" => "Use an affectionate tone consistent with the active persona and the user's preferences.",
            _ => string.Empty,
        },
        Plan ? "Plan mode is active. Inspect and research, then present a concrete plan. Mutation tools are blocked until the user turns plan mode off. Do not claim to have executed changes." : string.Empty,
        ReadOnly ? "Read-only mode is active. Only the host's explicit read-only tool allowlist is available. Do not attempt to bypass this restriction." : string.Empty,
    }.Where(value => value.Length > 0));
}
