
using System;
using System.Collections.Generic;
using System.Linq;

namespace LLATIA.Core.Ai.Providers;

public readonly record struct AiProviderId(string Value)
{
    public static AiProviderId From(string? raw)
    {
        var s = (raw ?? string.Empty).Trim().ToLowerInvariant();
        var chars = s.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '-').ToArray();
        return new AiProviderId(new string(chars).Trim('-'));
    }
    public bool IsEmpty => string.IsNullOrEmpty(Value);
    public override string ToString() => Value;
}

public enum AiProviderKind
{
    OpenAiCompatible,
    LocalOpenAiCompatible,
    ClaudeNative,
    DeepSeekCompatible,
    CustomHttpGateway,
    Offline
}

public enum AiProviderStatus { Disabled, NotConfigured, Configured, Validated, Failed, NotImplemented }

[Flags]
public enum AiProviderCapabilities
{
    None = 0,
    Chat = 1 << 0,
    Streaming = 1 << 1,
    ToolsNative = 1 << 2,
    ToolsPromptFallback = 1 << 3,
    JsonMode = 1 << 4,
    Embeddings = 1 << 5,
    Vision = 1 << 6,
    Audio = 1 << 7,
    Code = 1 << 8,
    LongContext = 1 << 9,
    UsageReporting = 1 << 10,
    NativeSystemPrompt = 1 << 11,
    NativeToolMessages = 1 << 12
}

public enum AiProviderErrorKind
{
    AuthFailure, RateLimited, Timeout, UnsupportedCapability, InvalidRequest,
    ProviderUnavailable, NetworkFailure, ContentRefusal, Cancelled, Unknown
}

public sealed record AiProviderError(AiProviderErrorKind Kind, string Message, int? StatusCode = null, bool Retryable = false)
{
    public static AiProviderError FromHttpStatus(int status, string? detail = null)
    {
        var msg = string.IsNullOrWhiteSpace(detail) ? $"HTTP {status}" : $"HTTP {status}: {detail}";
        return status switch
        {
            401 or 403 => new AiProviderError(AiProviderErrorKind.AuthFailure, msg, status),
            429 => new AiProviderError(AiProviderErrorKind.RateLimited, msg, status, Retryable: true),
            408 => new AiProviderError(AiProviderErrorKind.Timeout, msg, status, Retryable: true),
            400 or 404 or 422 => new AiProviderError(AiProviderErrorKind.InvalidRequest, msg, status),
            >= 500 => new AiProviderError(AiProviderErrorKind.ProviderUnavailable, msg, status, Retryable: true),
            _ => new AiProviderError(AiProviderErrorKind.Unknown, msg, status),
        };
    }

    public static AiProviderError CancelledError() => new(AiProviderErrorKind.Cancelled, "Request cancelled.");
    public static AiProviderError TimeoutError() => new(AiProviderErrorKind.Timeout, "Request timed out.", Retryable: true);
    public static AiProviderError Network(string message) => new(AiProviderErrorKind.NetworkFailure, message, Retryable: true);
    public static AiProviderError NotImplementedError(AiProviderKind kind) =>
        new(AiProviderErrorKind.UnsupportedCapability, $"Provider kind '{kind}' has no implemented adapter (placeholder only).");
}

public static class AiProviderRedaction
{
    public static string RedactUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "(not set)";
        try
        {
            var u = new Uri(url, UriKind.Absolute);
            return u.IsDefaultPort ? $"{u.Scheme}://{u.Host}" : $"{u.Scheme}://{u.Host}:{u.Port}";
        }
        catch { return "(invalid url)"; }
    }
}

public sealed record AiProviderEndpoint
{
    public required AiProviderId Id { get; init; }
    public AiProviderKind Kind { get; init; } = AiProviderKind.OpenAiCompatible;
    public string DisplayName { get; init; } = "";
    public string BaseUrl { get; init; } = "";
    public string ModelId { get; init; } = "";
    public string ApiKeyRef { get; init; } = "";
    public bool Enabled { get; init; }
    public int TimeoutSeconds { get; init; } = 120;
    public int MaxRetries { get; init; } = 0;
    public AiProviderCapabilities CapabilityOverrides { get; init; } = AiProviderCapabilities.None;
    public IReadOnlyList<string> DefaultRouteKinds { get; init; } = Array.Empty<string>();
    public bool AllowAsCloudFallback { get; init; }

    public bool IsLocal => Kind == AiProviderKind.LocalOpenAiCompatible;
    public string Name => string.IsNullOrWhiteSpace(DisplayName) ? Id.Value : DisplayName;
    public string RedactedBaseUrl => AiProviderRedaction.RedactUrl(BaseUrl);
    public bool HasKey => !string.IsNullOrWhiteSpace(ApiKeyRef);
}

public sealed record AiProviderDescriptor
{
    public required AiProviderId Id { get; init; }
    public AiProviderKind Kind { get; init; }
    public string DisplayName { get; init; } = "";
    public string ModelId { get; init; } = "";
    public string RedactedBaseUrl { get; init; } = "";
    public AiProviderCapabilities Capabilities { get; init; } = AiProviderCapabilities.None;
    public AiProviderStatus Status { get; init; } = AiProviderStatus.NotConfigured;
    public bool Enabled { get; init; }
    public bool IsLocal { get; init; }
    public bool Implemented { get; init; }
    public string? LastError { get; init; }
    public DateTimeOffset? LastValidatedUtc { get; init; }
    public bool HasKey { get; init; }
}

public sealed record AiProviderUsage(int PromptTokens, int CompletionTokens, int TotalTokens);

public sealed record AiProviderRequest
{
    public required IReadOnlyList<ChatMessage> Messages { get; init; }
    public string? SystemPrompt { get; init; }
    public AiSamplingOptions Sampling { get; init; } = AiSamplingOptions.Default;
    public string? ModelOverride { get; init; }
    internal bool? LocalThinking { get; init; }
    internal string? LocalReasoningEffort { get; init; }
    public string? CorrelationId { get; init; }

    public IReadOnlyList<AiToolDefinition>? Tools { get; init; }
    public AiToolChoice? ToolChoice { get; init; }
    public AiToolCallMode ToolCallMode { get; init; } = AiToolCallMode.NativePreferred;
    public string? ResponseFormat { get; init; }
    public IReadOnlyList<AiToolResultMessage>? ToolResults { get; init; }
}

public sealed record AiProviderResponse
{
    public bool Success { get; init; }
    public string Text { get; init; } = "";
    public AiFinishReason FinishReason { get; init; } = AiFinishReason.Unknown;
    public AiProviderUsage? Usage { get; init; }
    public AiProviderError? Error { get; init; }
    public IReadOnlyList<AiToolCall> ToolCalls { get; init; } = Array.Empty<AiToolCall>();

    public static AiProviderResponse Ok(string text, AiFinishReason finish, AiProviderUsage? usage = null) =>
        new() { Success = true, Text = text, FinishReason = finish, Usage = usage };
    public static AiProviderResponse Fail(AiProviderError error) =>
        new() { Success = false, Error = error, FinishReason = error.Kind == AiProviderErrorKind.Cancelled ? AiFinishReason.Cancelled : AiFinishReason.Error };
}

public sealed record AiProviderStreamChunk
{
    public string TextDelta { get; init; } = "";
    public string ReasoningDelta { get; init; } = "";
    public bool IsFinal { get; init; }
    public AiFinishReason? FinishReason { get; init; }
    public AiProviderUsage? Usage { get; init; }
    public AiProviderError? Error { get; init; }
    public IReadOnlyList<AiToolCall>? ToolCalls { get; init; }

    public static AiProviderStreamChunk Delta(string text) => new() { TextDelta = text };
    public static AiProviderStreamChunk Reasoning(string text) => new() { ReasoningDelta = text };
    public static AiProviderStreamChunk Final(AiFinishReason reason, AiProviderUsage? usage = null, IReadOnlyList<AiToolCall>? toolCalls = null) =>
        new() { IsFinal = true, FinishReason = reason, Usage = usage, ToolCalls = toolCalls };
    public static AiProviderStreamChunk Fail(AiProviderError error) =>
        new() { IsFinal = true, Error = error, FinishReason = error.Kind == AiProviderErrorKind.Cancelled ? AiFinishReason.Cancelled : AiFinishReason.Error };
}

public sealed record AiProviderValidationResult(bool Ok, string Message, AiProviderError? Error = null);
