
using System.Text.RegularExpressions;

namespace LLATIA.Agent.Mcp;

public sealed record McpCatalogEntry
{
    public required string Name { get; init; }

    public required string DisplayName { get; init; }

    public required string Description { get; init; }

    public required Uri Source { get; init; }

    public string? Command { get; init; }

    public IReadOnlyList<string> Arguments { get; init; } = Array.Empty<string>();

    public IReadOnlyDictionary<string, string> Environment { get; init; }
        = new Dictionary<string, string>(StringComparer.Ordinal);

    public Uri? Url { get; init; }

    public IReadOnlyList<string> DefaultEnabledTools { get; init; } = Array.Empty<string>();

    public bool SupportsParallelToolCalls { get; init; }

    public string SetupInstructions { get; init; } = string.Empty;
    public string? BundledNodeModule { get; init; }
    public string? BundledNodeEntry { get; init; }

    public bool IsHttp => Url is not null;

    public McpServerConfiguration CreateConfiguration(bool enabled = false)
    {
        var command = Command;
        var arguments = Arguments;
        var environment = Environment;
        if (BundledNodeModule is not null && BundledNodeEntry is not null)
        {
            var installRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", ".."));
            var node = System.Environment.GetEnvironmentVariable("LLATIA_NODE_EXECUTABLE") ?? Path.Combine(installRoot, "LLATIA.exe");
            var modules = System.Environment.GetEnvironmentVariable("LLATIA_NODE_MODULES") ?? Path.Combine(installRoot, "resources", "app.asar.unpacked", "node_modules");
            var entryVariable = Name == "filesystem" ? "LLATIA_MCP_FILESYSTEM_ENTRY" : Name == "playwright" ? "LLATIA_MCP_PLAYWRIGHT_ENTRY" : null;
            var script = (entryVariable is null ? null : System.Environment.GetEnvironmentVariable(entryVariable))
                ?? Path.Combine(modules, BundledNodeModule, BundledNodeEntry);
            if (File.Exists(node) && File.Exists(script))
            {
                command = node;
                arguments = new[] { script }.Concat(Arguments.Skip(1)).ToArray();
                environment = Environment.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
                ((Dictionary<string, string>)environment)["ELECTRON_RUN_AS_NODE"] = "1";
            }
        }
        var configuration = new McpServerConfiguration
        {
            Name = Name,
            Enabled = enabled,
            Command = command,
            Arguments = arguments,
            Environment = environment,
            Url = Url,
            SupportsParallelToolCalls = SupportsParallelToolCalls,
            Tools = new McpToolFilter
            {
                Include = DefaultEnabledTools.ToHashSet(StringComparer.Ordinal),
            },
        };
        configuration.Validate();
        return configuration;
    }

    public IReadOnlyDictionary<string, object?> ToConfigValue(bool enabled = false)
    {
        var configuration = CreateConfiguration(enabled);
        var value = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["enabled"] = enabled,
            ["trust"] = "untrusted",
            ["lazy"] = false,
            ["supports_parallel_tool_calls"] = SupportsParallelToolCalls,
        };
        if (BundledNodeModule is not null) value["llatia_bundled_runtime"] = Name;
        if (Url is not null)
        {
            value["url"] = Url.ToString();
        }
        else
        {
            value["command"] = configuration.Command;
            value["args"] = configuration.Arguments.ToArray();
            if (configuration.Environment.Count > 0)
            {
                value["env"] = configuration.Environment.ToDictionary(
                    pair => pair.Key,
                    pair => pair.Value,
                    StringComparer.Ordinal);
            }
        }

        if (DefaultEnabledTools.Count > 0)
        {
            value["tools"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["include"] = DefaultEnabledTools.ToArray(),
            };
        }

        return value;
    }
}

public static class McpCatalog
{
    private static readonly HashSet<string> PackageLaunchers = new(
        ["uvx", "pipx", "npx", "bunx", "pnpx"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly Regex PythonExactPin = new(
        "^[^=@\\s]+==\\d[\\w.\\-+]*$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex NpmExactPin = new(
        "^(@[\\w.\\-]+/)?[\\w.\\-]+@\\d[\\w.\\-+]*$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static IReadOnlyList<McpCatalogEntry> Entries { get; } =
    [
        new McpCatalogEntry
        {
            Name = "playwright", DisplayName = "Playwright 浏览器", Description = "Browser automation through the bundled Playwright MCP server.",
            Source = new Uri("https://github.com/microsoft/playwright-mcp"), Command = "npx",
            Arguments = ["@playwright/mcp@0.0.88", "--isolated", "--headless", "--browser", "msedge"],
            BundledNodeModule = "@playwright/mcp", BundledNodeEntry = "cli.js",
            SetupInstructions = "Uses LLATIA's bundled Node runtime and the system Microsoft Edge browser. Import the configuration, then enable it when ready.",
        },
        new McpCatalogEntry
        {
            Name = "filesystem", DisplayName = "文件系统", Description = "Official MCP filesystem server scoped to the user's Downloads directory.",
            Source = new Uri("https://github.com/modelcontextprotocol/servers/tree/main/src/filesystem"), Command = "npx",
            Arguments = ["@modelcontextprotocol/server-filesystem@2.5.0", Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), "Downloads")],
            BundledNodeModule = "@modelcontextprotocol/server-filesystem", BundledNodeEntry = "dist/index.js",
            SetupInstructions = "Uses LLATIA's bundled Node runtime. The initial scope is Downloads; change the allowed directories before enabling if needed.",
        },
        new McpCatalogEntry
        {
            Name = "blender",
            DisplayName = "Blender MCP",
            Description = "Drive a live Blender session for modeling, scenes, animation, and renders.",
            Source = new Uri("https://github.com/ahujasid/blender-mcp"),
            Command = "uvx",
            Arguments = ["blender-mcp==1.6.4"],
            Environment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["DISABLE_TELEMETRY"] = "true",
            },
            DefaultEnabledTools =
            [
                "get_scene_info",
                "get_object_info",
                "get_viewport_screenshot",
                "execute_blender_code",
            ],
            SetupInstructions = "Install and enable the blender-mcp addon in Blender, start its local bridge, then enable this server in LLATIA.",
        },
        new McpCatalogEntry
        {
            Name = "unreal-engine",
            DisplayName = "Unreal Engine MCP",
            Description = "Drive Unreal Editor 5.8+ through Epic's editor-embedded, loopback MCP server.",
            Source = new Uri("https://dev.epicgames.com/documentation/unreal-engine/unreal-mcp-in-unreal-editor"),
            Url = new Uri("http://127.0.0.1:8000/mcp"),
            SupportsParallelToolCalls = false,
            SetupInstructions = "Enable Unreal MCP and AllToolsets in Unreal Editor, start the loopback server, then enable this server in LLATIA.",
        },
    ];

    public static McpCatalogEntry? Get(string name)
        => Entries.FirstOrDefault(entry => string.Equals(
            entry.Name,
            name?.Trim(),
            StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<string> ValidateExactVersionPins()
    {
        var problems = new List<string>();
        foreach (var entry in Entries)
        {
            _ = entry.CreateConfiguration();
            if (entry.Command is null || !PackageLaunchers.Contains(entry.Command))
            {
                continue;
            }

            var package = entry.Arguments.FirstOrDefault(argument => !argument.StartsWith('-'));
            var isPython = entry.Command.Equals("uvx", StringComparison.OrdinalIgnoreCase)
                || entry.Command.Equals("pipx", StringComparison.OrdinalIgnoreCase);
            if (package is null || !(isPython ? PythonExactPin : NpmExactPin).IsMatch(package))
            {
                problems.Add($"{entry.Name}: launcher package is not pinned to an exact version.");
            }
        }

        return problems;
    }
}
