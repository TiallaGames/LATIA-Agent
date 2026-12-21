using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Events;

namespace LLATIA.Core.Memory.Rerank
{

    public enum RerankProviderKind
    {
        Disabled = 0,
        Heuristic = 1,
        LocalCrossEncoder = 2,
        LocalSmallModel = 3,
        CloudProvider = 4,
        CustomProvider = 5,
    }

    public sealed record RerankCandidate(
        string Id,
        string Content,
        int OriginalRank,
        double OriginalScore)
    {
        public string? Title { get; init; }
        public IReadOnlyList<string>? Tags { get; init; }
        public string SourceKind { get; init; } = "Memory";
        public string? Layer { get; init; }
        public DateTime? TimestampUtc { get; init; }
        public double Importance { get; init; }
        public string? Trust { get; init; }
        public bool FeedbackApproved { get; init; }
        public bool FeedbackHelpful { get; init; }
        public bool FeedbackRejected { get; init; }
        public bool FeedbackOutdated { get; init; }
        public bool FeedbackSensitive { get; init; }
    }

    public sealed record RerankRequest(
        string Query,
        IReadOnlyList<RerankCandidate> Candidates)
    {
        public string Scope { get; init; } = "Memory.Rag";
        public int TopK { get; init; } = 8;
        public bool AllowCloud { get; init; }
        public bool ContainsSensitive { get; init; }
    }

    public sealed record RerankScore(string Id, double Score, int OriginalRank, int NewRank);

    public sealed record RerankResult(
        bool Ok,
        RerankProviderKind Provider,
        IReadOnlyList<RerankScore> Scores,
        double DurationMs)
    {
        public bool FallbackUsed { get; init; }
        public string? Error { get; init; }
    }

    public sealed record HeuristicRerankWeights
    {
        public double OriginalRankPrior { get; init; } = 1.0;
        public double TermCoverage { get; init; } = 0.8;
        public double ExactPhrase { get; init; } = 0.5;
        public double TitleTagMatch { get; init; } = 0.4;
        public double Recency { get; init; } = 0.3;
        public double Importance { get; init; } = 0.15;
        public double FeedbackBoost { get; init; } = 0.4;
        public double FeedbackPenalty { get; init; } = 0.6;
        public double TrustVerified { get; init; } = 0.2;
        public double TrustLow { get; init; } = 0.2;
        public double TrustUntrusted { get; init; } = 0.5;
        public double DuplicatePenalty { get; init; } = 0.5;
        public double StaleWebPenalty { get; init; } = 0.3;
    }

    public sealed record RerankPolicy
    {
        public RerankProviderKind Provider { get; init; } = RerankProviderKind.Heuristic;
        public int MaxCandidates { get; init; } = 64;
        public int MaxSnippetChars { get; init; } = 512;
        public TimeSpan Timeout { get; init; } = TimeSpan.FromMilliseconds(250);
        public HeuristicRerankWeights Weights { get; init; } = new();
        public IReadOnlyDictionary<string, double>? SourceKindWeights { get; init; }
        public IReadOnlyDictionary<string, double>? LayerWeights { get; init; }
        public int StaleWebDays { get; init; } = 30;
    }

    public sealed record RerankDiagnostics(
        bool Enabled,
        RerankProviderKind Provider,
        long Requests,
        long Fallbacks,
        long Failures,
        int LastCandidateCount,
        int LastMovedCount,
        double LastDurationMs,
        DateTimeOffset? LastUsedUtc,
        string? LastError);


    public interface IReranker
    {
        RerankProviderKind Kind { get; }
        Task<RerankResult> RerankAsync(RerankRequest request, CancellationToken cancellationToken = default);
    }

    public interface IRerankerProvider
    {
        bool Enabled { get; }
        RerankPolicy Policy { get; }
        RerankDiagnostics Diagnostics { get; }
        event Action? Changed;

        Task<IReadOnlyList<RerankScore>?> TryRerankAsync(RerankRequest request, CancellationToken cancellationToken = default);
    }


    public sealed record RerankStartedEvent(string Scope, int Candidates) : DomainEvent
    {
        public override string EventName => "rerank.started";
        public override string Summary => $"Rerank started ({Scope}; {Candidates} candidate(s))";
    }

    public sealed record RerankCompletedEvent(string Scope, int Candidates, int Moved, double DurationMs, RerankProviderKind Provider) : DomainEvent
    {
        public override string EventName => "rerank.completed";
        public override string Summary => $"Rerank completed ({Scope}; {Provider}): {Moved}/{Candidates} moved in {DurationMs:0.0} ms";
    }

    public sealed record RerankFailedEvent(string Scope, string Reason) : DomainEvent
    {
        public override string EventName => "rerank.failed";
        public override string Summary => $"Rerank FAILED ({Scope}) → original order kept ({Reason})";
    }

    public sealed record RerankFallbackUsedEvent(string Scope, string Reason) : DomainEvent
    {
        public override string EventName => "rerank.fallback";
        public override string Summary => $"Rerank fallback ({Scope}): {Reason}";
    }
}
