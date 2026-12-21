using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Events;
using LLATIA.Agent.Providers;
using LLATIA.Agent.State;

namespace LLATIA.Services.Agent;

internal sealed record AgentProactiveConversationContext(
    IReadOnlyList<string> RecentConversation,
    IReadOnlyList<string> RecentCompanionMessages,
    DateTimeOffset? LastNormalConversationAt);

internal sealed record AgentProactiveMessageCommitResult(
    bool Committed,
    string? SessionId,
    bool DefinitelyNotCommitted,
    string? Error)
{
    public static AgentProactiveMessageCommitResult Success(string sessionId) =>
        new(true, sessionId, false, null);

    public static AgentProactiveMessageCommitResult Rejected(string? sessionId, string error) =>
        new(false, sessionId, true, error);

    public static AgentProactiveMessageCommitResult Unknown(string? sessionId, string error) =>
        new(false, sessionId, false, error);
}

internal sealed record AgentProactiveMessageLookupResult(
    bool Found,
    DateTimeOffset? CommittedAtUtc = null,
    string? SessionId = null);

public sealed partial class AgentEngineHost
{
    private const string ProactiveCompanionSource = "proactive-companion";
    private const string ProactiveCompanionSessionKeyPrefix = "proactive-companion:";

    internal bool HasActiveForegroundTurns
        => _engines.Values.Any(engine =>
            engine.State is AgentEngineState.Running or AgentEngineState.Interrupting);

    internal async Task<AgentProactiveConversationContext> CaptureProactiveConversationContextAsync(
        string? personaId,
        CancellationToken cancellationToken)
    {
        await EnsureWorkspaceReadyAsync(cancellationToken).ConfigureAwait(false);
        var sessions = await Sessions.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
        var companionKey = ProactiveCompanionSessionKey(personaId);
        var companion = sessions.FirstOrDefault(session =>
            session.Archived == 0
            && string.Equals(session.Source, ProactiveCompanionSource, StringComparison.Ordinal)
            && string.Equals(session.SessionKey, companionKey, StringComparison.Ordinal));
        var normal = sessions
            .Where(session => session.Archived == 0
                              && !string.Equals(
                                  session.Source,
                                  ProactiveCompanionSource,
                                  StringComparison.Ordinal))
            .OrderByDescending(SessionActivityTime)
            .FirstOrDefault();

        var recentNormal = normal is null
            ? Array.Empty<string>()
            : await ReadRecentConversationLinesAsync(normal.Id, 16, cancellationToken)
                .ConfigureAwait(false);
        var recentCompanion = companion is null
            ? Array.Empty<string>()
            : await ReadRecentConversationLinesAsync(companion.Id, 8, cancellationToken)
                .ConfigureAwait(false);

        return new AgentProactiveConversationContext(
            recentNormal,
            recentCompanion,
            normal is null ? null : SessionActivityTime(normal));
    }

    internal async Task<DateTimeOffset?> CaptureProactiveLastNormalConversationAtAsync(
        CancellationToken cancellationToken)
    {
        await EnsureWorkspaceReadyAsync(cancellationToken).ConfigureAwait(false);
        var sessions = await Sessions.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
        var normal = sessions
            .Where(session => session.Archived == 0
                              && !string.Equals(
                                  session.Source,
                                  ProactiveCompanionSource,
                                  StringComparison.Ordinal))
            .OrderByDescending(SessionActivityTime)
            .FirstOrDefault();
        return normal is null ? null : SessionActivityTime(normal);
    }

    internal async Task<string> GenerateProactiveDecisionAsync(
        string systemPrompt,
        string contextPrompt,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(systemPrompt);
        ArgumentException.ThrowIfNullOrWhiteSpace(contextPrompt);
        await EnsureWorkspaceReadyAsync(cancellationToken).ConfigureAwait(false);

        var liveConfiguration = await LLATIA.Agent.Config.AgentConfigSnapshot.LoadAsync(
                Home,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var auxiliary = new AuxiliaryClient(
            liveConfiguration,
            CreateProviderResolverForDesktop(liveConfiguration),
            new ModelMetadataCatalog(
                Home,
                _modelMetadataHttpClient
                ?? throw new InvalidOperationException("Model metadata network client is unavailable.")),
            CreateProvider);
        return await auxiliary.CompleteAsync(
                "proactive_companion",
                [
                    new ModelMessage("system", systemPrompt),
                    new ModelMessage("user", contextPrompt),
                ],
                maxOutputTokens: 600,
                timeout: TimeSpan.FromSeconds(45),
                cancellationToken)
            .ConfigureAwait(false);
    }

    internal async Task<AgentProactiveMessageCommitResult> CommitProactiveAssistantMessageAsync(
        string text,
        string deliveryId,
        string? personaId,
        string? personality,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        ArgumentException.ThrowIfNullOrWhiteSpace(deliveryId);
        var normalizedDeliveryId = deliveryId.Trim();
        if (normalizedDeliveryId.Length > 96
            || normalizedDeliveryId.Any(character =>
                !char.IsLetterOrDigit(character) && character is not ('-' or '_')))
        {
            throw new ArgumentException(
                "The proactive delivery id contains unsupported characters.",
                nameof(deliveryId));
        }

        SessionRecord session;
        try
        {
            await EnsureWorkspaceReadyAsync(cancellationToken).ConfigureAwait(false);
            session = await GetOrCreateProactiveCompanionSessionAsync(
                    personaId,
                    personality,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            return AgentProactiveMessageCommitResult.Rejected(null, exception.Message);
        }

        var messageId = "proactive-" + normalizedDeliveryId;
        var router = new SessionEventRouter(_eventBus, session.Id, Sessions);
        var snapshot = ToSnapshot(session);
        CommittedAssistantMessageAppendResult append;
        try
        {
            append = await Sessions.AppendCommittedAssistantMessageAsync(
                    new MessageDraft
                    {
                        SessionId = session.Id,
                        Role = "assistant",
                        Content = text.Trim(),
                        FinishReason = "stop",
                        PlatformMessageId = messageId,
                    },
                    messageId,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            MessageRecord? existing;
            try
            {
                existing = await FindProactiveMessageAsync(
                        session.Id,
                        messageId,
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception reconcileException)
            {
                return AgentProactiveMessageCommitResult.Unknown(
                    session.Id,
                    $"{exception.Message} Reconciliation failed: {reconcileException.Message}");
            }

            return existing is not null
                ? AgentProactiveMessageCommitResult.Success(session.Id)
                : AgentProactiveMessageCommitResult.Rejected(session.Id, exception.Message);
        }
        if (!append.Inserted)
        {
            return AgentProactiveMessageCommitResult.Success(session.Id);
        }

        var rowId = append.MessageRowId;

        await IgnoreProjectionFailureAsync(() => Sessions.UpdateSessionSidebarStatesAsync(
                [new SessionSidebarStateUpdate(session.Id, IsRead: false)],
                CancellationToken.None))
            .ConfigureAwait(false);
        await IgnoreProjectionFailureAsync(() => _eventBus.PublishAsync(
                new AgentEvent(
                    AgentEventType.SessionInfo,
                    session.Id,
                    JsonSerializer.SerializeToElement(new
                    {
                        model = snapshot.Model,
                        provider = snapshot.Provider,
                        personality,
                        running = true,
                        proactive = true,
                    })),
                CancellationToken.None).AsTask())
            .ConfigureAwait(false);
        await IgnoreProjectionFailureAsync(() => _eventBus.PublishAsync(
                new AgentEvent(
                    AgentEventType.SessionTitle,
                    session.Id,
                    JsonSerializer.SerializeToElement(new
                    {
                        title = session.Title ?? "Companion check-ins",
                    })),
                CancellationToken.None).AsTask())
            .ConfigureAwait(false);
        await IgnoreProjectionFailureAsync(() => router.PublishAsync(
                AgentEventType.MessageStart,
                new JsonObject
                {
                    ["message_id"] = messageId,
                    ["role"] = "assistant",
                    ["proactive"] = true,
                },
                CancellationToken.None).AsTask())
            .ConfigureAwait(false);
        await IgnoreProjectionFailureAsync(() => router.PublishAsync(
                AgentEventType.MessageComplete,
                new JsonObject
                {
                    ["message_id"] = messageId,
                    ["message_row_id"] = rowId,
                    ["content"] = text.Trim(),
                    ["reasoning"] = string.Empty,
                    ["finish_reason"] = "stop",
                    ["completed"] = true,
                    ["interrupted"] = false,
                    ["proactive"] = true,
                },
                CancellationToken.None).AsTask())
            .ConfigureAwait(false);
        await IgnoreProjectionFailureAsync(() => _eventBus.PublishAsync(
                new AgentEvent(
                    AgentEventType.SessionInfo,
                    session.Id,
                    JsonSerializer.SerializeToElement(new
                    {
                        model = snapshot.Model,
                        provider = snapshot.Provider,
                        personality,
                        running = false,
                        proactive = true,
                    })),
                CancellationToken.None).AsTask())
            .ConfigureAwait(false);
        return AgentProactiveMessageCommitResult.Success(session.Id);
    }

    internal async Task<AgentProactiveMessageLookupResult> LookupProactiveAssistantMessageAsync(
        string deliveryId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deliveryId);
        var normalizedDeliveryId = deliveryId.Trim();
        if (normalizedDeliveryId.Length > 96
            || normalizedDeliveryId.Any(character =>
                !char.IsLetterOrDigit(character) && character is not ('-' or '_')))
        {
            throw new ArgumentException(
                "The proactive delivery id contains unsupported characters.",
                nameof(deliveryId));
        }

        await EnsureWorkspaceReadyAsync(cancellationToken).ConfigureAwait(false);
        var messageId = "proactive-" + normalizedDeliveryId;
        var sessions = await Sessions.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var session in sessions.Where(session => string.Equals(
                     session.Source,
                     ProactiveCompanionSource,
                     StringComparison.Ordinal)))
        {
            var message = await FindProactiveMessageAsync(
                    session.Id,
                    messageId,
                    cancellationToken)
                .ConfigureAwait(false);
            if (message is null)
            {
                continue;
            }

            return new AgentProactiveMessageLookupResult(
                Found: true,
                CommittedAtUtc: DateTimeOffset.FromUnixTimeMilliseconds(
                    (long)(message.Timestamp * 1000)),
                SessionId: session.Id);
        }

        return new AgentProactiveMessageLookupResult(Found: false);
    }

    private async Task<MessageRecord?> FindProactiveMessageAsync(
        string sessionId,
        string messageId,
        CancellationToken cancellationToken) =>
        await Sessions.GetMessageByPlatformMessageIdAsync(
                sessionId,
                messageId,
                cancellationToken)
            .ConfigureAwait(false);

    private static async Task IgnoreProjectionFailureAsync(Func<Task> projection)
    {
        try
        {
            await projection().ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task<SessionRecord> GetOrCreateProactiveCompanionSessionAsync(
        string? personaId,
        string? personality,
        CancellationToken cancellationToken)
    {
        var key = ProactiveCompanionSessionKey(personaId);
        var existing = (await Sessions.ListSessionsAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(session =>
                session.Archived == 0
                && string.Equals(session.Source, ProactiveCompanionSource, StringComparison.Ordinal)
                && string.Equals(session.SessionKey, key, StringComparison.Ordinal));
        if (existing is not null)
        {
            return existing;
        }

        var defaults = await ResolveNewSessionRuntimeAsync(personality, cancellationToken)
            .ConfigureAwait(false);
        var id = Guid.NewGuid().ToString("N");
        await Sessions.CreateSessionAsync(
                new SessionCreate
                {
                    Id = id,
                    Source = ProactiveCompanionSource,
                    SessionKey = key,
                    Model = defaults.Model,
                    ModelConfig = defaults.ModelConfig,
                    ProfileName = Home.ProfileName,
                },
                cancellationToken)
            .ConfigureAwait(false);
        var title = await Sessions.SetUniqueSessionTitleAsync(
                id,
                "Companion check-ins",
                cancellationToken)
            .ConfigureAwait(false);
        var created = await Sessions.GetSessionAsync(id, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The proactive companion session could not be read back.");
        return created with { Title = title };
    }

    private async Task<string[]> ReadRecentConversationLinesAsync(
        string sessionId,
        int limit,
        CancellationToken cancellationToken)
    {
        var page = await Sessions.GetMessagesBeforeAsync(
                sessionId,
                limit: limit,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var lines = new List<string>(page.Messages.Count);
        foreach (var message in page.Messages)
        {
            if (message.Role is not ("user" or "assistant") || string.IsNullOrWhiteSpace(message.Content))
            {
                continue;
            }

            var normalized = NormalizeContextText(message.Content, 700);
            if (normalized.Length > 0)
            {
                lines.Add(message.Role + ": " + normalized);
            }
        }

        return lines.ToArray();
    }

    private static string NormalizeContextText(string? value, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(Math.Min(value.Length, maxChars));
        var previousWhitespace = false;
        foreach (var character in value.Trim())
        {
            var whitespace = char.IsWhiteSpace(character);
            if (whitespace && previousWhitespace)
            {
                continue;
            }

            builder.Append(whitespace ? ' ' : character);
            previousWhitespace = whitespace;
            if (builder.Length >= maxChars)
            {
                break;
            }
        }

        return builder.ToString();
    }

    private static DateTimeOffset SessionActivityTime(SessionRecord session)
        => DateTimeOffset.FromUnixTimeMilliseconds(
            (long)((session.LastActivityAt ?? session.StartedAt) * 1000));

    private static string ProactiveCompanionSessionKey(string? personaId)
    {
        var normalized = string.IsNullOrWhiteSpace(personaId)
            ? "default"
            : new string(personaId.Trim().ToLowerInvariant()
                .Where(character => char.IsLetterOrDigit(character) || character is '-' or '_')
                .Take(64)
                .ToArray());
        return ProactiveCompanionSessionKeyPrefix
               + (normalized.Length == 0 ? "default" : normalized);
    }
}
