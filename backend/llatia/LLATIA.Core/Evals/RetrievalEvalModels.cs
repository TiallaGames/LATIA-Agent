
using System;
using System.Collections.Generic;
using LLATIA.Core.Events;

namespace LLATIA.Core.Evals;

public enum RetrievalSourceScope { Memory = 0, Web = 1, File = 2, Artifact = 3, Research = 4 }

public sealed record RetrievalMemoryFixture(string Id, string Text)
{
    public string Layer { get; init; } = "Semantic";
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    public string Trust { get; init; } = "Normal";
    public DateTime? TimestampUtc { get; init; }
    public double Importance { get; init; } = 1.0;
    public string? Title { get; init; }
    public bool Approved { get; init; }
    public bool Helpful { get; init; }
    public bool Rejected { get; init; }
    public bool Outdated { get; init; }
    public bool Sensitive { get; init; }
    public float[]? Embedding { get; init; }

    public string ScopeId { get; init; } = "eval:persona:default";
    public string? OriginSessionId { get; init; }
    public string? Subject { get; init; }
    public string? Predicate { get; init; }
    public string? Value { get; init; }
    public string? TemporalType { get; init; }
    public DateTime? ValidFromUtc { get; init; }
    public DateTime? ValidUntilUtc { get; init; }
}

public sealed record RetrievalExpectedSource(string Id)
{
    public IReadOnlyList<string> Aliases { get; init; } = Array.Empty<string>();
    public string? Layer { get; init; }
}

public sealed record RetrievalEvalCase
{
    public string Query { get; init; } = "";
    public string? QueryContext { get; init; }
    public RetrievalSourceScope Scope { get; init; } = RetrievalSourceScope.Memory;
    public IReadOnlyList<RetrievalExpectedSource> ExpectedSources { get; init; } = Array.Empty<RetrievalExpectedSource>();
    public IReadOnlyList<string> QueryLayers { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ExpectedLayers { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ForbiddenIds { get; init; } = Array.Empty<string>();
    public int K { get; init; } = 5;
    public double? MinRecallAtK { get; init; }
    public double? MinMrr { get; init; }
    public int? MaxLatencyMs { get; init; }
    public bool? UseReranker { get; init; }
    public float[]? QueryEmbedding { get; init; }
    public IReadOnlyList<RetrievalMemoryFixture> Corpus { get; init; } = Array.Empty<RetrievalMemoryFixture>();

    public bool UseTemporalGraph { get; init; }
    public string MemoryScopeId { get; init; } = "eval:persona:default";
    public DateTime? AsOfUtc { get; init; }
    public bool IncludeExpired { get; init; }
    public int? MaxRetrievedCount { get; init; }
    public int? MinGraphCandidates { get; init; }
}

public sealed record RetrievalEvalSuite
{
    public IReadOnlyList<RetrievalMemoryFixture> SharedCorpus { get; init; } = Array.Empty<RetrievalMemoryFixture>();
    public RetrievalSourceScope DefaultScope { get; init; } = RetrievalSourceScope.Memory;
}

public sealed record RetrievalMetric(string Name, double Value, string Unit = "");

public sealed record RetrievalRetrievedEntry(string Id, double Score, int Rank, string Contribution = "");

public sealed record RetrievalEvalResult
{
    public int K { get; init; }
    public double RecallAt1 { get; init; }
    public double RecallAt3 { get; init; }
    public double RecallAt5 { get; init; }
    public double RecallAtK { get; init; }
    public double Mrr { get; init; }
    public double HitRate { get; init; }
    public int ForbiddenHitCount { get; init; }
    public IReadOnlyList<string> ForbiddenHitIds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> MissingExpectedIds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> LayerViolations { get; init; } = Array.Empty<string>();
    public IReadOnlyList<RetrievalRetrievedEntry> TopRetrieved { get; init; } = Array.Empty<RetrievalRetrievedEntry>();
    public int RetrievedCount { get; init; }
    public int CandidateCount { get; init; }
    public int? ContextTokens { get; init; }
    public bool RerankerUsed { get; init; }
    public bool RerankerChangedOrder { get; init; }
    public int RerankerMovedCount { get; init; }
    public int LexicalCount { get; init; }
    public int VectorCount { get; init; }
    public int GraphCount { get; init; }
    public int FusedCount { get; init; }
    public int FeedbackHidden { get; init; }
    public long LatencyMs { get; init; }
    public string ModeLabel { get; init; } = "";
    public IReadOnlyList<RetrievalMetric> Metrics { get; init; } = Array.Empty<RetrievalMetric>();
}

public sealed record RetrievalEvalPolicy
{
    public bool AllowLiveMemory { get; init; }
    public bool IncludeContentInReports { get; init; }
    public int DefaultK { get; init; } = 5;
    public int MaxTopShown { get; init; } = 5;
    public int MaxFixtureTextChars { get; init; } = 4096;
    public int MaxCorpusPerSuite { get; init; } = 200;

    public RetrievalEvalPolicy Normalized() => this with
    {
        DefaultK = Math.Clamp(DefaultK, 1, 50),
        MaxTopShown = Math.Clamp(MaxTopShown, 1, 20),
        MaxFixtureTextChars = Math.Clamp(MaxFixtureTextChars, 256, 8192),
        MaxCorpusPerSuite = Math.Clamp(MaxCorpusPerSuite, 1, 500),
    };
}


public sealed record RetrievalEvalRunStartedEvent(string RunId, string SuiteId, string Mode, int Cases) : DomainEvent
{
    public override string EventName => "RetrievalEvalRunStarted";
    public override string Summary => $"Retrieval eval run {RunId} started: {SuiteId} [{Mode}], {Cases} case(s)";
}

public sealed record RetrievalEvalCaseCompletedEvent(string RunId, string CaseId, string Outcome, double RecallAtK, double Mrr) : DomainEvent
{
    public override string EventName => "RetrievalEvalCaseCompleted";
    public override string Summary => $"Retrieval eval case {CaseId} → {Outcome} (recall@k {RecallAtK:0.00}, MRR {Mrr:0.00})";
}

public sealed record RetrievalEvalRunCompletedEvent(string RunId, string SuiteId, int Cases, double AvgRecallAtK, double AvgMrr, int Failed, int ForbiddenHits) : DomainEvent
{
    public override string EventName => "RetrievalEvalRunCompleted";
    public override string Summary => $"Retrieval eval run {RunId} completed: {Cases} case(s), avg recall@k {AvgRecallAtK:0.00}, avg MRR {AvgMrr:0.00}, {Failed} failed, {ForbiddenHits} forbidden hit(s)";
}
