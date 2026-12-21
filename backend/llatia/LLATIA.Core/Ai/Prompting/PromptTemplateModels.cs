using System;
using System.Collections.Generic;

namespace LLATIA.Core.Ai.Prompting
{

    public enum PromptTemplateKind
    {
        Auto = 0, ChatML, Llama2, Llama3, Gemma, MistralInstruct, DeepSeek, Qwen,
        Alpaca, OpenAiCompatible, PlainCompletion, Custom, Unknown,
    }

    public enum PromptTemplateConfidence { Low = 0, Medium = 1, High = 2 }

    public enum PromptTemplateSource
    {
        GgufMetadata, ModelNameHeuristic, ProviderDescriptor, UserOverride, FallbackDefault,
    }

    public sealed record PromptTemplateDetectionRequest(string? ModelPathOrName)
    {
        public string? EmbeddedChatTemplate { get; init; }
        public string? ProviderHint { get; init; }
    }

    public sealed record PromptTemplateDescriptor(
        PromptTemplateKind Kind,
        string DisplayName,
        bool RendererSupported,
        string Markers);

    public sealed record PromptTemplateOverride(PromptTemplateKind Kind, bool IsActive);

    public sealed record PromptTemplateValidationResult(
        bool RendererSupported,
        IReadOnlyList<string> Warnings);

    public sealed record PromptTemplateDetectionResult(
        PromptTemplateKind DetectedKind,
        PromptTemplateConfidence Confidence,
        PromptTemplateSource Source,
        string Reason)
    {
        public string MetadataSummary { get; init; } = "";
        public bool OverrideActive { get; init; }
        public PromptTemplateKind EffectiveKind { get; init; } = PromptTemplateKind.Auto;
        public PromptTemplateValidationResult Validation { get; init; } = new(true, Array.Empty<string>());
        public string? ModelName { get; init; }
        public DateTimeOffset DetectedUtc { get; init; } = DateTimeOffset.UtcNow;
    }

    public interface IPromptTemplateDetector
    {
        PromptTemplateDetectionResult Detect(PromptTemplateDetectionRequest request);

        PromptTemplateDetectionResult? Current { get; }

        ChatTemplateKind EffectiveRenderKind(string? modelPathOrName);

        void ReportLoadedModel(string modelPath, string? embeddedChatTemplate);

        IReadOnlyList<PromptTemplateDescriptor> Catalog { get; }

        event Action? Changed;
    }
}
