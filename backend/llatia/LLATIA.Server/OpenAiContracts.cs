using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LLATIA.Server;



public sealed class ChatCompletionRequest
{
    [JsonPropertyName("model")] public string? Model { get; set; }
    [JsonPropertyName("messages")] public List<OpenAiMessage> Messages { get; set; } = new();
    [JsonPropertyName("stream")] public bool Stream { get; set; }
    [JsonPropertyName("stream_options")] public StreamOptions? StreamOptions { get; set; }

    [JsonPropertyName("temperature")] public float? Temperature { get; set; }
    [JsonPropertyName("top_p")] public float? TopP { get; set; }
    [JsonPropertyName("max_tokens")] public int? MaxTokens { get; set; }
    [JsonPropertyName("frequency_penalty")] public float? FrequencyPenalty { get; set; }
    [JsonPropertyName("presence_penalty")] public float? PresencePenalty { get; set; }
    [JsonPropertyName("seed")] public uint? Seed { get; set; }

    [JsonPropertyName("stop")] public JsonElement? Stop { get; set; }

    [JsonPropertyName("tools")] public List<ToolSpec>? Tools { get; set; }

    [JsonPropertyName("tool_choice")] public JsonElement? ToolChoice { get; set; }

    [JsonPropertyName("tialla_mode")] public string? TiallaMode { get; set; }
}

public sealed class StreamOptions
{
    [JsonPropertyName("include_usage")] public bool IncludeUsage { get; set; }
}

public sealed class OpenAiMessage
{
    [JsonPropertyName("role")] public string Role { get; set; } = "user";

    [JsonPropertyName("content")] public JsonElement? Content { get; set; }

    public string? GetText()
    {
        if (Content is not { } el) return null;
        if (el.ValueKind == JsonValueKind.String) return el.GetString();
        if (el.ValueKind != JsonValueKind.Array) return null;
        var sb = new System.Text.StringBuilder();
        foreach (var part in el.EnumerateArray())
            if (part.ValueKind == JsonValueKind.Object &&
                part.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() == "text" &&
                part.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                sb.Append(txt.GetString()).Append('\n');
        return sb.Length == 0 ? null : sb.ToString().TrimEnd();
    }

    public bool TryGetMediaParts(int maxUrlChars, out IReadOnlyList<string> imageUrls, out string? error)
    {
        var urls = new List<string>();
        imageUrls = urls;
        error = null;
        if (Content is not { } el || el.ValueKind != JsonValueKind.Array) return true;

        foreach (var part in el.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object ||
                !part.TryGetProperty("type", out var t) || t.ValueKind != JsonValueKind.String)
            { error = "content array entry is missing a string 'type'"; return false; }

            switch (t.GetString())
            {
                case "text":
                    break;
                case "image_url":
                    if (!part.TryGetProperty("image_url", out var imageUrl) || imageUrl.ValueKind != JsonValueKind.Object ||
                        !imageUrl.TryGetProperty("url", out var url) || url.ValueKind != JsonValueKind.String ||
                        url.GetString() is not { Length: > 0 } u)
                    { error = "image_url entry is missing image_url.url"; return false; }
                    if (u.Length > maxUrlChars)
                    { error = $"image data exceeds the {maxUrlChars / 1024} KB inline limit"; return false; }
                    urls.Add(u);
                    break;
                default:
                    error = $"unsupported content type '{t.GetString()}'";
                    return false;
            }
        }
        return true;
    }

    [JsonPropertyName("name")] public string? Name { get; set; }

    [JsonPropertyName("tool_call_id")] public string? ToolCallId { get; set; }

    [JsonPropertyName("tool_calls")] public List<ToolCall>? ToolCalls { get; set; }
}


public sealed class EmbeddingsRequest
{
    [JsonPropertyName("model")] public string? Model { get; set; }
    [JsonPropertyName("input")] public JsonElement? Input { get; set; }
    [JsonPropertyName("encoding_format")] public string? EncodingFormat { get; set; }
    [JsonPropertyName("user")] public string? User { get; set; }
}

public sealed class EmbeddingsResponse
{
    [JsonPropertyName("object")] public string Object { get; set; } = "list";
    [JsonPropertyName("data")] public List<EmbeddingData> Data { get; set; } = new();
    [JsonPropertyName("model")] public string Model { get; set; } = "";
    [JsonPropertyName("usage")] public EmbeddingsUsage? Usage { get; set; }
}

public sealed class EmbeddingData
{
    [JsonPropertyName("object")] public string Object { get; set; } = "embedding";
    [JsonPropertyName("embedding")] public float[] Embedding { get; set; } = [];
    [JsonPropertyName("index")] public int Index { get; set; }
}

public sealed class EmbeddingsUsage
{
    [JsonPropertyName("prompt_tokens")] public int PromptTokens { get; set; }
    [JsonPropertyName("total_tokens")] public int TotalTokens { get; set; }
}


public sealed class ToolSpec
{
    [JsonPropertyName("type")] public string Type { get; set; } = "function";
    [JsonPropertyName("function")] public FunctionSpec Function { get; set; } = new();
}

public sealed class FunctionSpec
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("parameters")] public JsonElement? Parameters { get; set; }
}

public sealed class ToolCall
{
    [JsonPropertyName("index")] public int? Index { get; set; }
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "function";
    [JsonPropertyName("function")] public FunctionCall Function { get; set; } = new();
}

public sealed class FunctionCall
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";

    [JsonPropertyName("arguments")] public string Arguments { get; set; } = "{}";
}


public sealed class ChatCompletionResponse
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("object")] public string Object { get; set; } = "chat.completion";
    [JsonPropertyName("created")] public long Created { get; set; }
    [JsonPropertyName("model")] public string Model { get; set; } = "";
    [JsonPropertyName("choices")] public List<MessageChoice> Choices { get; set; } = new();
    [JsonPropertyName("usage")] public Usage Usage { get; set; } = new();
}

public sealed class MessageChoice
{
    [JsonPropertyName("index")] public int Index { get; set; }
    [JsonPropertyName("message")] public OpenAiMessage Message { get; set; } = new();
    [JsonPropertyName("finish_reason")] public string? FinishReason { get; set; }
}

public sealed class Usage
{
    [JsonPropertyName("prompt_tokens")] public int PromptTokens { get; set; }
    [JsonPropertyName("completion_tokens")] public int CompletionTokens { get; set; }
    [JsonPropertyName("total_tokens")] public int TotalTokens { get; set; }
}


public sealed class ChatCompletionChunk
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("object")] public string Object { get; set; } = "chat.completion.chunk";
    [JsonPropertyName("created")] public long Created { get; set; }
    [JsonPropertyName("model")] public string Model { get; set; } = "";
    [JsonPropertyName("choices")] public List<ChunkChoice> Choices { get; set; } = new();
    [JsonPropertyName("usage")] public Usage? Usage { get; set; }
}

public sealed class ChunkChoice
{
    [JsonPropertyName("index")] public int Index { get; set; }
    [JsonPropertyName("delta")] public Delta Delta { get; set; } = new();
    [JsonPropertyName("finish_reason")] public string? FinishReason { get; set; }
}

public sealed class Delta
{
    [JsonPropertyName("role")] public string? Role { get; set; }
    [JsonPropertyName("content")] public string? Content { get; set; }

    [JsonPropertyName("tool_calls")] public List<ToolCall>? ToolCalls { get; set; }
}


public sealed class ModelList
{
    [JsonPropertyName("object")] public string Object { get; set; } = "list";
    [JsonPropertyName("data")] public List<ModelInfo> Data { get; set; } = new();
}

public sealed class ModelInfo
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("object")] public string Object { get; set; } = "model";
    [JsonPropertyName("created")] public long Created { get; set; }
    [JsonPropertyName("owned_by")] public string OwnedBy { get; set; } = "llatia";

    [JsonPropertyName("tialla_capabilities")] public List<string>? TiallaCapabilities { get; set; }
    [JsonPropertyName("tialla_endpoint_id")] public string? TiallaEndpointId { get; set; }
    [JsonPropertyName("tialla_provider")] public string? TiallaProvider { get; set; }
    [JsonPropertyName("tialla_available")] public bool? TiallaAvailable { get; set; }
    [JsonPropertyName("tialla_local")] public bool? TiallaLocal { get; set; }
    [JsonPropertyName("tialla_context_window")] public int? TiallaContextWindow { get; set; }
}


public sealed class ModelCapabilityList
{
    [JsonPropertyName("object")] public string Object { get; set; } = "tialla.model_capability_list";
    [JsonPropertyName("data")] public List<ModelCapabilityInfo> Data { get; set; } = new();
}

public sealed class ModelCapabilityInfo
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("endpoint_id")] public string EndpointId { get; set; } = "";
    [JsonPropertyName("display_name")] public string DisplayName { get; set; } = "";
    [JsonPropertyName("provider")] public string Provider { get; set; } = "";
    [JsonPropertyName("model_id")] public string ModelId { get; set; } = "";
    [JsonPropertyName("capabilities")] public List<string> Capabilities { get; set; } = new();
    [JsonPropertyName("available")] public bool Available { get; set; }
    [JsonPropertyName("selectable")] public bool Selectable { get; set; }
    [JsonPropertyName("local")] public bool Local { get; set; }
    [JsonPropertyName("latency_class")] public string LatencyClass { get; set; } = "";
    [JsonPropertyName("cost_class")] public string CostClass { get; set; } = "";
    [JsonPropertyName("context_window")] public int? ContextWindow { get; set; }
    [JsonPropertyName("detail")] public string Detail { get; set; } = "";
}
