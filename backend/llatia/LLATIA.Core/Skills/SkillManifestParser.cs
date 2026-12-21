
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace LLATIA.Core.Skills;

public sealed record SkillParseResult(AgentSkillManifest? Manifest, string Body, bool EnabledDefault, string? Error);

public static class SkillManifestParser
{
    public static SkillParseResult Parse(string markdown, string? json)
    {
        var (frontMatter, body) = SplitFrontMatter(markdown ?? string.Empty);
        var (scalars, lists) = ParseYaml(frontMatter);

        SkillJsonDto? dto = null;
        if (!string.IsNullOrWhiteSpace(json))
        {
            try { dto = JsonSerializer.Deserialize<SkillJsonDto>(json!, JsonOpts); }
            catch (JsonException ex) { return new SkillParseResult(null, body, true, $"skill.json is invalid: {ex.Message}"); }
        }

        var name = First(dto?.Name, Scalar(scalars, "name"));
        var idRaw = First(dto?.Id, Scalar(scalars, "id"), name);
        var id = AgentSkillId.From(idRaw);

        if (string.IsNullOrWhiteSpace(name) || id.IsEmpty)
            return new SkillParseResult(null, body, true, "Missing required 'name' (or it produced an empty id).");

        if (string.IsNullOrWhiteSpace(body))
            return new SkillParseResult(null, body, true, "SKILL.md has no instruction body.");

        var manifest = new AgentSkillManifest
        {
            Id = id,
            Name = name!.Trim(),
            DisplayName = First(dto?.DisplayName, Scalar(scalars, "displayName")) ?? "",
            Description = First(dto?.Description, Scalar(scalars, "description")) ?? "",
            Version = First(dto?.Version, Scalar(scalars, "version")) ?? "",
            Author = First(dto?.Author, Scalar(scalars, "author")) ?? "",
            AllowImplicitInvocation = dto?.AllowImplicitInvocation ?? Bool(scalars, "allowImplicitInvocation"),
            Tags = Merge(dto?.Tags, List(lists, "tags")),
            AppliesTo = ParseAreas(Merge(dto?.AppliesTo, List(lists, "appliesTo"))),
            RequiredTools = Merge(dto?.RequiredTools, List(lists, "requiredTools")),
            RequiredPermissions = Merge(dto?.RequiredPermissions, List(lists, "requiredPermissions")),
            References = Merge(dto?.References, List(lists, "references")),
            Scripts = Merge(dto?.Scripts, List(lists, "scripts")),
        };

        var enabledDefault = dto?.Enabled ?? BoolOrTrue(scalars, "enabled");
        return new SkillParseResult(manifest, body, enabledDefault, null);
    }

    public static (string FrontMatter, string Body) SplitFrontMatter(string markdown)
    {
        var text = markdown.Replace("\r\n", "\n").TrimStart('﻿');
        if (!text.StartsWith("---\n", StringComparison.Ordinal) && text != "---")
            return ("", markdown);

        var firstNl = text.IndexOf('\n');
        if (firstNl < 0) return ("", markdown);

        var rest = text[(firstNl + 1)..];
        var closeIdx = FindClosingFence(rest);
        if (closeIdx < 0) return ("", markdown);

        var frontMatter = rest[..closeIdx];
        var afterFence = rest[closeIdx..];
        var bodyStart = afterFence.IndexOf('\n');
        var body = bodyStart < 0 ? "" : afterFence[(bodyStart + 1)..];
        return (frontMatter, body.Trim('\n'));
    }

    private static int FindClosingFence(string s)
    {
        var pos = 0;
        foreach (var line in s.Split('\n'))
        {
            if (line.Trim() == "---") return pos;
            pos += line.Length + 1;
        }
        return -1;
    }

    private static (Dictionary<string, string> Scalars, Dictionary<string, List<string>> Lists) ParseYaml(string fm)
    {
        var scalars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lists = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        string? currentListKey = null;

        foreach (var rawLine in fm.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line)) continue;
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("#", StringComparison.Ordinal)) continue;

            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed == "-")
            {
                if (currentListKey is not null)
                {
                    var item = Unquote(trimmed.Length > 1 ? trimmed[1..].Trim() : "");
                    if (item.Length > 0) lists[currentListKey].Add(item);
                }
                continue;
            }

            var colon = line.IndexOf(':');
            if (colon < 0) { currentListKey = null; continue; }

            var key = line[..colon].Trim();
            var val = line[(colon + 1)..].Trim();
            currentListKey = null;
            if (key.Length == 0) continue;

            if (val.Length == 0)
            {
                currentListKey = key;
                if (!lists.ContainsKey(key)) lists[key] = new List<string>();
            }
            else if (val.StartsWith("[", StringComparison.Ordinal) && val.EndsWith("]", StringComparison.Ordinal))
            {
                var inner = val[1..^1];
                lists[key] = inner.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                  .Select(Unquote).Where(s => s.Length > 0).ToList();
            }
            else
            {
                scalars[key] = Unquote(val);
            }
        }
        return (scalars, lists);
    }

    private static string Unquote(string s)
    {
        s = s.Trim();
        if (s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\'')))
            return s[1..^1];
        return s;
    }

    private static string? Scalar(Dictionary<string, string> s, string key) => s.TryGetValue(key, out var v) ? v : null;
    private static List<string> List(Dictionary<string, List<string>> l, string key) => l.TryGetValue(key, out var v) ? v : new List<string>();
    private static bool Bool(Dictionary<string, string> s, string key) => s.TryGetValue(key, out var v) && IsTrue(v);
    private static bool BoolOrTrue(Dictionary<string, string> s, string key) => !s.TryGetValue(key, out var v) || IsTrue(v);
    private static bool IsTrue(string v) => v.Trim() is "true" or "yes" or "1" or "on" or "True";

    private static string? First(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    private static IReadOnlyList<string> Merge(string[]? jsonValues, List<string> yamlValues)
    {
        if (jsonValues is { Length: > 0 }) return jsonValues.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToArray();
        return yamlValues;
    }

    private static IReadOnlyList<AgentSkillArea> ParseAreas(IReadOnlyList<string> raw)
    {
        var areas = new List<AgentSkillArea>();
        foreach (var token in raw)
            if (Enum.TryParse<AgentSkillArea>(token.Trim(), ignoreCase: true, out var area) && !areas.Contains(area))
                areas.Add(area);
        return areas;
    }

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private sealed class SkillJsonDto
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? DisplayName { get; set; }
        public string? Description { get; set; }
        public string? Version { get; set; }
        public string? Author { get; set; }
        public bool? AllowImplicitInvocation { get; set; }
        public bool? Enabled { get; set; }
        public string[]? Tags { get; set; }
        public string[]? AppliesTo { get; set; }
        public string[]? RequiredTools { get; set; }
        public string[]? RequiredPermissions { get; set; }
        public string[]? References { get; set; }
        public string[]? Scripts { get; set; }
    }
}
