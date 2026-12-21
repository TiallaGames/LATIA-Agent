
using System;
using System.Collections.Generic;

namespace LLATIA.Core.Research;

public enum ResearchMode { Quick, Balanced, Deep }

public enum ResearchRunStatus { Planning, Running, Completed, Failed, Cancelled }

public enum ResearchSourceKind { WebSearchResult, RenderedWebPage, Memory, Conversation, WorkspaceFile, MCPToolResult, Artifact }

public enum ResearchTrust { Local, Verified, Web, Untrusted }

public sealed record ResearchPolicy
{
    public int MaxQueries { get; init; } = 3;
    public int MaxSourcesPerQuery { get; init; } = 5;
    public int MaxPageInspections { get; init; }
    public int MaxToolCalls { get; init; } = 8;
    public int MaxTotalSourceChars { get; init; } = 24000;
    public TimeSpan MaxRuntime { get; init; } = TimeSpan.FromSeconds(45);
    public int MaxSynthesisTokens { get; init; } = 700;
    public double MinSourceScore { get; init; } = 0.15;
    public int MinCitations { get; init; } = 1;

    public static ResearchPolicy For(ResearchMode mode) => mode switch
    {
        ResearchMode.Quick => new ResearchPolicy
        {
            MaxQueries = 1, MaxSourcesPerQuery = 3, MaxPageInspections = 0, MaxToolCalls = 3,
            MaxTotalSourceChars = 8000, MaxRuntime = TimeSpan.FromSeconds(20), MaxSynthesisTokens = 350, MinCitations = 0
        },
        ResearchMode.Deep => new ResearchPolicy
        {
            MaxQueries = 5, MaxSourcesPerQuery = 6, MaxPageInspections = 3, MaxToolCalls = 16,
            MaxTotalSourceChars = 48000, MaxRuntime = TimeSpan.FromSeconds(90), MaxSynthesisTokens = 1200, MinCitations = 2
        },
        _ => new ResearchPolicy()
    };
}

public sealed record ResearchRequest
{
    public required string Question { get; init; }
    public ResearchMode Mode { get; init; } = ResearchMode.Balanced;

    public bool UseMemory { get; init; } = true;
    public bool UseConversation { get; init; } = true;
    public bool UseWeb { get; init; } = true;
    public bool UseBrowser { get; init; }
    public bool UseFiles { get; init; }
    public bool UseMcp { get; init; }
    public bool UseArtifacts { get; init; }

    public IReadOnlyList<string> AllowedDomains { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> BlockedDomains { get; init; } = Array.Empty<string>();
    public int? FreshnessDays { get; init; }
    public string? CitationStyle { get; init; }
    public string? ConversationId { get; init; }
    public string? Source { get; init; }
    public string? CorrelationId { get; init; }
}

public sealed record ResearchQuestion(string Text, bool IsSubquestion);
public sealed record ResearchQuery(string Text, int QuestionIndex);

public sealed record ResearchSourceScore(double Relevance, double Recency, double TypeWeight, double Trust, double Agreement, double FeedbackAdjustment = 0)
{
    public double FreshnessAdjustment { get; init; }

    public double Total => Math.Round(Math.Clamp(
        (Relevance * 0.40) + (TypeWeight * 0.20) + (Trust * 0.20) + (Recency * 0.10) + (Agreement * 0.10) + FeedbackAdjustment + FreshnessAdjustment, 0d, 1.3d), 3);
}

public sealed record ResearchSource
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..8];
    public ResearchSourceKind Kind { get; init; }
    public string Title { get; init; } = "";
    public string? Reference { get; init; }
    public string Snippet { get; init; } = "";
    public ResearchTrust Trust { get; init; } = ResearchTrust.Web;
    public bool Truncated { get; init; }
    public string? ContentHash { get; init; }
    public DateTimeOffset CapturedUtc { get; init; } = DateTimeOffset.UtcNow;
    public ResearchSourceScore? Score { get; init; }
    public bool Discarded { get; init; }
    public string? DiscardReason { get; init; }
}

public sealed record ResearchEvidence
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..8];
    public string Text { get; init; } = "";
    public string SourceId { get; init; } = "";
    public ResearchSourceKind SourceKind { get; init; }
    public ResearchTrust Trust { get; init; }
    public bool Truncated { get; init; }
    public DateTimeOffset CapturedUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record ResearchCitation
{
    public required string Id { get; init; }
    public string Title { get; init; } = "";
    public string? Reference { get; init; }
    public ResearchSourceKind Kind { get; init; }
    public ResearchTrust Trust { get; init; }
    public DateTimeOffset CapturedUtc { get; init; } = DateTimeOffset.UtcNow;
    public string SnippetSummary { get; init; } = "";

    public string? Freshness { get; init; }
}

public sealed record ResearchPlan
{
    public IReadOnlyList<ResearchQuestion> Questions { get; init; } = Array.Empty<ResearchQuestion>();
    public IReadOnlyList<ResearchQuery> Queries { get; init; } = Array.Empty<ResearchQuery>();
    public IReadOnlyList<ResearchSourceKind> PlannedSources { get; init; } = Array.Empty<ResearchSourceKind>();
    public string Rationale { get; init; } = "";
}

public sealed record ResearchSynthesis
{
    public string Answer { get; init; } = "";
    public IReadOnlyList<ResearchCitation> Citations { get; init; } = Array.Empty<ResearchCitation>();
    public IReadOnlyList<string> Uncertainties { get; init; } = Array.Empty<string>();
    public bool LlmGenerated { get; init; }
}

public sealed record ResearchResult
{
    public required string RunId { get; init; }
    public required string Question { get; init; }
    public ResearchMode Mode { get; init; }
    public ResearchRunStatus Status { get; init; }
    public ResearchPlan Plan { get; init; } = new();
    public IReadOnlyList<ResearchSource> Sources { get; init; } = Array.Empty<ResearchSource>();
    public IReadOnlyList<ResearchEvidence> Evidence { get; init; } = Array.Empty<ResearchEvidence>();
    public ResearchSynthesis Synthesis { get; init; } = new();
    public IReadOnlyList<ResearchSource> Discarded { get; init; } = Array.Empty<ResearchSource>();
    public IReadOnlyList<string> Uncertainties { get; init; } = Array.Empty<string>();

    public string? ArtifactId { get; init; }

    public IReadOnlyList<string> ArtifactIds { get; init; } = Array.Empty<string>();

    public long ElapsedMs { get; init; }
    public string? Error { get; init; }
    public DateTimeOffset StartedUtc { get; init; } = DateTimeOffset.UtcNow;

    public bool Failed => Status == ResearchRunStatus.Failed;
    public int CitationCount => Synthesis.Citations.Count;
    public int KeptSourceCount { get { var n = 0; foreach (var s in Sources) if (!s.Discarded) n++; return n; } }
}
