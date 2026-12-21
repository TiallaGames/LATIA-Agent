using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Services.Messaging.Platforms;

[Flags]
public enum MessagePlatformCapabilities
{
    None = 0,
    Polling = 1 << 0,
    Markdown = 1 << 1,
    InboundAttachmentMetadata = 1 << 2,
    ApprovalButtons = 1 << 3,
    Reauthorization = 1 << 4,
}

public sealed record MessagePlatformDescriptor(
    string Id,
    string DisplayName,
    MessagePlatformCapabilities Capabilities,
    bool DesktopAdapterAvailable);

public static class MessagePlatformCatalog
{
    public static IReadOnlyList<MessagePlatformDescriptor> All { get; } =
    [
        Available("slack", "Slack"),
        Available("telegram", "Telegram"),
        Available("discord", "Discord"),
        Planned("teams", "Microsoft Teams"),
        Planned("matrix", "Matrix"),
        Planned("feishu", "Feishu"),
    ];

    private static MessagePlatformDescriptor Available(string id, string displayName) => new(
        id,
        displayName,
        MessagePlatformCapabilities.Polling
        | MessagePlatformCapabilities.Markdown
        | MessagePlatformCapabilities.InboundAttachmentMetadata
        | MessagePlatformCapabilities.ApprovalButtons
        | MessagePlatformCapabilities.Reauthorization,
        DesktopAdapterAvailable: true);

    private static MessagePlatformDescriptor Planned(string id, string displayName) => new(
        id,
        displayName,
        MessagePlatformCapabilities.Markdown
        | MessagePlatformCapabilities.InboundAttachmentMetadata
        | MessagePlatformCapabilities.ApprovalButtons
        | MessagePlatformCapabilities.Reauthorization,
        DesktopAdapterAvailable: false);
}

public sealed record PlatformAttachment(
    string Id,
    string FileName,
    string MediaType,
    long? Size,
    string? RemoteReference = null);

public sealed record PlatformAction(string Label, string Value, bool Destructive = false);

public sealed record PlatformInboundMessage
{
    public required string PlatformMessageId { get; init; }

    public required string ConversationId { get; init; }

    public required string ConversationType { get; init; }

    public required string SenderId { get; init; }

    public required string Text { get; init; }

    public string? Title { get; init; }

    public DateTimeOffset ReceivedAt { get; init; } = DateTimeOffset.UtcNow;

    public IReadOnlyList<PlatformAttachment> Attachments { get; init; } = [];

    public string? ActionValue { get; init; }
}

public sealed record PlatformPollResult(
    IReadOnlyList<PlatformInboundMessage> Messages,
    string? Cursor,
    TimeSpan? RetryAfter = null);

public sealed record PlatformOutboundMessage
{
    public required string DestinationId { get; init; }

    public required string ConversationType { get; init; }

    public required string Text { get; init; }

    public string? IdempotencyKey { get; init; }

    public string? ReplyToMessageId { get; init; }

    public int PartNumber { get; init; } = 1;

    public int PartCount { get; init; } = 1;

    public IReadOnlyList<PlatformAction> Actions { get; init; } = [];
}

public sealed record PlatformSendReceipt(string ReceiptId);

public sealed record PlatformIdentity(string AccountId, string DisplayName);

public interface IMessagePlatformAdapter : IAsyncDisposable
{
    string PlatformId { get; }

    string AccountId { get; }

    string DisplayName { get; }

    int MaximumMessageCharacters { get; }

    MessagePlatformCapabilities Capabilities { get; }

    MessageGatewayPlatformOptions Options { get; }

    Task<PlatformIdentity> InitializeAsync(CancellationToken cancellationToken = default);

    Task<PlatformPollResult> PollAsync(
        string? cursor,
        CancellationToken cancellationToken = default);

    Task<PlatformSendReceipt> SendAsync(
        PlatformOutboundMessage message,
        CancellationToken cancellationToken = default);

    Task<PlatformIdentity> ReauthorizeAsync(CancellationToken cancellationToken = default);
}

public sealed class MessagePlatformRateLimitException : Exception
{
    public MessagePlatformRateLimitException(TimeSpan retryAfter)
        : base("The messaging platform rate limit was reached.")
    {
        RetryAfter = retryAfter <= TimeSpan.Zero ? TimeSpan.FromSeconds(1) : retryAfter;
    }

    public TimeSpan RetryAfter { get; }
}

public sealed class MessagePlatformAuthenticationException(string message) : Exception(message);

public sealed class MessagePlatformProtocolException(string message) : Exception(message);

public enum MessageGatewayConnectionState
{
    Disabled,
    Connecting,
    Healthy,
    Degraded,
    RateLimited,
    ReauthRequired,
    Failed,
}

public sealed record MessageGatewayHealthSnapshot(
    string Platform,
    string DisplayName,
    string AccountLabel,
    MessageGatewayConnectionState State,
    DateTimeOffset? LastInboundAt,
    DateTimeOffset? LastOutboundAt,
    DateTimeOffset? RetryAt,
    int RecoveryCount,
    int DuplicateRiskCount,
    string StatusCode);

public sealed record MessageGatewayLogEntry(
    DateTimeOffset Timestamp,
    string Platform,
    string Level,
    string Code,
    string Message);

public interface IMessageGatewayHealthService
{
    event Action? Changed;

    IReadOnlyList<MessageGatewayHealthSnapshot> Snapshot();

    IReadOnlyList<MessageGatewayLogEntry> RecentLogs(int maximum = 80);

    Task RetryAsync(string platform, CancellationToken cancellationToken = default);

    Task ReauthorizeAsync(string platform, CancellationToken cancellationToken = default);
}
