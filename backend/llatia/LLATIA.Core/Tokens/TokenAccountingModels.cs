using System;
using System.Collections.Generic;
using LLATIA.Core.Events;

namespace LLATIA.Core.Tokens
{

    public enum TokenAccountingMode
    {
        ExactLocalTokenizer = 0,
        ProviderReported = 1,
        ProviderEstimated = 2,
        HeuristicFallback = 3,
        Unknown = 4,
    }

    public enum TokenUsageSource
    {
        LocalChat, LocalApi, CloudProvider, AgenticStep, AgenticTask, Embedding, Rag, Eval, Scheduler, Other,
    }

    public sealed record TokenCountRequest(string? Text)
    {
        public string? ModelId { get; init; }
    }

    public sealed record TokenCountResult(int Count, TokenAccountingMode Mode, string? TokenizerId = null)
    {
        public bool IsExact => Mode == TokenAccountingMode.ExactLocalTokenizer;
    }

    public sealed record TokenUsage(
        TokenUsageSource Source,
        int InputTokens,
        int OutputTokens,
        TokenAccountingMode Mode)
    {
        public int? CachedInputTokens { get; init; }
        public int? ReasoningTokens { get; init; }
        public int? EmbeddingInputTokens { get; init; }
        public int TotalTokens => InputTokens + OutputTokens + (ReasoningTokens ?? 0) + (EmbeddingInputTokens ?? 0);
        public bool IsExact => Mode is TokenAccountingMode.ExactLocalTokenizer or TokenAccountingMode.ProviderReported;
        public string? TokenizerId { get; init; }
        public string Label { get; init; } = "";
        public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;
    }

    public sealed record TokenBudget
    {
        public int ContextWindow { get; init; } = 4096;
        public int? MaxInputTokens { get; init; }
        public int? MaxOutputTokens { get; init; }
        public int ReservedOutputTokens { get; init; } = 512;
        public double WarningThreshold { get; init; } = 0.85;
    }

    public sealed record TokenBudgetResult(
        bool Fits,
        bool NearLimit,
        int InputTokens,
        int EffectiveLimit,
        int Remaining,
        TokenAccountingMode Mode)
    {
        public double FillRatio => EffectiveLimit <= 0 ? 0 : Math.Min(1.0, (double)InputTokens / EffectiveLimit);
    }

    public interface ITokenCounter
    {
        TokenCountResult Count(TokenCountRequest request);
    }

    public interface ITokenAccountingService : ITokenCounter
    {
        int? CurrentContextWindow { get; }

        void Record(TokenUsage usage);

        IReadOnlyList<TokenUsage> Recent { get; }

        TokenBudgetResult CheckBudget(int inputTokens, TokenBudget? budget = null,
            TokenAccountingMode mode = TokenAccountingMode.Unknown, string? label = null);

        event Action? Changed;
    }


    public sealed record TokenUsageRecorded(TokenUsageSource UsageSource, int Input, int Output, int Total, TokenAccountingMode Mode, string Label) : DomainEvent
    {
        public override string EventName => "tokens.usage.recorded";
        public override string Summary => $"Token usage ({UsageSource}/{Label}): {Input} in + {Output} out = {Total} total ({(Mode is TokenAccountingMode.ExactLocalTokenizer or TokenAccountingMode.ProviderReported ? "exact" : "estimated")})";
    }

    public sealed record TokenBudgetWarningRaised(int InputTokens, int EffectiveLimit, double FillPercent, string Label) : DomainEvent
    {
        public override string EventName => "tokens.budget.warning";
        public override string Summary => $"Prompt near the context limit ({Label}): {InputTokens}/{EffectiveLimit} tokens ({FillPercent:0}%)";
    }

    public sealed record TokenBudgetExceeded(int InputTokens, int EffectiveLimit, string Label) : DomainEvent
    {
        public override string EventName => "tokens.budget.exceeded";
        public override string Summary => $"Prompt exceeds the usable context ({Label}): {InputTokens}/{EffectiveLimit} tokens";
    }
}
