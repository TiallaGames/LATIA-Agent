using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Ai;

public interface IAiStructuredEngine : IAiEngine
{
    Task<AiStructuredResponse> CompleteStructuredAsync(
        AiChatRequest request,
        CancellationToken cancellationToken = default);

    IAsyncEnumerable<AiStructuredStreamChunk> InferStructuredStreamAsync(
        AiChatRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record AiStructuredStreamChunk
{
    public string TextDelta { get; init; } = "";
    public string ReasoningDelta { get; init; } = "";
    public bool IsFinal { get; init; }
    public AiFinishReason? FinishReason { get; init; }
    public IReadOnlyList<AiToolCall>? ToolCalls { get; init; }
    public int? PromptTokens { get; init; }
    public int? CompletionTokens { get; init; }
    public int? TotalTokens { get; init; }

    public static AiStructuredStreamChunk Delta(string text) => new() { TextDelta = text };

    public static AiStructuredStreamChunk Final(
        AiFinishReason finish,
        IReadOnlyList<AiToolCall>? toolCalls = null,
        int? promptTokens = null,
        int? completionTokens = null,
        int? totalTokens = null) => new()
        {
            IsFinal = true,
            FinishReason = finish,
            ToolCalls = toolCalls,
            PromptTokens = promptTokens,
            CompletionTokens = completionTokens,
            TotalTokens = totalTokens,
        };
}
