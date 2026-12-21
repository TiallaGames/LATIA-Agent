
using System;
using System.Collections.Generic;
using LLATIA.Core.Events;

namespace LLATIA.Core.Planning;

public enum QuerySourceKind
{
    None = 0,
    Memory = 1,
    Conversation = 2,
    WebSearch = 3,
    BrowserInspection = 4,
    WorkspaceFiles = 5,
    Artifacts = 6,
    McpTools = 7,
    ProceduralSkills = 8,
    ResearchMode = 9,
    UserClarification = 10,
}

public enum QueryPlannerMode
{
    Disabled = 0,
    Heuristic = 1,
    ModelAssisted = 2,
}

public enum QueryPlanDecision
{
    Proceed = 0,
    ProceedWithDefaults = 1,
    AskClarification = 2,
}

public enum QueryPlanRisk { Low = 0, Medium = 1, High = 2 }

public sealed record QueryPlanRequest(string Query)
{
    public string Surface { get; init; } = "Chat";
    public string? ConversationId { get; init; }
    public bool HasConversationHistory { get; init; } = true;

    public bool MemoryAvailable { get; init; } = true;
    public bool WebSearchAllowed { get; init; }
    public bool BrowserAllowed { get; init; }
    public bool WorkspaceAvailable { get; init; }
    public bool ArtifactsAvailable { get; init; } = true;
    public bool McpToolsAvailable { get; init; }
    public bool SkillsAvailable { get; init; }
    public bool ResearchAvailable { get; init; } = true;
    public bool LocalOnly { get; init; }
}

public sealed record QueryPlanReason(QuerySourceKind Source, string Code, string Detail);

public sealed record QueryPlanStep(QuerySourceKind Source, int Order)
{
    public int Budget { get; init; }
    public int TokenBudget { get; init; }
    public bool RequiresPermission { get; init; }
    public bool RequiresCitations { get; init; }
    public string? FreshnessRequirement { get; init; }
    public string? TrustRequirement { get; init; }
}

public sealed record QueryPlan
{
    public required string PlanId { get; init; }
    public QueryPlannerMode Mode { get; init; }
    public QueryPlanDecision Decision { get; init; } = QueryPlanDecision.ProceedWithDefaults;
    public IReadOnlyList<QueryPlanStep> Steps { get; init; } = Array.Empty<QueryPlanStep>();
    public IReadOnlyList<QueryPlanReason> Selected { get; init; } = Array.Empty<QueryPlanReason>();
    public IReadOnlyList<QueryPlanReason> Skipped { get; init; } = Array.Empty<QueryPlanReason>();
    public QueryPlanRisk Risk { get; init; }
    public double Confidence { get; init; }
    public string? ClarificationHint { get; init; }
    public string FallbackSummary { get; init; } = "unavailable/failed sources are skipped; existing defaults answer";
    public long LatencyMs { get; init; }

    public bool Uncertain => Decision != QueryPlanDecision.Proceed;

    public bool Selects(QuerySourceKind kind)
    {
        foreach (var s in Steps) if (s.Source == kind) return true;
        return false;
    }

    public QueryPlanStep? StepFor(QuerySourceKind kind)
    {
        foreach (var s in Steps) if (s.Source == kind) return s;
        return null;
    }

    public string Summary
    {
        get
        {
            if (Decision == QueryPlanDecision.AskClarification) return $"clarify: {ClarificationHint ?? "ambiguous query"} · conf {Confidence:0.00}";
            if (Steps.Count == 0) return $"{Decision} · no sources · conf {Confidence:0.00}";
            var names = new List<string>(Steps.Count);
            foreach (var s in Steps) names.Add(s.Budget > 0 ? $"{s.Source}({s.Budget})" : s.Source.ToString());
            return $"{string.Join("+", names)} · conf {Confidence:0.00} · {Risk} risk{(Decision == QueryPlanDecision.ProceedWithDefaults ? " · defaults" : "")}";
        }
    }
}

public sealed record QueryPlanPolicy
{
    public QueryPlannerMode Mode { get; init; } = QueryPlannerMode.Heuristic;
    public double MinConfidence { get; init; } = 0.55;
    public int MemoryTopK { get; init; } = 6;
    public int MaxWebQueries { get; init; } = 1;
    public int MaxFileMatches { get; init; } = 40;
    public int MaxBrowserInspections { get; init; } = 1;
    public int MaxMcpCalls { get; init; } = 3;
    public int MaxArtifactLookups { get; init; } = 3;
    public int MaxSkillLookups { get; init; } = 2;
    public int TokenBudget { get; init; } = 2000;

    public QueryPlanPolicy Normalized() => this with
    {
        MinConfidence = Math.Clamp(MinConfidence, 0.0, 0.95),
        MemoryTopK = Math.Clamp(MemoryTopK, 1, 20),
        MaxWebQueries = Math.Clamp(MaxWebQueries, 1, 5),
        MaxFileMatches = Math.Clamp(MaxFileMatches, 5, 200),
        MaxBrowserInspections = Math.Clamp(MaxBrowserInspections, 1, 5),
        MaxMcpCalls = Math.Clamp(MaxMcpCalls, 1, 10),
        MaxArtifactLookups = Math.Clamp(MaxArtifactLookups, 1, 10),
        MaxSkillLookups = Math.Clamp(MaxSkillLookups, 1, 5),
        TokenBudget = Math.Clamp(TokenBudget, 256, 16_000),
    };
}

public sealed record QueryPlanDiagnostics(
    bool Enabled,
    QueryPlannerMode Mode,
    long Plans,
    long DefaultFallbacks,
    long Clarifications,
    double LastLatencyMs,
    string? LastSurface,
    string? LastPlanSummary,
    IReadOnlyList<string> LastSelected,
    IReadOnlyList<string> LastSkipped,
    double LastConfidence,
    DateTimeOffset? LastUtc);

public interface IQueryPlanner
{
    bool Enabled { get; }
    QueryPlannerMode Mode { get; }
    QueryPlanPolicy Policy { get; }
    QueryPlanDiagnostics Diagnostics { get; }
    event Action? Changed;

    QueryPlan Plan(QueryPlanRequest request);
}


public sealed record QueryPlanCreatedEvent(string Surface, string Decision, int Sources, double Confidence, QueryPlanRisk Risk, double LatencyMs) : DomainEvent
{
    public override string EventName => "QueryPlanCreated";
    public override string Summary => $"Query plan ({Surface}): {Decision}, {Sources} source(s), conf {Confidence:0.00}, {Risk} risk in {LatencyMs:0.0} ms";
}

public sealed record QueryPlanSourceSelectedEvent(string Surface, QuerySourceKind SourceKind, string Code, int Budget) : DomainEvent
{
    public override string EventName => "QueryPlanSourceSelected";
    public override string Summary => $"Query plan ({Surface}): + {SourceKind} [{Code}] budget {Budget}";
}

public sealed record QueryPlanSourceSkippedEvent(string Surface, QuerySourceKind SourceKind, string Code) : DomainEvent
{
    public override string EventName => "QueryPlanSourceSkipped";
    public override string Summary => $"Query plan ({Surface}): − {SourceKind} [{Code}]";
}

public sealed record QueryPlanFallbackUsedEvent(string Surface, string Reason) : DomainEvent
{
    public override string EventName => "QueryPlanFallbackUsed";
    public override string Summary => $"Query plan ({Surface}): defaults used ({Reason})";
}
