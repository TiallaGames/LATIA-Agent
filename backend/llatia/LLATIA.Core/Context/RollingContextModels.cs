
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Ai;
using LLATIA.Core.Events;

namespace LLATIA.Core.Context;


public enum ContextPressureState { Normal = 0, Warning = 1, NeedsCompaction = 2, Critical = 3 }

public enum CompactionOutcome { NotNeeded = 0, Compacted = 1, Failed = 2, Degraded = 3, Skipped = 4 }

public sealed record ContextCompactionPolicy
{
    public double WarningThreshold { get; init; } = 0.70;
    public double CompactionThreshold { get; init; } = 0.83;
    public double HardStopThreshold { get; init; } = 0.95;

    public int MinRecentTurnsToKeep { get; init; } = 4;
    public int MaxSummaryTokens { get; init; } = 700;
    public int MaxLiveTailTokens { get; init; } = 1500;
    public int MaxCompactionAttemptsPerTurn { get; init; } = 1;
    public int ReserveTokensForResponse { get; init; } = 512;
    public bool KeepLiveWindowOnFailure { get; init; } = true;

    public static ContextCompactionPolicy Default { get; } = new();

    public ContextCompactionPolicy Normalized()
    {
        var warn = Clamp01(WarningThreshold, 0.50);
        var comp = Math.Max(warn + 0.01, Clamp01(CompactionThreshold, 0.83));
        var hard = Math.Max(comp + 0.01, Clamp01(HardStopThreshold, 0.95));
        return this with
        {
            WarningThreshold = warn,
            CompactionThreshold = comp,
            HardStopThreshold = Math.Min(0.99, hard),
            MinRecentTurnsToKeep = Math.Max(1, MinRecentTurnsToKeep),
            MaxSummaryTokens = Math.Max(64, MaxSummaryTokens),
            MaxLiveTailTokens = Math.Max(128, MaxLiveTailTokens),
            MaxCompactionAttemptsPerTurn = Math.Max(1, MaxCompactionAttemptsPerTurn),
            ReserveTokensForResponse = Math.Max(0, ReserveTokensForResponse),
        };
    }

    public ContextPressureState Classify(double ratio) =>
        ratio >= HardStopThreshold ? ContextPressureState.Critical
        : ratio >= CompactionThreshold ? ContextPressureState.NeedsCompaction
        : ratio >= WarningThreshold ? ContextPressureState.Warning
        : ContextPressureState.Normal;

    private static double Clamp01(double v, double fallback) =>
        double.IsFinite(v) && v > 0 && v < 1 ? v : fallback;
}

public sealed record ContextPressureInput
{
    public required string ConversationId { get; init; }
    public int ContextSize { get; init; } = 4096;
    public int RequestPromptTokens { get; init; }
    public int RecentTailTokens { get; init; }
    public int MemoryTokens { get; init; }
    public int SummaryTokens { get; init; }
    public int GeneratedTokens { get; init; }
    public bool Estimated { get; init; } = true;
}

public sealed record ContextPressureSnapshot(
    string ConversationId,
    int ContextSize,
    int EstimatedLiveTokens,
    int RequestPromptTokens,
    int RecentTailTokens,
    int SummaryTokens,
    int MemoryTokens,
    int GeneratedTokens,
    double PressureRatio,
    ContextPressureState State,
    bool Estimated,
    DateTimeOffset UpdatedUtc)
{
    public bool NeedsCompaction => State is ContextPressureState.NeedsCompaction or ContextPressureState.Critical;
    public bool AtHardStop => State == ContextPressureState.Critical;
}


public sealed record SessionCompaction
{
    public required string ConversationId { get; init; }
    public required string CompactionId { get; init; }

    public int SourceFromIndex { get; init; }
    public int SourceToIndex { get; init; }
    public int SourceMessageCount { get; init; }
    public int SourceTokenEstimate { get; init; }

    public string Summary { get; init; } = "";
    public int SummaryTokenEstimate { get; init; }

    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
    public string PromptVersion { get; init; } = "session-compaction.v1";
    public string ModelId { get; init; } = "";

    public string SourceHash { get; init; } = "";

    public string? PreviousCompactionId { get; init; }

    public IReadOnlyList<string> Provenance { get; init; } = Array.Empty<string>();

    public bool ContainedRedactions { get; init; }
    public bool Estimated { get; init; }
}

public sealed record CompactionResult(
    CompactionOutcome Outcome,
    string ConversationId,
    SessionCompaction? Compaction,
    bool EngineResetRequested,
    bool EngineResetConfirmed,
    string RedactedNote,
    double ElapsedMs)
{
    public bool Ok => Outcome == CompactionOutcome.Compacted;
    public static CompactionResult NotNeeded(string id) => new(CompactionOutcome.NotNeeded, id, null, false, false, "under threshold", 0);
}

public sealed record CompactionRequest
{
    public required string ConversationId { get; init; }
    public IReadOnlyList<ChatMessage> Window { get; init; } = Array.Empty<ChatMessage>();
    public IReadOnlyList<string>? MessageIds { get; init; }
    public string? PersonaPrompt { get; init; }
    public int ContextSize { get; init; } = 4096;
    public bool Manual { get; init; }
}


public sealed record ContextAssemblyDiagnostics(
    int PersonaTokens,
    int SummaryTokens,
    int MemoryTokens,
    int HistoryTokens,
    int CurrentTurnTokens,
    int HistoryBudget,
    bool SummaryIncluded,
    int HistoryKept,
    int HistoryDropped,
    string Note)
{
    public static ContextAssemblyDiagnostics Empty { get; } =
        new(0, 0, 0, 0, 0, 0, false, 0, 0, "no assembly recorded yet");
}


public interface IContextSummaryProvider
{
    SessionCompaction? GetActiveCompaction(string conversationId);

    void ReportAssembly(string conversationId, ContextAssemblyDiagnostics diagnostics);
}

public interface IConversationSummarizer
{
    bool IsAvailable { get; }
    string ModelId { get; }
    Task<string> SummarizeAsync(string prompt, int maxTokens, CancellationToken ct = default);
}

public interface ISessionCompactionStore
{
    SessionCompaction? Get(string conversationId);
    void Save(SessionCompaction compaction);
    void Remove(string conversationId);
    IReadOnlyList<SessionCompaction> Recent(int max = 50);
}

public interface IConversationCompactionService : IContextSummaryProvider
{
    ContextCompactionPolicy Policy { get; }

    ContextPressureSnapshot UpdatePressure(ContextPressureInput input);
    ContextPressureSnapshot? GetPressure(string conversationId);

    Task<CompactionResult> CompactAsync(CompactionRequest request, CancellationToken ct = default);

    bool RequestEngineReset(string conversationId);

    void ForgetCompaction(string conversationId);

    bool IsDegraded(string conversationId);
    bool EngineResetFailed(string conversationId);

    IReadOnlyList<ContextPressureSnapshot> RecentPressure(int max = 50);
    IReadOnlyList<CompactionResult> RecentCompactions(int max = 50);

    event Action? Changed;
}


public sealed record ContextPressureUpdated(string ConversationId, double PressureRatio, ContextPressureState State, bool Estimated) : DomainEvent
{
    public override string EventName => "context.pressure.updated";
    public override string Summary => $"Context pressure {PressureRatio:P0} [{State}] for {ConversationId}{(Estimated ? " (estimated)" : "")}";
}

public sealed record ContextCompactionStarted(string ConversationId, int SourceMessages, bool Manual) : DomainEvent
{
    public override string EventName => "context.compaction.started";
    public override string Summary => $"Compaction started for {ConversationId} ({SourceMessages} source turn(s){(Manual ? ", manual" : "")})";
}

public sealed record ContextCompactionCompleted(string ConversationId, int SummaryTokens, int SourceTokens, double ElapsedMs) : DomainEvent
{
    public override string EventName => "context.compaction.completed";
    public override string Summary => $"Compaction completed for {ConversationId}: {SourceTokens}→{SummaryTokens} tokens ({ElapsedMs:0} ms)";
}

public sealed record ContextCompactionFailed(string ConversationId, string Stage, string RedactedReason) : DomainEvent
{
    public override string EventName => "context.compaction.failed";
    public override string Summary => $"Compaction failed for {ConversationId} at {Stage}: {RedactedReason}";
}

public sealed record ContextLiveWindowTrimmed(string ConversationId, int RoundsArchived, int TokensFreed) : DomainEvent
{
    public override string EventName => "context.live_window.trimmed";
    public override string Summary => $"Live window trimmed for {ConversationId}: {RoundsArchived} round(s) archived, ~{TokensFreed} tokens freed";
}

public sealed record ContextEngineContextReset(string ConversationId, bool Confirmed) : DomainEvent
{
    public override string EventName => "context.engine_context_reset";
    public override string Summary => $"Engine context reset {(Confirmed ? "confirmed" : "REQUESTED (unconfirmed)")} for {ConversationId}";
}

public sealed record ContextCompactionDegraded(string ConversationId, string RedactedReason) : DomainEvent
{
    public override string EventName => "context.compaction.degraded";
    public override string Summary => $"Conversation context DEGRADED for {ConversationId}: {RedactedReason} (live window preserved)";
}
