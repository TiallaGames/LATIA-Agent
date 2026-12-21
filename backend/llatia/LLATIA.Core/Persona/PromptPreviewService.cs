
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using LLATIA.Core.Agents;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Events;
using LLATIA.Core.Tokens;

namespace LLATIA.Core.Persona;

public enum PromptPreviewSource
{
    System = 0, Persona = 1, CapabilityProfile = 2, Bundle = 3, Skills = 4,
    ToolPermissions = 5, MemoryPolicy = 6, ModelRouting = 7, Lora = 8,
    VoiceProfile = 9, SafetyStyle = 10, Settings = 11,
}

public enum PromptDiffCategory
{
    TextChange = 0,
    SafetyChange = 1,
    MemoryBehaviorChange = 2,
    ToolPermissionChange = 3,
    CloudWebBehaviorChange = 4,
    LoraModelRouteChange = 5,
    VoiceOverlayChange = 6,
}

public sealed record PromptPreviewRequest
{
    public string? PersonaId { get; init; }
    public bool IncludeFullPrompt { get; init; }
}

public sealed record PromptPreviewSection(string Id, string Title, string Content, PromptPreviewSource Source)
{
    public int? TokenCount { get; init; }
    public bool IsFullPrompt { get; init; }
}

public sealed record PromptPreviewResult
{
    public required string PersonaId { get; init; }
    public string DisplayName { get; init; } = "";
    public bool IsActivePersona { get; init; }
    public bool IsLegacyPersona { get; init; }
    public IReadOnlyList<PromptPreviewSection> Sections { get; init; } = Array.Empty<PromptPreviewSection>();

    public string Personality { get; init; } = "";
    public string MemoryBehavior { get; init; } = "";
    public string WebToolBehavior { get; init; } = "";
    public string VoiceBehavior { get; init; } = "";
    public string SafetyBehavior { get; init; } = "";

    public string? TemplateKind { get; init; }
    public int? TotalTokens { get; init; }
    public DateTimeOffset GeneratedUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record PromptPreviewDiffItem(PromptDiffCategory Category, string Field, string Before, string After)
{
    public bool IsHighRisk { get; init; }
    public string? RiskReason { get; init; }
}

public sealed record PromptPreviewDiff
{
    public required string FromPersonaId { get; init; }
    public required string ToPersonaId { get; init; }
    public IReadOnlyList<PromptPreviewDiffItem> Items { get; init; } = Array.Empty<PromptPreviewDiffItem>();
    public bool HasHighRisk { get; init; }
    public string Summary { get; init; } = "";
    public DateTimeOffset GeneratedUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record PromptPreviewPolicy
{
    public bool AllowFullPrompt { get; init; } = true;
    public int MaxSectionChars { get; init; } = 4000;
    public int MaxDiffValueChars { get; init; } = 240;

    public PromptPreviewPolicy Normalized() => this with
    {
        MaxSectionChars = Math.Clamp(MaxSectionChars, 400, 32_000),
        MaxDiffValueChars = Math.Clamp(MaxDiffValueChars, 60, 2000),
    };
}

public interface IPromptPreviewService
{
    PromptPreviewPolicy Policy { get; }
    PromptPreviewResult Preview(PromptPreviewRequest request);
    PromptPreviewDiff Diff(string? fromPersonaId, string toPersonaId);
    string? ExportRedacted(PromptPreviewRequest request, bool createArtifact = false);
    event Action? Changed;
}


public sealed record PromptPreviewGeneratedEvent(string PersonaId, int Sections, bool FullPrompt) : DomainEvent
{
    public override string EventName => "PromptPreviewGenerated";
    public override string Summary => $"Prompt preview generated ({PersonaId}; {Sections} section(s){(FullPrompt ? "; full prompt" : "")})";
}

public sealed record PromptDiffGeneratedEvent(string FromPersonaId, string ToPersonaId, int Changes, bool HighRisk) : DomainEvent
{
    public override string EventName => "PromptDiffGenerated";
    public override string Summary => $"Prompt diff generated ({FromPersonaId} → {ToPersonaId}; {Changes} change(s){(HighRisk ? "; HIGH RISK" : "")})";
}

public sealed record PromptChangeRiskDetectedEvent(string ToPersonaId, string Category, string Reason) : DomainEvent
{
    public override string EventName => "PromptChangeRiskDetected";
    public override string Summary => $"⚠ High-risk persona change ({ToPersonaId}; {Category}: {Reason})";
}


public sealed class PromptPreviewService : IPromptPreviewService
{
    private readonly IPersonaService? _personas;
    private readonly IPersonaProfileService? _profiles;
    private readonly IPersonaBundleService? _bundles;
    private readonly ITokenCounter? _tokens;
    private readonly Func<string?>? _templateKind;
    private readonly Func<string?>? _loraStatus;
    private readonly Func<string?>? _routeSummary;
    private readonly IArtifactStore? _artifacts;
    private readonly IDomainEventBus? _bus;

    public PromptPreviewService(
        IPersonaService? personas = null,
        IPersonaProfileService? profiles = null,
        IPersonaBundleService? bundles = null,
        ITokenCounter? tokens = null,
        Func<string?>? templateKindProvider = null,
        Func<string?>? loraStatusProvider = null,
        Func<string?>? routeSummaryProvider = null,
        IArtifactStore? artifacts = null,
        IDomainEventBus? bus = null,
        PromptPreviewPolicy? policy = null)
    {
        _personas = personas;
        _profiles = profiles;
        _bundles = bundles;
        _tokens = tokens;
        _templateKind = templateKindProvider;
        _loraStatus = loraStatusProvider;
        _routeSummary = routeSummaryProvider;
        _artifacts = artifacts;
        _bus = bus;
        Policy = (policy ?? new PromptPreviewPolicy()).Normalized();

        if (_personas is not null) _personas.PersonaChanged += _ => RaiseChanged();
        if (_profiles is not null) _profiles.Changed += RaiseChanged;
        if (_bundles is not null) _bundles.Changed += RaiseChanged;
    }

    public PromptPreviewPolicy Policy { get; }
    public event Action? Changed;
    private void RaiseChanged() { try { Changed?.Invoke(); } catch { } }

    public PromptPreviewResult Preview(PromptPreviewRequest request)
    {
        try
        {
            request ??= new PromptPreviewRequest();
            var personaId = request.PersonaId ?? _personas?.Active?.Id ?? "(none)";
            var persona = FindPersona(personaId);
            var profile = _profiles?.Get(personaId);
            var caps = profile?.Capabilities ?? PersonaCapabilityProfile.Default;
            var isActive = string.Equals(_personas?.Active?.Id, personaId, StringComparison.OrdinalIgnoreCase);

            var sections = new List<PromptPreviewSection>
            {
                Section("persona.header", "Persona", PromptPreviewSource.Persona,
                    persona is null
                        ? $"id: {personaId} · (persona not found in the registry)"
                        : $"id: {persona.Id} · name: {persona.DisplayName} · {(isActive ? "ACTIVE" : "not active")}"
                          + (profile is { IsLegacy: true } ? " · legacy (prompt-only)" : "")
                          + (profile is null ? "" : $" · source: {profile.SourceFileName}")),

                Section("persona.prompt", "Persona prompt (summary)", PromptPreviewSource.Persona,
                    persona is null
                        ? "(unavailable)"
                        : Clip(persona.Instruction, 500)
                          + (persona.Constraints.Count > 0 ? $"\nconstraints: {persona.Constraints.Count} rule(s)" : "")
                          + (string.IsNullOrEmpty(persona.TalkingStyle) ? "" : $"\ntalking style: {Clip(persona.TalkingStyle!, 160)}")),
            };

            if (request.IncludeFullPrompt && Policy.AllowFullPrompt && persona is not null)
                sections.Add(Section("persona.fullprompt", "Full rendered persona prompt", PromptPreviewSource.Persona,
                    ComposePrompt(persona), isFullPrompt: true));

            sections.Add(Section("capabilities", "Capability profile", PromptPreviewSource.CapabilityProfile,
                profile is null ? "(capability service unavailable — Default assumed)" :
                $"tool policy: {(caps.ToolPolicy.HasRestrictions ? $"{caps.ToolPolicy.AllowedTools.Count} allowed / {caps.ToolPolicy.DeniedTools.Count} denied" : "unrestricted")}"
                + $"\nconnectors: {ListOr(caps.AllowedConnectors, "any")} (denied: {ListOr(caps.DeniedConnectors, "none")})"
                + $"\nskills: {ListOr(caps.AllowedSkills, "any")} (denied: {ListOr(caps.DeniedSkills, "none")})"
                + $"\nplugins: {ListOr(caps.AllowedPlugins, "any")}"
                + $"\nrequested permission categories: {ListOr(caps.RequiredPermissionCategories, "none")}"));

            sections.Add(Section("permissions", "Effective capabilities (persona ∩ available; permissions still gate at use time)",
                PromptPreviewSource.ToolPermissions,
                _profiles?.GetEffectivePersonaCapabilities(personaId)?.Summary
                    ?? "(effective-capability computation unavailable)"));

            sections.Add(Section("memory", "Memory policy", PromptPreviewSource.MemoryPolicy,
                $"read: {OnOff(caps.MemoryPolicy.AllowMemoryRead)} · write: {OnOff(caps.MemoryPolicy.AllowMemoryWrite)}"
                + $"\nlayers: {string.Join("+", caps.MemoryPolicy.PreferredLayers)}"
                + $"\nsensitive memories: {(caps.MemoryPolicy.Sensitivity == PersonaMemorySensitivity.IncludeSensitive ? "INCLUDED (high-risk preference)" : "excluded")}"
                + $"\nretrieval visibility: {caps.MemoryPolicy.RagVisibility}"));

            sections.Add(Section("safety", "Safety style", PromptPreviewSource.SafetyStyle, caps.SafetyStyle.ToString()));

            sections.Add(Section("voice", "Voice profile", PromptPreviewSource.VoiceProfile,
                caps.VoiceProfile.Enabled
                    ? $"enabled · voice: {caps.VoiceProfile.VoiceId ?? "(default)"} · style: {caps.VoiceProfile.TtsStyle ?? "(none)"} · rate {caps.VoiceProfile.SpeakingRate:0.0}× · pitch {caps.VoiceProfile.Pitch:+0.0;-0.0;0}"
                    : "voice off"));

            sections.Add(Section("routing", "Model route preferences (suggestions — routing safety rules always win)",
                PromptPreviewSource.ModelRouting,
                (caps.ModelPreferences.HasAny
                    ? $"chat: {caps.ModelPreferences.ChatEndpointId ?? "-"} · planning: {caps.ModelPreferences.PlanningEndpointId ?? "-"} · summarization: {caps.ModelPreferences.SummarizationEndpointId ?? "-"} · emotion: {caps.ModelPreferences.EmotionEndpointId ?? "-"} · voice: {caps.ModelPreferences.VoiceEndpointId ?? "-"}"
                    : "(no per-persona route preferences)")
                + (Safe(_routeSummary) is { Length: > 0 } route ? $"\nactual route now: {route}" : "")));

            sections.Add(Section("lora", "LoRA adapter", PromptPreviewSource.Lora,
                $"persona adapter ref: {persona?.LoraId ?? "(none)"}"
                + (Safe(_loraStatus) is { Length: > 0 } lora ? $"\nstatus: {lora}" : "")));

            var bundle = _bundles?.GetBundle(personaId);
            sections.Add(Section("bundle", "Persona bundle", PromptPreviewSource.Bundle,
                _bundles is null ? "(bundle service unavailable)"
                : bundle is null ? "(no bundle — legacy persona)"
                : $"declared ({bundle.SourceFileName}) · status: {bundle.Status}"
                  + (_bundles.ComputeEffective(personaId) is { } eff ? $"\neffective: {eff.Summary}" : "")));

            if (Safe(_templateKind) is { Length: > 0 } kind)
                sections.Add(Section("template", "Prompt template", PromptPreviewSource.System,
                    $"effective chat template: {kind} (JSON tool-call directives are parsed by the agentic registry; tool catalog is advertised per run)"));

            int? total = null;
            if (_tokens is not null)
            {
                var counted = new List<PromptPreviewSection>(sections.Count);
                var sum = 0;
                foreach (var s in sections)
                {
                    int? n = null;
                    try { n = _tokens.Count(new TokenCountRequest(s.Content)).Count; } catch { }
                    if (n is { } v) sum += v;
                    counted.Add(s with { TokenCount = n });
                }
                sections = counted;
                total = sum;
            }

            var result = new PromptPreviewResult
            {
                PersonaId = personaId,
                DisplayName = persona?.DisplayName ?? personaId,
                IsActivePersona = isActive,
                IsLegacyPersona = profile?.IsLegacy ?? true,
                Sections = sections,
                Personality = persona is null ? "No personality is selected."
                    : Clip($"{persona.DisplayName}: {FirstLine(persona.Instruction)}", 200),
                MemoryBehavior = !caps.MemoryPolicy.AllowMemoryRead ? "Doesn't use saved memories."
                    : !caps.MemoryPolicy.AllowMemoryWrite ? "Remembers nothing new (read-only memory)."
                    : caps.MemoryPolicy.Sensitivity == PersonaMemorySensitivity.IncludeSensitive
                        ? "Uses and saves memories — INCLUDING ones you marked sensitive."
                        : "Uses and saves memories; sensitive ones stay excluded.",
                WebToolBehavior = caps.ToolPolicy.HasRestrictions
                    ? $"Tools are limited for this companion ({caps.ToolPolicy.AllowedTools.Count} allowed / {caps.ToolPolicy.DeniedTools.Count} blocked). Your permission settings still apply."
                    : "Can use any tool you've allowed in Settings — your permission settings always apply.",
                VoiceBehavior = caps.VoiceProfile.Enabled ? "Speaks out loud with its own voice settings." : "Voice is off.",
                SafetyBehavior = caps.SafetyStyle switch
                {
                    PersonaSafetyStyle.Strict => "Extra careful and formal.",
                    PersonaSafetyStyle.Cautious => "Careful and considerate.",
                    PersonaSafetyStyle.Playful => "Playful tone (same safety rules).",
                    PersonaSafetyStyle.CompanionLike => "Companion-like tone (same safety rules).",
                    PersonaSafetyStyle.AssistantLike => "Assistant-like and to the point.",
                    _ => "Standard behavior.",
                },
                TemplateKind = Safe(_templateKind),
                TotalTokens = total,
            };

            Publish(new PromptPreviewGeneratedEvent(personaId, sections.Count, sections.Any(s => s.IsFullPrompt)));
            return result;
        }
        catch (Exception ex)
        {
            return new PromptPreviewResult
            {
                PersonaId = request?.PersonaId ?? "(error)",
                Sections = new[] { Section("error", "Preview failed", PromptPreviewSource.System, SecretRedactor.Redact(ex.Message) ?? "error") },
            };
        }
    }

    public PromptPreviewDiff Diff(string? fromPersonaId, string toPersonaId)
    {
        try
        {
            var fromId = fromPersonaId ?? _personas?.Active?.Id ?? "(none)";
            var items = new List<PromptPreviewDiffItem>();

            var fromPersona = FindPersona(fromId);
            var toPersona = FindPersona(toPersonaId);
            var from = _profiles?.Get(fromId)?.Capabilities ?? PersonaCapabilityProfile.Default;
            var to = _profiles?.Get(toPersonaId)?.Capabilities ?? PersonaCapabilityProfile.Default;

            if (!string.Equals(fromPersona?.Instruction, toPersona?.Instruction, StringComparison.Ordinal))
                items.Add(Item(PromptDiffCategory.TextChange, "Instruction",
                    FirstLine(fromPersona?.Instruction), FirstLine(toPersona?.Instruction)));
            if ((fromPersona?.Constraints.Count ?? 0) != (toPersona?.Constraints.Count ?? 0))
                items.Add(Item(PromptDiffCategory.TextChange, "Constraints",
                    $"{fromPersona?.Constraints.Count ?? 0} rule(s)", $"{toPersona?.Constraints.Count ?? 0} rule(s)"));
            if (!string.Equals(fromPersona?.TalkingStyle, toPersona?.TalkingStyle, StringComparison.Ordinal))
                items.Add(Item(PromptDiffCategory.TextChange, "Talking style",
                    fromPersona?.TalkingStyle ?? "(none)", toPersona?.TalkingStyle ?? "(none)"));

            DiffList(items, PromptDiffCategory.ToolPermissionChange, "Allowed tools",
                from.ToolPolicy.AllowedTools, to.ToolPolicy.AllowedTools,
                addedRisk: from.ToolPolicy.HasRestrictions ? "widens the tool allow-list" : null);
            DiffList(items, PromptDiffCategory.ToolPermissionChange, "Denied tools",
                from.ToolPolicy.DeniedTools, to.ToolPolicy.DeniedTools,
                removedRisk: "removes a tool denial (enables tool)");
            DiffList(items, PromptDiffCategory.ToolPermissionChange, "Allowed connectors",
                from.AllowedConnectors, to.AllowedConnectors, addedRisk: "enables a connector");
            DiffList(items, PromptDiffCategory.ToolPermissionChange, "Allowed plugins",
                from.AllowedPlugins, to.AllowedPlugins, addedRisk: "enables a plugin");
            DiffList(items, PromptDiffCategory.ToolPermissionChange, "Allowed skills",
                from.AllowedSkills, to.AllowedSkills, addedRisk: null);
            DiffList(items, PromptDiffCategory.CloudWebBehaviorChange, "Requested permission categories",
                from.RequiredPermissionCategories, to.RequiredPermissionCategories,
                addedRisk: "requests a new permission category (web/files/browser/cloud are high-risk)");

            if (from.MemoryPolicy.AllowMemoryWrite != to.MemoryPolicy.AllowMemoryWrite)
                items.Add(Item(PromptDiffCategory.MemoryBehaviorChange, "Memory write",
                    OnOff(from.MemoryPolicy.AllowMemoryWrite), OnOff(to.MemoryPolicy.AllowMemoryWrite),
                    highRisk: to.MemoryPolicy.AllowMemoryWrite && !from.MemoryPolicy.AllowMemoryWrite,
                    riskReason: "stores more memory"));
            if (from.MemoryPolicy.AllowMemoryRead != to.MemoryPolicy.AllowMemoryRead)
                items.Add(Item(PromptDiffCategory.MemoryBehaviorChange, "Memory read",
                    OnOff(from.MemoryPolicy.AllowMemoryRead), OnOff(to.MemoryPolicy.AllowMemoryRead)));
            if (from.MemoryPolicy.Sensitivity != to.MemoryPolicy.Sensitivity)
                items.Add(Item(PromptDiffCategory.MemoryBehaviorChange, "Sensitive memories",
                    from.MemoryPolicy.Sensitivity.ToString(), to.MemoryPolicy.Sensitivity.ToString(),
                    highRisk: to.MemoryPolicy.Sensitivity == PersonaMemorySensitivity.IncludeSensitive,
                    riskReason: "includes sensitivity-flagged memories"));
            if (!from.MemoryPolicy.PreferredLayers.SequenceEqual(to.MemoryPolicy.PreferredLayers))
                items.Add(Item(PromptDiffCategory.MemoryBehaviorChange, "Memory layers",
                    string.Join("+", from.MemoryPolicy.PreferredLayers), string.Join("+", to.MemoryPolicy.PreferredLayers)));
            if (from.MemoryPolicy.RagVisibility != to.MemoryPolicy.RagVisibility)
                items.Add(Item(PromptDiffCategory.MemoryBehaviorChange, "Retrieval visibility",
                    from.MemoryPolicy.RagVisibility.ToString(), to.MemoryPolicy.RagVisibility.ToString()));

            if (from.SafetyStyle != to.SafetyStyle)
            {
                var weakened = (from.SafetyStyle is PersonaSafetyStyle.Strict or PersonaSafetyStyle.Cautious)
                               && to.SafetyStyle is PersonaSafetyStyle.Playful or PersonaSafetyStyle.CompanionLike;
                items.Add(Item(PromptDiffCategory.SafetyChange, "Safety style",
                    from.SafetyStyle.ToString(), to.SafetyStyle.ToString(),
                    highRisk: weakened, riskReason: weakened ? "weakens the safety style" : null));
            }

            if (from.VoiceProfile.Enabled != to.VoiceProfile.Enabled)
                items.Add(Item(PromptDiffCategory.VoiceOverlayChange, "Voice",
                    OnOff(from.VoiceProfile.Enabled), OnOff(to.VoiceProfile.Enabled)));

            if (!string.Equals(fromPersona?.LoraId, toPersona?.LoraId, StringComparison.OrdinalIgnoreCase))
                items.Add(Item(PromptDiffCategory.LoraModelRouteChange, "LoRA adapter",
                    fromPersona?.LoraId ?? "(none)", toPersona?.LoraId ?? "(none)"));
            if (from.ModelPreferences != to.ModelPreferences)
                items.Add(Item(PromptDiffCategory.LoraModelRouteChange, "Model route preferences",
                    from.ModelPreferences.HasAny ? "custom" : "(default)",
                    to.ModelPreferences.HasAny ? "custom" : "(default)",
                    riskReason: to.ModelPreferences.HasAny ? "verify the preferred endpoints stay local" : null));

            var highRisk = items.Any(i => i.IsHighRisk);
            var diff = new PromptPreviewDiff
            {
                FromPersonaId = fromId,
                ToPersonaId = toPersonaId,
                Items = items,
                HasHighRisk = highRisk,
                Summary = items.Count == 0
                    ? "No behavior changes."
                    : $"{items.Count} change(s)" + (highRisk ? $" · ⚠ {items.Count(i => i.IsHighRisk)} high-risk" : ""),
            };

            Publish(new PromptDiffGeneratedEvent(fromId, toPersonaId, items.Count, highRisk));
            foreach (var risky in items.Where(i => i.IsHighRisk))
                Publish(new PromptChangeRiskDetectedEvent(toPersonaId, risky.Category.ToString(), risky.RiskReason ?? risky.Field)
                { Severity = DomainEventSeverity.Warning });
            return diff;
        }
        catch (Exception ex)
        {
            return new PromptPreviewDiff
            {
                FromPersonaId = fromPersonaId ?? "(error)",
                ToPersonaId = toPersonaId,
                Summary = "Diff failed: " + (SecretRedactor.Redact(ex.Message) ?? "error"),
            };
        }
    }

    public string? ExportRedacted(PromptPreviewRequest request, bool createArtifact = false)
    {
        try
        {
            var p = Preview(request);
            var sb = new StringBuilder();
            sb.Append("# Prompt preview: ").Append(p.DisplayName).Append(" (").Append(p.PersonaId).Append(")\n");
            sb.Append("generated: ").Append(p.GeneratedUtc.ToString("u"));
            if (p.TotalTokens is { } t) sb.Append(" · ~").Append(t).Append(" tokens");
            sb.Append("\n\n");
            foreach (var s in p.Sections)
            {
                sb.Append("## ").Append(s.Title).Append("  [source: ").Append(s.Source).Append(']');
                if (s.TokenCount is { } n) sb.Append("  (~").Append(n).Append(" tokens)");
                sb.Append('\n').Append(s.Content).Append("\n\n");
            }
            var text = SecretRedactor.Redact(sb.ToString()) ?? "";
            if (createArtifact && _artifacts is not null)
            {
                try
                {
                    _artifacts.CreateText(ArtifactKind.Report, $"Prompt preview: {p.PersonaId}", text,
                        new ArtifactSource(ArtifactSourceType.Diagnostic, "prompt-preview"),
                        description: "Redacted persona prompt preview (read-only; no secrets).",
                        tags: new[] { "persona", "prompt-preview", p.PersonaId });
                }
                catch {                                     }
            }
            return text;
        }
        catch { return null; }
    }

    private Persona? FindPersona(string personaId)
        => _personas?.All.FirstOrDefault(p => string.Equals(p.Id, personaId, StringComparison.OrdinalIgnoreCase));

    private static string ComposePrompt(Persona p)
    {
        var sb = new StringBuilder(p.Instruction.Length + 200);
        sb.Append(p.Instruction.Trim());
        if (p.Constraints.Count > 0)
        {
            sb.Append("\n\nGuidelines:");
            foreach (var c in p.Constraints) sb.Append("\n- ").Append(c);
        }
        if (!string.IsNullOrWhiteSpace(p.TalkingStyle))
            sb.Append("\n\nTalking style: ").Append(p.TalkingStyle!.Trim());
        return sb.ToString();
    }

    private PromptPreviewSection Section(string id, string title, PromptPreviewSource source, string content, bool isFullPrompt = false)
        => new(id, title, Clip(SecretRedactor.Redact(content) ?? "", Policy.MaxSectionChars), source) { IsFullPrompt = isFullPrompt };

    private PromptPreviewDiffItem Item(PromptDiffCategory cat, string field, string? before, string? after,
        bool highRisk = false, string? riskReason = null)
        => new(cat, field,
            Clip(SecretRedactor.Redact(before) ?? "(none)", Policy.MaxDiffValueChars),
            Clip(SecretRedactor.Redact(after) ?? "(none)", Policy.MaxDiffValueChars))
        { IsHighRisk = highRisk, RiskReason = riskReason };

    private void DiffList(List<PromptPreviewDiffItem> items, PromptDiffCategory cat, string field,
        IReadOnlyList<string> before, IReadOnlyList<string> after, string? addedRisk = null, string? removedRisk = null)
    {
        var b = new HashSet<string>(before, StringComparer.OrdinalIgnoreCase);
        var a = new HashSet<string>(after, StringComparer.OrdinalIgnoreCase);
        var added = a.Where(x => !b.Contains(x)).ToList();
        var removed = b.Where(x => !a.Contains(x)).ToList();
        if (added.Count > 0)
            items.Add(Item(cat, field + " (added)", "(absent)", string.Join(", ", added),
                highRisk: addedRisk is not null, riskReason: addedRisk));
        if (removed.Count > 0)
            items.Add(Item(cat, field + " (removed)", string.Join(", ", removed), "(absent)",
                highRisk: removedRisk is not null, riskReason: removedRisk));
    }

    private static string ListOr(IReadOnlyList<string> list, string fallback)
        => list.Count == 0 ? fallback : string.Join(", ", list.Take(8)) + (list.Count > 8 ? $" (+{list.Count - 8})" : "");

    private static string OnOff(bool b) => b ? "on" : "off";

    private static string FirstLine(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "(none)";
        var nl = s!.IndexOf('\n');
        var line = nl < 0 ? s : s[..nl];
        return line.Length <= 160 ? line.Trim() : line[..160].Trim() + "…";
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private static string? Safe(Func<string?>? f)
    {
        try { return f?.Invoke(); } catch { return null; }
    }

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "PersonaLab" }); } catch { }
    }
}
