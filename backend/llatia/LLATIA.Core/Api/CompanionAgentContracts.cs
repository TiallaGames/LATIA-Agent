using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Api;

public sealed record CompanionAccess(string KeyId, CompanionPairing Pairing, Func<bool> IsAuthorized);

public sealed record CompanionRunRequest(
    string RequestId,
    string PlayerId,
    string ConversationId,
    string Mode,
    string Message,
    string Channel,
    string? CharacterPrompt = null,
    bool RecallHistory = true,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ApprovalMode = null);

public sealed record CompanionApprovalRequest(string RequestId, string Choice);

public sealed record CompanionApprovalModeRequest(string Mode);

public sealed record CompanionApproval(string RequestId, string Tool, string Description, string Target, int TimeoutSeconds, IReadOnlyList<string>? Choices = null);

public sealed record CompanionRunEvent(long Sequence, string Type, JsonElement Payload);

public sealed record CompanionFileChange(string Path, string Action);

public sealed record CompanionRunSnapshot(
    string RunId,
    string RequestId,
    string ConversationId,
    string Mode,
    string Status,
    string Text,
    string? FinishReason,
    string? Error,
    long InputTokens,
    long OutputTokens,
    int ToolErrors,
    IReadOnlyList<CompanionFileChange> FileChanges,
    long Cursor,
    bool Reset,
    IReadOnlyList<CompanionApproval> PendingApprovals,
    IReadOnlyList<CompanionRunEvent> Events)
{
    public bool Terminal => Status is "completed" or "completed_with_errors" or "failed" or "cancelled" or "interrupted";
}

public sealed record CompanionStatus(
    bool LocalModelReady, bool TasksEnabled, bool EditsRequireApproval,
    bool TasksUseConfiguredModel, bool TerminalEnabled, int ApiVersion = 1, bool SupportsApprovalMode = true);

public sealed record CompanionMemorySnapshot(IReadOnlyList<string> Memory, IReadOnlyList<string> User);

public sealed record CompanionMemoryMutation(string Target, string Action, string? Content, string? OldText);

public sealed class CompanionApiException(int statusCode, string code, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
}

public interface ICompanionAgentApi
{
    Task<CompanionStatus> GetStatusAsync(CompanionAccess access, CancellationToken cancellationToken);
    Task<CompanionRunSnapshot> StartRunAsync(CompanionAccess access, CompanionRunRequest request, CancellationToken cancellationToken);
    Task<CompanionRunSnapshot> GetRunAsync(CompanionAccess access, string runId, long after, CancellationToken cancellationToken);
    Task<CompanionRunSnapshot> CancelRunAsync(CompanionAccess access, string runId, CancellationToken cancellationToken);
    Task<CompanionRunSnapshot> RespondAsync(CompanionAccess access, string runId, CompanionApprovalRequest request, CancellationToken cancellationToken);
    Task<CompanionRunSnapshot> SetApprovalModeAsync(CompanionAccess access, string runId, CompanionApprovalModeRequest request, CancellationToken cancellationToken);
    Task<CompanionMemorySnapshot> GetMemoryAsync(CompanionAccess access, string playerId, CancellationToken cancellationToken);
    Task<CompanionMemorySnapshot> MutateMemoryAsync(CompanionAccess access, string playerId, CompanionMemoryMutation request, CancellationToken cancellationToken);
}
