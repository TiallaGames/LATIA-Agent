
using System;
using LLATIA.Core.Ai;
using LLATIA.Core.Events;

namespace LLATIA.Core.Generation;


public enum GenerationFinishReason
{
    Unknown = 0,
    Completed = 1,
    StopSequence = 2,
    MaxOutputTokens = 3,
    ContextWindowFull = 4,
    ProviderLengthLimit = 5,
    Cancelled = 6,
    Error = 7,
}

public static class GenerationFinish
{
    public static GenerationFinishReason Map(AiFinishReason raw, bool contextNearFull) => raw switch
    {
        AiFinishReason.EndOfSequence => GenerationFinishReason.Completed,
        AiFinishReason.StopSequence => GenerationFinishReason.StopSequence,
        AiFinishReason.LengthLimit => contextNearFull ? GenerationFinishReason.ContextWindowFull : GenerationFinishReason.MaxOutputTokens,
        AiFinishReason.Cancelled => GenerationFinishReason.Cancelled,
        AiFinishReason.Error => GenerationFinishReason.Error,
        AiFinishReason.ToolCalls => GenerationFinishReason.Completed,
        AiFinishReason.ContentFilter => GenerationFinishReason.Completed,
        _ => GenerationFinishReason.Unknown,
    };

    public static bool IsLengthLimited(GenerationFinishReason r) =>
        r is GenerationFinishReason.MaxOutputTokens or GenerationFinishReason.ContextWindowFull or GenerationFinishReason.ProviderLengthLimit;

    public static string Describe(GenerationFinishReason r) => r switch
    {
        GenerationFinishReason.Completed => "Finished",
        GenerationFinishReason.StopSequence => "Finished",
        GenerationFinishReason.MaxOutputTokens => "Continuing the long answer…",
        GenerationFinishReason.ContextWindowFull => "Optimizing context to continue…",
        GenerationFinishReason.ProviderLengthLimit => "Continuing the long answer…",
        GenerationFinishReason.Cancelled => "Stopped",
        GenerationFinishReason.Error => "Error",
        _ => "Finished",
    };
}


public enum GenerationAnswerKind { Short = 0, Default = 1, Long = 2 }

public sealed record GenerationBudgetPolicy
{
    public int ShortAnswerTokens { get; init; } = 384;
    public int DefaultAnswerTokens { get; init; } = 1536;
    public int LongAnswerTokens { get; init; } = 8192;

    public double LongAnswerContextFraction { get; init; } = 0.7;
    public double DefaultAnswerContextFraction { get; init; } = 0.30;

    public int MaxContinuationSegments { get; init; } = 6;
    public int PerSegmentTokenCap { get; init; } = 8192;
    public int MinRemainingContextTokens { get; init; } = 256;
    public int ContextSafetyMarginTokens { get; init; } = 192;

    public bool AutoContinueEnabled { get; init; } = true;
    public int MaxUserMaxTokens { get; init; } = 8192;

    public static GenerationBudgetPolicy Default { get; } = new();

    public GenerationBudgetPolicy Normalized() => this with
    {
        ShortAnswerTokens = Math.Clamp(ShortAnswerTokens, 32, 8192),
        DefaultAnswerTokens = Math.Clamp(DefaultAnswerTokens, 64, 16384),
        LongAnswerTokens = Math.Clamp(LongAnswerTokens, 128, 65536),
        LongAnswerContextFraction = Math.Clamp(LongAnswerContextFraction, 0.1, 0.95),
        DefaultAnswerContextFraction = Math.Clamp(DefaultAnswerContextFraction, 0.05, 0.9),
        MaxContinuationSegments = Math.Clamp(MaxContinuationSegments, 0, 16),
        PerSegmentTokenCap = Math.Clamp(PerSegmentTokenCap, 64, 32768),
        MinRemainingContextTokens = Math.Max(32, MinRemainingContextTokens),
        ContextSafetyMarginTokens = Math.Max(0, ContextSafetyMarginTokens),
        MaxUserMaxTokens = Math.Clamp(MaxUserMaxTokens, 128, 32768),
    };
}

public sealed record GenerationBudgetRequest
{
    public required string ConversationId { get; init; }
    public string Prompt { get; init; } = "";
    public int ContextSize { get; init; } = 4096;
    public int EstimatedPromptTokens { get; init; }
    public int? UserMaxTokens { get; init; }
}

public sealed record GenerationBudget
{
    public required string ConversationId { get; init; }
    public GenerationAnswerKind AnswerKind { get; init; }
    public int ContextSize { get; init; }
    public int EstimatedPromptTokens { get; init; }
    public int ReservedCompletionTokens { get; init; }
    public int AssemblerContextBudget { get; init; }
    public int PerSegmentMaxTokens { get; init; }
    public int RemainingContextTokens { get; init; }
    public int SafetyMarginTokens { get; init; }
    public bool RecoverableTooFull { get; init; }
    public string Note { get; init; } = "";
}


public enum ContinuationStopReason
{
    NotStopped = 0, NormalFinish = 1, SegmentCapReached = 2, Cancelled = 3,
    NoNewText = 4, AutoContinueDisabled = 5, NotLengthLimited = 6,
}

public sealed record ContinuationDecision(bool ShouldContinue, bool NeedsContextRebuild, ContinuationStopReason StopReason);


public interface IGenerationBudgetService
{
    GenerationBudgetPolicy Policy { get; }

    GenerationBudget Compute(GenerationBudgetRequest request);

    ContinuationDecision Decide(GenerationFinishReason finishReason, int completedContinuationSegments,
        bool contextPressureHigh, bool producedNewText, bool userCancelled);

    GenerationAnswerKind DetectAnswerKind(string? prompt);
}


public static class ContinuationText
{
    public static string Merge(string existing, string next, int maxOverlap = 240)
    {
        if (string.IsNullOrEmpty(next)) return existing ?? "";
        if (string.IsNullOrEmpty(existing)) return next;

        var window = Math.Min(maxOverlap, Math.Min(existing.Length, next.Length));
        for (var len = window; len > 0; len--)
        {
            var tail = existing.AsSpan(existing.Length - len, len);
            var head = next.AsSpan(0, len);
            if (tail.SequenceEqual(head))
                return existing + next[len..];
        }
        var needsSpace = !char.IsWhiteSpace(existing[^1]) && !char.IsWhiteSpace(next[0]);
        return existing + (needsSpace ? " " : "") + next;
    }
}


public sealed record GenerationBudgetComputed(string ConversationId, GenerationAnswerKind Kind, int ReservedCompletion, int RemainingContext) : DomainEvent
{
    public override string EventName => "generation.budget.computed";
    public override string Summary => $"Generation budget for {ConversationId}: {Kind}, reserved {ReservedCompletion} tok, remaining ctx {RemainingContext}";
}

public sealed record GenerationLengthLimitHit(string ConversationId, GenerationFinishReason Reason, int Segment) : DomainEvent
{
    public override string EventName => "generation.length_limit_hit";
    public override string Summary => $"Generation length limit for {ConversationId}: {Reason} (segment {Segment})";
}

public sealed record GenerationContinuationStarted(string ConversationId, int Segment, bool Rebuilt) : DomainEvent
{
    public override string EventName => "generation.continuation.started";
    public override string Summary => $"Continuation segment {Segment} for {ConversationId}{(Rebuilt ? " (context rebuilt)" : "")}";
}

public sealed record GenerationContinuationCompleted(string ConversationId, int Segments, GenerationFinishReason FinalReason) : DomainEvent
{
    public override string EventName => "generation.continuation.completed";
    public override string Summary => $"Continuation completed for {ConversationId}: {Segments} segment(s), final {FinalReason}";
}

public sealed record GenerationContinuationFailed(string ConversationId, ContinuationStopReason Reason) : DomainEvent
{
    public override string EventName => "generation.continuation.failed";
    public override string Summary => $"Continuation could not finish the answer for {ConversationId}: {Reason}";
}

public sealed record GenerationContextRebuiltForContinuation(string ConversationId, int Segment) : DomainEvent
{
    public override string EventName => "generation.context_rebuilt_for_continuation";
    public override string Summary => $"Live context rebuilt before continuation for {ConversationId} (segment {Segment})";
}

public sealed record GenerationPartialPersisted(string ConversationId, int Segment) : DomainEvent
{
    public override string EventName => "generation.partial_persisted";
    public override string Summary => $"Partial answer persisted for {ConversationId} (segment {Segment})";
}
