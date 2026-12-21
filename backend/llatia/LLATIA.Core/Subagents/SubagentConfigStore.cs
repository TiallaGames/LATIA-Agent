
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace LLATIA.Core.Subagents;

public sealed class SubagentConfigStore
{
    private static readonly JsonSerializerOptions ReadOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true };
    private readonly string _path;
    private readonly object _gate = new();

    public SubagentConfigStore(string path) => _path = path ?? throw new ArgumentNullException(nameof(path));

    public IReadOnlyList<SubagentDefinition> Load(out IReadOnlyList<string> errors)
    {
        var errs = new List<string>();
        errors = errs;
        SubagentsFileDto? file;
        lock (_gate)
        {
            if (!File.Exists(_path)) return Array.Empty<SubagentDefinition>();
            try { file = JsonSerializer.Deserialize<SubagentsFileDto>(File.ReadAllText(_path), ReadOpts); }
            catch (Exception ex) { errs.Add($"subagents.json is invalid: {ex.Message}"); return Array.Empty<SubagentDefinition>(); }
        }

        var list = new List<SubagentDefinition>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dto in file?.Subagents ?? new List<SubagentDto>())
        {
            var id = SubagentId.From(dto.Id);
            if (id.IsEmpty) { errs.Add("A subagent entry is missing a valid 'id'."); continue; }
            if (!seen.Add(id.Value)) { errs.Add($"Duplicate subagent id '{id}' ignored."); continue; }
            if (!Enum.TryParse<SubagentRole>(dto.Role, ignoreCase: true, out var role)) role = SubagentRole.GeneralAssistant;
            Enum.TryParse<SubagentContextPolicy>(dto.ContextPolicy ?? "", ignoreCase: true, out var ctx);
            if (!Enum.TryParse<SubagentRiskLevel>(dto.RiskLevel ?? "", ignoreCase: true, out var risk)) risk = SubagentRiskLevel.Low;

            list.Add(new SubagentDefinition
            {
                Id = id,
                Role = role,
                DisplayName = dto.DisplayName ?? "",
                Enabled = dto.Enabled ?? true,
                Description = dto.Description ?? "",
                Instructions = Clip(dto.Instructions ?? "", 4000),
                AllowedTools = dto.AllowedTools?.ToArray() ?? Array.Empty<string>(),
                RequiredPermissions = dto.RequiredPermissions?.ToArray() ?? Array.Empty<string>(),
                PreferredSkills = dto.PreferredSkills?.ToArray() ?? Array.Empty<string>(),
                ContextPolicy = ctx,
                MaxIterations = dto.MaxIterations ?? 4,
                MaxTokens = dto.MaxTokens ?? 1200,
                TimeoutSeconds = dto.TimeoutSeconds ?? 60,
                ModelPreference = dto.ModelPreference,
                CapabilityTags = dto.CapabilityTags?.ToArray() ?? Array.Empty<string>(),
                AllowedConnectors = dto.AllowedConnectors?.ToArray() ?? Array.Empty<string>(),
                AllowedSkills = dto.AllowedSkills?.ToArray() ?? Array.Empty<string>(),
                ModelRouteKind = dto.ModelRouteKind,
                ConcurrencyLimit = dto.ConcurrencyLimit ?? 1,
                RiskLevel = risk,
                PluginId = string.IsNullOrWhiteSpace(dto.PluginId) ? null : dto.PluginId,
            });
        }
        return list;
    }

    public IReadOnlyList<string> ImportPluginSubagents(string pluginId, IEnumerable<SubagentDefinition> defs)
    {
        if (string.IsNullOrWhiteSpace(pluginId) || defs is null) return Array.Empty<string>();
        lock (_gate)
        {
            var file = LoadFileOrNew();
            file.Subagents.RemoveAll(d => string.Equals(d.PluginId, pluginId, StringComparison.OrdinalIgnoreCase));
            var added = new List<string>();
            foreach (var d in defs)
            {
                if (d.Id.IsEmpty) continue;
                file.Subagents.Add(ToDto(d, pluginId));
                added.Add(d.Id.Value);
            }
            WriteFile(file);
            return added;
        }
    }

    public void RemovePluginSubagents(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId)) return;
        lock (_gate)
        {
            var file = LoadFileOrNew();
            if (file.Subagents.RemoveAll(d => string.Equals(d.PluginId, pluginId, StringComparison.OrdinalIgnoreCase)) > 0)
                WriteFile(file);
        }
    }

    public string ReadRaw()
    {
        lock (_gate)
        {
            try { return File.Exists(_path) ? File.ReadAllText(_path) : ""; }
            catch { return ""; }
        }
    }

    public void WriteRaw(string? content)
    {
        lock (_gate)
        {
            try
            {
                var dir = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(_path, content ?? "", new UTF8Encoding(false));
            }
            catch {                   }
        }
    }

    private SubagentsFileDto LoadFileOrNew()
    {
        try { if (File.Exists(_path)) return JsonSerializer.Deserialize<SubagentsFileDto>(File.ReadAllText(_path), ReadOpts) ?? new SubagentsFileDto(); }
        catch {                                                              }
        return new SubagentsFileDto();
    }

    private void WriteFile(SubagentsFileDto file)
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_path, JsonSerializer.Serialize(file, WriteOpts), new UTF8Encoding(false));
        }
        catch {                   }
    }

    private static SubagentDto ToDto(SubagentDefinition d, string pluginId) => new()
    {
        Id = d.Id.Value,
        Role = d.Role.ToString(),
        DisplayName = d.DisplayName,
        Enabled = false,
        Description = d.Description,
        Instructions = Clip(d.Instructions, 4000),
        AllowedTools = d.AllowedTools.ToList(),
        RequiredPermissions = d.RequiredPermissions.ToList(),
        PreferredSkills = d.PreferredSkills.ToList(),
        ContextPolicy = d.ContextPolicy.ToString(),
        MaxIterations = d.MaxIterations,
        MaxTokens = d.MaxTokens,
        TimeoutSeconds = d.TimeoutSeconds,
        ModelPreference = d.ModelPreference,
        CapabilityTags = d.CapabilityTags.ToList(),
        AllowedConnectors = d.AllowedConnectors.ToList(),
        AllowedSkills = d.AllowedSkills.ToList(),
        ModelRouteKind = d.ModelRouteKind,
        ConcurrencyLimit = d.ConcurrencyLimit,
        RiskLevel = d.RiskLevel.ToString(),
        PluginId = pluginId,
    };

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private sealed class SubagentsFileDto { public List<SubagentDto> Subagents { get; set; } = new(); }

    private sealed class SubagentDto
    {
        public string? Id { get; set; }
        public string? Role { get; set; }
        public string? DisplayName { get; set; }
        public bool? Enabled { get; set; }
        public string? Description { get; set; }
        public string? Instructions { get; set; }
        public List<string>? AllowedTools { get; set; }
        public List<string>? RequiredPermissions { get; set; }
        public List<string>? PreferredSkills { get; set; }
        public string? ContextPolicy { get; set; }
        public int? MaxIterations { get; set; }
        public int? MaxTokens { get; set; }
        public int? TimeoutSeconds { get; set; }
        public string? ModelPreference { get; set; }
        public List<string>? CapabilityTags { get; set; }
        public List<string>? AllowedConnectors { get; set; }
        public List<string>? AllowedSkills { get; set; }
        public string? ModelRouteKind { get; set; }
        public int? ConcurrencyLimit { get; set; }
        public string? RiskLevel { get; set; }
        public string? PluginId { get; set; }
    }
}
