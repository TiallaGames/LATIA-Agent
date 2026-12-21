
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Agents;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Checkpoints;
using LLATIA.Core.Events;

namespace LLATIA.Core.Persona;

public sealed class PersonaBundleService : IPersonaBundleService
{
    private const int MaxFileBytes = 256 * 1024;
    private const int MaxListEntries = 32;
    private const int MaxPromptFragments = 8;
    private const int MaxPromptChars = 500;
    private const string BundleSuffix = ".bundle.json";

    private static readonly JsonSerializerOptions Json = CreateJson(false);
    private static readonly JsonSerializerOptions JsonIndented = CreateJson(true);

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
    private readonly IPersonaProfileService? _profiles;
    private readonly LoraWrapper? _lora;
    private readonly IDomainEventBus? _bus;
    private readonly ICheckpointService? _checkpoints;
    private readonly IArtifactStore? _artifacts;
    private readonly Func<IEnumerable<(string Id, bool Enabled, bool Valid)>>? _skills;
    private readonly Func<IEnumerable<(string Id, bool Enabled)>>? _plugins;
    private readonly Func<IEnumerable<(string Id, bool Enabled)>>? _connectors;

    private readonly object _lock = new();
    private volatile IReadOnlyList<PersonaBundle> _bundles = Array.Empty<PersonaBundle>();
    private volatile string? _activePersonaId;
    private volatile IReadOnlyList<string> _preferredSkills = Array.Empty<string>();

    public event Action? Changed;

    public PersonaBundleService(
        IPersonaService persona,
        string personaDirectory,
        IPersonaProfileService? profiles = null,
        LoraWrapper? lora = null,
        IDomainEventBus? bus = null,
        ICheckpointService? checkpoints = null,
        IArtifactStore? artifacts = null,
        Func<IEnumerable<(string Id, bool Enabled, bool Valid)>>? skills = null,
        Func<IEnumerable<(string Id, bool Enabled)>>? plugins = null,
        Func<IEnumerable<(string Id, bool Enabled)>>? connectors = null)
    {
        _persona = persona ?? throw new ArgumentNullException(nameof(persona));
        _directory = string.IsNullOrWhiteSpace(personaDirectory) ? "personas" : personaDirectory;
        _profiles = profiles;
        _lora = lora;
        _bus = bus;
        _checkpoints = checkpoints;
        _artifacts = artifacts;
        _skills = skills;
        _plugins = plugins;
        _connectors = connectors;

        try { Reload(); } catch {                                          }
    }

    public IReadOnlyList<PersonaBundle> Bundles => _bundles;
    public string? ActiveBundlePersonaId => _activePersonaId;
    public IReadOnlyList<string> PreferredSkillIdsForActivePersona => _preferredSkills;

    public PersonaBundle? GetBundle(string personaId) =>
        string.IsNullOrWhiteSpace(personaId)
            ? null
            : _bundles.FirstOrDefault(b => string.Equals(b.PersonaId, personaId, StringComparison.OrdinalIgnoreCase));


    public void Reload()
    {
        var events = new List<DomainEvent>();

        lock (_lock)
        {
            var byId = new Dictionary<string, PersonaBundle>(StringComparer.OrdinalIgnoreCase);
            string? full = null;
            try { full = Path.GetFullPath(_directory); } catch { }

            if (full is not null && Directory.Exists(full))
            {
                foreach (var path in SafeEnumerate(full))
                {
                    var file = Path.GetFileName(path);
                    try
                    {
                        if (file.EndsWith(BundleSuffix, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (!file.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
                        if (new FileInfo(path).Length > MaxFileBytes) continue;

                        var text = File.ReadAllText(path);
                        var dto = JsonSerializer.Deserialize<PersonaWithBundleDto>(text, Json);
                        if (dto?.Id is null || dto.Bundle is null) continue;

                        if (!string.Equals(SecretRedactor.Redact(text), text, StringComparison.Ordinal)) continue;

                        byId[dto.Id] = new PersonaBundle
                        {
                            PersonaId = dto.Id,
                            Source = PersonaBundleSource.InlinePersonaJson,
                            SourceFileName = file,
                            Manifest = dto.Bundle,
                        };
                    }
                    catch {                                          }
                }

                foreach (var path in SafeEnumerate(full))
                {
                    var file = Path.GetFileName(path);
                    if (!file.EndsWith(BundleSuffix, StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        if (new FileInfo(path).Length > MaxFileBytes) continue;
                        var personaId = file[..^BundleSuffix.Length];
                        var text = File.ReadAllText(path);
                        if (!string.Equals(SecretRedactor.Redact(text), text, StringComparison.Ordinal)) continue;
                        var manifest = JsonSerializer.Deserialize<PersonaBundleManifest>(text, Json);
                        if (manifest is null) continue;

                        byId[personaId] = new PersonaBundle
                        {
                            PersonaId = personaId,
                            Source = PersonaBundleSource.ExternalFile,
                            SourceFileName = file,
                            Manifest = manifest,
                        };
                    }
                    catch {                                    }
                }
            }

            var validated = new List<PersonaBundle>(byId.Count);
            foreach (var bundle in byId.Values.OrderBy(b => b.PersonaId, StringComparer.OrdinalIgnoreCase))
            {
                var (normalized, result) = ValidateAndNormalize(bundle);
                validated.Add(normalized with
                {
                    Validation = result,
                    Status = result.Ok ? PersonaBundleStatus.Validated : PersonaBundleStatus.Loaded,
                });
                events.Add(new PersonaBundleValidatedEvent(bundle.PersonaId, result.Warnings.Count, result.Errors.Count, result.Conflicts.Count));
                if (result.Conflicts.Count > 0)
                    events.Add(new PersonaBundleConflictDetectedEvent(bundle.PersonaId, result.Conflicts.Count));
            }

            _bundles = validated;
            RefreshPreferredSkills();
        }

        foreach (var evt in events) Publish(evt);
        SafeChanged();
    }

    private static IEnumerable<string> SafeEnumerate(string directory)
    {
        try { return Directory.EnumerateFiles(directory).ToList(); }
        catch { return Array.Empty<string>(); }
    }


    public PersonaBundleValidationResult Validate(string personaId)
    {
        var bundle = GetBundle(personaId);
        if (bundle is null)
            return new PersonaBundleValidationResult { PersonaId = personaId ?? "" };
        return ValidateAndNormalize(bundle).Result;
    }

    private (PersonaBundle Bundle, PersonaBundleValidationResult Result) ValidateAndNormalize(PersonaBundle bundle)
    {
        var errors = new List<PersonaCapabilityIssue>();
        var warnings = new List<PersonaCapabilityIssue>();
        var highRisk = new List<string>();
        var conflicts = new List<PersonaBundleConflict>();

        var m = bundle.Manifest ?? PersonaBundleManifest.Empty;

        if (m.SchemaVersion > PersonaSchema.CurrentCapabilitySchemaVersion)
            warnings.Add(new("W_SCHEMA_NEWER", $"Bundle schema v{m.SchemaVersion} is newer than supported; loaded best-effort."));

        m = m with
        {
            Skills = CleanNames(m.Skills, "bundle.skills", warnings),
            Plugins = CleanNames(m.Plugins, "bundle.plugins", warnings),
            Connectors = CleanNames(m.Connectors, "bundle.connectors", warnings),
            McpToolsets = CleanNames(m.McpToolsets, "bundle.mcpToolsets", warnings),
            Prompts = CleanPrompts(m.Prompts, warnings),
            UnityAnimationSet = NormalizeIdOrWarn(m.UnityAnimationSet, "bundle.unityAnimationSet", warnings),
            VoiceProfile = NormalizeIdOrWarn(m.VoiceProfile, "bundle.voiceProfile", warnings),
            MemoryPolicy = NormalizeIdOrWarn(m.MemoryPolicy, "bundle.memoryPolicy", warnings),
            ModelRouteProfile = NormalizeIdOrWarn(m.ModelRouteProfile, "bundle.modelRouteProfile", warnings),
            UiProfile = NormalizeIdOrWarn(m.UiProfile, "bundle.uiProfile", warnings),
            LoraScale = m.LoraScale is { } s ? Math.Clamp(float.IsFinite(s) ? s : 1.0f, 0.0f, 4.0f) : null,
        };

        if (!string.IsNullOrWhiteSpace(m.LoraAdapter))
        {
            var lora = m.LoraAdapter!.Trim();
            if (lora.Contains("..", StringComparison.Ordinal))
            {
                errors.Add(new("E_LORA_TRAVERSAL", "bundle.loraAdapter contains '..' — path traversal is blocked."));
                m = m with { LoraAdapter = null };
            }
            else
            {
                try { if (!File.Exists(lora)) warnings.Add(new("W_LORA_MISSING", "bundle.loraAdapter file was not found; the preference is kept but cannot apply.")); }
                catch { warnings.Add(new("W_LORA_MISSING", "bundle.loraAdapter could not be checked.")); }
            }
        }

        var caps = _profiles?.Get(bundle.PersonaId)?.Capabilities;
        var skillSet = SafeTriples(_skills);
        var pluginSet = SafePairs(_plugins);
        var connectorSet = SafePairs(_connectors);

        foreach (var id in m.Skills)
        {
            if (skillSet is not null && !skillSet.ContainsKey(id))
                warnings.Add(new("W_UNKNOWN_SKILL", $"Bundle skill '{Clip(id, 48)}' is not installed."));
            if (caps?.DeniedSkills.Contains(id, StringComparer.OrdinalIgnoreCase) == true)
                conflicts.Add(new(PersonaBundleRefKind.Skill, id, "capabilityProfile.deniedSkills", "the persona capability profile denies this skill"));
        }
        foreach (var id in m.Plugins)
        {
            if (pluginSet is not null && !pluginSet.ContainsKey(id))
                warnings.Add(new("W_UNKNOWN_PLUGIN", $"Bundle plugin '{Clip(id, 48)}' is not installed."));
            else if (pluginSet is not null && !pluginSet[id])
                warnings.Add(new("W_PLUGIN_DISABLED", $"Bundle plugin '{Clip(id, 48)}' is installed but DISABLED — enable it explicitly in Agent Plugins if safe."));
        }
        foreach (var id in m.Connectors.Concat(m.McpToolsets))
        {
            if (connectorSet is not null && !connectorSet.ContainsKey(id))
                warnings.Add(new("W_UNKNOWN_CONNECTOR", $"Bundle connector/toolset '{Clip(id, 48)}' is not configured."));
            else if (connectorSet is not null && !connectorSet[id])
                warnings.Add(new("W_CONNECTOR_DISABLED", $"Bundle connector '{Clip(id, 48)}' is DISABLED — enable it explicitly in Agent Connectors if safe."));
            if (caps?.DeniedConnectors.Contains(id, StringComparer.OrdinalIgnoreCase) == true)
                conflicts.Add(new(PersonaBundleRefKind.Connector, id, "capabilityProfile.deniedConnectors", "the persona capability profile denies this connector"));
            if (id.Contains("mcp", StringComparison.OrdinalIgnoreCase) || id.Contains("browser", StringComparison.OrdinalIgnoreCase))
                highRisk.Add($"connector:{id}");
        }

        if (highRisk.Count > 0)
            warnings.Add(new("W_HIGH_RISK", $"{highRisk.Count} high-risk ref(s) — never auto-enabled; explicit approval via the existing panels is required."));

        var ok = errors.Count == 0;
        var result = new PersonaBundleValidationResult
        {
            PersonaId = bundle.PersonaId,
            Ok = ok,
            Errors = errors,
            Warnings = warnings,
            HighRiskRequests = highRisk.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Conflicts = conflicts,
        };
        return (bundle with { Manifest = ok ? m : PersonaBundleManifest.Empty }, result);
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
            if (s.Length > 128 || s.Contains("..", StringComparison.Ordinal) || s.Contains('/') || s.Contains('\\') || s.Any(char.IsControl))
            {
                warnings.Add(new("W_BAD_NAME", $"{field}: a path-like or oversized entry was dropped."));
                continue;
            }
            if (seen.Add(s)) list.Add(s);
        }
        return list;
    }

    private static IReadOnlyList<string> CleanPrompts(IReadOnlyList<string>? raw, List<PersonaCapabilityIssue> warnings)
    {
        if (raw is null || raw.Count == 0) return Array.Empty<string>();
        var list = new List<string>();
        foreach (var entry in raw)
        {
            if (list.Count >= MaxPromptFragments)
            {
                warnings.Add(new("W_LIST_TRUNCATED", $"bundle.prompts: more than {MaxPromptFragments} fragments; extras ignored."));
                break;
            }
            var s = entry?.Trim();
            if (string.IsNullOrEmpty(s)) continue;
            if (s.Length > MaxPromptChars)
            {
                warnings.Add(new("W_PROMPT_TRUNCATED", $"bundle.prompts: a fragment over {MaxPromptChars} chars was truncated."));
                s = s[..MaxPromptChars];
            }
            list.Add(s);
        }
        return list;
    }

    private static string? NormalizeIdOrWarn(string? raw, string field, List<PersonaCapabilityIssue> warnings)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var normalized = PersonaAnimationMap.NormalizeName(raw);
        if (normalized is null)
            warnings.Add(new("W_BAD_NAME", $"{field}: invalid id (names are [a-z0-9_.-], no paths) — ignored."));
        return normalized;
    }

    private Dictionary<string, bool>? SafePairs(Func<IEnumerable<(string Id, bool Enabled)>>? provider)
    {
        if (provider is null) return null;
        try
        {
            var map = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var (id, enabled) in provider())
                if (!string.IsNullOrWhiteSpace(id)) map[id] = enabled;
            return map;
        }
        catch { return null; }
    }

    private Dictionary<string, (bool Enabled, bool Valid)>? SafeTriples(Func<IEnumerable<(string Id, bool Enabled, bool Valid)>>? provider)
    {
        if (provider is null) return null;
        try
        {
            var map = new Dictionary<string, (bool, bool)>(StringComparer.OrdinalIgnoreCase);
            foreach (var (id, enabled, valid) in provider())
                if (!string.IsNullOrWhiteSpace(id)) map[id] = (enabled, valid);
            return map;
        }
        catch { return null; }
    }


    public PersonaBundleEffective? ComputeEffective(string personaId)
    {
        if (string.IsNullOrWhiteSpace(personaId)) return null;
        var known = _persona.All.Any(p => string.Equals(p.Id, personaId, StringComparison.OrdinalIgnoreCase))
                    || GetBundle(personaId) is not null;
        if (!known) return null;

        var bundle = GetBundle(personaId);
        var decisions = new List<PersonaBundleRefDecision>();
        var caps = _profiles?.Get(personaId)?.Capabilities;

        if (bundle is not null)
        {
            var m = bundle.Manifest;
            var skillSet = SafeTriples(_skills);
            var pluginSet = SafePairs(_plugins);
            var connectorSet = SafePairs(_connectors);

            foreach (var id in m.Skills)
                decisions.Add(DecideAvailability(PersonaBundleRefKind.Skill, id,
                    skillSet is null ? (bool?)null : skillSet.TryGetValue(id, out var sk) ? sk.Enabled && sk.Valid : null,
                    deniedByProfile: caps?.DeniedSkills.Contains(id, StringComparer.OrdinalIgnoreCase) == true,
                    allowList: caps?.AllowedSkills));

            foreach (var id in m.Plugins)
                decisions.Add(DecideAvailability(PersonaBundleRefKind.Plugin, id,
                    pluginSet is null ? (bool?)null : pluginSet.TryGetValue(id, out var pl) ? pl : null,
                    deniedByProfile: false, allowList: null));

            foreach (var id in m.Connectors)
                decisions.Add(DecideConnector(PersonaBundleRefKind.Connector, id, connectorSet, caps));
            foreach (var id in m.McpToolsets)
                decisions.Add(DecideConnector(PersonaBundleRefKind.McpToolset, id, connectorSet, caps));

            for (var i = 0; i < m.Prompts.Count; i++)
                decisions.Add(new(PersonaBundleRefKind.Prompt, $"fragment-{i + 1}", PersonaBundleRefState.Preferred,
                    "declared prompt fragment (display-only in v1; not yet injected into prompt composition)"));

            if (!string.IsNullOrWhiteSpace(m.LoraAdapter))
            {
                bool exists;
                try { exists = File.Exists(m.LoraAdapter); } catch { exists = false; }
                decisions.Add(new(PersonaBundleRefKind.LoraAdapter, Path.GetFileName(m.LoraAdapter!),
                    exists ? PersonaBundleRefState.Preferred : PersonaBundleRefState.Missing,
                    exists ? "adapter preference; applied via the existing LoRA mapping + persona hot-swap"
                           : "adapter file not found"));
            }
            AddIdPreference(decisions, PersonaBundleRefKind.VoiceProfile, m.VoiceProfile, "voice profile id (fields validated; no TTS pipeline yet)");
            AddIdPreference(decisions, PersonaBundleRefKind.MemoryPolicy, m.MemoryPolicy, "memory policy id (merges with the capability profile policy)");
            AddIdPreference(decisions, PersonaBundleRefKind.ModelRouteProfile, m.ModelRouteProfile, "route profile suggestion (the Model Router still obeys capability + local/cloud policy)");
            AddIdPreference(decisions, PersonaBundleRefKind.UiProfile, m.UiProfile, "UI profile hint (user settings win)");
        }

        return new PersonaBundleEffective
        {
            PersonaId = personaId,
            Decisions = decisions,
            Notes = new[]
            {
                "A bundle requests — it never grants: the Tool Permission System and connector/plugin policy gate everything at runtime.",
                "Disabled or high-risk refs are NEVER auto-enabled; approve them explicitly in the Agent Plugins / Agent Connectors panels.",
                "User-owned memory/profile facts remain global; bundle memory policy never hides them.",
                bundle is null ? "This persona declares no bundle — behavior is identical to before." : $"Bundle source: {bundle.Source} ({bundle.SourceFileName}).",
            },
        };
    }

    private static PersonaBundleRefDecision DecideAvailability(PersonaBundleRefKind kind, string id, bool? enabledOrNull,
        bool deniedByProfile, IReadOnlyList<string>? allowList)
    {
        if (deniedByProfile)
            return new(kind, id, PersonaBundleRefState.Blocked, "denied by the persona capability profile");
        if (allowList is { Count: > 0 } && !allowList.Contains(id, StringComparer.OrdinalIgnoreCase))
            return new(kind, id, PersonaBundleRefState.Blocked, "not in the persona capability allow list");
        return enabledOrNull switch
        {
            null => new(kind, id, PersonaBundleRefState.Missing, "not installed / not found"),
            false => new(kind, id, PersonaBundleRefState.Disabled, "installed but disabled — enable explicitly if safe"),
            true => new(kind, id, PersonaBundleRefState.Enabled, "available; runtime permission policy still applies"),
        };
    }

    private static PersonaBundleRefDecision DecideConnector(PersonaBundleRefKind kind, string id,
        Dictionary<string, bool>? connectors, PersonaCapabilityProfile? caps)
    {
        if (caps?.DeniedConnectors.Contains(id, StringComparer.OrdinalIgnoreCase) == true)
            return new(kind, id, PersonaBundleRefState.Blocked, "denied by the persona capability profile");
        var highRisk = id.Contains("mcp", StringComparison.OrdinalIgnoreCase) || id.Contains("browser", StringComparison.OrdinalIgnoreCase);
        if (connectors is null || !connectors.TryGetValue(id, out var enabled))
            return new(kind, id, PersonaBundleRefState.Missing, "not configured");
        if (!enabled)
            return new(kind, id, highRisk ? PersonaBundleRefState.PendingApproval : PersonaBundleRefState.Disabled,
                highRisk ? "disabled HIGH-RISK connector — requires explicit approval in Agent Connectors"
                         : "disabled — enable explicitly if safe");
        return new(kind, id, PersonaBundleRefState.Enabled, "configured + enabled; connector policy still applies");
    }

    private static void AddIdPreference(List<PersonaBundleRefDecision> decisions, PersonaBundleRefKind kind, string? id, string reason)
    {
        if (!string.IsNullOrWhiteSpace(id))
            decisions.Add(new(kind, id!, PersonaBundleRefState.Preferred, reason));
    }


    public async Task<PersonaBundleActivationResult> ActivateAsync(string personaId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(personaId))
            return PersonaBundleActivationResult.Fail(personaId ?? "", "Persona id is required.");

        var validation = Validate(personaId);
        if (!validation.Ok)
        {
            var reason = validation.Errors.FirstOrDefault()?.Message ?? "Bundle validation failed.";
            Publish(new PersonaBundleActivationFailedEvent(personaId, Clip(reason, 120), RolledBack: false));
            return PersonaBundleActivationResult.Fail(personaId, reason);
        }

        var previousPersonaId = _persona.Active?.Id;
        var previousBundleId = _activePersonaId;

        string? checkpointId = null;
        try
        {
            var record = _checkpoints?.Create(new CheckpointRequest
            {
                Scope = CheckpointScope.Settings,
                Kind = CheckpointKind.Other,
                Target = CheckpointTarget.For("persona-bundle", $"Activate bundle for persona '{personaId}'", personaId),
                Source = "Persona",
                Description = $"Before persona bundle activation ('{previousBundleId ?? "none"}' -> '{personaId}')",
                Rollback = _ =>
                {
                    try
                    {
                        RestorePrevious(previousPersonaId, previousBundleId);
                        return Task.FromResult(RollbackResult.Ok("Previous persona/bundle restored."));
                    }
                    catch (Exception ex)
                    {
                        return Task.FromResult(RollbackResult.Fail("Restore failed.", Clip(SecretRedactor.Redact(ex.Message), 160)));
                    }
                },
            });
            checkpointId = record?.Id.ToString();
        }
        catch {                                 }

        try
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();

            if (!string.Equals(_persona.Active?.Id, personaId, StringComparison.OrdinalIgnoreCase) &&
                !_persona.SetActive(personaId))
                throw new InvalidOperationException($"Persona '{personaId}' is not registered.");

            var bundle = GetBundle(personaId);
            var manifest = bundle?.Manifest ?? PersonaBundleManifest.Empty;
            if (_lora is not null && !string.IsNullOrWhiteSpace(manifest.LoraAdapter))
            {
                bool exists;
                try { exists = File.Exists(manifest.LoraAdapter); } catch { exists = false; }
                if (exists) _lora.Map(personaId, manifest.LoraAdapter!, manifest.LoraScale ?? 1.0f);
            }

            PersonaBundleEffective? effective;
            lock (_lock)
            {
                _activePersonaId = personaId;
                RefreshPreferredSkills();
                effective = ComputeEffective(personaId);
                if (bundle is not null)
                {
                    var list = _bundles.ToList();
                    var idx = list.FindIndex(b => string.Equals(b.PersonaId, personaId, StringComparison.OrdinalIgnoreCase));
                    if (idx >= 0) list[idx] = list[idx] with { Status = PersonaBundleStatus.Active };
                    _bundles = list;
                }
            }

            var enabled = effective?.Decisions.Count(d => d.State is PersonaBundleRefState.Enabled or PersonaBundleRefState.Preferred) ?? 0;
            var blocked = effective?.Decisions.Count(d => d.State is PersonaBundleRefState.Blocked or PersonaBundleRefState.PendingApproval or PersonaBundleRefState.Disabled or PersonaBundleRefState.Missing) ?? 0;
            Publish(new PersonaBundleActivatedEvent(personaId, enabled, blocked));
            SafeChanged();
            return PersonaBundleActivationResult.Ok(personaId, effective, checkpointId);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            var rolledBack = false;
            try { RestorePrevious(previousPersonaId, previousBundleId); rolledBack = true; } catch { }
            var reason = Clip(SecretRedactor.Redact(ex.Message), 160);
            Publish(new PersonaBundleActivationFailedEvent(personaId, reason, rolledBack));
            SafeChanged();
            return PersonaBundleActivationResult.Fail(personaId, reason, rolledBack);
        }
    }

    public void Deactivate()
    {
        string? previous;
        lock (_lock)
        {
            previous = _activePersonaId;
            if (previous is null) return;
            _activePersonaId = null;
            RefreshPreferredSkills();
            var list = _bundles.ToList();
            var idx = list.FindIndex(b => string.Equals(b.PersonaId, previous, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) list[idx] = list[idx] with { Status = PersonaBundleStatus.Deactivated };
            _bundles = list;
        }
        Publish(new PersonaBundleDeactivatedEvent(previous!));
        SafeChanged();
    }

    private void RestorePrevious(string? previousPersonaId, string? previousBundleId)
    {
        if (!string.IsNullOrWhiteSpace(previousPersonaId))
            _persona.SetActive(previousPersonaId!);
        lock (_lock)
        {
            _activePersonaId = previousBundleId;
            RefreshPreferredSkills();
        }
        SafeChanged();
    }

    private void RefreshPreferredSkills()
    {
        var active = _activePersonaId;
        if (active is null) { _preferredSkills = Array.Empty<string>(); return; }
        try
        {
            var effective = ComputeEffective(active);
            _preferredSkills = effective is null
                ? Array.Empty<string>()
                : effective.Decisions
                    .Where(d => d.Kind == PersonaBundleRefKind.Skill && d.State == PersonaBundleRefState.Enabled)
                    .Select(d => d.Id).ToList();
        }
        catch { _preferredSkills = Array.Empty<string>(); }
    }


    public string? ExportBundleJson(string personaId, bool createArtifact = false)
    {
        var bundle = GetBundle(personaId);
        if (bundle is null) return null;

        var json = SecretRedactor.Redact(JsonSerializer.Serialize(bundle.Manifest, JsonIndented));
        if (createArtifact)
        {
            try
            {
                _artifacts?.CreateText(ArtifactKind.Json, $"Persona bundle export: {personaId}", json,
                    new ArtifactSource(ArtifactSourceType.Manual, personaId),
                    description: "Persona bundle manifest export", tags: new[] { "persona", "bundle", "export" });
            }
            catch {                                                  }
        }
        return json;
    }

    public PersonaBundleValidationResult ImportBundleJson(string personaId, string json)
    {
        static PersonaBundleValidationResult Fail(string id, string code, string message) => new()
        {
            PersonaId = id, Ok = false,
            Errors = new[] { new PersonaCapabilityIssue(code, message) },
        };

        if (string.IsNullOrWhiteSpace(personaId)) return Fail("", "E_NO_PERSONA", "Select a persona first.");
        if (!_persona.All.Any(p => string.Equals(p.Id, personaId, StringComparison.OrdinalIgnoreCase)))
            return Fail(personaId, "E_UNKNOWN_PERSONA", "No persona with this id is registered.");
        if (string.IsNullOrWhiteSpace(json)) return Fail(personaId, "E_EMPTY", "No JSON provided.");
        if (json.Length > MaxFileBytes) return Fail(personaId, "E_TOO_LARGE", $"Bundle JSON exceeds {MaxFileBytes / 1024} KB.");
        if (!string.Equals(SecretRedactor.Redact(json), json, StringComparison.Ordinal))
            return Fail(personaId, "E_SECRET", "The bundle JSON contains secret-like content (keys/tokens); remove it and retry.");

        var safeId = SafeFileId(personaId);
        if (safeId is null) return Fail(personaId, "E_BAD_ID", "Persona id is not file-safe (letters/digits/_/- only).");

        PersonaBundleManifest? manifest;
        try { manifest = JsonSerializer.Deserialize<PersonaBundleManifest>(json, Json); }
        catch (Exception ex) { return Fail(personaId, "E_PARSE", $"Invalid JSON: {Clip(SecretRedactor.Redact(ex.Message), 140)}"); }
        if (manifest is null) return Fail(personaId, "E_PARSE", "Bundle JSON is empty.");

        var (candidate, result) = ValidateAndNormalize(new PersonaBundle
        {
            PersonaId = personaId,
            Source = PersonaBundleSource.ExternalFile,
            SourceFileName = safeId + BundleSuffix,
            Manifest = manifest,
        });
        if (!result.Ok) return result;

        try
        {
            var dir = Path.GetFullPath(_directory);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, safeId + BundleSuffix),
                JsonSerializer.Serialize(candidate.Manifest, JsonIndented));

            lock (_lock)
            {
                var list = _bundles.Where(b => !string.Equals(b.PersonaId, personaId, StringComparison.OrdinalIgnoreCase)).ToList();
                list.Add(candidate with { Validation = result, Status = PersonaBundleStatus.Validated });
                _bundles = list.OrderBy(b => b.PersonaId, StringComparer.OrdinalIgnoreCase).ToList();
                RefreshPreferredSkills();
            }
            Publish(new PersonaBundleValidatedEvent(personaId, result.Warnings.Count, result.Errors.Count, result.Conflicts.Count));
            SafeChanged();
            return result;
        }
        catch (Exception ex)
        {
            return Fail(personaId, "E_WRITE", Clip(SecretRedactor.Redact(ex.Message), 160));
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

    private sealed record PersonaWithBundleDto
    {
        public string? Id { get; init; }
        public PersonaBundleManifest? Bundle { get; init; }
    }
}
