
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace LLATIA.Core.Connectors.Gateway;

public sealed class ConnectorPolicyStore
{
    private static readonly JsonSerializerOptions ReadOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true };

    private readonly string _path;
    private readonly object _gate = new();
    private readonly Dictionary<string, ConnectorPolicy> _policies = new(StringComparer.OrdinalIgnoreCase);

    public ConnectorPolicyStore(string path)
    {
        _path = path ?? throw new ArgumentNullException(nameof(path));
        Load();
    }

    public ConnectorPolicy Get(string connectorId)
    {
        lock (_gate) return _policies.TryGetValue(connectorId, out var p) ? p : ConnectorPolicy.Default;
    }

    public bool Has(string connectorId) { lock (_gate) return _policies.ContainsKey(connectorId); }

    public void Set(string connectorId, ConnectorPolicy policy)
    {
        if (string.IsNullOrWhiteSpace(connectorId) || policy is null) return;
        lock (_gate) { _policies[connectorId] = policy; Save(); }
    }

    public void Remove(string connectorId) { lock (_gate) { if (_policies.Remove(connectorId)) Save(); } }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var dto = JsonSerializer.Deserialize<Dictionary<string, PolicyDto>>(File.ReadAllText(_path), ReadOpts);
            if (dto is null) return;
            foreach (var kv in dto)
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value is not null)
                    _policies[kv.Key] = kv.Value.ToPolicy();
        }
        catch {                                           }
    }

    private void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var dto = _policies.ToDictionary(kv => kv.Key, kv => PolicyDto.From(kv.Value));
            File.WriteAllText(_path, JsonSerializer.Serialize(dto, WriteOpts), new UTF8Encoding(false));
        }
        catch {                   }
    }

    private sealed class PolicyDto
    {
        public bool Enabled { get; set; }
        public bool Trusted { get; set; }
        public bool ReadOnly { get; set; }
        public bool RequireApprovalForSideEffects { get; set; } = true;
        public bool RequireApprovalForUnknownRisk { get; set; } = true;
        public List<string>? AllowedTaskKinds { get; set; }
        public List<string>? AllowedTools { get; set; }
        public List<string>? DeniedTools { get; set; }
        public List<string>? AllowedResources { get; set; }
        public List<string>? DeniedResources { get; set; }
        public List<string>? AllowedPrompts { get; set; }
        public List<string>? DeniedPrompts { get; set; }
        public int MaxCallsPerTask { get; set; } = 25;
        public long MaxOutputBytes { get; set; } = 16 * 1024;
        public int MaxRuntimeMs { get; set; } = 30000;
        public List<string>? PermissionCategories { get; set; }

        public ConnectorPolicy ToPolicy() => new()
        {
            Enabled = Enabled,
            Trusted = Trusted,
            ReadOnly = ReadOnly,
            RequireApprovalForSideEffects = RequireApprovalForSideEffects,
            RequireApprovalForUnknownRisk = RequireApprovalForUnknownRisk,
            AllowedTaskKinds = AllowedTaskKinds?.ToArray() ?? Array.Empty<string>(),
            AllowedTools = AllowedTools?.ToArray() ?? Array.Empty<string>(),
            DeniedTools = DeniedTools?.ToArray() ?? Array.Empty<string>(),
            AllowedResources = AllowedResources?.ToArray() ?? Array.Empty<string>(),
            DeniedResources = DeniedResources?.ToArray() ?? Array.Empty<string>(),
            AllowedPrompts = AllowedPrompts?.ToArray() ?? Array.Empty<string>(),
            DeniedPrompts = DeniedPrompts?.ToArray() ?? Array.Empty<string>(),
            MaxCallsPerTask = MaxCallsPerTask,
            MaxOutputBytes = MaxOutputBytes,
            MaxRuntimeMs = MaxRuntimeMs,
            PermissionCategories = PermissionCategories?.ToArray() ?? Array.Empty<string>()
        };

        public static PolicyDto From(ConnectorPolicy p) => new()
        {
            Enabled = p.Enabled, Trusted = p.Trusted, ReadOnly = p.ReadOnly,
            RequireApprovalForSideEffects = p.RequireApprovalForSideEffects, RequireApprovalForUnknownRisk = p.RequireApprovalForUnknownRisk,
            AllowedTaskKinds = p.AllowedTaskKinds.ToList(), AllowedTools = p.AllowedTools.ToList(), DeniedTools = p.DeniedTools.ToList(),
            AllowedResources = p.AllowedResources.ToList(), DeniedResources = p.DeniedResources.ToList(),
            AllowedPrompts = p.AllowedPrompts.ToList(), DeniedPrompts = p.DeniedPrompts.ToList(),
            MaxCallsPerTask = p.MaxCallsPerTask, MaxOutputBytes = p.MaxOutputBytes, MaxRuntimeMs = p.MaxRuntimeMs,
            PermissionCategories = p.PermissionCategories.ToList()
        };
    }
}

public static class ConnectorCatalog
{
    public static IReadOnlyList<ConnectorCatalogEntry> Entries { get; } = new[]
    {
        new ConnectorCatalogEntry
        {
            Id = "mcp-filesystem",
            Name = "MCP Filesystem (stdio)",
            Type = AgentConnectorType.McpStdio,
            Description = "Reference MCP server exposing read-only filesystem tools. Uses an exact, cooldown-aged npm package pin; tool calls are permission-gated and the template starts DISABLED.",
            Author = "modelcontextprotocol",
            RequiredPermissions = new[] { "Process", "FileRead" },
            Tags = new[] { "mcp", "filesystem", "stdio" },
            ExampleConfigJson = """
            { "id": "mcp-filesystem", "type": "McpStdio", "enabled": false, "trusted": false,
              "command": "npx", "args": ["-y", "@modelcontextprotocol/server-filesystem@2026.7.4", "."],
              "env": {}, "defaultApprovalMode": "Prompt",
              "instructions": "Read-only filesystem MCP server (disabled). Enable only if installed; calls require approval." }
            """
        },
        new ConnectorCatalogEntry
        {
            Id = "mcp-fetch",
            Name = "MCP Fetch (stdio)",
            Type = AgentConnectorType.McpStdio,
            Description = "Reference MCP server that fetches a URL and returns extracted text. Uses the official Python server with an exact package pin; starts DISABLED + untrusted.",
            Author = "modelcontextprotocol",
            RequiredPermissions = new[] { "Process", "Network" },
            Tags = new[] { "mcp", "web", "fetch", "stdio" },
            ExampleConfigJson = """
            { "id": "mcp-fetch", "type": "McpStdio", "enabled": false, "trusted": false,
              "command": "uvx", "args": ["mcp-server-fetch==2026.6.4"],
              "env": {}, "defaultApprovalMode": "Prompt",
              "instructions": "URL fetch MCP server (disabled). Network access; enable only if installed; calls require approval." }
            """
        }
    };

    public static ConnectorCatalogEntry? Get(string id)
        => Entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
}
