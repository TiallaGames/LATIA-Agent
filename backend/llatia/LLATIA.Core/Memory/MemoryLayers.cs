
using System;
using System.Collections.Generic;

namespace LLATIA.Core.Memory;

public enum MemoryLayer
{
    Semantic = 0,
    Working = 1,
    Episodic = 2,
    ProceduralSkill = 3
}

public enum MemoryVisibility
{
    Normal = 0,
    UserProfile = 1,
    Internal = 2
}

public enum MemoryTrust
{
    Normal = 0,
    Verified = 1,
    Low = 2,
    Untrusted = 3
}

public sealed record MemoryLayerRule(
    TimeSpan? DefaultTtl,
    bool RetrievedByDefault,
    bool ExtractionEligible,
    bool UserVisible,
    double RecencyBoost);

public static class MemoryLayerPolicy
{
    public static MemoryLayerRule For(MemoryLayer layer) => layer switch
    {
        MemoryLayer.Working         => new(TimeSpan.FromHours(6),  RetrievedByDefault: false, ExtractionEligible: true, UserVisible: true, RecencyBoost: 0.60),
        MemoryLayer.Episodic        => new(null,                   RetrievedByDefault: true,  ExtractionEligible: true, UserVisible: true, RecencyBoost: 0.30),
        MemoryLayer.ProceduralSkill => new(null,                   RetrievedByDefault: false, ExtractionEligible: true, UserVisible: true, RecencyBoost: 0.10),
        _                           => new(null,                   RetrievedByDefault: true,  ExtractionEligible: true, UserVisible: true, RecencyBoost: 0.00)
    };

    public static readonly IReadOnlyList<MemoryLayer> DefaultRetrievalLayers = new[] { MemoryLayer.Semantic, MemoryLayer.Episodic };

    public static MemoryLayer Parse(string? s) => (s ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "working" => MemoryLayer.Working,
        "episodic" => MemoryLayer.Episodic,
        "procedural" or "proceduralskill" or "procedural_skill" or "skill" or "procedure" => MemoryLayer.ProceduralSkill,
        "semantic" => MemoryLayer.Semantic,
        _ => MemoryLayer.Semantic
    };

    public static MemoryLayer FromKind(SemanticMemoryKind kind) => kind switch
    {
        SemanticMemoryKind.Summary => MemoryLayer.Episodic,
        _ => MemoryLayer.Semantic
    };
}
