
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Events;
using LLATIA.Agent.State;
using LLATIA.Server;
using Microsoft.AspNetCore.Http;

namespace LLATIA.Services.Agent;

public sealed partial class AgentEngineHost
{
    private const int MaximumApiTitleLength = 100;

    private static readonly Regex ApiTitleAsciiControls = new(
        "[\\x00-\\x08\\x0b\\x0c\\x0e-\\x1f\\x7f]",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex ApiTitleUnicodeControls = new(
        "[\\u200b-\\u200f\\u2028-\\u202e\\u2060-\\u2069\\ufeff\\ufffc\\ufff9-\\ufffb]",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex ApiTitleWhitespace = new(
        "\\s+",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex ApiLineageTitleSuffix = new(
        "^(.*?) #(\\d+)$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly SemaphoreSlim _sessionApiMutationGate = new(1, 1);

    async Task<IReadOnlyList<SessionApiSession>> IAgentSessionApi.ListSessionsAsync(
        SessionApiListQuery query,
        CancellationToken cancellationToken)
    {
        await EnsureWorkspaceReadyAsync(cancellationToken).ConfigureAwait(false);
        await Sessions.PruneExpiredSessionDeletionsAsync(cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var records = await Sessions.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
        var byId = records.ToDictionary(record => record.Id, StringComparer.Ordinal);
        var candidates = records
            .Where(record => record.Archived == 0)
            .Where(record => string.IsNullOrEmpty(query.Source)
                || string.Equals(record.Source, query.Source, StringComparison.Ordinal))
            .Where(record => query.IncludeChildren || IsClientVisibleRootOrBranch(record, byId))
            .ToArray();

        var compressionBranches = records
            .Where(IsCompressionBranch)
            .Select(record => record.Id)
            .ToHashSet(StringComparer.Ordinal);
        var childrenByParent = records
            .Where(record => !string.IsNullOrEmpty(record.ParentSessionId))
            .GroupBy(record => record.ParentSessionId!, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.OrderBy(record => record.StartedAt).ToArray(),
                StringComparer.Ordinal);
        var projections = new List<(
            SessionRecord Root,
            SessionRecord Surfaced,
            string? LineageRootId)>(candidates.Length);
        foreach (var root in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var surfaced = root;
            string? lineageRootId = null;
            if (!query.IncludeChildren
                && string.Equals(root.EndReason, "compression", StringComparison.Ordinal))
            {
                var tip = ResolveCompressionTip(
                    root,
                    byId,
                    childrenByParent,
                    compressionBranches);
                if (!string.Equals(tip.Id, root.Id, StringComparison.Ordinal))
                {
                    surfaced = tip;
                    lineageRootId = root.Id;
                }
            }

            if (query.Archived == "only" && surfaced.SidebarArchived == 0
                || query.Archived == "exclude" && surfaced.SidebarArchived != 0)
                continue;
            projections.Add((root, surfaced, lineageRootId));
        }

        var metadataById = (await Sessions.GetSessionListMetadataAsync(
                projections.Select(projection => projection.Surfaced.Id).ToArray(),
                cancellationToken)
            .ConfigureAwait(false))
            .ToDictionary(metadata => metadata.SessionId, StringComparer.Ordinal);

        var resources = new List<SessionApiSession>(projections.Count);
        foreach (var (root, surfaced, lineageRootId) in projections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            metadataById.TryGetValue(surfaced.Id, out var metadata);
            var lastActive = Math.Max(metadata?.LastActive ?? surfaced.StartedAt, surfaced.LastActivityAt ?? surfaced.StartedAt);
            var preview = BuildPreview(metadata?.FirstUserContent);
            var resource = ToApiSession(root) with
            {
                LastActive = lastActive,
                Preview = preview,
            };

            if (lineageRootId is not null)
            {
                resource = resource with
                {
                    Id = surfaced.Id,
                    Model = surfaced.Model,
                    Title = surfaced.Title,
                    EndedAt = surfaced.EndedAt,
                    EndReason = surfaced.EndReason,
                    MessageCount = surfaced.MessageCount,
                    ToolCallCount = surfaced.ToolCallCount,
                    LastActive = lastActive,
                    Preview = preview,
                    LineageRootId = lineageRootId,
                    HasSystemPrompt = !string.IsNullOrEmpty(surfaced.SystemPrompt),
                    Cwd = surfaced.Cwd,
                    GitBranch = surfaced.GitBranch,
                    GitRepoRoot = surfaced.GitRepoRoot,
                    ProjectId = surfaced.ProjectId,
                    Pinned = surfaced.Pinned != 0,
                    Unread = surfaced.SidebarRead == 0,
                    Archived = surfaced.SidebarArchived != 0,
                    PinnedOrder = surfaced.PinnedOrder,
                    ManualOrder = surfaced.ManualOrder,
                };
            }

            resources.Add(resource);
        }

        return resources
            .OrderByDescending(resource => query.Order == "created" ? resource.StartedAt : resource.LastActive ?? resource.StartedAt)
            .ThenByDescending(resource => resource.StartedAt)
            .ThenBy(resource => resource.Id, StringComparer.Ordinal)
            .Skip(query.Offset)
            .Take(query.Limit)
            .ToArray();
    }

    async Task<SessionApiSession?> IAgentSessionApi.GetSessionAsync(
        string sessionId,
        CancellationToken cancellationToken)
    {
        await EnsureWorkspaceReadyAsync(cancellationToken).ConfigureAwait(false);
        var record = await Sessions.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return record is null || record.Archived != 0 ? null : ToApiSession(record);
    }

    async Task<SessionApiSession> IAgentSessionApi.CreateSessionAsync(
        SessionApiCreate create,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(create);
        await EnsureWorkspaceReadyAsync(cancellationToken).ConfigureAwait(false);
        var normalizedTitle = create.HasTitle ? SanitizeApiTitle(create.Title) : null;

        await _sessionApiMutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (await Sessions.GetSessionAsync(create.Id, cancellationToken).ConfigureAwait(false) is not null)
            {
                throw new SessionApiOperationException(
                    StatusCodes.Status409Conflict,
                    "session_exists",
                    $"Session already exists: {create.Id}");
            }

            if (normalizedTitle is not null)
            {
                await EnsureApiTitleAvailableAsync(normalizedTitle, null, cancellationToken)
                    .ConfigureAwait(false);
            }

            await Sessions.CreateSessionAsync(
                new SessionCreate
                {
                    Id = create.Id,
                    Source = "api_server",
                    Model = create.Model,
                    SystemPrompt = create.SystemPrompt,
                    ProfileName = Home.ProfileName,
                },
                cancellationToken).ConfigureAwait(false);

            var record = await Sessions.GetSessionAsync(create.Id, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The REST-created session could not be read back.");
            if (create.HasTitle)
            {
                record = record with { Title = normalizedTitle };
                await Sessions.UpdateSessionAsync(record, cancellationToken).ConfigureAwait(false);
            }

            return ToApiSession(record);
        }
        finally
        {
            _sessionApiMutationGate.Release();
        }
    }

    async Task<SessionApiSession?> IAgentSessionApi.PatchSessionAsync(
        string sessionId,
        SessionApiPatch patch,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(patch);
        await EnsureWorkspaceReadyAsync(cancellationToken).ConfigureAwait(false);
        var normalizedTitle = patch.HasTitle ? SanitizeApiTitle(patch.Title) : null;

        await _sessionApiMutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var record = await Sessions.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
            if (record is null || record.Archived != 0)
            {
                return null;
            }

            if (patch.HasTitle)
            {
                if (normalizedTitle is not null)
                {
                    await EnsureApiTitleAvailableAsync(normalizedTitle, sessionId, cancellationToken)
                        .ConfigureAwait(false);
                }

            }

            if (patch.HasProjectMembership)
            {
                var moved = await SetSessionProjectAsync(sessionId, patch.ProjectId, cancellationToken).ConfigureAwait(false);
                if (moved.Status == AgentSessionMoveStatus.SessionNotFound) return null;
                if (!moved.Moved) throw new SessionApiOperationException(
                    moved.Status == AgentSessionMoveStatus.InvalidTarget ? StatusCodes.Status400BadRequest : StatusCodes.Status409Conflict,
                    moved.Status == AgentSessionMoveStatus.InvalidTarget ? "invalid_project" : "session_busy",
                    moved.Message ?? "Project membership could not be updated.");
            }

            if (patch.HasTitle || patch.EndReason is not null)
                await Sessions.PatchSessionTitleAndEndAsync(sessionId, patch.HasTitle, normalizedTitle, patch.EndReason, cancellationToken)
                    .ConfigureAwait(false);
            if (patch.Pinned.HasValue || patch.Unread.HasValue || patch.Archived.HasValue)
            {
                await UpdateSessionSidebarStatesAsync([new AgentSessionSidebarStateUpdate(sessionId,
                    IsPinned: patch.Pinned, IsRead: patch.Unread is { } unread ? !unread : null,
                    IsArchived: patch.Archived, ClearPinnedOrder: patch.Archived == true || patch.Pinned == false)], cancellationToken)
                    .ConfigureAwait(false);
                await _eventBus.PublishAsync(new AgentEvent(AgentEventType.SessionsChanged, sessionId, null), cancellationToken)
                    .ConfigureAwait(false);
            }
            if (patch.HasTitle)
            {
                await _eventBus.PublishAsync(
                    new AgentEvent(
                        AgentEventType.SessionTitle,
                        sessionId,
                        JsonSerializer.SerializeToElement(new { title = normalizedTitle ?? string.Empty })),
                    cancellationToken).ConfigureAwait(false);
            }

            var current = await Sessions.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
            return current is null || current.Archived != 0 ? null : ToApiSession(current);
        }
        finally
        {
            _sessionApiMutationGate.Release();
        }
    }

    Task<bool> IAgentSessionApi.DeleteSessionAsync(
        string sessionId,
        CancellationToken cancellationToken)
        => DeleteSessionAsync(sessionId, cancellationToken);

    async Task<SessionApiMessagePage?> IAgentSessionApi.GetMessagesAsync(
        string sessionId,
        SessionApiMessageQuery query,
        CancellationToken cancellationToken)
    {
        await EnsureWorkspaceReadyAsync(cancellationToken).ConfigureAwait(false);
        var source = await Sessions.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (source is null || source.Archived != 0)
        {
            return null;
        }

        var lineage = await Sessions.GetCompressionLineageAsync(sessionId, cancellationToken)
            .ConfigureAwait(false);
        var resolvedId = lineage.Count == 0 ? sessionId : lineage[^1];
        if (query.IsPaged)
        {
            if (query.Limit is < 1 or > SessionDb.MaximumMessagePageSize)
            {
                throw new SessionApiOperationException(
                    StatusCodes.Status400BadRequest,
                    "invalid_pagination",
                    $"limit must be between 1 and {SessionDb.MaximumMessagePageSize}");
            }

            long? beforeMessageId = null;
            if (!string.IsNullOrWhiteSpace(query.Cursor))
            {
                if (!SessionHistoryCursorCodec.TryDecodeBound(
                        query.Cursor,
                        sessionId,
                        resolvedId,
                        out var decoded))
                {
                    throw new SessionApiOperationException(
                        StatusCodes.Status400BadRequest,
                        "invalid_cursor",
                        "The transcript cursor is invalid, belongs to another session, or targets a stale compression tip.");
                }

                beforeMessageId = decoded.BeforeMessageId;
            }

            var historyPage = await Sessions.GetMessagesBeforeAsync(
                    resolvedId,
                    beforeMessageId,
                    query.Limit,
                    cancellationToken)
                .ConfigureAwait(false);
            var nextCursor = historyPage.HasMore
                             && historyPage.NextBeforeMessageId is { } nextBoundary
                ? SessionHistoryCursorCodec.Encode(sessionId, resolvedId, nextBoundary)
                : null;
            return new SessionApiMessagePage(
                resolvedId,
                historyPage.Messages.Select(ToApiMessage).ToArray(),
                new SessionApiMessagePagination(
                    query.Limit,
                    historyPage.Messages.Count,
                    historyPage.HasMore,
                    nextCursor));
        }

        var messages = await Sessions.GetMessagesAsync(
            resolvedId,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return new SessionApiMessagePage(
            resolvedId,
            messages.Where(message => !message.IsInternal).Select(ToApiMessage).ToArray());
    }

    async Task<SessionApiSession?> IAgentSessionApi.ForkSessionAsync(
        string sessionId,
        SessionApiFork fork,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fork);
        await EnsureWorkspaceReadyAsync(cancellationToken).ConfigureAwait(false);

        await _sessionApiMutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var source = await Sessions.GetSessionAsync(sessionId, cancellationToken)
                .ConfigureAwait(false);
            if (source is null || source.Archived != 0)
            {
                return null;
            }

            if (await Sessions.GetSessionAsync(fork.Id, cancellationToken).ConfigureAwait(false) is not null)
            {
                throw new SessionApiOperationException(
                    StatusCodes.Status409Conflict,
                    "session_exists",
                    $"Session already exists: {fork.Id}");
            }

            var title = fork.HasTitle
                ? SanitizeApiTitle(fork.Title)
                : SanitizeApiTitle(await GetNextApiForkTitleAsync(source, cancellationToken)
                    .ConfigureAwait(false));
            if (title is not null)
            {
                await EnsureApiTitleAvailableAsync(title, null, cancellationToken).ConfigureAwait(false);
            }

            var modelConfig = ParseModelConfig(source.ModelConfig);
            modelConfig["_branched_from"] = sessionId;
            var status = await Sessions.ForkSessionAsync(
                new SessionForkCreate
                {
                    SourceId = sessionId,
                    Id = fork.Id,
                    Source = "api_server",
                    ModelConfig = modelConfig.ToJsonString(),
                    Title = title,
                },
                cancellationToken).ConfigureAwait(false);
            if (status == SessionForkStatus.SourceNotFound)
            {
                return null;
            }

            if (status == SessionForkStatus.TargetExists)
            {
                throw new SessionApiOperationException(
                    StatusCodes.Status409Conflict,
                    "session_exists",
                    $"Session already exists: {fork.Id}");
            }

            var child = await Sessions.GetSessionAsync(fork.Id, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The REST fork could not be read back.");
            return ToApiSession(child);
        }
        finally
        {
            _sessionApiMutationGate.Release();
        }
    }

    Task<SessionApiChatResult?> IAgentSessionApi.ChatAsync(
        string sessionId,
        SessionApiChatRequest request,
        CancellationToken cancellationToken)
        => RunSessionApiTurnAsync(sessionId, request, cancellationToken);

    async IAsyncEnumerable<SessionApiStreamEvent> IAgentSessionApi.StreamChatAsync(
        string sessionId,
        SessionApiChatRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var runId = $"run_{Guid.NewGuid():N}";
        var messageId = $"msg_{Guid.NewGuid():N}";
        long sequence = 0;

        await using var subscription = _eventBus.Subscribe();
        var run = RunSessionApiTurnAsync(sessionId, request, cancellationToken);
        yield return CreateApiStreamEvent(
            "run.started",
            new JsonObject
            {
                ["user_message"] = new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = request.Message,
                },
            },
            sessionId,
            runId,
            ref sequence);
        yield return CreateApiStreamEvent(
            "message.started",
            new JsonObject
            {
                ["message"] = new JsonObject
                {
                    ["id"] = messageId,
                    ["role"] = "assistant",
                },
            },
            sessionId,
            runId,
            ref sequence);

        while (!run.IsCompleted)
        {
            while (subscription.Reader.TryRead(out var agentEvent))
            {
                if (string.Equals(agentEvent.SessionId, sessionId, StringComparison.Ordinal))
                {
                    yield return CreateApiStreamEvent(
                        agentEvent.Type.Value,
                        CloneApiEventPayload(agentEvent.Payload),
                        sessionId,
                        runId,
                        ref sequence);
                }
            }

            if (run.IsCompleted)
            {
                break;
            }

            var readable = subscription.Reader.WaitToReadAsync(cancellationToken).AsTask();
            _ = await Task.WhenAny(run, readable).WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        while (subscription.Reader.TryRead(out var remaining))
        {
            if (string.Equals(remaining.SessionId, sessionId, StringComparison.Ordinal))
            {
                yield return CreateApiStreamEvent(
                    remaining.Type.Value,
                    CloneApiEventPayload(remaining.Payload),
                    sessionId,
                    runId,
                    ref sequence);
            }
        }

        SessionApiChatResult? result = null;
        Exception? failure = null;
        try
        {
            result = await run.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        if (failure is not null || result is null)
        {
            var message = failure is SessionApiOperationException apiFailure
                ? apiFailure.Message
                : "Session chat failed";
            yield return CreateApiStreamEvent(
                "error",
                new JsonObject { ["message"] = message },
                sessionId,
                runId,
                ref sequence);
            yield return CreateApiStreamEvent(
                "done",
                new JsonObject(),
                sessionId,
                runId,
                ref sequence);
            yield break;
        }

        yield return CreateApiStreamEvent(
            "assistant.completed",
            new JsonObject
            {
                ["message_id"] = messageId,
                ["content"] = result.Content,
                ["completed"] = result.Completed,
                ["partial"] = !result.Completed,
                ["interrupted"] = result.Interrupted,
            },
            result.SessionId,
            runId,
            ref sequence);
        yield return CreateApiStreamEvent(
            "run.completed",
            new JsonObject
            {
                ["message_id"] = messageId,
                ["completed"] = result.Completed,
                ["usage"] = JsonSerializer.SerializeToNode(result.Usage),
            },
            result.SessionId,
            runId,
            ref sequence);
        yield return CreateApiStreamEvent(
            "done",
            new JsonObject(),
            result.SessionId,
            runId,
            ref sequence);
    }

    private async Task<SessionApiChatResult?> RunSessionApiTurnAsync(
        string sessionId,
        SessionApiChatRequest request,
        CancellationToken cancellationToken,
        string? platformMessageId = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        await EnsureWorkspaceReadyAsync(cancellationToken).ConfigureAwait(false);
        var session = await Sessions.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (session is null || session.Archived != 0)
        {
            return null;
        }

        var engine = await GetOrCreateEngineAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (engine.State is AgentEngineState.Running or AgentEngineState.Interrupting)
        {
            throw new SessionApiOperationException(
                StatusCodes.Status409Conflict,
                "session_busy",
                "This session already has an active turn");
        }

        AgentTurnResult result;
        try
        {
            result = await engine.SubmitPromptAsync(
                request.Message,
                platformMessageId,
                cancellationToken)
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException) when (
            engine.State is AgentEngineState.Running or AgentEngineState.Interrupting)
        {
            throw new SessionApiOperationException(
                StatusCodes.Status409Conflict,
                "session_busy",
                "This session already has an active turn");
        }

        if (result.Error is not null)
        {
            throw new SessionApiOperationException(
                StatusCodes.Status502BadGateway,
                "agent_turn_failed",
                result.Error.SafeMessage);
        }

        return new SessionApiChatResult(
            result.SessionId,
            result.Response ?? string.Empty,
            new SessionApiUsage
            {
                InputTokens = result.Usage.InputTokens,
                OutputTokens = result.Usage.OutputTokens,
                TotalTokens = result.Usage.TotalTokens,
                CacheReadTokens = result.Usage.CacheReadTokens,
                CacheWriteTokens = result.Usage.CacheWriteTokens,
                ReasoningTokens = result.Usage.ReasoningTokens,
                EstimatedCostUsd = result.Usage.EstimatedCostUsd,
                CostStatus = result.Usage.CostStatus,
                CostSource = result.Usage.CostSource,
                PricingVersion = result.Usage.PricingVersion,
                BillingMode = result.Usage.BillingMode,
            },
            result.Completed,
            result.Interrupted);
    }

    private async Task<string> GetNextApiForkTitleAsync(
        SessionRecord source,
        CancellationToken cancellationToken)
    {
        var requested = source.Title ?? "fork";
        var match = ApiLineageTitleSuffix.Match(requested);
        var baseTitle = match.Success ? match.Groups[1].Value : requested;
        var found = false;
        var maximum = 1;
        foreach (var session in await Sessions.ListSessionsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (string.Equals(session.Title, baseTitle, StringComparison.Ordinal))
            {
                found = true;
                continue;
            }

            if (session.Title is null)
            {
                continue;
            }

            var numbered = ApiLineageTitleSuffix.Match(session.Title);
            if (numbered.Success
                && string.Equals(numbered.Groups[1].Value, baseTitle, StringComparison.Ordinal)
                && int.TryParse(numbered.Groups[2].Value, out var suffix))
            {
                found = true;
                maximum = Math.Max(maximum, suffix);
            }
        }

        return found ? $"{baseTitle} #{maximum + 1}" : baseTitle;
    }

    private static JsonObject CloneApiEventPayload(JsonElement? payload)
    {
        if (payload is null || payload.Value.ValueKind == JsonValueKind.Undefined)
        {
            return new JsonObject();
        }

        try
        {
            var node = JsonNode.Parse(payload.Value.GetRawText());
            return node as JsonObject ?? new JsonObject { ["payload"] = node };
        }
        catch (JsonException)
        {
            return new JsonObject();
        }
    }

    private static SessionApiStreamEvent CreateApiStreamEvent(
        string name,
        JsonObject payload,
        string sessionId,
        string runId,
        ref long sequence)
    {
        var eventSequence = ++sequence;
        payload["session_id"] ??= sessionId;
        payload["run_id"] ??= runId;
        payload["seq"] ??= eventSequence;
        payload["ts"] ??= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
        return new SessionApiStreamEvent(name, JsonSerializer.SerializeToElement(payload));
    }

    private async Task EnsureApiTitleAvailableAsync(
        string title,
        string? currentSessionId,
        CancellationToken cancellationToken)
    {
        var conflict = (await Sessions.ListSessionsAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(record => !string.Equals(record.Id, currentSessionId, StringComparison.Ordinal)
                && string.Equals(record.Title, title, StringComparison.Ordinal));
        if (conflict is not null)
        {
            throw new SessionApiOperationException(
                StatusCodes.Status400BadRequest,
                "invalid_title",
                $"Title already in use by another session: {title}");
        }
    }

    private static string? SanitizeApiTitle(string? title)
    {
        if (string.IsNullOrEmpty(title))
        {
            return null;
        }

        var cleaned = ApiTitleAsciiControls.Replace(title, string.Empty);
        cleaned = ApiTitleUnicodeControls.Replace(cleaned, string.Empty);
        cleaned = ApiTitleWhitespace.Replace(cleaned, " ").Trim();
        if (cleaned.Length == 0)
        {
            return null;
        }

        if (cleaned.Length > MaximumApiTitleLength)
        {
            throw new SessionApiOperationException(
                StatusCodes.Status400BadRequest,
                "invalid_title",
                $"Title too long ({cleaned.Length} chars, max {MaximumApiTitleLength})");
        }

        return cleaned;
    }

    private static bool IsClientVisibleRootOrBranch(
        SessionRecord record,
        IReadOnlyDictionary<string, SessionRecord> byId)
    {
        if (string.IsNullOrEmpty(record.ParentSessionId))
        {
            return true;
        }

        JsonObject config = ParseModelConfig(record.ModelConfig);
        if (config["_delegate_from"] is not null)
        {
            return false;
        }

        if (config["_branched_from"] is not null)
        {
            return true;
        }

        return byId.TryGetValue(record.ParentSessionId, out var parent)
            && string.Equals(parent.EndReason, "branched", StringComparison.Ordinal)
            && parent.EndedAt is { } endedAt
            && record.StartedAt >= endedAt;
    }

    private static bool IsCompressionBranch(SessionRecord record)
        => ParseModelConfig(record.ModelConfig)["_branched_from"] is not null;

    private static SessionRecord ResolveCompressionTip(
        SessionRecord requested,
        IReadOnlyDictionary<string, SessionRecord> byId,
        IReadOnlyDictionary<string, SessionRecord[]> childrenByParent,
        IReadOnlySet<string> branchIds)
    {
        if (branchIds.Contains(requested.Id))
        {
            return requested;
        }

        var root = requested;
        var ancestors = new HashSet<string>(StringComparer.Ordinal) { root.Id };
        while (!string.IsNullOrEmpty(root.ParentSessionId) && !branchIds.Contains(root.Id))
        {
            if (!byId.TryGetValue(root.ParentSessionId, out var parent)
                || !string.Equals(parent.EndReason, "compression", StringComparison.Ordinal)
                || !ancestors.Add(parent.Id))
            {
                break;
            }

            root = parent;
        }

        var lineage = new List<SessionRecord> { root };
        var seen = new HashSet<string>(StringComparer.Ordinal) { root.Id };
        var current = root;
        while (string.Equals(current.EndReason, "compression", StringComparison.Ordinal)
               && childrenByParent.TryGetValue(current.Id, out var children))
        {
            var next = children.FirstOrDefault(candidate => !branchIds.Contains(candidate.Id));
            if (next is null || !seen.Add(next.Id))
            {
                break;
            }

            lineage.Add(next);
            current = next;
        }

        return lineage.Any(record => string.Equals(record.Id, requested.Id, StringComparison.Ordinal))
            ? lineage[^1]
            : requested;
    }

    private static SessionApiSession ToApiSession(SessionRecord record)
        => new()
        {
            Id = record.Id,
            Source = record.Source,
            UserId = record.UserId,
            Model = record.Model,
            Title = record.Title,
            StartedAt = record.StartedAt,
            EndedAt = record.EndedAt,
            EndReason = record.EndReason,
            MessageCount = record.MessageCount,
            ToolCallCount = record.ToolCallCount,
            InputTokens = record.InputTokens,
            OutputTokens = record.OutputTokens,
            CacheReadTokens = record.CacheReadTokens,
            CacheWriteTokens = record.CacheWriteTokens,
            ReasoningTokens = record.ReasoningTokens,
            EstimatedCostUsd = record.EstimatedCostUsd,
            ActualCostUsd = record.ActualCostUsd,
            CostStatus = record.CostStatus,
            CostSource = record.CostSource,
            PricingVersion = record.PricingVersion,
            BillingMode = record.BillingMode,
            ApiCallCount = record.ApiCallCount,
            ParentSessionId = record.ParentSessionId,
            Cwd = record.Cwd,
            GitBranch = record.GitBranch,
            GitRepoRoot = record.GitRepoRoot,
            ProfileName = record.ProfileName,
            ProjectId = record.ProjectId,
            Pinned = record.Pinned != 0,
            Unread = record.SidebarRead == 0,
            Archived = record.SidebarArchived != 0,
            PinnedOrder = record.PinnedOrder,
            ManualOrder = record.ManualOrder,
            HasSystemPrompt = !string.IsNullOrEmpty(record.SystemPrompt),
            HasModelConfig = !string.IsNullOrEmpty(record.ModelConfig),
        };

    private static SessionApiMessage ToApiMessage(MessageRecord message)
        => new()
        {
            Id = message.Id,
            SessionId = message.SessionId,
            Role = message.Role,
            Content = message.Content,
            ToolCallId = message.ToolCallId,
            ToolCalls = ParseToolCalls(message.ToolCalls),
            ToolName = message.ToolName,
            Timestamp = message.Timestamp,
            TokenCount = message.TokenCount,
            FinishReason = message.FinishReason,
            Reasoning = message.Reasoning,
            ReasoningContent = message.ReasoningContent,
        };

    private static JsonElement? ParseToolCalls(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(Array.Empty<object>());
        }
    }

    private static string BuildPreview(string? content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return string.Empty;
        }

        return content.Length > 60 ? content[..60] + "..." : content;
    }
}
