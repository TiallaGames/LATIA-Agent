
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace LLATIA.Core.Connectors;

public sealed class ConnectorConfigStore
{
    private static readonly JsonSerializerOptions ReadOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true };

    private readonly string _path;

    public ConnectorConfigStore(string path) => _path = path ?? throw new ArgumentNullException(nameof(path));

    public void EnsureSeeded()
    {
        try
        {
            if (File.Exists(_path)) return;
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_path, SeedJson, new UTF8Encoding(false));
        }
        catch {                                                   }
    }

    public IReadOnlyList<AgentConnectorConfig> Load(out IReadOnlyList<string> errors)
    {
        var errs = new List<string>();
        errors = errs;
        if (!File.Exists(_path)) return Array.Empty<AgentConnectorConfig>();

        ConnectorsFileDto? file;
        try { file = JsonSerializer.Deserialize<ConnectorsFileDto>(File.ReadAllText(_path), ReadOpts); }
        catch (Exception ex) { errs.Add($"connectors.json is invalid: {ex.Message}"); return Array.Empty<AgentConnectorConfig>(); }

        var list = new List<AgentConnectorConfig>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dto in file?.Connectors ?? new List<ConnectorConfigDto>())
        {
            var id = AgentConnectorId.From(dto.Id);
            if (id.IsEmpty) { errs.Add("A connector entry is missing a valid 'id'."); continue; }
            if (!seen.Add(id.Value)) { errs.Add($"Duplicate connector id '{id}' ignored."); continue; }

            list.Add(new AgentConnectorConfig
            {
                Id = id.Value,
                Type = ParseType(dto.Type),
                Enabled = dto.Enabled,
                Trusted = dto.Trusted,
                Command = string.IsNullOrWhiteSpace(dto.Command) ? null : dto.Command,
                Args = dto.Args?.ToArray() ?? Array.Empty<string>(),
                Env = dto.Env ?? new Dictionary<string, string>(),
                EnabledTools = dto.EnabledTools?.ToArray() ?? Array.Empty<string>(),
                DisabledTools = dto.DisabledTools?.ToArray() ?? Array.Empty<string>(),
                DefaultApprovalMode = ParseApproval(dto.DefaultApprovalMode),
                StartupTimeoutMs = dto.StartupTimeoutMs is > 0 ? dto.StartupTimeoutMs.Value : 15000,
                ToolTimeoutMs = dto.ToolTimeoutMs is > 0 ? dto.ToolTimeoutMs.Value : 30000,
                Instructions = dto.Instructions,
                Url = dto.Url,
            });
        }
        return list;
    }

    public void SetEnabled(AgentConnectorId id, bool enabled)
    {
        try
        {
            if (!File.Exists(_path)) return;
            var file = JsonSerializer.Deserialize<ConnectorsFileDto>(File.ReadAllText(_path), ReadOpts);
            if (file?.Connectors is null) return;
            var changed = false;
            foreach (var dto in file.Connectors)
                if (AgentConnectorId.From(dto.Id).Equals(id)) { dto.Enabled = enabled; changed = true; }
            if (changed) File.WriteAllText(_path, JsonSerializer.Serialize(file, WriteOpts), new UTF8Encoding(false));
        }
        catch {                   }
    }

    public void ImportPluginConnectors(string pluginId, IEnumerable<string> connectorJsonContents)
    {
        if (string.IsNullOrWhiteSpace(pluginId) || connectorJsonContents is null) return;
        try
        {
            var file = LoadFileOrNew();
            var byId = new Dictionary<string, ConnectorConfigDto>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in file.Connectors) { var cid = AgentConnectorId.From(c.Id); if (!cid.IsEmpty) byId[cid.Value] = c; }

            foreach (var json in connectorJsonContents)
            {
                ConnectorConfigDto? dto;
                try { dto = JsonSerializer.Deserialize<ConnectorConfigDto>(json ?? "", ReadOpts); }
                catch { continue; }
                if (dto is null) continue;
                var id = AgentConnectorId.From(dto.Id);
                if (id.IsEmpty) continue;
                dto.Enabled = false;
                dto.Trusted = false;
                dto.PluginId = pluginId;
                byId[id.Value] = dto;
            }
            file.Connectors = byId.Values.ToList();
            WriteFile(file);
        }
        catch {                   }
    }

    public int RemovePluginConnectors(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId)) return 0;
        try
        {
            if (!File.Exists(_path)) return 0;
            var file = JsonSerializer.Deserialize<ConnectorsFileDto>(File.ReadAllText(_path), ReadOpts);
            if (file?.Connectors is null) return 0;
            var before = file.Connectors.Count;
            file.Connectors = file.Connectors.Where(c => !string.Equals(c.PluginId, pluginId, StringComparison.OrdinalIgnoreCase)).ToList();
            var removed = before - file.Connectors.Count;
            if (removed > 0) WriteFile(file);
            return removed;
        }
        catch { return 0; }
    }

    public IReadOnlyList<string> ImportConnectors(IEnumerable<string> connectorJsonContents)
    {
        var imported = new List<string>();
        if (connectorJsonContents is null) return imported;
        try
        {
            var file = LoadFileOrNew();
            var byId = new Dictionary<string, ConnectorConfigDto>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in file.Connectors) { var cid = AgentConnectorId.From(c.Id); if (!cid.IsEmpty) byId[cid.Value] = c; }
            foreach (var json in connectorJsonContents)
            {
                ConnectorConfigDto? dto;
                try { dto = JsonSerializer.Deserialize<ConnectorConfigDto>(json ?? "", ReadOpts); }
                catch { continue; }
                if (dto is null) continue;
                var id = AgentConnectorId.From(dto.Id);
                if (id.IsEmpty) continue;
                dto.Enabled = false; dto.Trusted = false; dto.PluginId = null;
                byId[id.Value] = dto;
                imported.Add(id.Value);
            }
            file.Connectors = byId.Values.ToList();
            WriteFile(file);
        }
        catch { }
        return imported;
    }

    public string? ReadRaw() { try { return File.Exists(_path) ? File.ReadAllText(_path) : null; } catch { return null; } }

    public void WriteRaw(string? json)
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_path, json ?? "{ \"connectors\": [] }", new UTF8Encoding(false));
        }
        catch { }
    }

    private ConnectorsFileDto LoadFileOrNew()
    {
        try { if (File.Exists(_path)) return JsonSerializer.Deserialize<ConnectorsFileDto>(File.ReadAllText(_path), ReadOpts) ?? new ConnectorsFileDto(); }
        catch { }
        return new ConnectorsFileDto();
    }

    private void WriteFile(ConnectorsFileDto file)
    {
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_path, JsonSerializer.Serialize(file, WriteOpts), new UTF8Encoding(false));
    }

    private static AgentConnectorType ParseType(string? raw)
    {
        var s = (raw ?? "").Trim().Replace("Mpc", "Mcp", StringComparison.OrdinalIgnoreCase);
        return Enum.TryParse<AgentConnectorType>(s, ignoreCase: true, out var t) ? t : AgentConnectorType.Unknown;
    }

    private static AgentConnectorApprovalMode ParseApproval(string? raw)
        => Enum.TryParse<AgentConnectorApprovalMode>((raw ?? "").Trim(), ignoreCase: true, out var m) ? m : AgentConnectorApprovalMode.Prompt;

    private sealed class ConnectorsFileDto { public List<ConnectorConfigDto> Connectors { get; set; } = new(); }

    private sealed class ConnectorConfigDto
    {
        public string? Id { get; set; }
        public string? Type { get; set; }
        public bool Enabled { get; set; }
        public bool Trusted { get; set; }
        public string? Command { get; set; }
        public List<string>? Args { get; set; }
        public Dictionary<string, string>? Env { get; set; }
        public List<string>? EnabledTools { get; set; }
        public List<string>? DisabledTools { get; set; }
        public string? DefaultApprovalMode { get; set; }
        public int? StartupTimeoutMs { get; set; }
        public int? ToolTimeoutMs { get; set; }
        public string? Instructions { get; set; }
        public string? Url { get; set; }

        public string? PluginId { get; set; }
    }

    private const string SeedJson = """
    {
      "connectors": [
        {
          "id": "local-docs",
          "type": "McpStdio",
          "enabled": false,
          "trusted": false,
          "command": "npx",
          "args": ["-y", "@modelcontextprotocol/server-filesystem@2026.7.4", "."],
          "env": {},
          "enabledTools": [],
          "disabledTools": [],
          "defaultApprovalMode": "Prompt",
          "startupTimeoutMs": 15000,
          "toolTimeoutMs": 30000,
          "instructions": "Example MCP stdio connector (disabled). Enable it only if you have the server installed; tool calls require approval."
        }
      ]
    }
    """;
}
