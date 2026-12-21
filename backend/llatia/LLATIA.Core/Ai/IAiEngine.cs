
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Ai;

public enum AiEngineKind
{
    Local = 0,
    Cloud = 1
}

public enum AiFinishReason
{
    Unknown = 0,

    EndOfSequence = 1,

    StopSequence = 2,

    LengthLimit = 3,

    Cancelled = 4,

    Error = 5,


    ToolCalls = 6,

    ContentFilter = 7
}

public enum ChatRole
{
    System = 0,
    User = 1,
    Assistant = 2,
    Tool = 3
}

public sealed record ChatMessage(ChatRole Role, string Content)
{
    public string? ToolCallId { get; init; }

    public IReadOnlyList<AiToolCall>? ToolCalls { get; init; }

    public IReadOnlyList<AiContentPart>? ContentParts { get; init; }

    public bool HasMedia => AiContentParts.HasMedia(ContentParts);
}

public sealed record AiSamplingOptions
{
    public float Temperature { get; init; } = 0.7f;
    public float TopP { get; init; } = 0.9f;

    public int TopK { get; init; } = 40;

    public float MinP { get; init; } = 0.05f;

    public float RepeatPenalty { get; init; } = 1.1f;

    public int PenaltyCount { get; init; } = 64;

    public float FrequencyPenalty { get; init; } = 0f;

    public float PresencePenalty { get; init; } = 0f;

    public uint? Seed { get; init; }

    public int MaxTokens { get; init; } = 512;

    public IReadOnlyList<string>? StopSequences { get; init; }


    public bool UseMirostat { get; init; } = false;

    public int MirostatVersion { get; init; } = 2;

    public float MirostatTau { get; init; } = 5.0f;

    public float MirostatEta { get; init; } = 0.1f;

    public static AiSamplingOptions Default { get; } = new();
}

public sealed record AiReasoningOptions
{
    public bool Enabled { get; init; }

    public string? Effort { get; init; }
}

public sealed record AiChatRequest
{
    public required IReadOnlyList<ChatMessage> Messages { get; init; }
    public string? SystemPrompt { get; init; }
    public AiSamplingOptions Sampling { get; init; } = AiSamplingOptions.Default;
    public AiReasoningOptions? Reasoning { get; init; }
    public bool ResetConversation { get; init; }


    public IReadOnlyList<AiToolDefinition>? Tools { get; init; }

    public AiToolChoice? ToolChoice { get; init; }

    public AiToolCallMode ToolCallMode { get; init; } = AiToolCallMode.PromptFallback;

    public string? ResponseFormat { get; init; }

    public IReadOnlyList<AiToolResultMessage>? ToolResults { get; init; }

    public static AiChatRequest FromUser(string text, string? systemPrompt = null) => new()
    {
        Messages = new[] { new ChatMessage(ChatRole.User, text) },
        SystemPrompt = systemPrompt
    };
}

public interface IAiEngine : IAsyncDisposable
{
    AiEngineKind Kind { get; }

    string ModelId { get; }

    bool IsReady { get; }

    Task InitializeAsync(CancellationToken cancellationToken = default);

    IAsyncEnumerable<string> InferStreamAsync(AiChatRequest request, CancellationToken cancellationToken = default);

    AiFinishReason LastFinishReason { get; }
}

public static class AiEngineExtensions
{
    public static async Task<string> CompleteAsync(this IAiEngine engine, AiChatRequest request, CancellationToken ct = default)
    {
        var sb = new StringBuilder();
        await foreach (var token in engine.InferStreamAsync(request, ct).ConfigureAwait(false))
            sb.Append(token);
        return sb.ToString();
    }

    public static string ToWireRole(this ChatRole role) => role switch
    {
        ChatRole.System => "system",
        ChatRole.User => "user",
        ChatRole.Assistant => "assistant",
        ChatRole.Tool => "tool",
        _ => "user"
    };

    internal static IEnumerable<ChatMessage> WithSystemPrompt(this IReadOnlyList<ChatMessage> messages, string? systemPrompt)
    {
        if (!string.IsNullOrWhiteSpace(systemPrompt) &&
            (messages.Count == 0 || messages[0].Role != ChatRole.System))
        {
            yield return new ChatMessage(ChatRole.System, systemPrompt!);
        }

        foreach (var m in messages) yield return m;
    }
}
