using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Approvals;
using LLATIA.Agent.State;
using LLATIA.Server;
using LLATIA.Services.Messaging;
using LLATIA.Services.Messaging.Platforms;

namespace LLATIA.Services.Agent;

public sealed partial class AgentEngineHost
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _externalMessageGates =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _externalSessionIds =
        new(StringComparer.Ordinal);

    async Task<string> IExternalMessageAgent.ResolveSessionAsync(
        ExternalMessageRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateExternalMessage(request);
        await EnsureWorkspaceReadyAsync(cancellationToken).ConfigureAwait(false);

        var platform = request.Platform.Trim().ToLowerInvariant();
        var sessionKey = BuildExternalSessionKey(
            platform,
            request.AccountId,
            request.ConversationType,
            request.ConversationId,
            request.SenderId);
        var sessionGate = _externalMessageGates.GetOrAdd(
            sessionKey,
            static _ => new SemaphoreSlim(1, 1));
        await sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await GetOrCreateExternalSessionAsync(
                request,
                platform,
                sessionKey,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            sessionGate.Release();
        }
    }

    async Task<ExternalMessageReply> IExternalMessageAgent.ReplyAsync(
        ExternalMessageRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateExternalMessage(request);
        await EnsureWorkspaceReadyAsync(cancellationToken).ConfigureAwait(false);

        var platform = request.Platform.Trim().ToLowerInvariant();
        var sessionKey = BuildExternalSessionKey(
            platform,
            request.AccountId,
            request.ConversationType,
            request.ConversationId,
            request.SenderId);
        var sessionGate = _externalMessageGates.GetOrAdd(
            sessionKey,
            static _ => new SemaphoreSlim(1, 1));

        await sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var sessionId = await GetOrCreateExternalSessionAsync(
                request,
                platform,
                sessionKey,
                cancellationToken).ConfigureAwait(false);
            var priorReply = await FindExternalMessageReplyAsync(
                sessionId,
                request.PlatformMessageId,
                cancellationToken).ConfigureAwait(false);
            if (priorReply is not null)
            {
                return new ExternalMessageReply(sessionId, priorReply);
            }

            var result = await RunSessionApiTurnAsync(
                sessionId,
                new SessionApiChatRequest(MessageContentPipeline.BuildInboundPrompt(
                    request.Text,
                    request.Attachments.Select(attachment => new PlatformAttachment(
                        attachment.Id,
                        attachment.FileName,
                        attachment.MediaType,
                        attachment.Size)).ToArray(),
                    maximumCharacters: 100_000)),
                cancellationToken,
                request.PlatformMessageId).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The external messaging session disappeared.");
            return new ExternalMessageReply(result.SessionId, result.Content);
        }
        finally
        {
            sessionGate.Release();
        }
    }

    async Task<bool> IExternalMessageAgent.RespondApprovalAsync(
        ExternalApprovalResponse response,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        cancellationToken.ThrowIfCancellationRequested();
        if (response.Choice is not ("once" or "deny")
            || string.IsNullOrWhiteSpace(response.RequestId)
            || string.IsNullOrWhiteSpace(response.SessionId))
        {
            return false;
        }

        var session = await Sessions.GetSessionAsync(response.SessionId, cancellationToken)
            .ConfigureAwait(false);
        if (session is null
            || session.Archived != 0
            || !string.Equals(
                session.Source,
                "messaging:" + response.Platform.Trim().ToLowerInvariant(),
                StringComparison.Ordinal)
            || !string.Equals(session.UserId, response.SenderId.Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        var expectedKey = BuildExternalSessionKey(
            response.Platform.Trim().ToLowerInvariant(),
            response.AccountId,
            response.ConversationType,
            response.ConversationId,
            response.SenderId);
        if (!string.Equals(session.SessionKey, expectedKey, StringComparison.Ordinal))
        {
            return false;
        }

        return _approvals?.RespondForSession(
            response.RequestId,
            response.SessionId,
            response.Choice == "once" ? ApprovalChoice.Once : ApprovalChoice.Deny) == true;
    }

    private async Task<string?> FindExternalMessageReplyAsync(
        string sessionId,
        string platformMessageId,
        CancellationToken cancellationToken)
    {
        var messages = await Sessions.GetMessagesAsync(
            sessionId,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var inboundIndex = -1;
        for (var index = messages.Count - 1; index >= 0; index--)
        {
            if (string.Equals(
                    messages[index].PlatformMessageId,
                    platformMessageId,
                    StringComparison.Ordinal))
            {
                inboundIndex = index;
                break;
            }
        }

        if (inboundIndex < 0)
        {
            return null;
        }

        string? reply = null;
        for (var index = inboundIndex + 1; index < messages.Count; index++)
        {
            var message = messages[index];
            if (string.Equals(message.Role, "user", StringComparison.Ordinal)
                && !message.IsInternal)
            {
                break;
            }

            if (string.Equals(message.Role, "assistant", StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(message.Content))
            {
                reply = message.Content;
            }
        }

        return reply;
    }

    private async Task<string> GetOrCreateExternalSessionAsync(
        ExternalMessageRequest request,
        string platform,
        string sessionKey,
        CancellationToken cancellationToken)
    {
        if (_externalSessionIds.TryGetValue(sessionKey, out var cachedId))
        {
            var cached = await Sessions.GetSessionAsync(cachedId, cancellationToken).ConfigureAwait(false);
            if (cached is not null && cached.Archived == 0)
            {
                return cachedId;
            }

            _externalSessionIds.TryRemove(sessionKey, out _);
        }

        var existing = (await Sessions.ListSessionsAsync(cancellationToken).ConfigureAwait(false))
            .Where(candidate => candidate.Archived == 0
                && string.Equals(candidate.SessionKey, sessionKey, StringComparison.Ordinal))
            .OrderByDescending(candidate => candidate.StartedAt)
            .FirstOrDefault();
        if (existing is not null)
        {
            _externalSessionIds[sessionKey] = existing.Id;
            return existing.Id;
        }

        var defaults = await ResolveNewSessionRuntimeAsync(
            request.Personality,
            cancellationToken).ConfigureAwait(false);
        var baseId = BuildExternalSessionId(platform, sessionKey);
        var id = await Sessions.GetSessionAsync(baseId, cancellationToken).ConfigureAwait(false) is null
            ? baseId
            : $"{baseId}_{Guid.NewGuid().ToString("N")[..8]}";
        await Sessions.CreateSessionAsync(
            new SessionCreate
            {
                Id = id,
                Source = $"messaging:{platform}",
                UserId = request.SenderId.Trim(),
                SessionKey = sessionKey,
                ChatId = request.ConversationId,
                ChatType = request.ConversationType.Trim().ToLowerInvariant(),
                Model = defaults.Model,
                ModelConfig = defaults.ModelConfig,
                Cwd = defaults.WorkingDirectory,
                ProfileName = Home.ProfileName,
            },
            cancellationToken).ConfigureAwait(false);

        var requestedTitle = string.IsNullOrWhiteSpace(request.Title)
            ? $"{platform.ToUpperInvariant()} conversation"
            : request.Title.Trim();
        _ = await Sessions.SetUniqueSessionTitleAsync(id, requestedTitle, cancellationToken)
            .ConfigureAwait(false);
        _externalSessionIds[sessionKey] = id;
        return id;
    }

    private static string BuildExternalSessionKey(
        string platform,
        string accountId,
        string conversationType,
        string conversationId,
        string senderId)
    {
        var canonical = string.Join(
            '\n',
            platform,
            accountId.Trim(),
            conversationType.Trim().ToLowerInvariant(),
            conversationId.Trim(),
            senderId.Trim());
        return $"messaging:{platform}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant()}";
    }

    private static string BuildExternalSessionId(string platform, string sessionKey)
    {
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sessionKey)))
            .ToLowerInvariant();
        return $"msg_{platform}_{digest[..24]}";
    }

    private static void ValidateExternalMessage(ExternalMessageRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Platform);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.AccountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ConversationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ConversationType);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SenderId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.PlatformMessageId);
        if (string.IsNullOrWhiteSpace(request.Text) && request.Attachments.Count == 0)
        {
            throw new ArgumentException("External message has no text or attachment metadata.", nameof(request));
        }
        if (request.Attachments.Count > 20)
        {
            throw new ArgumentException("External message has too many attachments.", nameof(request));
        }
        foreach (var attachment in request.Attachments)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(attachment.Id);
            ArgumentException.ThrowIfNullOrWhiteSpace(attachment.FileName);
            ArgumentException.ThrowIfNullOrWhiteSpace(attachment.MediaType);
        }
        if (request.Platform.Any(character => !char.IsAsciiLetterOrDigit(character)
                && character is not '-' and not '_'))
        {
            throw new ArgumentException("Platform contains unsupported characters.", nameof(request));
        }
    }

    private void DisposeExternalMessageBridge()
    {
        foreach (var gate in _externalMessageGates.Values)
        {
            gate.Dispose();
        }

        _externalMessageGates.Clear();
        _externalSessionIds.Clear();
    }
}
