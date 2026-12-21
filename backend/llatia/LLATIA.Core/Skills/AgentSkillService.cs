
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace LLATIA.Core.Skills;

public sealed class AgentSkillService : IAgentSkillService
{
    private static readonly Regex InvocationRegex = new(@"(?<![\w$])\$([A-Za-z0-9_][A-Za-z0-9_-]*)", RegexOptions.Compiled);

    private readonly object _gate = new();
    private readonly AgentSkillOptions _options;

    private List<AgentSkill> _skills = new();
    private List<string> _errors = new();
    private readonly HashSet<AgentSkillId> _userDisabled = new();
    private bool _catalogEnabled = true;

    public event Action? SkillsChanged;

    public AgentSkillService(AgentSkillOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        Rescan();
    }

    public IReadOnlyList<AgentSkill> Skills { get { lock (_gate) return _skills.ToArray(); } }
    public IReadOnlyList<string> Errors { get { lock (_gate) return _errors.ToArray(); } }

    public bool CatalogEnabled
    {
        get { lock (_gate) return _catalogEnabled; }
        set { lock (_gate) _catalogEnabled = value; }
    }

    public AgentSkill? GetSkill(AgentSkillId id)
    {
        lock (_gate) return _skills.FirstOrDefault(s => s.Id.Equals(id));
    }

    public AgentSkill? FindByName(string? nameOrId)
    {
        if (string.IsNullOrWhiteSpace(nameOrId)) return null;
        var id = AgentSkillId.From(nameOrId);
        lock (_gate) return _skills.FirstOrDefault(s => s.Id.Equals(id));
    }

    public void SetEnabled(AgentSkillId id, bool enabled)
    {
        var changed = false;
        lock (_gate)
        {
            if (enabled) changed = _userDisabled.Remove(id);
            else changed = _userDisabled.Add(id);

            var idx = _skills.FindIndex(s => s.Id.Equals(id));
            if (idx >= 0 && _skills[idx].IsValid && _skills[idx].Enabled != enabled)
            {
                _skills[idx] = _skills[idx] with { Enabled = enabled };
                changed = true;
            }
        }
        if (changed) Raise();
    }

    public void Rescan()
    {
        TrySeedBuiltIns();

        var found = new List<AgentSkill>();
        var errors = new List<string>();
        var seen = new HashSet<AgentSkillId>();

        lock (_gate)
        {
            foreach (var root in _options.Roots)
            {
                if (found.Count >= _options.MaxSkills) break;
                if (string.IsNullOrWhiteSpace(root.Path)) continue;

                string rootFull;
                try { rootFull = Path.GetFullPath(root.Path); } catch { continue; }
                if (!Directory.Exists(rootFull)) continue;

                string[] dirs;
                try { dirs = Directory.GetDirectories(rootFull); } catch (Exception ex) { errors.Add($"{root.Scope} root '{Short(rootFull)}': {ex.Message}"); continue; }

                foreach (var dir in dirs)
                {
                    if (found.Count >= _options.MaxSkills) break;
                    var skill = LoadFromDirectory(root, dir, errors);
                    if (skill is null) continue;

                    if (!seen.Add(skill.Id))
                    {
                        errors.Add($"Duplicate skill id '{skill.Id}' at {root.Scope}:{Path.GetFileName(dir)} ignored (already defined earlier).");
                        continue;
                    }

                    var enabled = skill.IsValid && skill.Enabled && !_userDisabled.Contains(skill.Id);
                    found.Add(skill with { Enabled = enabled });
                }
            }

            _skills = found;
            _errors = errors;
        }
        Raise();
    }

    public string GetSkillCatalogForPrompt(int maxChars = 1200, AgentSkillArea? area = null)
    {
        List<AgentSkill> snapshot;
        bool enabled;
        lock (_gate) { snapshot = _skills.ToList(); enabled = _catalogEnabled; }
        if (!enabled) return string.Empty;

        var usable = snapshot.Where(s => s.IsValid && s.Enabled)
                             .Where(s => area is null || s.AppliesTo.Count == 0 || s.AppliesTo.Contains(area.Value))
                             .ToList();
        if (usable.Count == 0) return string.Empty;

        var sb = new StringBuilder();
        sb.Append("Available skills (reusable workflows; invoke with $name):\n");
        var budget = Math.Max(120, maxChars);
        foreach (var s in usable)
        {
            var areas = s.AppliesTo.Count == 0 ? "" : " [" + string.Join(", ", s.AppliesTo) + "]";
            var tools = s.RequiredTools.Count == 0 ? "" : " tools: " + string.Join(", ", s.RequiredTools) + ";";
            var trig = s.AllowImplicitInvocation ? "auto/explicit" : "explicit";
            var line = $"- ${s.Id}{areas} ({trig}):{tools} {OneLine(s.Description)}\n";
            if (sb.Length + line.Length > budget) { sb.Append("- …more skills available (open Settings → Agent Skills).\n"); break; }
            sb.Append(line);
        }
        return sb.ToString().TrimEnd();
    }

    public AgentSkillExecutionResult LoadSkillInstructions(AgentSkillId id)
    {
        var skill = GetSkill(id);
        if (skill is null) return AgentSkillExecutionResult.Fail(id, "Skill not found.");
        if (!skill.IsValid) return AgentSkillExecutionResult.Fail(id, skill.Error ?? "Skill is invalid.");
        if (string.IsNullOrEmpty(skill.InstructionPath) || !File.Exists(skill.InstructionPath))
            return AgentSkillExecutionResult.Fail(id, "Skill instructions file is missing.");

        if (!IsInside(skill.Source.Directory, skill.InstructionPath))
            return AgentSkillExecutionResult.Fail(id, "Skill instructions path escaped the skill folder.");

        try
        {
            var md = ReadBounded(skill.InstructionPath);
            var (_, body) = SkillManifestParser.SplitFrontMatter(md);
            return AgentSkillExecutionResult.Ok(id, string.IsNullOrWhiteSpace(body) ? md : body);
        }
        catch (Exception ex)
        {
            return AgentSkillExecutionResult.Fail(id, $"Failed to read instructions: {ex.Message}");
        }
    }

    public AgentSkillDetails? GetSkillDetails(AgentSkillId id)
    {
        var skill = GetSkill(id);
        if (skill is null) return null;

        var load = LoadSkillInstructions(id);
        var instructions = load.Success ? (load.Instructions ?? "") : (load.Error ?? "");
        var references = ResolveReferenceNames(skill);
        return new AgentSkillDetails(skill, instructions, references);
    }

    public AgentSkillInvocation? DetectExplicitInvocation(string? userText)
    {
        if (string.IsNullOrWhiteSpace(userText)) return null;
        foreach (Match m in InvocationRegex.Matches(userText))
        {
            var token = m.Groups[1].Value;
            var skill = FindByName(token);
            if (skill is { IsValid: true, Enabled: true })
                return new AgentSkillInvocation(skill.Id, skill.Name, AgentSkillInvocationSource.ExplicitUser, m.Value);
        }
        return null;
    }

    private AgentSkill? LoadFromDirectory(AgentSkillRoot root, string dir, List<string> errors)
    {
        var skillMd = Path.Combine(dir, "SKILL.md");
        if (!File.Exists(skillMd)) return null;

        var folderName = Path.GetFileName(dir);
        var source = new AgentSkillSource(root.Scope, root.Path, dir);

        string markdown;
        try { markdown = ReadBounded(skillMd); }
        catch (Exception ex)
        {
            errors.Add($"{folderName}: cannot read SKILL.md ({ex.Message}).");
            return InvalidSkill(folderName, source, skillMd, $"Cannot read SKILL.md: {ex.Message}");
        }

        string? json = null;
        var skillJson = Path.Combine(dir, "skill.json");
        if (File.Exists(skillJson))
        {
            try { json = ReadBounded(skillJson); } catch {                                     }
        }

        var result = SkillManifestParser.Parse(markdown, json);
        if (result.Manifest is null)
        {
            errors.Add($"{folderName}: {result.Error}");
            return InvalidSkill(folderName, source, skillMd, result.Error ?? "Invalid skill.");
        }

        return new AgentSkill
        {
            Manifest = result.Manifest,
            Source = source,
            InstructionPath = skillMd,
            Enabled = result.EnabledDefault,
            Error = null
        };
    }

    private static AgentSkill InvalidSkill(string folderName, AgentSkillSource source, string skillMd, string error)
    {
        var id = AgentSkillId.From(folderName);
        var manifest = new AgentSkillManifest
        {
            Id = id.IsEmpty ? new AgentSkillId("invalid-skill") : id,
            Name = folderName
        };
        return new AgentSkill { Manifest = manifest, Source = source, InstructionPath = skillMd, Enabled = false, Error = error };
    }

    private IReadOnlyList<string> ResolveReferenceNames(AgentSkill skill)
    {
        var refsDir = Path.Combine(skill.Source.Directory, "references");
        if (!Directory.Exists(refsDir)) return Array.Empty<string>();
        try
        {
            return Directory.GetFiles(refsDir)
                .Where(f => IsInside(skill.Source.Directory, f))
                .Select(Path.GetFileName)
                .Where(n => !string.IsNullOrEmpty(n))
                .Select(n => n!)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch { return Array.Empty<string>(); }
    }

    private void TrySeedBuiltIns()
    {
        if (!_options.SeedBuiltInSkills || string.IsNullOrWhiteSpace(_options.UserSkillsRoot)) return;
        try
        {
            var root = _options.UserSkillsRoot!;
            Directory.CreateDirectory(root);
            foreach (var b in BuiltInSkills.All)
            {
                var dir = Path.Combine(root, b.Folder);
                var md = Path.Combine(dir, "SKILL.md");
                if (File.Exists(md)) continue;
                Directory.CreateDirectory(dir);
                File.WriteAllText(md, b.SkillMarkdown, new UTF8Encoding(false));
            }
        }
        catch {                                                                               }
    }

    private string ReadBounded(string path)
    {
        var info = new FileInfo(path);
        if (info.Length <= _options.MaxFileBytes)
            return File.ReadAllText(path, Encoding.UTF8);

        var buffer = new byte[_options.MaxFileBytes];
        using var fs = File.OpenRead(path);
        var read = fs.Read(buffer, 0, buffer.Length);
        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    private static bool IsInside(string root, string candidate)
    {
        try
        {
            var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(candidate);
            return full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static string OneLine(string? s)
        => string.IsNullOrWhiteSpace(s) ? "(no description)" : Regex.Replace(s.Trim(), @"\s+", " ");

    private static string Short(string path) => path.Length <= 60 ? path : "…" + path[^57..];

    private void Raise()
    {
        try { SkillsChanged?.Invoke(); } catch {                                               }
    }
}
