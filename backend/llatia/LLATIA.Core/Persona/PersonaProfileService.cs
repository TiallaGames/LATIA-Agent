
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using LLATIA.Core.Agents;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Checkpoints;
using LLATIA.Core.Events;
using LLATIA.Core.Permissions;

namespace LLATIA.Core.Persona;

public sealed class PersonaProfileService : IPersonaProfileService
{
    private const int MaxFileBytes = 256 * 1024;
    private const int MaxListEntries = 64;
    private const string SidecarSuffix = ".capabilities.json";

    private static readonly HashSet<string> HighRiskCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        nameof(ToolPermissionCategory.Process), nameof(ToolPermissionCategory.ExternalScript),
        nameof(ToolPermissionCategory.ComputerUse), nameof(ToolPermissionCategory.SecretAccess),
        nameof(ToolPermissionCategory.ConnectorAction), nameof(ToolPermissionCategory.BrowserAction),
        nameof(ToolPermissionCategory.FileWrite),
    };

    private static readonly string[] HighRiskToolHints = { "browser.", "computer", "script", "shell", "exec", "process", "mcp." };

    private static readonly JsonSerializerOptions Json = CreateJson(indented: false);
    private static readonly JsonSerializerOptions JsonIndented = CreateJson(indented: true);

    private static JsonSerializerOptions CreateJson(bool indented)
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = indented,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
        o.Converters.Add(new JsonStringEnumConverter());
        return o;
    }

    private readonly IPersonaService _persona;
    private readonly string _directory;
    private readonly IDomainEventBus? _bus;
    private readonly ICheckpointService? _checkpoints;
    private readonly IArtifactStore? _artifacts;
    private readonly Func<IEnumerable<string>>? _availableTools;
    private readonly Func<IEnumerable<string>>? _availableSkills;
    private readonly Func<IEnumerable<string>>? _availableConnectors;
    private readonly IPersonaDeletionTombstoneStore? _tombstones;

    private readonly object _lock = new();
    private volatile IReadOnlyList<PersonaProfile> _profiles = Array.Empty<PersonaProfile>();
    private volatile ToolGate _gate = ToolGate.Open;

    private volatile Dictionary<string, FileIssues> _fileIssues = new(StringComparer.OrdinalIgnoreCase);
    private sealed record FileIssues(List<PersonaCapabilityIssue> Errors, List<PersonaCapabilityIssue> Warnings)
    {
        public static FileIssues New() => new(new List<PersonaCapabilityIssue>(), new List<PersonaCapabilityIssue>());
    }

    public event Action? Changed;

    private sealed record ToolGate(bool Restricted, HashSet<string> Allow, HashSet<string> Deny)
    {
        public static ToolGate Open { get; } = new(false,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    }

    public PersonaProfileService(
        IPersonaService persona,
        string personaDirectory,
        IDomainEventBus? bus = null,
        ICheckpointService? checkpoints = null,
        IArtifactStore? artifacts = null,
        Func<IEnumerable<string>>? availableTools = null,
        Func<IEnumerable<string>>? availableSkills = null,
        Func<IEnumerable<string>>? availableConnectors = null,
        IPersonaDeletionTombstoneStore? tombstones = null)
    {
        _persona = persona ?? throw new ArgumentNullException(nameof(persona));
        _directory = string.IsNullOrWhiteSpace(personaDirectory) ? "personas" : personaDirectory;
        _bus = bus;
        _checkpoints = checkpoints;
        _artifacts = artifacts;
        _availableTools = availableTools;
        _availableSkills = availableSkills;
        _availableConnectors = availableConnectors;
        _tombstones = tombstones;

        _persona.PersonaChanged += p =>
        {
            try
            {
                RebuildGate();
                if (p is not null)
                    Publish(new PersonaActivatedEvent(p.Id, Get(p.Id)?.IsLegacy ?? true));
            }
            catch {                                                          }
        };

        try { Reload(); } catch {                                                          }
    }

    public IReadOnlyList<PersonaProfile> Profiles => _profiles;

    public PersonaProfile? Get(string personaId) =>
        string.IsNullOrWhiteSpace(personaId)
            ? null
            : _profiles.FirstOrDefault(p => string.Equals(p.PersonaId, personaId, StringComparison.OrdinalIgnoreCase));

    public PersonaProfile? ActiveProfile => _persona.Active is { } a ? Get(a.Id) : null;


    public void Reload()
    {
        var events = new List<DomainEvent>();

        lock (_lock)
        {
            var fileIssues = new Dictionary<string, FileIssues>(StringComparer.OrdinalIgnoreCase);
            var byId = new Dictionary<string, PersonaProfile>(StringComparer.OrdinalIgnoreCase);

            foreach (var p in _persona.All)
            {
                if (_tombstones?.IsDeleted(p.Id) == true)
                    continue;
                byId[p.Id] = new PersonaProfile
                {
                    PersonaId = p.Id,
                    DisplayName = string.IsNullOrWhiteSpace(p.DisplayName) ? p.Id : p.DisplayName,
                    PromptSummary = Clip(p.Instruction, 160),
                };
            }

            string? full = null;
            try { full = Path.GetFullPath(_directory); } catch { }
            if (full is not null && Directory.Exists(full))
            {
                foreach (var path in SafeEnumerate(full))
                {
                    var file = Path.GetFileName(path);
                    if (file.EndsWith(SidecarSuffix, StringComparison.OrdinalIgnoreCase))
                        continue;
                    try
                    {
                        switch (Path.GetExtension(path).ToLowerInvariant())
                        {
                            case ".txt":
                            {
                                var id = Path.GetFileNameWithoutExtension(path);
                                if (_tombstones?.IsDeleted(id) == true) break;
                                byId[id] = (byId.TryGetValue(id, out var ex)
                                        ? ex
                                        : new PersonaProfile { PersonaId = id, DisplayName = id })
                                    with { SourceFileName = file, IsLegacy = true };
                                break;
                            }
                            case ".json":
                            {
                                if (new FileInfo(path).Length > MaxFileBytes) break;
                                var text = File.ReadAllText(path);
                                var dto = JsonSerializer.Deserialize<PersonaFileDto>(text, Json);
                                if (dto is null || string.IsNullOrWhiteSpace(dto.Id)) break;
                                if (_tombstones?.IsDeleted(dto.Id) == true) break;

                                var issues = IssuesFor(fileIssues, dto.Id!);

                                var secretFree = string.Equals(SecretRedactor.Redact(text), text, StringComparison.Ordinal);
                                if (!secretFree)
                                    issues.Errors.Add(new("E_SECRET", "Persona file contains secret-like content (keys/tokens); capability profile rejected."));

                                if (dto.LoraAdapterPath?.Contains("..", StringComparison.Ordinal) == true)
                                    issues.Warnings.Add(new("W_PATH_TRAVERSAL", "loraAdapterPath contains '..' — review this persona file."));

                                var hasCaps = secretFree && dto.Capabilities is not null;
                                var baseProfile = byId.TryGetValue(dto.Id!, out var ex)
                                    ? ex
                                    : new PersonaProfile { PersonaId = dto.Id!, DisplayName = dto.DisplayName ?? dto.Id! };
                                byId[dto.Id!] = baseProfile with
                                {
                                    DisplayName = string.IsNullOrWhiteSpace(dto.DisplayName) ? baseProfile.DisplayName : dto.DisplayName!,
                                    SourceFileName = file,
                                    PromptSummary = string.IsNullOrWhiteSpace(dto.Instruction) ? baseProfile.PromptSummary : Clip(dto.Instruction, 160),
                                    SchemaVersion = hasCaps ? PersonaSchema.CurrentPersonaSchemaVersion : PersonaSchema.LegacyPersonaSchemaVersion,
                                    IsLegacy = !hasCaps,
                                    Capabilities = hasCaps ? dto.Capabilities! : baseProfile.Capabilities,
                                };
                                break;
                            }
                        }
                    }
                    catch {                                                                      }
                }

                foreach (var path in SafeEnumerate(full))
                {
                    var file = Path.GetFileName(path);
                    if (!file.EndsWith(SidecarSuffix, StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        if (new FileInfo(path).Length > MaxFileBytes) continue;
                        var id = file[..^SidecarSuffix.Length];
                        if (_tombstones?.IsDeleted(id) == true) continue;
                        var text = File.ReadAllText(path);
                        if (!string.Equals(SecretRedactor.Redact(text), text, StringComparison.Ordinal))
                        {
                            IssuesFor(fileIssues, id).Errors.Add(new("E_SECRET", "Capability sidecar contains secret-like content; rejected."));
                            continue;
                        }
                        var caps = JsonSerializer.Deserialize<PersonaCapabilityProfile>(text, Json);
                        if (caps is null) continue;
                        if (byId.TryGetValue(id, out var existing))
                            byId[id] = existing with
                            {
                                Capabilities = caps,
                                IsLegacy = false,
                                SchemaVersion = PersonaSchema.CurrentPersonaSchemaVersion,
                            };
                    }
                    catch {                                }
                }
            }

            _fileIssues = fileIssues;

            var validated = new List<PersonaProfile>(byId.Count);
            foreach (var profile in byId.Values.OrderBy(p => p.PersonaId, StringComparer.OrdinalIgnoreCase))
            {
                var (normalized, result) = ValidateAndNormalize(profile);
                validated.Add(normalized with { Validation = result });
                events.Add(new PersonaLoadedEvent(profile.PersonaId, normalized.IsLegacy, normalized.SchemaVersion));
                if (result.Ok)
                    events.Add(new PersonaValidatedEvent(profile.PersonaId, result.Warnings.Count, result.Errors.Count, result.HighRiskRequests.Count));
                else
                    events.Add(new PersonaValidationFailedEvent(profile.PersonaId, Clip(result.Errors.FirstOrDefault()?.Message ?? "invalid", 120)));
            }

            _profiles = validated;
            RebuildGate();
        }

        foreach (var evt in events) Publish(evt);
        SafeChanged();
    }

    private static FileIssues IssuesFor(Dictionary<string, FileIssues> map, string personaId)
    {
        if (!map.TryGetValue(personaId, out var issues))
            map[personaId] = issues = FileIssues.New();
        return issues;
    }

    private static IEnumerable<string> SafeEnumerate(string directory)
    {
        try { return Directory.EnumerateFiles(directory).OrderBy(path => string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase)).ToList(); }
        catch { return Array.Empty<string>(); }
    }


    public PersonaProfileValidationResult Validate(string personaId)
    {
        var profile = Get(personaId);
        if (profile is null)
            return new PersonaProfileValidationResult
            {
                PersonaId = personaId ?? "", Ok = false,
                Errors = new[] { new PersonaCapabilityIssue("E_UNKNOWN_PERSONA", "No persona with this id is loaded.") },
            };
        return ValidateAndNormalize(profile).Result;
    }

    private (PersonaProfile Profile, PersonaProfileValidationResult Result) ValidateAndNormalize(PersonaProfile profile)
    {
        var errors = new List<PersonaCapabilityIssue>();
        var warnings = new List<PersonaCapabilityIssue>();
        var highRisk = new List<string>();

        lock (_fileIssues)
        {
            if (_fileIssues.TryGetValue(profile.PersonaId, out var fileIssues))
            {
                errors.AddRange(fileIssues.Errors);
                warnings.AddRange(fileIssues.Warnings);
            }
        }

        var caps = profile.Capabilities ?? PersonaCapabilityProfile.Default;

        if (caps.SchemaVersion <= 0) caps = caps with { SchemaVersion = PersonaSchema.CurrentCapabilitySchemaVersion };
        else if (caps.SchemaVersion > PersonaSchema.CurrentCapabilitySchemaVersion)
            warnings.Add(new("W_SCHEMA_NEWER", $"Capability schema v{caps.SchemaVersion} is newer than supported v{PersonaSchema.CurrentCapabilitySchemaVersion}; loaded best-effort."));

        var toolPolicy = caps.ToolPolicy ?? PersonaToolPolicy.Unrestricted;
        caps = caps with
        {
            ToolPolicy = new PersonaToolPolicy
            {
                AllowedTools = CleanNames(toolPolicy.AllowedTools, "allowedTools", warnings),
                DeniedTools = CleanNames(toolPolicy.DeniedTools, "deniedTools", warnings),
            },
            AllowedConnectors = CleanNames(caps.AllowedConnectors, "allowedConnectors", warnings),
            DeniedConnectors = CleanNames(caps.DeniedConnectors, "deniedConnectors", warnings),
            AllowedSkills = CleanNames(caps.AllowedSkills, "allowedSkills", warnings),
            DeniedSkills = CleanNames(caps.DeniedSkills, "deniedSkills", warnings),
            AllowedPlugins = CleanNames(caps.AllowedPlugins, "allowedPlugins", warnings),
            VoiceProfile = (caps.VoiceProfile ?? PersonaVoiceProfile.Default).Normalized(),
            AnimationMap = NormalizeAnimationMap(caps.AnimationMap ?? PersonaAnimationMap.Empty, warnings),
            MemoryPolicy = NormalizeMemoryPolicy(caps.MemoryPolicy ?? PersonaMemoryPolicy.Default, warnings),
            ModelPreferences = caps.ModelPreferences ?? PersonaModelPreferences.Default,
            UiPreferences = caps.UiPreferences ?? PersonaUiPreferences.Default,
        };

        var validCategories = new List<string>();
        foreach (var c in caps.RequiredPermissionCategories ?? Array.Empty<string>())
        {
            if (Enum.TryParse<ToolPermissionCategory>(c?.Trim(), ignoreCase: true, out var parsed) && parsed != ToolPermissionCategory.Unknown)
            {
                if (!validCategories.Contains(parsed.ToString())) validCategories.Add(parsed.ToString());
                if (HighRiskCategories.Contains(parsed.ToString()))
                    highRisk.Add($"permission:{parsed}");
            }
            else
                warnings.Add(new("W_BAD_CATEGORY", $"Unknown permission category '{Clip(SecretRedactor.Redact(c), 40)}' was ignored."));
        }
        caps = caps with { RequiredPermissionCategories = validCategories };

        WarnUnknown(caps.ToolPolicy.AllowedTools, SafeNames(_availableTools), "W_UNKNOWN_TOOL", "tool", warnings);
        WarnUnknown(caps.AllowedSkills, SafeNames(_availableSkills), "W_UNKNOWN_SKILL", "skill", warnings);
        WarnUnknown(caps.AllowedConnectors, SafeNames(_availableConnectors), "W_UNKNOWN_CONNECTOR", "connector", warnings);

        foreach (var t in caps.ToolPolicy.AllowedTools)
            if (HighRiskToolHints.Any(h => t.Contains(h, StringComparison.OrdinalIgnoreCase)))
                highRisk.Add($"tool:{t}");
        if (caps.MemoryPolicy.Sensitivity == PersonaMemorySensitivity.IncludeSensitive)
        {
            highRisk.Add("memory:include-sensitive");
            warnings.Add(new("W_SENSITIVE_MEMORY", "Persona requests sensitivity-flagged memories; this requires explicit approval and is not honored by default."));
        }
        if (highRisk.Count > 0)
            warnings.Add(new("W_HIGH_RISK", $"{highRisk.Count} high-risk capability request(s) — persona profiles never grant these; runtime approval is still required."));

        var ok = errors.Count == 0;
        var result = new PersonaProfileValidationResult
        {
            PersonaId = profile.PersonaId,
            Ok = ok,
            IsLegacy = profile.IsLegacy,
            SchemaVersion = profile.SchemaVersion,
            Errors = errors,
            Warnings = warnings,
            HighRiskRequests = highRisk.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        };

        var normalized = ok
            ? profile with { Capabilities = caps }
            : profile with { Capabilities = PersonaCapabilityProfile.Default, IsLegacy = true };
        return (normalized, result);
    }

    private static IReadOnlyList<string> CleanNames(IReadOnlyList<string>? raw, string field, List<PersonaCapabilityIssue> warnings)
    {
        if (raw is null || raw.Count == 0) return Array.Empty<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (var entry in raw)
        {
            if (list.Count >= MaxListEntries)
            {
                warnings.Add(new("W_LIST_TRUNCATED", $"{field}: more than {MaxListEntries} entries; extras ignored."));
                break;
            }
            var s = entry?.Trim();
            if (string.IsNullOrEmpty(s)) continue;

            var pathLike = s.Length > 128
                || s.Contains("..", StringComparison.Ordinal)
                || s.Contains('/') || s.Contains('\\')
                || s.Any(char.IsControl);
            if (pathLike)
            {
                warnings.Add(new("W_BAD_NAME", $"{field}: a path-like or oversized entry was dropped."));
                continue;
            }
            if (seen.Add(s)) list.Add(s);
        }
        return list;
    }

    private static PersonaAnimationMap NormalizeAnimationMap(PersonaAnimationMap map, List<PersonaCapabilityIssue> warnings)
    {
        static Dictionary<string, string> CleanMap(IReadOnlyDictionary<string, string>? source, string field, List<PersonaCapabilityIssue> warnings)
        {
            var clean = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (source is null) return clean;
            foreach (var kv in source)
            {
                if (clean.Count >= MaxListEntries)
                {
                    warnings.Add(new("W_LIST_TRUNCATED", $"{field}: more than {MaxListEntries} entries; extras ignored."));
                    break;
                }
                var key = PersonaAnimationMap.NormalizeName(kv.Key);
                var value = PersonaAnimationMap.NormalizeName(kv.Value);
                if (key is null || value is null)
                {
                    warnings.Add(new("W_BAD_ANIMATION", $"{field}: an invalid trigger/animation name was dropped (names are [a-z0-9_.-], no paths)."));
                    continue;
                }
                clean[key] = value;
            }
            return clean;
        }

        var triggers = CleanMap(map.Triggers, "animationMap.triggers", warnings);
        var emotions = CleanMap(map.EmotionAnimations, "animationMap.emotionAnimations", warnings);
        return triggers.Count == 0 && emotions.Count == 0
            ? PersonaAnimationMap.Empty
            : new PersonaAnimationMap { Triggers = triggers, EmotionAnimations = emotions };
    }

    private static PersonaMemoryPolicy NormalizeMemoryPolicy(PersonaMemoryPolicy policy, List<PersonaCapabilityIssue> warnings)
    {
        var layers = (policy.PreferredLayers ?? PersonaMemoryPolicy.AllLayers)
            .Where(l => Enum.IsDefined(l)).Distinct().ToList();
        if (layers.Count == 0)
        {
            warnings.Add(new("W_EMPTY_LAYERS", "memoryPolicy.preferredLayers was empty/invalid; defaulted to all layers."));
            layers = PersonaMemoryPolicy.AllLayers.ToList();
        }
        return policy with { PreferredLayers = layers };
    }

    private static void WarnUnknown(IReadOnlyList<string> requested, HashSet<string>? available, string code, string kind, List<PersonaCapabilityIssue> warnings)
    {
        if (available is null || available.Count == 0) return;
        foreach (var name in requested)
            if (!available.Contains(name))
                warnings.Add(new(code, $"Referenced {kind} '{Clip(name, 48)}' is not currently available."));
    }

    private static HashSet<string>? SafeNames(Func<IEnumerable<string>>? provider)
    {
        if (provider is null) return null;
        try { return new HashSet<string>(provider().Where(n => !string.IsNullOrWhiteSpace(n)), StringComparer.OrdinalIgnoreCase); }
        catch { return null; }
    }


    public PersonaEffectiveCapabilities? GetEffectivePersonaCapabilities(string personaId, PersonaCapabilityContext? context = null)
    {
        var profile = Get(personaId);
        if (profile is null) return null;
        var caps = profile.Capabilities;

        var tools = context?.AvailableTools is { } t ? new HashSet<string>(t, StringComparer.OrdinalIgnoreCase) : SafeNames(_availableTools);
        var skills = context?.AvailableSkills is { } s ? new HashSet<string>(s, StringComparer.OrdinalIgnoreCase) : SafeNames(_availableSkills);
        var connectors = context?.AvailableConnectors is { } c ? new HashSet<string>(c, StringComparer.OrdinalIgnoreCase) : SafeNames(_availableConnectors);

        return new PersonaEffectiveCapabilities
        {
            PersonaId = profile.PersonaId,
            Tools = Decide(tools, caps.ToolPolicy.AllowedTools, caps.ToolPolicy.DeniedTools, "tool"),
            Skills = Decide(skills, caps.AllowedSkills, caps.DeniedSkills, "skill"),
            Connectors = Decide(connectors, caps.AllowedConnectors, caps.DeniedConnectors, "connector"),
            MemoryRead = caps.MemoryPolicy.AllowMemoryRead,
            MemoryWrite = caps.MemoryPolicy.AllowMemoryWrite,
            MemoryLayers = caps.MemoryPolicy.PreferredLayers,
            Notes = new[]
            {
                "Persona policy narrows but never grants: the Tool Permission System remains the runtime authority.",
                "Connector/skill/plugin policy and task policy still apply to everything allowed here.",
                "User-corrected profile facts stay user-owned; persona memory policy never hides them.",
                "High-risk capabilities always require explicit approval at runtime.",
            },
        };
    }

    private static IReadOnlyList<PersonaCapabilityDecision> Decide(
        HashSet<string>? available, IReadOnlyList<string> allowed, IReadOnlyList<string> denied, string kind)
    {
        var decisions = new List<PersonaCapabilityDecision>();
        var deniedSet = new HashSet<string>(denied, StringComparer.OrdinalIgnoreCase);
        var allowedSet = new HashSet<string>(allowed, StringComparer.OrdinalIgnoreCase);
        var restricted = allowedSet.Count > 0;

        var universe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (available is not null) universe.UnionWith(available);
        universe.UnionWith(allowedSet);
        universe.UnionWith(deniedSet);

        foreach (var name in universe.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            var isAvailable = available?.Contains(name) ?? true;
            if (deniedSet.Contains(name))
                decisions.Add(new(name, false, "persona denies it"));
            else if (restricted && !allowedSet.Contains(name))
                decisions.Add(new(name, false, "not in the persona allow list"));
            else if (!isAvailable)
                decisions.Add(new(name, false, $"referenced by persona but the {kind} is not available"));
            else
                decisions.Add(new(name, true, restricted
                    ? "persona allows it; runtime permission policy still applies"
                    : "no persona restriction; runtime permission policy still applies"));
        }
        return decisions;
    }


    public bool IsToolAllowedForActivePersona(string toolName)
    {
        try
        {
            var gate = _gate;
            if (!gate.Restricted || string.IsNullOrEmpty(toolName)) return true;
            if (gate.Deny.Contains(toolName)) return false;
            return gate.Allow.Count == 0 || gate.Allow.Contains(toolName);
        }
        catch { return true; }
    }

    private void RebuildGate()
    {
        var policy = ActiveProfile?.Capabilities.ToolPolicy;
        _gate = policy is null || !policy.HasRestrictions
            ? ToolGate.Open
            : new ToolGate(true,
                new HashSet<string>(policy.AllowedTools, StringComparer.OrdinalIgnoreCase),
                new HashSet<string>(policy.DeniedTools, StringComparer.OrdinalIgnoreCase));
    }


    public bool SaveCapabilities(string personaId, PersonaCapabilityProfile capabilities, out string? error)
    {
        error = null;
        var profile = Get(personaId);
        if (profile is null) { error = "Unknown persona id."; return false; }

        var safeId = SafeFileId(personaId);
        if (safeId is null) { error = "Persona id is not file-safe (letters/digits/_/- only)."; return false; }

        var (candidate, result) = ValidateAndNormalize(profile with
        {
            Capabilities = capabilities ?? PersonaCapabilityProfile.Default,
            IsLegacy = false,
            SchemaVersion = PersonaSchema.CurrentPersonaSchemaVersion,
        });
        if (!result.Ok)
        {
            error = result.Errors.FirstOrDefault()?.Message ?? "Capability profile is invalid.";
            Publish(new PersonaValidationFailedEvent(personaId, Clip(error, 120)));
            return false;
        }

        try
        {
            var dir = Path.GetFullPath(_directory);
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, safeId + SidecarSuffix);

            var previous = File.Exists(path) ? File.ReadAllText(path) : null;
            _checkpoints?.Create(new CheckpointRequest
            {
                Scope = CheckpointScope.Settings,
                Kind = CheckpointKind.Other,
                Target = CheckpointTarget.For("persona-capabilities", $"Persona '{personaId}' capability profile", safeId),
                Source = "Persona",
                Description = $"Before capability change for persona '{personaId}'",
                PayloadSizeBytes = previous?.Length ?? 0,
                Rollback = _ =>
                {
                    try
                    {
                        if (previous is null) File.Delete(path); else File.WriteAllText(path, previous);
                        Reload();
                        return Task.FromResult(RollbackResult.Ok("Persona capability profile restored."));
                    }
                    catch (Exception ex)
                    {
                        return Task.FromResult(RollbackResult.Fail("Restore failed.", Clip(SecretRedactor.Redact(ex.Message), 160)));
                    }
                },
            });

            File.WriteAllText(path, JsonSerializer.Serialize(candidate.Capabilities, JsonIndented));

            lock (_lock)
            {
                var list = _profiles.ToList();
                var idx = list.FindIndex(p => string.Equals(p.PersonaId, personaId, StringComparison.OrdinalIgnoreCase));
                var updated = candidate with { Validation = result };
                if (idx >= 0) list[idx] = updated; else list.Add(updated);
                _profiles = list;
                RebuildGate();
            }

            Publish(new PersonaCapabilityChangedEvent(personaId));
            SafeChanged();
            return true;
        }
        catch (Exception ex)
        {
            error = Clip(SecretRedactor.Redact(ex.Message), 200);
            return false;
        }
    }

    public string? ExportPersonaJson(string personaId, bool createArtifact = false)
    {
        var profile = Get(personaId);
        if (profile is null) return null;
        var persona = _persona.All.FirstOrDefault(p => string.Equals(p.Id, personaId, StringComparison.OrdinalIgnoreCase));

        var dto = new PersonaFileDto
        {
            SchemaVersion = PersonaSchema.CurrentPersonaSchemaVersion,
            Id = profile.PersonaId,
            DisplayName = profile.DisplayName,
            Instruction = persona?.Instruction ?? "",
            TalkingStyle = persona?.TalkingStyle,
            Constraints = persona?.Constraints,
            LoraId = persona?.LoraId,
            Capabilities = profile.Capabilities,
        };

        var json = SecretRedactor.Redact(JsonSerializer.Serialize(dto, JsonIndented));

        if (createArtifact)
        {
            try
            {
                _artifacts?.CreateText(ArtifactKind.Json, $"Persona export: {profile.PersonaId}", json,
                    new ArtifactSource(ArtifactSourceType.Manual, profile.PersonaId),
                    description: "Persona capability profile export", tags: new[] { "persona", "export" });
            }
            catch {                                                  }
        }
        return json;
    }

    public PersonaProfileValidationResult ImportPersonaJson(string json)
    {
        static PersonaProfileValidationResult Fail(string id, string code, string message) => new()
        {
            PersonaId = id, Ok = false,
            Errors = new[] { new PersonaCapabilityIssue(code, message) },
        };

        if (string.IsNullOrWhiteSpace(json)) return Fail("", "E_EMPTY", "No JSON provided.");
        if (json.Length > MaxFileBytes) return Fail("", "E_TOO_LARGE", $"Persona JSON exceeds {MaxFileBytes / 1024} KB.");

        if (!string.Equals(SecretRedactor.Redact(json), json, StringComparison.Ordinal))
            return Fail("", "E_SECRET", "The persona JSON contains secret-like content (keys/tokens); remove it and retry.");

        PersonaFileDto? dto;
        try { dto = JsonSerializer.Deserialize<PersonaFileDto>(json, Json); }
        catch (Exception ex) { return Fail("", "E_PARSE", $"Invalid JSON: {Clip(SecretRedactor.Redact(ex.Message), 140)}"); }
        if (dto is null || string.IsNullOrWhiteSpace(dto.Id)) return Fail("", "E_NO_ID", "'id' is required.");
        if (string.IsNullOrWhiteSpace(dto.Instruction)) return Fail(dto.Id ?? "", "E_NO_INSTRUCTION", "'instruction' (the system prompt) is required.");

        var safeId = SafeFileId(dto.Id!);
        if (safeId is null) return Fail(dto.Id!, "E_BAD_ID", "Persona id must be file-safe (letters/digits/_/-, no paths).");

        var (candidate, result) = ValidateAndNormalize(new PersonaProfile
        {
            PersonaId = dto.Id!,
            DisplayName = string.IsNullOrWhiteSpace(dto.DisplayName) ? dto.Id! : dto.DisplayName!,
            PromptSummary = Clip(dto.Instruction, 160),
            SourceFileName = safeId + ".json",
            IsLegacy = dto.Capabilities is null,
            SchemaVersion = dto.Capabilities is null ? PersonaSchema.LegacyPersonaSchemaVersion : PersonaSchema.CurrentPersonaSchemaVersion,
            Capabilities = dto.Capabilities ?? PersonaCapabilityProfile.Default,
        });
        if (!result.Ok)
        {
            Publish(new PersonaValidationFailedEvent(dto.Id!, Clip(result.Errors.FirstOrDefault()?.Message ?? "invalid", 120)));
            return result;
        }

        try
        {
            var dir = Path.GetFullPath(_directory);
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, safeId + ".json");
            File.WriteAllText(path, JsonSerializer.Serialize(dto with { SchemaVersion = candidate.SchemaVersion }, JsonIndented));
            if (_tombstones is not null
                && !_tombstones.TryClearDeleted(dto.Id!, out var tombstoneError))
            {
                throw new IOException(tombstoneError ?? "Persona deletion marker could not be cleared.");
            }

            _persona.Register(new Persona
            {
                Id = dto.Id!,
                DisplayName = candidate.DisplayName,
                Instruction = dto.Instruction!,
                TalkingStyle = dto.TalkingStyle,
                Constraints = dto.Constraints ?? Array.Empty<string>(),
                LoraId = dto.LoraId,
            });

            lock (_lock)
            {
                var list = _profiles.Where(p => !string.Equals(p.PersonaId, dto.Id, StringComparison.OrdinalIgnoreCase)).ToList();
                list.Add(candidate with { Validation = result });
                _profiles = list.OrderBy(p => p.PersonaId, StringComparer.OrdinalIgnoreCase).ToList();
                RebuildGate();
            }

            Publish(new PersonaLoadedEvent(dto.Id!, candidate.IsLegacy, candidate.SchemaVersion));
            Publish(new PersonaValidatedEvent(dto.Id!, result.Warnings.Count, result.Errors.Count, result.HighRiskRequests.Count));
            SafeChanged();
            return result;
        }
        catch (Exception ex)
        {
            return Fail(dto.Id!, "E_WRITE", Clip(SecretRedactor.Redact(ex.Message), 160));
        }
    }


    private static string? SafeFileId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var s = id.Trim();
        if (s.Length > 64) return null;
        foreach (var c in s)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) return null;
        return s;
    }

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "Persona" }); } catch {                              }
    }

    private void SafeChanged()
    {
        try { Changed?.Invoke(); } catch {                                                    }
    }

    private static string Clip(string? s, int max) =>
        string.IsNullOrEmpty(s) ? "" : (s!.Length <= max ? s : s[..max] + "…");

    private sealed record PersonaFileDto
    {
        public int? SchemaVersion { get; init; }
        public string? Id { get; init; }
        public string? DisplayName { get; init; }
        public string? Instruction { get; init; }
        public string? TalkingStyle { get; init; }
        public IReadOnlyList<string>? Constraints { get; init; }
        public string? LoraId { get; init; }
        public string? LoraAdapterPath { get; init; }
        public float? LoraScale { get; init; }
        public PersonaCapabilityProfile? Capabilities { get; init; }
    }
}
