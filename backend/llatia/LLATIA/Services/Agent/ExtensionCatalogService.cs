using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Network;
using LLATIA.Agent.Providers;
using LLATIA.Agent.Skills;
using LLATIA.Core.Plugins;

namespace LLATIA.Services.Agent;

public sealed class ExtensionCatalogItem
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Title { get; init; } = "";
    public string Kind { get; init; } = "";
    public string Origin { get; init; } = "";
    public string Category { get; init; } = "";
    public string Description { get; init; } = "";
    public string Version { get; init; } = "";
    public string License { get; init; } = "";
    public string Repository { get; init; } = "";
    public string Revision { get; init; } = "";
    public string Subdirectory { get; init; } = "";
    public string AssetPath { get; init; } = "";
    public string Runtime { get; init; } = "";
    public string[] Dependencies { get; init; } = [];
    public bool HasExecutableSkill { get; init; }
    public JsonElement? Manifest { get; init; }
    public JsonElement? Capabilities { get; init; }
}

public sealed class ExtensionCatalogService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const long MaximumArchiveBytes = 16 * 1024 * 1024;
    private const long MaximumExpandedBytes = 128 * 1024 * 1024;
    private readonly AgentEngineHost _host;
    private readonly IAgentSettingsGateway _settings;
    private readonly IAgentPluginService _plugins;
    private readonly string _assets = Path.Combine(AppContext.BaseDirectory, "Assets");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ExtensionCatalogItem[]? _entries;

    public ExtensionCatalogService(AgentEngineHost host, IAgentSettingsGateway settings, IAgentPluginService plugins)
    {
        _host = host;
        _settings = settings;
        _plugins = plugins;
    }

    private ExtensionCatalogItem[] Entries => _entries ??= LoadEntries();
    private string InstallRoot => Path.Combine(_host.Home.Directory, "extensions");

    private ExtensionCatalogItem[] LoadEntries()
    {
        var path = Path.Combine(_assets, "extensions", "catalog.json");
        if (!File.Exists(path)) return [];
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.GetProperty("entries").Deserialize<ExtensionCatalogItem[]>(Json) ?? [];
    }

    public object Query(string? query, string? kind, string? origin, int offset, int limit)
    {
        var published = Entries.Where(item => item.Kind != "backend" || NativeRoute(item).Length > 0)
            .Where(item => item.Origin != "cyrene" || item.Kind != "plugin").ToArray();
        var matching = published.Where(item => (string.IsNullOrWhiteSpace(kind) || item.Kind == kind)
            && (string.IsNullOrWhiteSpace(origin) || item.Origin == origin)
            && (string.IsNullOrWhiteSpace(query) || $"{item.Name} {item.Title} {item.Description} {item.Category}".Contains(query.Trim(), StringComparison.OrdinalIgnoreCase)))
            .OrderBy(item => item.Kind == "skill" ? 0 : item.Kind == "backend" ? 1 : 2)
            .ThenBy(item => item.Title, StringComparer.OrdinalIgnoreCase).ToArray();
        return new
        {
            total = matching.Length,
            counts = published.GroupBy(item => item.Kind).ToDictionary(group => group.Key, group => group.Count()),
            items = matching.Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, 60)).Select(item => new
            {
                item.Id, item.Name, item.Title, item.Kind, item.Origin, item.Category, item.Description, item.Version,
                runtime = NativeRoute(item).Length > 0 ? "native" : item.Runtime,
                nativeRoute = NativeRoute(item), item.License, item.Dependencies, item.HasExecutableSkill,
                isBundled = item.AssetPath.Length > 0,
                isImported = item.Kind == "skill" ? File.Exists(Path.Combine(_host.Home.SkillsDirectory, item.AssetPath.Replace("skills/bundled/", "", StringComparison.Ordinal), "SKILL.md")) : File.Exists(ReceiptPath(item.Id)),
                needsAdapter = NativeRoute(item).Length == 0 && item.Runtime is "python" or "node",
            }).ToArray(),
        };
    }

    public object Details(string id)
    {
        var item = Get(id);
        JsonNode? receipt = File.Exists(ReceiptPath(id)) ? JsonNode.Parse(File.ReadAllText(ReceiptPath(id))) : null;
        return new { item, receipt, nativeRoute = NativeRoute(item) };
    }

    public async Task<object> SyncSkillsAsync(CancellationToken ct)
    {
        new BundledSkillSeeder(_host.Home.Directory).SeedIfChanged();
        await _host.ReloadSkillsAsync(ct).ConfigureAwait(false);
        return new { succeeded = true, message = $"已同步 {Entries.Count(item => item.Kind == "skill")} 个内置 Skill，保留用户修改及删除记录。" };
    }

    public async Task<object> ImportAsync(string id, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var item = Get(id);
            if (NativeRoute(item).Length > 0) return new { succeeded = true, message = "此能力已由 LLATIA 原生后端提供，请在对应设置页配置。" };
            if (item.Runtime is "python" or "node")
                return new { succeeded = false, message = "此扩展需要原项目的宿主 API，当前尚未作为可运行能力上架；请使用对应的原生功能或 MCP。" };
            if (item.Kind == "skill")
            {
                new BundledSkillSeeder(_host.Home.Directory).SeedIfChanged();
                var existing = await _settings.GetSkillsAsync(ct).ConfigureAwait(false);
                if (!existing.Any(skill => skill.Name == item.Name))
                {
                    var source = Within(_assets, item.AssetPath);
                    var destination = Within(_host.Home.SkillsDirectory, item.AssetPath["skills/bundled/".Length..]);
                    if (Directory.Exists(destination)) throw new IOException("This Skill directory contains local files. Review them before restoring the bundled version.");
                    try { CopyTree(source, destination); }
                    catch
                    {
                        if (Directory.Exists(destination)) Directory.Delete(destination, true);
                        throw;
                    }
                }
                await _host.ReloadSkillsAsync(ct).ConfigureAwait(false);
                return new { succeeded = true, message = "Skill 已接入当前 Agent 配置。工具及外部服务依赖仍按实际可用能力生效。" };
            }
            if (File.Exists(ReceiptPath(id)))
                return new { succeeded = false, message = "此版本已经导入。请先查看已安装内容，避免覆盖本地修改。" };
            Directory.CreateDirectory(InstallRoot);
            var staging = Path.Combine(InstallRoot, ".stage-" + Guid.NewGuid().ToString("N"));
            var package = Path.Combine(InstallRoot, SafeName(id) + "-" + item.Revision[..12]);
            Directory.CreateDirectory(staging);
            var createdPackage = false;
            try
            {
                await DownloadAsync(item, staging, ct).ConfigureAwait(false);
                var root = Directory.GetDirectories(staging).Single();
                var source = item.Subdirectory.Length == 0 ? root : Within(root, item.Subdirectory);
                if (!Directory.Exists(source)) throw new InvalidDataException("The pinned plugin subdirectory was not found.");
                if (Directory.Exists(package)) throw new IOException("An unregistered package directory already exists; review it before installing again.");
                createdPackage = true;
                CopyTree(source, package);
                var result = await ImportContentAsync(item, package, ct).ConfigureAwait(false);
                var receipt = new
                {
                    item.Id, item.Repository, item.Revision, item.Subdirectory,
                    installedAt = DateTimeOffset.UtcNow, packagePath = package,
                    skills = result.Skills, mcpServers = result.McpServers,
                    needsAdapter = result.NeedsAdapter,
                };
                await File.WriteAllTextAsync(ReceiptPath(id), JsonSerializer.Serialize(receipt, Json), ct).ConfigureAwait(false);
                return new
                {
                    succeeded = true,
                    message = $"已导入 {result.Skills.Count} 个 Skill 和 {result.McpServers.Count} 个 MCP 配置。MCP 在配置完成后启用。"
                        + (result.NeedsAdapter ? " 原项目专用代码尚未启用，需要单独适配。" : ""),
                };
            }
            catch
            {
                if (createdPackage && Directory.Exists(package) && !File.Exists(ReceiptPath(id))) Directory.Delete(Within(InstallRoot, Path.GetFileName(package)), true);
                throw;
            }
            finally
            {
                if (Directory.Exists(staging)) Directory.Delete(Within(InstallRoot, Path.GetFileName(staging)), true);
            }
        }
        finally { _gate.Release(); }
    }

    private async Task<(List<string> Skills, List<string> McpServers, bool NeedsAdapter)> ImportContentAsync(ExtensionCatalogItem item, string package, CancellationToken ct)
    {
        var skills = new List<string>();
        var mcp = new List<string>();
        var root = new JsonObject();
        var servers = new JsonObject();
        foreach (var file in Directory.EnumerateFiles(package, "*.json", SearchOption.AllDirectories)
                     .Where(file => Path.GetFileName(file) is "mcp.json" or ".mcp.json"))
        {
            if (new FileInfo(file).Length > 1024 * 1024) throw new InvalidDataException("MCP configuration is too large.");
            var value = JsonNode.Parse(await File.ReadAllTextAsync(file, ct).ConfigureAwait(false)) as JsonObject;
            if (value is null) continue;
            var definitions = value["mcpServers"] as JsonObject ?? value["mcp_servers"] as JsonObject ?? value;
            foreach (var pair in definitions)
            {
                if (pair.Value is not JsonObject configuration || configuration["command"] is null && configuration["url"] is null) continue;
                var name = SafeName(item.Name + "-" + pair.Key);
                var expanded = configuration.ToJsonString().Replace("${CLAUDE_PLUGIN_ROOT}", JsonEncoded(package))
                    .Replace("${HERMES_PLUGIN_ROOT}", JsonEncoded(package)).Replace("${PLUGIN_ROOT}", JsonEncoded(package));
                var safe = JsonNode.Parse(expanded)!.AsObject();
                safe["enabled"] = false;
                safe["trust"] = "untrusted";
                servers[name] = safe;
                mcp.Add(name);
            }
        }
        var plans = Directory.EnumerateFiles(package, "SKILL.md", SearchOption.AllDirectories)
            .Select(file => Path.GetDirectoryName(file)!).OrderBy(directory => directory.Length)
            .Aggregate(new List<string>(), (roots, directory) =>
            {
                if (!roots.Any(root => directory.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))) roots.Add(directory);
                return roots;
            }).Select(directory =>
            {
                var relative = Path.GetRelativePath(package, directory);
                return (Source: directory, Destination: Within(_host.Home.SkillsDirectory, "extensions/" + SafeName(item.Id) + "/" + (relative == "." ? "skill" : relative)));
            }).ToArray();
        if (plans.Any(plan => Directory.Exists(plan.Destination))) throw new IOException("An imported Skill already exists; local changes were preserved.");
        var rollback = "";
        try
        {
            foreach (var plan in plans)
            {
                skills.Add(plan.Destination);
                CopyTree(plan.Source, plan.Destination);
            }
            if (servers.Count > 0)
            {
                root["mcp_servers"] = servers;
                var preview = await _settings.PreviewConfigImportAsync(root.ToJsonString(), ct).ConfigureAwait(false);
                if (!preview.CanApply) throw new InvalidOperationException(preview.Summary);
                var applied = await _settings.ApplyConfigImportAsync(preview.PreviewId, ct).ConfigureAwait(false);
                if (!applied.Succeeded) throw new InvalidOperationException(applied.Message);
                rollback = applied.RollbackId;
            }
            if (skills.Count > 0) await _host.ReloadSkillsAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            foreach (var directory in skills)
                if (Directory.Exists(directory)) Directory.Delete(Within(_host.Home.SkillsDirectory, Path.GetRelativePath(_host.Home.SkillsDirectory, directory)), true);
            if (rollback.Length > 0)
            {
                var result = await _settings.RollbackConfigImportAsync(rollback, CancellationToken.None).ConfigureAwait(false);
                if (!result.Succeeded) throw new InvalidOperationException("Extension import failed; the MCP configuration rollback requires review: " + result.Message);
            }
            throw;
        }
        var needsAdapter = Directory.EnumerateFiles(package, "*", SearchOption.AllDirectories).Any(file =>
            Path.GetDirectoryName(file) == package && Path.GetFileName(file) is "plugin.yaml" or "__init__.py" or "index.cjs" or "index.js" or "index.ts" || file.Contains(Path.DirectorySeparatorChar + "desktop" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        return (skills, mcp, needsAdapter || skills.Count == 0 && mcp.Count == 0);
    }

    private async Task DownloadAsync(ExtensionCatalogItem item, string staging, CancellationToken ct)
    {
        if (!Regex.IsMatch(item.Revision, "^[a-f0-9]{40}$")) throw new InvalidDataException("A full source commit is required.");
        if (!Uri.TryCreate(item.Repository, UriKind.Absolute, out var repository) || repository.Scheme != "https" || repository.Host != "github.com")
            throw new NotSupportedException("Only pinned public GitHub packages can be downloaded automatically.");
        var segments = repository.AbsolutePath.Trim('/').Split('/');
        if (segments.Length != 2 || segments.Any(segment => !Regex.IsMatch(segment, "^[a-zA-Z0-9_.-]+$"))) throw new InvalidDataException("Invalid repository address.");
        var url = $"https://codeload.github.com/{segments[0]}/{segments[1].Replace(".git", "", StringComparison.Ordinal)}/zip/{item.Revision}";
        await _host.StartAsync(ct).ConfigureAwait(false);
        using var factory = new BrokeredHttpClientFactory(_host.NetworkPolicyBroker ?? throw new InvalidOperationException("The Agent network policy is unavailable."));
        using var http = factory.CreateClient(new NetworkClientDescriptor
        {
            Purpose = NetworkPurpose.CodeHosting, ToolName = "extensions.install", DataClassification = NetworkDataClassification.Public,
            MaximumDownloadBytes = MaximumArchiveBytes,
        });
        http.Timeout = TimeSpan.FromMinutes(2);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("LLATIA/0.1.0");
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaximumArchiveBytes) throw new InvalidDataException("The package exceeds the 16 MiB download limit.");
        var archivePath = Path.Combine(staging, "package.zip");
        await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var output = File.Create(archivePath))
        {
            var buffer = new byte[81920];
            long total = 0;
            int length;
            while ((length = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                total += length;
                if (total > MaximumArchiveBytes) throw new InvalidDataException("The package exceeds the download limit.");
                await output.WriteAsync(buffer.AsMemory(0, length), ct).ConfigureAwait(false);
            }
        }
        using var archive = ZipFile.OpenRead(archivePath);
        if (archive.Entries.Count > 10000 || archive.Entries.Sum(entry => entry.Length) > MaximumExpandedBytes) throw new InvalidDataException("The expanded package is too large.");
        long expanded = 0;
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000 || entry.FullName.Contains(':')
                || Regex.IsMatch(entry.FullName.Replace('\\', '/'), @"(^|/)(con|prn|aux|nul|com[1-9]|lpt[1-9])(\.|/|$)", RegexOptions.IgnoreCase))
                throw new InvalidDataException("Archive links and device paths are not allowed.");
            var destination = Within(staging, entry.FullName);
            if (entry.FullName.EndsWith('/')) { Directory.CreateDirectory(destination); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await using var input = entry.Open();
            await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write);
            var buffer = new byte[81920];
            int length;
            while ((length = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                expanded += length;
                if (expanded > MaximumExpandedBytes) throw new InvalidDataException("The expanded package exceeds its size limit.");
                await output.WriteAsync(buffer.AsMemory(0, length), ct).ConfigureAwait(false);
            }
        }
    }

    public object NativePlugins() => new
    {
        enabled = _plugins.Enabled,
        items = _plugins.Plugins.Select(plugin => new
        {
            id = plugin.Id.Value, plugin.Manifest.Name, plugin.Manifest.Description, version = plugin.Manifest.Version.ToString(),
            plugin.Enabled, plugin.Status, plugin.RuntimeReady, plugin.ValidationError, plugin.RequiresReauthorization,
        }).ToArray(),
        health = _plugins.RuntimeHealth,
    };

    public AgentPluginPermissionPreview PreviewNative(string path) => _plugins.PreviewPermissions(path);
    public Task<AgentPluginInstallResult> InstallNativeAsync(string path, CancellationToken ct)
        => _plugins.InstallAsync(new AgentPluginInstallRequest { SourcePath = path, RequireApproval = true, EnableAfterInstall = false }, ct);
    public Task<bool> EnableNativeAsync(string id, bool enabled, CancellationToken ct)
        => enabled ? _plugins.EnableAsync(AgentPluginId.From(id), ct) : _plugins.DisableAsync(AgentPluginId.From(id), ct);
    public Task<bool> UninstallNativeAsync(string id, CancellationToken ct) => _plugins.UninstallAsync(AgentPluginId.From(id), ct);

    private ExtensionCatalogItem Get(string id) => Entries.FirstOrDefault(item => item.Id == id) ?? throw new ArgumentException("Unknown extension.");
    private static string NativeRoute(ExtensionCatalogItem item)
    {
        if (item.Kind != "backend") return "";
        var parts = item.Subdirectory.Split('/');
        var category = parts.Length > 1 ? parts[1] : "";
        var name = parts[^1];
        if (category == "model-providers" && ProviderCatalog.TryGet(name, out _)) return "models";
        if (category == "platforms" && name is "discord" or "slack" or "telegram") return "config-messaging";
        if (category == "web" && name is "brave_free" or "ddgs" or "tavily" or "searxng") return "config-web";
        if (category == "delegation" && name == "default") return "config-advanced";
        if (category == "computer_use" && name == "cua") return "computer";
        return "";
    }
    private string ReceiptPath(string id) => Path.Combine(InstallRoot, SafeName(id) + ".json");
    private static string SafeName(string text)
    {
        var normalized = Regex.Replace(text.ToLowerInvariant(), "[^a-z0-9_-]", "-").Trim('-');
        if (normalized.Length == 0) throw new ArgumentException("An extension identifier is required.");
        return normalized.Length <= 63 ? normalized : normalized[..48] + "-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..12].ToLowerInvariant();
    }
    private static string JsonEncoded(string text) => JsonSerializer.Serialize(text)[1..^1];
    private static string Within(string root, string relative)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(Path.Combine(fullRoot, relative));
        if (!candidate.StartsWith(fullRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) throw new InvalidDataException("The extension path escaped its package.");
        return candidate;
    }
    private static void CopyTree(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Extension links are not allowed.");
            var target = Within(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: false);
        }
    }
}
