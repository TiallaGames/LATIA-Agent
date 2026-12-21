
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Server;

public interface IAgentSessionApi
{
    Task<IReadOnlyList<SessionApiSession>> ListSessionsAsync(
        SessionApiListQuery query,
        CancellationToken cancellationToken = default);

    Task<SessionApiSession?> GetSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default);

    Task<SessionApiSession> CreateSessionAsync(
        SessionApiCreate create,
        CancellationToken cancellationToken = default);

    Task<SessionApiSession?> PatchSessionAsync(
        string sessionId,
        SessionApiPatch patch,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default);

    Task<SessionApiMessagePage?> GetMessagesAsync(
        string sessionId,
        SessionApiMessageQuery query,
        CancellationToken cancellationToken = default);

    Task<SessionApiSession?> ForkSessionAsync(
        string sessionId,
        SessionApiFork fork,
        CancellationToken cancellationToken = default);

    Task<SessionApiChatResult?> ChatAsync(
        string sessionId,
        SessionApiChatRequest request,
        CancellationToken cancellationToken = default);

    IAsyncEnumerable<SessionApiStreamEvent> StreamChatAsync(
        string sessionId,
        SessionApiChatRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record SessionApiListQuery(
    int Limit,
    int Offset,
    string? Source,
    bool IncludeChildren,
    string Archived = "exclude",
    string Order = "recent");

public sealed record SessionApiCreate(
    string Id,
    string? Model,
    string? SystemPrompt,
    bool HasTitle,
    string? Title);

public sealed record SessionApiPatch(
    bool HasTitle,
    string? Title,
    string? EndReason,
    bool? Pinned = null,
    bool? Unread = null,
    bool? Archived = null,
    bool HasProjectMembership = false,
    string? ProjectId = null);

public sealed record SessionApiMessageQuery(
    bool IsPaged,
    int Limit,
    string? Cursor);

public sealed record SessionApiSession
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("source")]
    public required string Source { get; init; }

    [JsonPropertyName("user_id")]
    public string? UserId { get; init; }

    [JsonPropertyName("model")]
    public string? Model { get; init; }

    [JsonPropertyName("title")]
    public string? Title { get; init; }

    [JsonPropertyName("started_at")]
    public double StartedAt { get; init; }

    [JsonPropertyName("ended_at")]
    public double? EndedAt { get; init; }

    [JsonPropertyName("end_reason")]
    public string? EndReason { get; init; }

    [JsonPropertyName("message_count")]
    public long? MessageCount { get; init; }

    [JsonPropertyName("tool_call_count")]
    public long? ToolCallCount { get; init; }

    [JsonPropertyName("input_tokens")]
    public long? InputTokens { get; init; }

    [JsonPropertyName("output_tokens")]
    public long? OutputTokens { get; init; }

    [JsonPropertyName("cache_read_tokens")]
    public long? CacheReadTokens { get; init; }

    [JsonPropertyName("cache_write_tokens")]
    public long? CacheWriteTokens { get; init; }

    [JsonPropertyName("reasoning_tokens")]
    public long? ReasoningTokens { get; init; }

    [JsonPropertyName("estimated_cost_usd")]
    public double? EstimatedCostUsd { get; init; }

    [JsonPropertyName("actual_cost_usd")]
    public double? ActualCostUsd { get; init; }

    [JsonPropertyName("cost_status")]
    public string? CostStatus { get; init; }

    [JsonPropertyName("cost_source")]
    public string? CostSource { get; init; }

    [JsonPropertyName("pricing_version")]
    public string? PricingVersion { get; init; }

    [JsonPropertyName("billing_mode")]
    public string? BillingMode { get; init; }

    [JsonPropertyName("api_call_count")]
    public long? ApiCallCount { get; init; }

    [JsonPropertyName("parent_session_id")]
    public string? ParentSessionId { get; init; }

    [JsonPropertyName("cwd")]
    public string? Cwd { get; init; }

    [JsonPropertyName("git_branch")]
    public string? GitBranch { get; init; }

    [JsonPropertyName("git_repo_root")]
    public string? GitRepoRoot { get; init; }

    [JsonPropertyName("profile_name")]
    public string? ProfileName { get; init; }

    [JsonPropertyName("project_id")]
    public string? ProjectId { get; init; }

    [JsonPropertyName("pinned")]
    public bool Pinned { get; init; }

    [JsonPropertyName("unread")]
    public bool Unread { get; init; }

    [JsonPropertyName("archived")]
    public bool Archived { get; init; }

    [JsonPropertyName("pinned_order")]
    public long? PinnedOrder { get; init; }

    [JsonPropertyName("manual_order")]
    public long? ManualOrder { get; init; }

    [JsonPropertyName("last_active")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? LastActive { get; init; }

    [JsonPropertyName("preview")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Preview { get; init; }

    [JsonPropertyName("_lineage_root_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LineageRootId { get; init; }

    [JsonPropertyName("has_system_prompt")]
    public bool HasSystemPrompt { get; init; }

    [JsonPropertyName("has_model_config")]
    public bool HasModelConfig { get; init; }
}

public sealed record SessionApiMessage
{
    [JsonPropertyName("id")]
    public long Id { get; init; }

    [JsonPropertyName("session_id")]
    public required string SessionId { get; init; }

    [JsonPropertyName("role")]
    public required string Role { get; init; }

    [JsonPropertyName("content")]
    public string? Content { get; init; }

    [JsonPropertyName("tool_call_id")]
    public string? ToolCallId { get; init; }

    [JsonPropertyName("tool_calls")]
    public JsonElement? ToolCalls { get; init; }

    [JsonPropertyName("tool_name")]
    public string? ToolName { get; init; }

    [JsonPropertyName("timestamp")]
    public double Timestamp { get; init; }

    [JsonPropertyName("token_count")]
    public long? TokenCount { get; init; }

    [JsonPropertyName("finish_reason")]
    public string? FinishReason { get; init; }

    [JsonPropertyName("reasoning")]
    public string? Reasoning { get; init; }

    [JsonPropertyName("reasoning_content")]
    public string? ReasoningContent { get; init; }
}

public sealed record SessionApiMessagePage(
    string SessionId,
    IReadOnlyList<SessionApiMessage> Data,
    SessionApiMessagePagination? Pagination = null);

public sealed record SessionApiMessagePagination(
    int Limit,
    int Returned,
    bool HasMore,
    string? NextCursor);

public sealed record SessionApiFork(
    string Id,
    bool HasTitle,
    string? Title);

public sealed record SessionApiChatRequest(string Message);

public sealed record SessionApiUsage
{
    [JsonPropertyName("input_tokens")]
    public long InputTokens { get; init; }

    [JsonPropertyName("output_tokens")]
    public long OutputTokens { get; init; }

    [JsonPropertyName("total_tokens")]
    public long TotalTokens { get; init; }

    [JsonPropertyName("cache_read_tokens")]
    public long CacheReadTokens { get; init; }

    [JsonPropertyName("cache_write_tokens")]
    public long CacheWriteTokens { get; init; }

    [JsonPropertyName("reasoning_tokens")]
    public long ReasoningTokens { get; init; }

    [JsonPropertyName("estimated_cost_usd")]
    public decimal? EstimatedCostUsd { get; init; }

    [JsonPropertyName("cost_status")]
    public string CostStatus { get; init; } = "unknown";

    [JsonPropertyName("cost_source")]
    public string CostSource { get; init; } = "none";

    [JsonPropertyName("pricing_version")]
    public string? PricingVersion { get; init; }

    [JsonPropertyName("billing_mode")]
    public string? BillingMode { get; init; }
}

public sealed record SessionApiChatResult(
    string SessionId,
    string Content,
    SessionApiUsage Usage,
    bool Completed,
    bool Interrupted);

public sealed record SessionApiStreamEvent(
    string Name,
    JsonElement Data);

public sealed class SessionApiOperationException : Exception
{
    public SessionApiOperationException(int statusCode, string code, string message)
        : base(message)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public int StatusCode { get; }

    public string Code { get; }
}
