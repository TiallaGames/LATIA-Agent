
using System;
using LLATIA.Core.Events;

namespace LLATIA.Core.Generation;

public sealed class GenerationBudgetService : IGenerationBudgetService
{
    private static readonly string[] LongHints =
    {
        "detailed", "in detail", "complete", "full document", "full code", "entire", "long", "step by step",
        "step-by-step", "continue", "write code", "technical document", "in depth", "in-depth", "comprehensive",
        "thorough", "elaborate", "essay", "everything", "walk me through", "full implementation", "whole",
        "详细", "完整", "完整输出", "完整回答", "完整文档", "全文", "长文", "长回答", "继续", "续写",
        "逐步", "一步步", "分步骤", "技术文档", "实现代码", "完整代码", "全部", "全面", "深入",
        "详尽", "展开", "不要省略", "不要简略", "尽可能详细", "系统性", "完整实现",
    };
    private static readonly string[] ShortHints =
    {
        "briefly", "in one sentence", "one line", "tl;dr", "tldr", "short answer", "in short", "concise", "summarize in",
        "简单", "简短", "简洁", "一句话", "一行", "简要", "概括", "总结一下",
    };

    private readonly GenerationBudgetPolicy _policy;
    private readonly IDomainEventBus? _bus;

    public GenerationBudgetService(GenerationBudgetPolicy? policy = null, IDomainEventBus? bus = null)
    {
        _policy = (policy ?? GenerationBudgetPolicy.Default).Normalized();
        _bus = bus;
    }

    public GenerationBudgetPolicy Policy => _policy;

    public GenerationAnswerKind DetectAnswerKind(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return GenerationAnswerKind.Default;
        var p = prompt!.ToLowerInvariant();
        foreach (var h in LongHints) if (p.Contains(h, StringComparison.Ordinal)) return GenerationAnswerKind.Long;
        foreach (var h in ShortHints) if (p.Contains(h, StringComparison.Ordinal)) return GenerationAnswerKind.Short;
        return prompt.Length > 600 ? GenerationAnswerKind.Long : GenerationAnswerKind.Default;
    }

    public GenerationBudget Compute(GenerationBudgetRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var ctxSize = Math.Max(256, request.ContextSize);
        var safety = _policy.ContextSafetyMarginTokens;
        var remainingAfterPrompt = Math.Max(0, ctxSize - Math.Max(0, request.EstimatedPromptTokens) - safety);

        GenerationAnswerKind kind;
        int desiredCompletion;
        if (request.UserMaxTokens is { } um && um > 0)
        {
            kind = GenerationAnswerKind.Default;
            desiredCompletion = Math.Clamp(um, 1, _policy.MaxUserMaxTokens);
        }
        else
        {
            kind = DetectAnswerKind(request.Prompt);
            desiredCompletion = kind switch
            {
                GenerationAnswerKind.Long => Math.Max(_policy.LongAnswerTokens, (int)(remainingAfterPrompt * _policy.LongAnswerContextFraction)),
                GenerationAnswerKind.Short => _policy.ShortAnswerTokens,
                _ => Math.Max(_policy.DefaultAnswerTokens, (int)(remainingAfterPrompt * _policy.DefaultAnswerContextFraction)),
            };
        }

        var reserved = Math.Min(desiredCompletion, remainingAfterPrompt);
        var perSegment = Math.Min(Math.Max(1, reserved), _policy.PerSegmentTokenCap);

        var assemblerBudget = Math.Max(_policy.MinRemainingContextTokens, ctxSize - perSegment - safety);
        var tooFull = remainingAfterPrompt < _policy.MinRemainingContextTokens;

        var budget = new GenerationBudget
        {
            ConversationId = string.IsNullOrWhiteSpace(request.ConversationId) ? "default" : request.ConversationId,
            AnswerKind = kind,
            ContextSize = ctxSize,
            EstimatedPromptTokens = Math.Max(0, request.EstimatedPromptTokens),
            ReservedCompletionTokens = reserved,
            AssemblerContextBudget = assemblerBudget,
            PerSegmentMaxTokens = perSegment,
            RemainingContextTokens = Math.Max(0, remainingAfterPrompt),
            SafetyMarginTokens = safety,
            RecoverableTooFull = tooFull,
            Note = tooFull
                ? "prompt leaves too little room — trim/compact before answering"
                : $"{kind} answer; reserved {reserved} of {ctxSize} tokens",
        };

        Publish(new GenerationBudgetComputed(budget.ConversationId, kind, reserved, budget.RemainingContextTokens));
        return budget;
    }

    public ContinuationDecision Decide(GenerationFinishReason finishReason, int completedContinuationSegments,
        bool contextPressureHigh, bool producedNewText, bool userCancelled)
    {
        if (userCancelled)
            return new ContinuationDecision(false, false, ContinuationStopReason.Cancelled);
        if (!_policy.AutoContinueEnabled || _policy.MaxContinuationSegments <= 0)
            return new ContinuationDecision(false, false, ContinuationStopReason.AutoContinueDisabled);
        if (!GenerationFinish.IsLengthLimited(finishReason))
            return new ContinuationDecision(false, false, ContinuationStopReason.NotLengthLimited);
        if (completedContinuationSegments >= _policy.MaxContinuationSegments)
            return new ContinuationDecision(false, false, ContinuationStopReason.SegmentCapReached);
        if (!producedNewText)
            return new ContinuationDecision(false, false, ContinuationStopReason.NoNewText);

        var rebuild = finishReason == GenerationFinishReason.ContextWindowFull || contextPressureHigh;
        return new ContinuationDecision(true, rebuild, ContinuationStopReason.NotStopped);
    }

    private void Publish(DomainEvent evt) { try { _bus?.Publish(evt with { Source = "GenerationBudget" }); } catch { } }
}
