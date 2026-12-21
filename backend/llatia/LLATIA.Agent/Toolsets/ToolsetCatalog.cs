
namespace LLATIA.Agent.Toolsets;

public sealed class ToolAvailabilityContext
{
    private readonly HashSet<string> _availableCredentials;
    private readonly Func<string, bool>? _credentialProbe;

    public ToolAvailabilityContext(
        IEnumerable<string>? availableCredentials = null,
        Func<string, bool>? credentialProbe = null)
    {
        _availableCredentials = new HashSet<string>(
            availableCredentials ?? Array.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);
        _credentialProbe = credentialProbe;
    }

    public static ToolAvailabilityContext Empty { get; } = new();

    public static ToolAvailabilityContext ProcessEnvironment { get; } = new(
        credentialProbe: name =>
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name)));

    public bool HasCredential(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return _availableCredentials.Contains(name)
            || (_credentialProbe?.Invoke(name) ?? false);
    }
}

public sealed record ToolsetDefinition(
    string Name,
    string Description,
    IReadOnlyList<string> Tools,
    IReadOnlyList<string> Includes,
    bool EnabledByDefault = true,
    IReadOnlyList<string>? AutoEnableWhenAnyCredential = null);

public sealed class ToolsetCatalog
{
    private readonly object _gate = new();
    private readonly Dictionary<string, ToolsetDefinition> _definitions =
        new(StringComparer.Ordinal);

    public ToolsetCatalog(IEnumerable<ToolsetDefinition>? definitions = null)
    {
        foreach (var definition in definitions ?? Array.Empty<ToolsetDefinition>())
        {
            Register(definition);
        }
    }

    public IReadOnlyList<string> Names
    {
        get
        {
            lock (_gate)
            {
                return _definitions.Keys.Order(StringComparer.Ordinal).ToArray();
            }
        }
    }

    public void Register(ToolsetDefinition definition, bool replace = false)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ValidateName(definition.Name, nameof(definition));

        var normalized = new ToolsetDefinition(
            definition.Name,
            definition.Description ?? string.Empty,
            NormalizeNames(definition.Tools),
            NormalizeNames(definition.Includes),
            definition.EnabledByDefault,
            NormalizeNames(definition.AutoEnableWhenAnyCredential));

        lock (_gate)
        {
            if (!replace && _definitions.ContainsKey(normalized.Name))
            {
                throw new InvalidOperationException(
                    $"Toolset '{normalized.Name}' is already registered.");
            }

            _definitions[normalized.Name] = normalized;
        }
    }

    public ToolsetDefinition? Get(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (_gate)
        {
            return _definitions.TryGetValue(name, out var definition)
                ? Clone(definition)
                : null;
        }
    }

    public IReadOnlyList<string> ResolveToolset(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var definitions = Snapshot();
        var tools = new HashSet<string>(StringComparer.Ordinal);

        if (name is "all" or "*")
        {
            foreach (var toolsetName in definitions.Keys.Order(StringComparer.Ordinal))
            {
                ResolveToolsCore(
                    toolsetName,
                    definitions,
                    new HashSet<string>(StringComparer.Ordinal),
                    tools);
            }
        }
        else
        {
            ResolveToolsCore(
                name,
                definitions,
                new HashSet<string>(StringComparer.Ordinal),
                tools);
        }

        return tools.Order(StringComparer.Ordinal).ToArray();
    }

    public IReadOnlyList<string> ResolveTools(
        IEnumerable<string>? enabledToolsets = null,
        IEnumerable<string>? disabledToolsets = null)
    {
        var definitions = Snapshot();
        var enabled = enabledToolsets?.ToArray()
            ?? definitions.Keys.Order(StringComparer.Ordinal).ToArray();
        var tools = new HashSet<string>(StringComparer.Ordinal);

        foreach (var name in enabled)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (name is "all" or "*")
            {
                foreach (var knownName in definitions.Keys)
                {
                    ResolveToolsCore(
                        knownName,
                        definitions,
                        new HashSet<string>(StringComparer.Ordinal),
                        tools);
                }

                continue;
            }

            ResolveToolsCore(
                name,
                definitions,
                new HashSet<string>(StringComparer.Ordinal),
                tools);
        }

        var disabled = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in disabledToolsets ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (name is "all" or "*")
            {
                tools.Clear();
                break;
            }

            ResolveToolsCore(
                name,
                definitions,
                new HashSet<string>(StringComparer.Ordinal),
                disabled);
        }

        tools.ExceptWith(disabled);
        return tools.Order(StringComparer.Ordinal).ToArray();
    }

    public IReadOnlyList<string> ResolveIncludedToolsetNames(
        IEnumerable<string>? toolsetNames)
    {
        var definitions = Snapshot();
        var result = new HashSet<string>(StringComparer.Ordinal);
        var names = toolsetNames?.ToArray()
            ?? definitions.Keys.Order(StringComparer.Ordinal).ToArray();

        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (name is "all" or "*")
            {
                result.UnionWith(definitions.Keys);
                continue;
            }

            ResolveNamesCore(name, definitions, result);
        }

        return result.Order(StringComparer.Ordinal).ToArray();
    }

    public IReadOnlyList<string> ResolveConfiguredToolsets(
        IEnumerable<string>? explicitlyConfigured,
        ToolAvailabilityContext? availability = null)
    {
        if (explicitlyConfigured is not null)
        {
            return NormalizeNames(explicitlyConfigured);
        }

        availability ??= ToolAvailabilityContext.ProcessEnvironment;
        var enabled = new HashSet<string>(StringComparer.Ordinal);
        foreach (var definition in Snapshot().Values)
        {
            if (definition.EnabledByDefault)
            {
                enabled.Add(definition.Name);
                continue;
            }

            if (definition.AutoEnableWhenAnyCredential?.Any(availability.HasCredential) == true)
            {
                enabled.Add(definition.Name);
            }
        }

        return enabled.Order(StringComparer.Ordinal).ToArray();
    }

    public static ToolsetCatalog CreateP2Defaults()
    {
        return new ToolsetCatalog(
        [
            new(
                "web",
                "Web research and content extraction tools",
                ["web_search", "web_extract"],
                []),
            new(
                "search",
                "Web search only (no content extraction)",
                ["web_search"],
                []),
            new(
                "terminal",
                "Terminal/command execution and process management tools",
                ["terminal", "process"],
                []),
            new(
                "file",
                "File manipulation tools: read, write, patch (with fuzzy matching), and search (content + files)",
                ["read_file", "write_file", "patch", "search_files"],
                []),
            new(
                "skills",
                "Access and manage reusable skill documents with progressive L0-L2 disclosure",
                ["skills_list", "skill_view", "skill_manage"],
                []),
            new(
                "todo",
                "Task planning and tracking for multi-step work",
                ["todo"],
                []),
            new(
                "kanban",
                "Durable boards, dependency-aware tasks, worker leases, comments, and attachments",
                [
                    "kanban_show", "kanban_list", "kanban_create", "kanban_complete",
                    "kanban_block", "kanban_unblock", "kanban_heartbeat", "kanban_comment",
                    "kanban_link", "kanban_attach", "kanban_attach_url", "kanban_attachments",
                ],
                [],
                EnabledByDefault: false),
            new(
                "memory",
                "Bounded persistent MEMORY.md and USER.md updates",
                ["memory"],
                []),
            new(
                "session_search",
                "FTS5 discovery and anchored recall over prior sessions",
                ["session_search"],
                []),
            new(
                "clarify",
                "Ask the user clarifying questions (multiple-choice or open-ended)",
                ["clarify"],
                []),
            new(
                "browser",
                "Navigate and interact with isolated Chrome/Edge pages",
                [
                    "browser_navigate", "browser_snapshot", "browser_click", "browser_type",
                    "browser_scroll", "browser_back", "browser_press", "browser_get_images",
                    "browser_dialog", "browser_vision",
                ],
                []),
            new(
                "computer",
                "Observe and control explicitly allowed native application windows",
                ["computer_use"],
                []),
            new(
                "image_gen",
                "Generate image artifacts through configured local or external providers",
                ["image_gen"],
                []),
            new(
                "video_gen",
                "Generate video artifacts through the configured Seedance provider",
                ["video_gen"],
                []),
            new(
                "tts",
                "Generate speech audio artifacts without taking over playback",
                ["tts"],
                []),
            new(
                "vision",
                "Analyze local, remote, or attached images with the configured auxiliary vision model",
                ["vision_analyze"],
                []),
            new(
                "video",
                "Analyze bounded local or remote videos with the configured auxiliary video model",
                ["video_analyze"],
                []),
            new(
                "code_execution",
                "Run bounded Session-scoped Python with a scrubbed child environment",
                ["execute_code"],
                []),
            new(
                "project",
                "List and manage desktop Workspace projects and their folders",
                [
                    "project_list", "project_create", "project_switch", "project_rename",
                    "project_add_folder", "project_remove_folder", "project_set_primary",
                ],
                []),
            new(
                "debugging",
                "Debugging and troubleshooting toolkit",
                ["terminal", "process"],
                ["web", "file"]),
            new(
                "coding",
                "Coding-focused toolset: files, terminal, search, web docs, skills, todo, delegate, vision, browser",
                [
                    "web_search", "web_extract",
                    "terminal", "process", "read_terminal", "close_terminal",
                    "read_file", "write_file", "patch", "search_files",
                    "vision_analyze", "skills_list", "skill_view", "skill_manage",
                    "browser_navigate", "browser_snapshot", "browser_click",
                    "browser_type", "browser_scroll", "browser_back",
                    "browser_press", "browser_get_images", "browser_vision",
                    "browser_dialog",
                    "todo", "memory", "session_search", "clarify",
                    "execute_code", "delegate_task",
                ],
                []),
            new(
                "homeassistant",
                "Home Assistant smart-home control",
                ["ha_list_entities", "ha_get_state", "ha_list_services", "ha_call_service"],
                [],
                EnabledByDefault: false,
                AutoEnableWhenAnyCredential: ["HASS_TOKEN"]),
            new(
                "discord",
                "Read and participate in Discord servers",
                ["discord"],
                [],
                EnabledByDefault: false,
                AutoEnableWhenAnyCredential: ["DISCORD_BOT_TOKEN"]),
            new(
                "discord_admin",
                "Inspect and administer Discord servers",
                ["discord_admin"],
                [],
                EnabledByDefault: false,
                AutoEnableWhenAnyCredential: ["DISCORD_BOT_TOKEN"]),
            new(
                "x_search",
                "Search X posts through xAI",
                ["x_search"],
                [],
                EnabledByDefault: false,
                AutoEnableWhenAnyCredential: ["xai-oauth", "XAI_API_KEY"]),
        ]);
    }

    private Dictionary<string, ToolsetDefinition> Snapshot()
    {
        lock (_gate)
        {
            return _definitions.ToDictionary(
                pair => pair.Key,
                pair => Clone(pair.Value),
                StringComparer.Ordinal);
        }
    }

    private static void ResolveToolsCore(
        string name,
        IReadOnlyDictionary<string, ToolsetDefinition> definitions,
        HashSet<string> visited,
        HashSet<string> tools)
    {
        if (!visited.Add(name) || !definitions.TryGetValue(name, out var definition))
        {
            return;
        }

        tools.UnionWith(definition.Tools);
        foreach (var includedName in definition.Includes)
        {
            ResolveToolsCore(includedName, definitions, visited, tools);
        }
    }

    private static void ResolveNamesCore(
        string name,
        IReadOnlyDictionary<string, ToolsetDefinition> definitions,
        HashSet<string> names)
    {
        if (!names.Add(name) || !definitions.TryGetValue(name, out var definition))
        {
            return;
        }

        foreach (var includedName in definition.Includes)
        {
            ResolveNamesCore(includedName, definitions, names);
        }
    }

    private static ToolsetDefinition Clone(ToolsetDefinition definition)
    {
        return new ToolsetDefinition(
            definition.Name,
            definition.Description,
            definition.Tools.ToArray(),
            definition.Includes.ToArray(),
            definition.EnabledByDefault,
            definition.AutoEnableWhenAnyCredential?.ToArray());
    }

    private static string[] NormalizeNames(IEnumerable<string>? names)
    {
        return (names ?? Array.Empty<string>())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static void ValidateName(string name, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("A toolset name is required.", parameterName);
        }
    }
}
