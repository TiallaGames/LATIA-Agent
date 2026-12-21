using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Services.Messaging;

public sealed record ExternalMessageRequest
{
    public required string Platform { get; init; }

    public required string AccountId { get; init; }

    public required string ConversationId { get; init; }

    public required string ConversationType { get; init; }

    public required string SenderId { get; init; }

    public required string PlatformMessageId { get; init; }

    public required string Text { get; init; }

    public string? Title { get; init; }

    public string? Personality { get; init; }

    public IReadOnlyList<ExternalMessageAttachment> Attachments { get; init; } = [];
}

public sealed record ExternalMessageReply(string SessionId, string Content);

public sealed record ExternalMessageAttachment(
    string Id,
    string FileName,
    string MediaType,
    long? Size);

public sealed record ExternalApprovalResponse
{
    public required string Platform { get; init; }

    public required string AccountId { get; init; }

    public required string ConversationId { get; init; }

    public required string ConversationType { get; init; }

    public required string SenderId { get; init; }

    public required string SessionId { get; init; }

    public required string RequestId { get; init; }

    public required string Choice { get; init; }
}

public enum ExternalDeliveryState
{
    Pending,
    Attempting,
    Delivered,
    Failed,
    Abandoned,
}

public enum ExternalDeliveryDisposition
{
    SendNow,
    AlreadyDelivered,
    AwaitRecovery,
}

public sealed record ExternalDeliveryCreate
{
    public required string SessionKey { get; init; }

    public required string Platform { get; init; }

    public required string AccountId { get; init; }

    public required string DestinationId { get; init; }

    public required string ConversationType { get; init; }

    public required string PlatformMessageId { get; init; }

    public required string Content { get; init; }

    public int PartNumber { get; init; } = 1;

    public int PartCount { get; init; } = 1;
}

public sealed record ExternalDeliveryRegistration(
    string ObligationId,
    ExternalDeliveryDisposition Disposition);

public sealed record ExternalDeliveryRecovery(
    string ObligationId,
    string SessionKey,
    string Platform,
    string AccountId,
    string DestinationId,
    string ConversationType,
    string PlatformMessageId,
    string Content,
    int PartNumber,
    int PartCount,
    int RecoveryAttempts,
    bool NeedsRecoveryMarker);

public interface IExternalMessageDeliveryLedger
{
    Task<IReadOnlyList<ExternalDeliveryRegistration>> RegisterAsync(
        IReadOnlyList<ExternalDeliveryCreate> obligations,
        CancellationToken cancellationToken = default);

    Task MarkAttemptingAsync(
        string obligationId,
        CancellationToken cancellationToken = default);

    Task MarkDeliveredAsync(
        string obligationId,
        string? platformReceiptId = null,
        CancellationToken cancellationToken = default);

    Task MarkFailedAsync(
        string obligationId,
        string? errorCode = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ExternalDeliveryRecovery>> ClaimRecoverableAsync(
        string platform,
        string accountId,
        CancellationToken cancellationToken = default);
}

public interface IExternalMessageAgent
{
    bool IsReady { get; }

    Task<string> ResolveSessionAsync(
        ExternalMessageRequest request,
        CancellationToken cancellationToken = default);

    Task<ExternalMessageReply> ReplyAsync(
        ExternalMessageRequest request,
        CancellationToken cancellationToken = default);

    Task<bool> RespondApprovalAsync(
        ExternalApprovalResponse response,
        CancellationToken cancellationToken = default);
}
