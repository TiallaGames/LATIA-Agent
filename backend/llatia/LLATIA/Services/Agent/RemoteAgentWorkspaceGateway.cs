using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Approvals;
using LLATIA.Agent.Context;
using LLATIA.Agent.Events;
using LLATIA.Agent.Skills;
using LLATIA.Agent.State;
using LLATIA.Observability;

namespace LLATIA.Services.Agent;

public sealed partial class RemoteAgentWorkspaceGateway : IAgentWorkspaceGateway, IAsyncDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan PromptTimeout = TimeSpan.FromMinutes(30);
    private readonly AgentGatewayConnectionService _connections;
    private readonly IStandardTelemetry _telemetry;
    private readonly IAgentWorkspaceProjectStore? _projectPreferences;
    private readonly ChannelAgentEventBus _events = new();
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly SemaphoreSlim _sessionMutationGate = new(1, 1);
    private readonly ConcurrentDictionary<long, PendingRpc> _pending = new();
    private readonly ConcurrentDictionary<string, string> _runtimeByStored = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _storedByRuntime = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RemoteUndo> _undo = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _pinnedSidebarOrder = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _manualSidebarOrder = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<RemoteSideQuestionCompletion>> _sideQuestions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RemoteSideQuestionCompletion> _earlySideQuestions = new(StringComparer.Ordinal);
    private ClientWebSocket? _socket;
    private CancellationTokenSource? _connectionLifetime;
    private Task? _receivePump;
    private long _nextRequestId;
    private AgentHostState _state = AgentHostState.Created;
    private string? _lastErrorType;
    private Uri? _baseUri;
    private string? _connectionToken;
    private string? _connectedNamespace;
    private string? _orderScope;
    private string _sessionNamespace = "remote:" + Guid.NewGuid().ToString("N");

    public RemoteAgentWorkspaceGateway(
        AgentGatewayConnectionService connections,
        IStandardTelemetry telemetry,
        IAgentWorkspaceProjectStore? projectPreferences = null)
    {
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
        _telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
        _projectPreferences = projectPreferences;
    }

    public string SessionNamespace => Volatile.Read(ref _sessionNamespace);
    public AgentHostState State => _state;
    public string? LastErrorType => _lastErrorType;
    public AgentHistoryPagingMode HistoryPagingMode => AgentHistoryPagingMode.Preferred;
    public event Action<AgentHostState>? StateChanged;
    public IAgentEventSubscription Subscribe() => _events.Subscribe();

    internal void RotateSessionNamespace()
    {
        Volatile.Write(ref _sessionNamespace, "remote:" + Guid.NewGuid().ToString("N"));
        _connectionLifetime?.Cancel();
        _pinnedSidebarOrder.Clear();
        _manualSidebarOrder.Clear();
        _orderScope = null;
        _undo.Clear();
        _canonicalFences.Clear();
        _canonicalPrompts.Clear();
        _canonicalImages.Clear();
        ResetRemoteProjectState();
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        var sessionNamespace = SessionNamespace;
        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureRemoteNamespace(sessionNamespace);
            if (_socket?.State == WebSocketState.Open && _connectedNamespace == sessionNamespace)
            {
                return;
            }

            await DisconnectCoreAsync().ConfigureAwait(false);
            SetState(AgentHostState.Starting);
            var resolved = await _connections.ResolveConnectionAsync(cancellationToken).ConfigureAwait(false);
            var socket = new ClientWebSocket();
            var lifetime = new CancellationTokenSource();
            try
            {
                await socket.ConnectAsync(resolved.WebSocketUri, cancellationToken).ConfigureAwait(false);
                EnsureRemoteNamespace(sessionNamespace);
            }
            catch
            {
                socket.Dispose();
                lifetime.Dispose();
                throw;
            }

            _socket = socket;
            _baseUri = resolved.BaseUri;
            _connectionToken = resolved.Token;
            _connectedNamespace = sessionNamespace;
            RestoreRemoteOrder(resolved.BaseUri, resolved.AuthMode);
            _connectionLifetime = lifetime;
            _canonicalWire = false;
            _protocolReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _receivePump = ReceiveAsync(socket, lifetime.Token);
            try { _canonicalWire = await _protocolReady.Task.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false); }
            catch (TimeoutException) when (socket.State == WebSocketState.Open) { }
            if (socket.State != WebSocketState.Open) throw new IOException("The remote Agent gateway connection closed before protocol readiness.");
            _lastErrorType = null;
            SetState(AgentHostState.Running);
            await _events.PublishAsync(new AgentEvent(
                AgentEventType.GatewayReady,
                null,
                JsonSerializer.SerializeToElement(new
                {
                    status = "Remote Agent gateway gateway ready",
                    url = resolved.BaseUri.ToString(),
                })), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _lastErrorType = exception.GetType().Name;
            SetState(AgentHostState.Faulted);
            throw;
        }
        finally
        {
            _connectGate.Release();
        }
    }

    public async Task DisconnectAsync()
    {
        await _connectGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await DisconnectCoreAsync().ConfigureAwait(false);
            SetState(AgentHostState.Stopped);
        }
        finally
        {
            _connectGate.Release();
        }
    }

    public async Task<IReadOnlyList<AgentSessionSnapshot>> ListSessionsAsync(
        CancellationToken cancellationToken = default)
    {
        var sessionNamespace = SessionNamespace;
        const int pageSize = 100;
        var sessions = new Dictionary<string, AgentSessionSnapshot>(StringComparer.Ordinal);
        for (var offset = 0; ; offset += pageSize)
        {
            var root = await GetJsonAsync(
                $"/api/sessions?limit={pageSize}&offset={offset}&archived=include&order=recent",
                cancellationToken, sessionNamespace).ConfigureAwait(false);
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("storage", out var storage)
                && storage.ValueKind == JsonValueKind.Object && storage.EnumerateObject().Any())
                throw new InvalidDataException("The remote Agent gateway session store is unavailable.");
            var page = ParseSessionArray(root);
            var previousCount = sessions.Count;
            foreach (var session in page)
            {
                sessions.TryAdd(session.Id, ApplySidebarOrder(session));
            }

            var total = ReadNullableLong(root, "total");
            if (page.Count < pageSize || sessions.Count == previousCount
                || (total.HasValue && offset + page.Count >= total.Value))
            {
                EnsureRemoteNamespace(sessionNamespace);
                return await MergeRemoteDraftsAsync(sessions, cancellationToken, sessionNamespace).ConfigureAwait(false);
            }
        }
    }

    public async Task<IReadOnlyList<AgentSessionSnapshot>> SearchSessionsAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return await ListSessionsAsync(cancellationToken).ConfigureAwait(false);
        var sessionNamespace = SessionNamespace;
        try
        {
            var root = await GetJsonAsync(
                "/api/sessions/search?q=" + Uri.EscapeDataString(query.Trim()),
                cancellationToken, sessionNamespace).ConfigureAwait(false);
            var parsed = ParseSessionArray(root);
            return parsed.Select(ApplySidebarOrder).Concat(_draftSessions.Values.Where(draft =>
                    draft.Title.Contains(query, StringComparison.OrdinalIgnoreCase)))
                .DistinctBy(session => session.Id, StringComparer.Ordinal).ToArray();
        }
        catch (HttpRequestException exception) when (exception.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
        }

        EnsureRemoteNamespace(sessionNamespace);
        var rows = await ListSessionsAsync(cancellationToken).ConfigureAwait(false);
        return rows.Where(row => row.Title.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    public Task<AgentSessionSnapshot> CreateSessionAsync(
        string? title = null, string? personality = null, CancellationToken cancellationToken = default,
        string? workingDirectory = null)
        => CreateRemoteSessionAsync(null, title, personality, cancellationToken, workingDirectory);

    public Task<AgentSessionSnapshot> CreateCodingSessionAsync(
        AgentCodingSessionOptions options, string? title = null, string? personality = null,
        CancellationToken cancellationToken = default, string? workingDirectory = null)
        => CreateRemoteSessionAsync(options.ProjectId, title, personality, cancellationToken, workingDirectory);

    private async Task<AgentSessionSnapshot> CreateRemoteSessionAsync(
        string? projectId, string? title, string? personality, CancellationToken cancellationToken, string? workingDirectory)
    {
        var sessionNamespace = SessionNamespace;
        var parameters = new Dictionary<string, object?>
        {
            ["cols"] = 96,
            ["source"] = "llatia-desktop",
            ["idempotency_key"] = Guid.NewGuid().ToString("N"),
            ["title"] = title,
        };
        await ConnectAsync(cancellationToken).ConfigureAwait(false);
        if (_canonicalWire && projectId is not null) parameters["project_id"] = projectId;
        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            parameters["cwd"] = workingDirectory.Trim();
            parameters["cwd_explicit"] = true;
        }
        var result = await RequestAsync("session.create", parameters, RequestTimeout, cancellationToken, sessionNamespace)
            .ConfigureAwait(false);
        var runtime = ReadString(result, "session_id");
        var stored = ReadString(result, "stored_session_id");
        if (stored.Length == 0) stored = runtime;
        if (stored.Length == 0) throw new InvalidDataException("The remote gateway did not return a session id.");
        EnsureRemoteNamespace(sessionNamespace);
        RememberSession(runtime, stored);
        await PublishCanonicalSnapshotAsync(stored, result, cancellationToken).ConfigureAwait(false);
        var info = result.TryGetProperty("info", out var infoValue) ? infoValue : result;
        var snapshot = ParseSession(info, stored, title ?? "New chat") with { Id = stored, ProjectId = projectId };
        _draftSessions[stored] = snapshot;
        if (projectId is not null && Volatile.Read(ref _projectsAvailable) != -1 && Volatile.Read(ref _membershipUnavailable) == 0)
            _pendingMembership[stored] = new PendingMembership(projectId);
        if (!string.IsNullOrWhiteSpace(personality))
        {
            await RequestAsync("config.set", new Dictionary<string, object?>
            {
                ["key"] = "personality",
                ["value"] = personality.Trim(),
                ["session_id"] = runtime,
            }, RequestTimeout, cancellationToken, sessionNamespace).ConfigureAwait(false);
        }
        return snapshot;
    }

    public async Task<bool> RenameSessionAsync(
        string sessionId,
        string title,
        CancellationToken cancellationToken = default)
    {
        var sessionNamespace = SessionNamespace;
        if (string.IsNullOrWhiteSpace(title)) return false;
        await ConnectAsync(cancellationToken).ConfigureAwait(false);
        if (_canonicalWire)
        {
            await MutateCanonicalSessionAsync(sessionId, "rename", new { title = title.Trim() }, cancellationToken, sessionNamespace).ConfigureAwait(false);
            if (_draftSessions.TryGetValue(sessionId, out var canonicalDraft)) _draftSessions[sessionId] = canonicalDraft with { Title = title.Trim() };
            return true;
        }
        if (_draftSessions.TryGetValue(sessionId, out var draft))
        {
            var runtimeId = await EnsureRuntimeAsync(sessionId, cancellationToken, sessionNamespace).ConfigureAwait(false);
            var renamed = await RequestAsync("session.title", new Dictionary<string, object?>
            {
                ["session_id"] = runtimeId, ["title"] = title.Trim(),
            }, RequestTimeout, cancellationToken, sessionNamespace).ConfigureAwait(false);
            if (!ReadBoolean(renamed, "ok", true)) return false;
            _draftSessions[sessionId] = draft with { Title = title.Trim() };
            return true;
        }
        using var response = await PatchSessionAsync(sessionId,
            new Dictionary<string, object?> { ["title"] = title.Trim() }, cancellationToken, sessionNamespace).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return true;

        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            var runtime = await EnsureRuntimeAsync(sessionId, cancellationToken, sessionNamespace).ConfigureAwait(false);
            var result = await RequestAsync("session.title", new Dictionary<string, object?>
            {
                ["session_id"] = runtime,
                ["title"] = title.Trim(),
            }, RequestTimeout, cancellationToken, sessionNamespace).ConfigureAwait(false);
            return ReadBoolean(result, "ok", defaultValue: true);
        }
        return false;
    }

    public async Task<bool> DeleteSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
        => (await SoftDeleteSessionsAsync([sessionId], cancellationToken: cancellationToken).ConfigureAwait(false)).Deleted;

    public async Task UpdateSessionSidebarStatesAsync(
        IReadOnlyCollection<AgentSessionSidebarStateUpdate> updates,
        CancellationToken cancellationToken = default)
    {
        var sessionNamespace = SessionNamespace;
        var orderChanged = false;
        foreach (var update in updates)
        {
            if (!string.Equals(sessionNamespace, SessionNamespace, StringComparison.Ordinal)) return;
            if (!UpdateDraftSidebar(update))
            {
                var payload = SidebarPayload(update);
                if (payload.Count > 0)
                {
                    using var response = await PatchSessionAsync(update.SessionId, payload, cancellationToken, sessionNamespace).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                }
            }
            if (!string.Equals(sessionNamespace, SessionNamespace, StringComparison.Ordinal)) return;
            if (update.ClearPinnedOrder) orderChanged |= _pinnedSidebarOrder.TryRemove(update.SessionId, out _);
            else if (update.PinnedOrder is { } order)
            {
                _pinnedSidebarOrder[update.SessionId] = order;
                orderChanged = true;
            }
        }
        if (orderChanged && string.Equals(sessionNamespace, SessionNamespace, StringComparison.Ordinal)) PersistRemoteOrder();
    }

    public Task SaveSessionSidebarOrderAsync(
        AgentSessionSidebarOrderKind kind, IReadOnlyList<string> orderedSessionIds,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var orders = kind == AgentSessionSidebarOrderKind.Pinned ? _pinnedSidebarOrder : _manualSidebarOrder;
        for (var index = 0; index < orderedSessionIds.Count; index++)
        {
            orders[orderedSessionIds[index]] = index;
        }
        PersistRemoteOrder();
        return Task.CompletedTask;
    }

    private void RestoreRemoteOrder(Uri endpoint, string authMode)
    {
        var scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint.GetLeftPart(UriPartial.Path) + "|" + authMode)));
        if (string.Equals(scope, _orderScope, StringComparison.Ordinal)) return;
        _orderScope = scope;
        _pinnedSidebarOrder.Clear();
        _manualSidebarOrder.Clear();
        if (_projectPreferences?.Load().RemoteSidebarOrders.TryGetValue(scope, out var saved) != true) return;
        foreach (var pair in saved!.Pinned) _pinnedSidebarOrder[pair.Key] = pair.Value;
        foreach (var pair in saved.Manual) _manualSidebarOrder[pair.Key] = pair.Value;
    }

    private void PersistRemoteOrder()
    {
        if (_projectPreferences is null || _orderScope is not { } scope) return;
        var saved = new AgentRemoteSidebarOrderState
        {
            Pinned = new Dictionary<string, long>(_pinnedSidebarOrder, StringComparer.Ordinal),
            Manual = new Dictionary<string, long>(_manualSidebarOrder, StringComparer.Ordinal),
        };
        try
        {
            _projectPreferences.Update(state => { state.RemoteSidebarOrders[scope] = saved; return true; });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
        }
    }

    private AgentSessionSnapshot ApplySidebarOrder(AgentSessionSnapshot snapshot)
        => snapshot with
        {
            PinnedOrder = _pinnedSidebarOrder.TryGetValue(snapshot.Id, out var pin) ? pin : snapshot.PinnedOrder,
            ManualOrder = _manualSidebarOrder.TryGetValue(snapshot.Id, out var manual) ? manual : snapshot.ManualOrder,
        };

    public async Task<AgentSessionDeleteResult> SoftDeleteSessionsAsync(
        IReadOnlyCollection<string> sessionIds,
        TimeSpan? undoWindow = null,
        CancellationToken cancellationToken = default)
    {
        var sessionNamespace = SessionNamespace;
        var archived = new List<RemoteDeletedSession>();
        var discarded = new List<string>();
        foreach (var id in sessionIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal))
        {
            JsonElement row;
            try
            {
                row = await GetJsonAsync($"/api/sessions/{Uri.EscapeDataString(id)}", cancellationToken, sessionNamespace).ConfigureAwait(false);
                if (row.TryGetProperty("session", out var nested)) row = nested;
            }
            catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.NotFound && _draftSessions.ContainsKey(id))
            {
                if (RuntimeFor(id) is { } runtime)
                    await RequestAsync("session.close", new Dictionary<string, object?> { ["session_id"] = runtime },
                        RequestTimeout, cancellationToken, sessionNamespace).ConfigureAwait(false);
                _draftSessions.TryRemove(id, out _);
                _pendingMembership.TryRemove(id, out _);
                _draftSidebarWrites.TryRemove(id, out _);
                if (_runtimeByStored.TryRemove(id, out var live)) _storedByRuntime.TryRemove(live, out _);
                discarded.Add(id);
                continue;
            }
            var previous = ParseSession(row, id, "New chat");
            using var response = await PatchSessionAsync(id,
                new Dictionary<string, object?> { ["archived"] = true, ["hidden"] = true, ["pinned"] = false },
                cancellationToken, sessionNamespace).ConfigureAwait(false);
            var usedHidden = true;
            var deleted = response.IsSuccessStatusCode;
            if (!deleted && response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
            {
                var detail = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (detail.Contains("hidden", StringComparison.OrdinalIgnoreCase))
                {
                    using var legacy = await PatchSessionAsync(id,
                        new Dictionary<string, object?> { ["archived"] = true, ["pinned"] = false },
                        cancellationToken, sessionNamespace).ConfigureAwait(false);
                    legacy.EnsureSuccessStatusCode();
                    usedHidden = false;
                    deleted = true;
                }
            }
            if (deleted)
            {
                archived.Add(new RemoteDeletedSession(id, previous.IsSidebarArchived, previous.IsPinned, usedHidden));
                _draftSessions.TryRemove(id, out _);
                _pendingMembership.TryRemove(id, out _);
                _draftSidebarWrites.TryRemove(id, out _);
                continue;
            }
            if (response.StatusCode == HttpStatusCode.BadRequest)
            {
                throw new NotSupportedException("This remote gateway does not support archived sessions.");
            }
            response.EnsureSuccessStatusCode();
        }

        if (archived.Count == 0)
        {
            return new AgentSessionDeleteResult(discarded.Count > 0, string.Empty, DateTimeOffset.UtcNow, discarded);
        }
        var expires = DateTimeOffset.UtcNow + (undoWindow ?? TimeSpan.FromMinutes(30));
        var token = Guid.NewGuid().ToString("N");
        _undo[token] = new RemoteUndo(archived, expires, sessionNamespace);
        return new AgentSessionDeleteResult(true, token, expires, archived.Select(item => item.Id).Concat(discarded).ToArray());
    }

    public async Task<AgentSessionDeleteUndoResult> UndoSessionDeleteAsync(
        string undoToken,
        CancellationToken cancellationToken = default)
    {
        if (!_undo.TryGetValue(undoToken, out var undo))
            return new AgentSessionDeleteUndoResult(false, false, "The remote undo token is unknown.", []);
        if (!string.Equals(undo.SessionNamespace, SessionNamespace, StringComparison.Ordinal))
            return new AgentSessionDeleteUndoResult(false, false, "The remote session source changed.", []);
        if (undo.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            _undo.TryRemove(undoToken, out _);
            return new AgentSessionDeleteUndoResult(false, true, "The remote undo window expired.", undo.Sessions.Select(item => item.Id).ToArray());
        }

        var restored = new List<string>();
        foreach (var session in undo.Sessions)
        {
            var payload = new Dictionary<string, object?> { ["archived"] = session.Archived, ["pinned"] = session.Pinned };
            if (session.UsedHidden) payload["hidden"] = false;
            using var response = await PatchSessionAsync(session.Id, payload,
                cancellationToken, undo.SessionNamespace).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) restored.Add(session.Id);
        }
        var remaining = undo.Sessions.Where(session => !restored.Contains(session.Id, StringComparer.Ordinal)).ToArray();
        if (remaining.Length == 0) _undo.TryRemove(undoToken, out _);
        else _undo[undoToken] = undo with { Sessions = remaining };
        return new AgentSessionDeleteUndoResult(
            remaining.Length == 0,
            false,
            $"Restored {restored.Count} remote session(s).",
            restored);
    }

    public async Task<IReadOnlyList<AgentHistoryEntry>> GetHistoryAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var retained = new List<AgentHistoryEntry>();
        var retainedIds = new HashSet<long>();
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var page = await GetHistoryPageAsync(
                    sessionId,
                    cursor,
                    SessionDb.MaximumMessagePageSize,
                    cancellationToken)
                .ConfigureAwait(false);
            long? beforeExclusive = retained.Count == 0
                ? null
                : retained.Min(static entry => entry.Id);
            RetainedHistoryPageMerger.PrependUniqueOlder(
                retained,
                page.Entries,
                retainedIds,
                static entry => entry.Id,
                beforeExclusive);

            if (!page.HasMore)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(page.NextCursor)
                || !seenCursors.Add(page.NextCursor))
            {
                throw new InvalidDataException(
                    "The remote history server returned a missing or repeated continuation cursor.");
            }

            cursor = page.NextCursor;
        }
        while (true);

        return retained;
    }

    public async Task<AgentHistoryPage> GetHistoryPageAsync(
        string sessionId,
        string? cursor = null,
        int limit = 200,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (limit is < 1 or > SessionDb.MaximumMessagePageSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(limit),
                $"History page size must be between 1 and {SessionDb.MaximumMessagePageSize}.");
        }

        var sessionNamespace = SessionNamespace;
        RemoteHistoryCursor? decodedCursor = null;
        if (!string.IsNullOrWhiteSpace(cursor)
            && !RemoteHistoryCursorCodec.TryDecodeBound(cursor, sessionId, out decodedCursor))
        {
            throw new ArgumentException(
                "The remote transcript history cursor is invalid or belongs to another session.",
                nameof(cursor));
        }

        var escapedSessionId = Uri.EscapeDataString(sessionId);
        string path;
        if (decodedCursor?.Kind == RemoteHistoryCursorKind.ServerCursor)
        {
            path = $"/api/sessions/{escapedSessionId}/messages?limit={limit}&cursor={Uri.EscapeDataString(decodedCursor.UpstreamCursor!)}";
        }
        else if (decodedCursor?.Kind == RemoteHistoryCursorKind.LatestOffset)
        {
            path = $"/api/sessions/{escapedSessionId}/messages?limit={limit}&offset={decodedCursor.Offset}&order=latest";
        }
        else
        {
            path = $"/api/sessions/{escapedSessionId}/messages?limit={limit}&order=latest";
        }

        JsonElement root;
        try
        {
            root = await GetJsonAsync(path, cancellationToken, sessionNamespace).ConfigureAwait(false);
        }
        catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.NotFound
            && string.IsNullOrWhiteSpace(cursor) && _draftSessions.ContainsKey(sessionId))
        {
            return new AgentHistoryPage(sessionId, sessionId, [], HasMore: false, NextCursor: null);
        }
        var envelope = RemoteHistoryProtocol.Parse(root, sessionId, limit);
        if (decodedCursor is not null
            && !string.Equals(
                decodedCursor.ResolvedSessionId,
                envelope.ResolvedSessionId,
                StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                "The remote transcript continuation now resolves to a different compression tip.");
        }

        var parsed = ParseHistoryEntries(envelope.Messages, envelope.ResolvedSessionId);
        if (envelope.PaginationKind == RemoteHistoryPaginationKind.Complete)
        {
            return new AgentHistoryPage(
                sessionId,
                envelope.ResolvedSessionId,
                parsed,
                HasMore: false,
                NextCursor: null);
        }

        if (envelope.PaginationKind == RemoteHistoryPaginationKind.ServerCursor)
        {
            var nextCursor = envelope.HasMore
                ? RemoteHistoryCursorCodec.EncodeServer(
                    sessionId,
                    envelope.ResolvedSessionId,
                    envelope.UpstreamNextCursor!)
                : null;
            return new AgentHistoryPage(
                sessionId,
                envelope.ResolvedSessionId,
                parsed,
                envelope.HasMore,
                nextCursor);
        }

        var beforeExclusive = decodedCursor?.BeforeMessageId;
        var selected = RemoteHistoryProtocol.SelectOlderOffsetPage(
            parsed,
            beforeExclusive,
            static entry => entry.Id);
        var nextOffset = checked((decodedCursor?.Offset ?? 0) + envelope.RawReturned);
        var nextBoundary = selected.Count > 0
            ? selected.Min(static entry => entry.Id)
            : beforeExclusive;
        var hasMore = envelope.HasMore && envelope.RawReturned > 0;
        if (hasMore && nextBoundary is null)
        {
            throw new InvalidDataException(
                "The remote history page has no durable message id for offset continuation.");
        }

        var offsetCursor = hasMore
            ? RemoteHistoryCursorCodec.EncodeOffset(
                sessionId,
                envelope.ResolvedSessionId,
                nextOffset,
                nextBoundary!.Value)
            : null;
        return new AgentHistoryPage(
            sessionId,
            envelope.ResolvedSessionId,
            selected,
            hasMore,
            offsetCursor);
    }

    private static IReadOnlyList<AgentHistoryEntry> ParseHistoryEntries(
        IReadOnlyList<JsonElement> messages,
        string defaultSessionId)
    {
        var result = new List<AgentHistoryEntry>(messages.Count);
        foreach (var item in messages)
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var timestamp = ReadDouble(item, "timestamp");
            var content = ReadNullableString(item, "content");
            result.Add(new AgentHistoryEntry(
                ReadLong(item, "id", result.Count + 1),
                ReadString(item, "session_id") is { Length: > 0 } sid ? sid : defaultSessionId,
                ReadString(item, "role"),
                content,
                ReadNullableString(item, "reasoning") ?? ReadNullableString(item, "reasoning_content"),
                ReadNullableString(item, "tool_call_id"),
                ReadNullableString(item, "tool_name"),
                ReadRaw(item, "tool_calls"),
                ReadNullableString(item, "finish_reason"),
                timestamp > 0
                    ? DateTimeOffset.FromUnixTimeMilliseconds((long)(timestamp * 1000))
                    : DateTimeOffset.UtcNow,
                [],
                ReadNullableString(item, "reasoning_details"),
                IsRemoteCompressedSummary(item, content),
                ReadNullableString(item, "codex_reasoning_items")));
        }

        return result;
    }

    private static bool IsRemoteCompressedSummary(JsonElement item, string? content)
    {
        foreach (var field in new[] { "codex_message_items", "metadata" })
        {
            if (!item.TryGetProperty(field, out var metadata))
            {
                continue;
            }

            var json = metadata.ValueKind == JsonValueKind.String
                ? metadata.GetString()
                : metadata.GetRawText();
            if (ContextMetadata.IsCompressedSummary(json))
            {
                return true;
            }
        }

        return content?.StartsWith(ContextCompressor.SummaryPrefix, StringComparison.Ordinal) == true;
    }

    public async Task SubmitPromptAsync(
        string sessionId,
        string prompt,
        CancellationToken cancellationToken = default)
    {
        using var span = _telemetry.StartSpan(
            StandardEventKind.Remote,
            "remote.prompt_submit",
            sessionId,
            new Dictionary<string, object?>
            {
                ["mode"] = "remote",
                ["remote"] = true,
                ["transport"] = "websocket",
            });
        var sessionNamespace = SessionNamespace;
        try
        {
            var runtime = await EnsureRuntimeAsync(sessionId, cancellationToken, sessionNamespace).ConfigureAwait(false);
            await using var subscription = _events.Subscribe();
            var parameters = new Dictionary<string, object?>
            {
                ["session_id"] = runtime,
                ["text"] = prompt,
            };
            if (_canonicalWire && _canonicalImages.TryGetValue(sessionId, out var images) && !images.IsEmpty)
                parameters["attachments"] = images.Select(pair => new { path = pair.Key, mime = pair.Value }).ToArray();
            var receipt = await RequestAsync("prompt.submit", parameters, PromptTimeout, cancellationToken, sessionNamespace).ConfigureAwait(false);
            if (_canonicalWire) _canonicalImages.TryRemove(sessionId, out _);
            if (_pendingMembership.ContainsKey(sessionId))
                await TryCommitPendingMembershipAsync(sessionId, cancellationToken, sessionNamespace).ConfigureAwait(false);
            if (_canonicalWire)
                await WaitForCanonicalAdmissionAsync(runtime, sessionId, receipt, cancellationToken, sessionNamespace).ConfigureAwait(false);
            else
            {
                using var completion = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _connectionLifetime!.Token);
                completion.CancelAfter(PromptTimeout);
                await foreach (var item in subscription.ReadAllAsync(completion.Token).ConfigureAwait(false))
                {
                    if (item.SessionId == sessionId && item.Type == AgentEventType.MessageComplete) break;
                }
            }
            span.SetOutcome("ok");
        }
        catch (Exception exception)
        {
            span.Fail(exception);
            throw;
        }
    }

    public async Task<AgentSideQuestionResult> AskSideQuestionAsync(
        string sessionId,
        string question,
        CancellationToken cancellationToken = default)
    {
        var sessionNamespace = SessionNamespace;
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(question);
        var normalizedQuestion = question.Trim();
        if (normalizedQuestion.Length > SideQuestionSnapshot.MaximumQuestionCharacters)
        {
            throw new ArgumentException(
                $"Side questions are limited to {SideQuestionSnapshot.MaximumQuestionCharacters:N0} characters.",
                nameof(question));
        }

        var runtime = await EnsureRuntimeAsync(sessionId, cancellationToken, sessionNamespace).ConfigureAwait(false);
        var snapshotAt = DateTimeOffset.UtcNow;
        var result = await RequestAsync(
            "prompt.btw",
            new Dictionary<string, object?>
            {
                ["session_id"] = runtime,
                ["text"] = normalizedQuestion,
            },
            RequestTimeout,
            cancellationToken, sessionNamespace).ConfigureAwait(false);
        var taskId = ReadString(result, "task_id");
        if (string.IsNullOrWhiteSpace(taskId))
        {
            throw new InvalidDataException("Remote Agent gateway did not return a side-question task id.");
        }

        var waiter = new TaskCompletionSource<RemoteSideQuestionCompletion>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_sideQuestions.TryAdd(taskId, waiter))
        {
            throw new InvalidOperationException("Remote Agent gateway reused an active side-question task id.");
        }

        if (_earlySideQuestions.TryRemove(taskId, out var early))
        {
            _sideQuestions.TryRemove(taskId, out _);
            waiter.TrySetResult(early);
        }

        try
        {
            var completion = await waiter.Task.WaitAsync(PromptTimeout, cancellationToken)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(completion.SessionId)
                && !string.Equals(completion.SessionId, sessionId, StringComparison.Ordinal))
            {
                throw new InvalidDataException("Remote Agent gateway returned a side answer for another session.");
            }

            if (!string.IsNullOrWhiteSpace(completion.Question)
                && !string.Equals(completion.Question.Trim(), normalizedQuestion, StringComparison.Ordinal))
            {
                throw new InvalidDataException("Remote Agent gateway returned a side answer for another question.");
            }

            var answer = completion.Text.Trim();
            if (answer.StartsWith("error:", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(answer);
            }
            if (answer.Length == 0)
            {
                throw new InvalidDataException("Remote Agent gateway returned an empty side answer.");
            }

            return new AgentSideQuestionResult(
                answer,
                "Remote Agent",
                string.Empty,
                snapshotAt);
        }
        finally
        {
            _sideQuestions.TryRemove(taskId, out _);
            _earlySideQuestions.TryRemove(taskId, out _);
        }
    }

    public async Task<AgentImageAttachment> AttachImageAsync(
        string sessionId,
        string path,
        CancellationToken cancellationToken = default)
    {
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        return await AttachImageBytesAsync(sessionId, bytes, Path.GetFileName(path), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<AgentFileAttachment> AttachFileAsync(
        string sessionId,
        string path,
        CancellationToken cancellationToken = default)
    {
        var sessionNamespace = SessionNamespace;
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            throw new FileNotFoundException("The attached file was not found.", path);
        }
        if (info.Length > 64L * 1024 * 1024)
        {
            throw new InvalidDataException("File attachments are limited to 64 MiB.");
        }
        var runtime = await EnsureRuntimeAsync(sessionId, cancellationToken, sessionNamespace).ConfigureAwait(false);
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        var result = await RequestAsync("file.attach", new Dictionary<string, object?>
        {
            ["session_id"] = runtime,
            ["path"] = Path.GetFullPath(path),
            ["name"] = Path.GetFileName(path),
            ["data_url"] = "data:application/octet-stream;base64," + Convert.ToBase64String(bytes),
        }, PromptTimeout, cancellationToken, sessionNamespace).ConfigureAwait(false);
        if (!ReadBoolean(result, "attached", defaultValue: false))
        {
            throw new InvalidOperationException("The remote gateway rejected the file attachment.");
        }
        var referenceText = ReadString(result, "ref_text");
        var parsedReference = ContextReferencePromptPreprocessor.Parse(referenceText);
        if (parsedReference.Count != 1
            || parsedReference[0].Kind != ContextReferenceKind.File
            || parsedReference[0].Start != 0
            || parsedReference[0].End != referenceText.Length)
        {
            throw new InvalidDataException(
                "The remote gateway attached the file without returning a usable @file reference.");
        }
        return new AgentFileAttachment(
            ReadString(result, "path"),
            ReadString(result, "name") is { Length: > 0 } name ? name : Path.GetFileName(path),
            referenceText,
            ReadBoolean(result, "uploaded", defaultValue: true),
            bytes.LongLength);
    }

    public async Task<AgentImageAttachment> AttachImageBytesAsync(
        string sessionId,
        ReadOnlyMemory<byte> bytes,
        string? fileName = null,
        CancellationToken cancellationToken = default)
    {
        var sessionNamespace = SessionNamespace;
        var runtime = await EnsureRuntimeAsync(sessionId, cancellationToken, sessionNamespace).ConfigureAwait(false);
        var result = await RequestAsync("image.attach_bytes", new Dictionary<string, object?>
        {
            ["session_id"] = runtime,
            ["content_base64"] = Convert.ToBase64String(bytes.Span),
            ["filename"] = string.IsNullOrWhiteSpace(fileName) ? "pasted-image.png" : Path.GetFileName(fileName),
        }, RequestTimeout, cancellationToken, sessionNamespace).ConfigureAwait(false);
        if (!ReadBoolean(result, "attached", defaultValue: false))
            throw new InvalidOperationException(ReadString(result, "message") is { Length: > 0 } message
                ? message
                : "The remote gateway rejected the image attachment.");
        var path = ReadString(result, "path");
        var name = ReadString(result, "name");
        if (name.Length == 0) name = Path.GetFileName(path);
        var mime = ReadString(result, "mime");
        if (mime.Length == 0) mime = ReadString(result, "media_type");
        if (mime.Length == 0) mime = "image/png";
        if (_canonicalWire && path.Length > 0)
            _canonicalImages.GetOrAdd(sessionId, _ => new(StringComparer.Ordinal))[path] = mime;
        return new AgentImageAttachment(
            path.Length > 0 ? path : Guid.NewGuid().ToString("N"),
            path,
            name,
            mime,
            bytes.Length);
    }

    public async Task<bool> DetachImageAsync(
        string sessionId,
        string attachmentIdOrPath,
        CancellationToken cancellationToken = default)
    {
        var sessionNamespace = SessionNamespace;
        var runtime = await EnsureRuntimeAsync(sessionId, cancellationToken, sessionNamespace).ConfigureAwait(false);
        if (_canonicalWire && _canonicalImages.TryGetValue(sessionId, out var images))
            return images.TryRemove(attachmentIdOrPath, out _);
        var result = await RequestAsync("image.detach", new Dictionary<string, object?>
        {
            ["session_id"] = runtime,
            ["path"] = attachmentIdOrPath,
        }, RequestTimeout, cancellationToken, sessionNamespace).ConfigureAwait(false);
        return ReadBoolean(result, "detached", defaultValue: false);
    }

    public async Task RewindPromptAsync(
        string sessionId,
        int userOrdinal,
        string prompt,
        CancellationToken cancellationToken = default)
    {
        var sessionNamespace = SessionNamespace;
        var runtime = await EnsureRuntimeAsync(sessionId, cancellationToken, sessionNamespace).ConfigureAwait(false);
        await RequestAsync("prompt.submit", new Dictionary<string, object?>
        {
            ["session_id"] = runtime,
            ["text"] = prompt,
            ["truncate_before_user_ordinal"] = userOrdinal,
        }, PromptTimeout, cancellationToken, sessionNamespace).ConfigureAwait(false);
    }

    public async Task RewindTurnsAsync(
        string sessionId,
        int userTurnCount,
        CancellationToken cancellationToken = default)
    {
        var sessionNamespace = SessionNamespace;
        if (userTurnCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(userTurnCount));
        }

        var runtime = await EnsureRuntimeAsync(sessionId, cancellationToken, sessionNamespace).ConfigureAwait(false);
        await RequestAsync("slash.exec", new Dictionary<string, object?>
        {
            ["session_id"] = runtime,
            ["command"] = $"/undo {userTurnCount.ToString(CultureInfo.InvariantCulture)}",
        }, RequestTimeout, cancellationToken, sessionNamespace).ConfigureAwait(false);
    }

    public async Task<AgentSessionSnapshot?> ForkMessageAsync(
        string parentSessionId,
        string role,
        string content,
        CancellationToken cancellationToken = default)
    {
        var result = await RequestAsync("session.create", new Dictionary<string, object?>
        {
            ["cols"] = 96,
            ["source"] = "llatia-desktop",
            ["parent_session_id"] = parentSessionId,
            ["messages"] = new[] { new Dictionary<string, string> { ["role"] = role, ["content"] = content } },
        }, RequestTimeout, cancellationToken).ConfigureAwait(false);
        var runtime = ReadString(result, "session_id");
        var stored = ReadString(result, "stored_session_id");
        if (stored.Length == 0) stored = runtime;
        RememberSession(runtime, stored);
        return ParseSession(result.TryGetProperty("info", out var info) ? info : result, stored, "Branch");
    }

    public bool Interrupt(string sessionId, string? message = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return false;
        var runtime = RuntimeFor(sessionId);
        if (runtime is null) return false;
        _ = InterruptAsync(sessionId, holdQueue: true).ContinueWith(task => _ = task.Exception,
            TaskContinuationOptions.OnlyOnFaulted);
        return true;
    }

    public async Task<bool> InterruptAsync(string sessionId, bool holdQueue, CancellationToken ct = default)
    {
        var scope = SessionNamespace;
        var runtime = await EnsureRuntimeAsync(sessionId, ct, scope).ConfigureAwait(false);
        var parameters = new Dictionary<string, object?>
        {
            ["session_id"] = runtime,
        };
        if (_canonicalWire) parameters["hold_queue"] = holdQueue;
        await RequestAsync("session.interrupt", parameters, RequestTimeout, ct, scope).ConfigureAwait(false);
        return true;
    }

    public Task<bool> RespondAsync(
        AgentInteractionKind kind,
        string requestId,
        string response,
        CancellationToken cancellationToken = default)
        => RespondAsync(kind, string.Empty, requestId, response, cancellationToken);

    public async Task<bool> RespondAsync(
        AgentInteractionKind kind,
        string sessionId,
        string? requestId,
        string response,
        CancellationToken cancellationToken = default)
    {
        if (kind == AgentInteractionKind.Approval
            ? string.IsNullOrWhiteSpace(sessionId) && string.IsNullOrWhiteSpace(requestId)
            : string.IsNullOrWhiteSpace(requestId))
        {
            return false;
        }

        var method = kind switch
        {
            AgentInteractionKind.Approval => "approval.respond",
            AgentInteractionKind.Clarify => "clarify.respond",
            AgentInteractionKind.Secret => "secret.respond",
            AgentInteractionKind.Sudo => "sudo.respond",
            AgentInteractionKind.TerminalRead => "terminal.read.respond",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        var field = kind switch
        {
            AgentInteractionKind.Approval => "choice",
            AgentInteractionKind.Clarify => "answer",
            AgentInteractionKind.Secret => "value",
            AgentInteractionKind.Sudo => "password",
            AgentInteractionKind.TerminalRead => "text",
            _ => "value",
        };
        var parameters = new Dictionary<string, object?>
        {
            [field] = kind == AgentInteractionKind.Approval
                ? NormalizeApprovalChoice(response)
                : response,
        };
        if (!string.IsNullOrWhiteSpace(requestId))
        {
            parameters["request_id"] = requestId;
        }

        if (kind == AgentInteractionKind.Approval && !string.IsNullOrWhiteSpace(sessionId))
        {
            parameters["session_id"] = RuntimeFor(sessionId) ?? sessionId;
        }
        if (_canonicalWire && kind == AgentInteractionKind.Clarify && !string.IsNullOrWhiteSpace(sessionId))
            parameters["session_id"] = RuntimeFor(sessionId) ?? sessionId;

        var result = await RequestAsync(method, parameters, RequestTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("resolved", out var resolved))
        {
            return resolved.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.Number when resolved.TryGetInt64(out var count) => count > 0,
                JsonValueKind.String when long.TryParse(
                    resolved.GetString(),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var count) => count > 0,
                _ => false,
            };
        }

        return ReadBoolean(result, "ok", defaultValue: false)
               || ReadString(result, "status").Length > 0;
    }

    public async Task<bool> RespondClarifyQuestionAsync(
        string sessionId,
        string requestId,
        string questionId,
        string response,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(requestId)
            || string.IsNullOrWhiteSpace(questionId))
        {
            return false;
        }

        var result = await RequestAsync(
                _canonicalWire ? "clarify.lock" : "clarify.respond",
                new Dictionary<string, object?>
                {
                    ["request_id"] = requestId,
                    ["question_id"] = questionId,
                    ["answer"] = response,
                },
                RequestTimeout,
                cancellationToken)
            .ConfigureAwait(false);
        return ReadBoolean(result, "ok", defaultValue: false)
               || ReadString(result, "status").Length > 0;
    }

    private static string NormalizeApprovalChoice(string response)
    {
        var normalized = (response ?? string.Empty)
            .Trim()
            .Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .ToLowerInvariant();
        return normalized switch
        {
            "once" or "allowonce" or "approveonce" => "once",
            "session" or "allowsession" or "approvesession" => "session",
            "always" or "allowalways" or "alwaysapprove" or "approvealways" => "always",
            "sessionall" or "allowsessionall" => "sessionall",
            "deny" or "reject" => "deny",
            _ => (response ?? string.Empty).Trim().ToLowerInvariant(),
        };
    }

    public async Task<bool> SetApprovalModeAsync(
        string mode,
        CancellationToken cancellationToken = default)
    {
        if (!ApprovalOptionsFactory.TryParseMode(mode, out var parsed))
        {
            return false;
        }
        var normalized = parsed == ApprovalMode.FullAccess ? "off" : ApprovalOptionsFactory.FormatMode(parsed);

        var result = await RequestAsync("config.set", new Dictionary<string, object?>
        {
            ["key"] = "approvals.mode",
            ["value"] = normalized,
        }, RequestTimeout, cancellationToken).ConfigureAwait(false);
        return ReadBoolean(result, "ok", defaultValue: true);
    }

    public async Task<bool> SetPersonalityAsync(
        string sessionId,
        string? personality,
        CancellationToken cancellationToken = default)
    {
        var sessionNamespace = SessionNamespace;
        var runtime = await EnsureRuntimeAsync(sessionId, cancellationToken, sessionNamespace).ConfigureAwait(false);
        var result = await RequestAsync("config.set", new Dictionary<string, object?>
        {
            ["key"] = "personality",
            ["value"] = personality ?? "none",
            ["session_id"] = runtime,
        }, RequestTimeout, cancellationToken, sessionNamespace).ConfigureAwait(false);
        return ReadBoolean(result, "ok", defaultValue: true);
    }

    public Task<AgentSessionSnapshot?> SetSessionModelAsync(
        string sessionId,
        string model,
        string provider,
        string reasoningEffort = "auto",
        CancellationToken cancellationToken = default)
        => SetSessionModelOptionsAsync(sessionId, model, provider, reasoningEffort, false, cancellationToken);

    public async Task<AgentSessionSnapshot?> SetSessionModelOptionsAsync(
        string sessionId,
        string model,
        string provider,
        string reasoningEffort,
        bool fastMode,
        CancellationToken cancellationToken = default)
    {
        var sessionNamespace = SessionNamespace;
        var runtime = await EnsureRuntimeAsync(sessionId, cancellationToken, sessionNamespace).ConfigureAwait(false);
        if (_canonicalWire)
        {
            await MutateCanonicalSessionAsync(sessionId, "model", new { model, provider }, cancellationToken, sessionNamespace).ConfigureAwait(false);
            if (reasoningEffort != "auto")
                await MutateCanonicalSessionAsync(sessionId, "reasoning", new { effort = reasoningEffort }, cancellationToken, sessionNamespace).ConfigureAwait(false);
            await RequestAsync("config.set", new Dictionary<string, object?>
            {
                ["key"] = "fast", ["value"] = fastMode ? "fast" : "normal", ["session_id"] = runtime,
            }, RequestTimeout, cancellationToken, sessionNamespace).ConfigureAwait(false);
        }
        else
        foreach (var pair in new Dictionary<string, object?>
                 {
                     ["model"] = $"{model} --provider {provider}",
                     ["reasoning"] = reasoningEffort,
                     ["fast"] = fastMode ? "fast" : "normal",
                 })
        {
            await RequestAsync("config.set", new Dictionary<string, object?>
            {
                ["key"] = pair.Key,
                ["value"] = pair.Value,
                ["session_id"] = runtime,
            }, RequestTimeout, cancellationToken, sessionNamespace).ConfigureAwait(false);
        }
        EnsureRemoteNamespace(sessionNamespace);
        var sessions = await ListSessionsAsync(cancellationToken).ConfigureAwait(false);
        EnsureRemoteNamespace(sessionNamespace);
        var current = sessions.FirstOrDefault(item => item.Id == sessionId);
        if (current is null) _draftSessions.TryGetValue(sessionId, out current);
        var updated = (current ?? new AgentSessionSnapshot(sessionId, "Chat", model, provider, DateTimeOffset.UtcNow))
            with { Model = model, Provider = provider, ReasoningEffort = reasoningEffort, FastMode = fastMode };
        if (_draftSessions.ContainsKey(sessionId)) _draftSessions[sessionId] = updated;
        return updated;
    }

    public async Task<CommandsCatalogResult> GetCommandsCatalogAsync(
        CancellationToken cancellationToken = default)
    {
        var result = await RequestAsync("commands.catalog", new Dictionary<string, object?>(), RequestTimeout, cancellationToken)
            .ConfigureAwait(false);
        var entries = ParseCommandEntries(FindArray(result, "entries", "commands"));
        var categories = new List<SlashCommandCategory>();
        if (result.TryGetProperty("categories", out var categoryArray) && categoryArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var category in categoryArray.EnumerateArray())
            {
                categories.Add(new SlashCommandCategory(
                    ReadString(category, "name"),
                    ParseCommandEntries(FindArray(category, "entries", "commands"))));
            }
        }
        return new CommandsCatalogResult(
            entries,
            categories,
            (int)ReadLong(result, "skill_count", 0),
            (int)ReadLong(result, "bundle_count", 0));
    }

    public async Task<SlashCompletionResult> CompleteSlashAsync(
        string text,
        int limit = 30,
        CancellationToken cancellationToken = default)
    {
        var result = await RequestAsync("complete.slash", new Dictionary<string, object?>
        {
            ["text"] = text,
            ["limit"] = limit,
        }, RequestTimeout, cancellationToken).ConfigureAwait(false);
        var items = FindArray(result, "items")?.EnumerateArray()
            .Select(item => new SlashCompletionItem(
                ReadString(item, "text"),
                ReadString(item, "display"),
                ReadString(item, "meta"),
                ReadString(item, "group")))
            .ToArray() ?? [];
        return new SlashCompletionResult(items, (int)ReadLong(result, "replace_from", 1));
    }

    public async Task<SlashCompletionResult> CompleteContextReferencesAsync(
        string sessionId,
        string word,
        int limit = 30,
        CancellationToken cancellationToken = default)
    {
        var sessionNamespace = SessionNamespace;
        var runtime = await EnsureRuntimeAsync(sessionId, cancellationToken, sessionNamespace).ConfigureAwait(false);
        var result = await RequestAsync("complete.path", new Dictionary<string, object?>
        {
            ["session_id"] = runtime,
            ["word"] = word,
            ["limit"] = limit,
        }, RequestTimeout, cancellationToken, sessionNamespace).ConfigureAwait(false);
        var items = FindArray(result, "items")?.EnumerateArray()
            .Select(item =>
            {
                var text = ContextReferenceCompletionService.NormalizeCompletionText(
                    ReadString(item, "text"));
                return new SlashCompletionItem(
                    text,
                    ReadString(item, "display"),
                    ReadString(item, "meta"),
                    "context");
            })
            .Where(item => ContextReferenceCompletionService.IsSupportedCompletionText(item.Text))
            .ToArray() ?? [];
        return new SlashCompletionResult(items);
    }

    private async Task<string> EnsureRuntimeAsync(string storedSessionId, CancellationToken cancellationToken, string expectedNamespace)
    {
        EnsureRemoteNamespace(expectedNamespace);
        await ConnectAsync(cancellationToken).ConfigureAwait(false);
        EnsureRemoteNamespace(expectedNamespace);
        if (_runtimeByStored.TryGetValue(storedSessionId, out var runtime)) return runtime;
        var result = await RequestAsync("session.resume", new Dictionary<string, object?>
        {
            ["session_id"] = storedSessionId,
            ["cols"] = 96,
            ["source"] = "llatia-desktop",
        }, RequestTimeout, cancellationToken, expectedNamespace).ConfigureAwait(false);
        runtime = ReadString(result, "session_id");
        if (runtime.Length == 0) runtime = storedSessionId;
        RememberSession(runtime, storedSessionId);
        await PublishCanonicalSnapshotAsync(storedSessionId, result, cancellationToken).ConfigureAwait(false);
        return runtime;
    }

    private string? RuntimeFor(string id)
        => _runtimeByStored.TryGetValue(id, out var runtime)
            ? runtime
            : _storedByRuntime.ContainsKey(id) ? id : null;

    private void RememberSession(string runtime, string stored)
    {
        if (runtime.Length == 0 || stored.Length == 0) return;
        _runtimeByStored[stored] = runtime;
        _storedByRuntime[runtime] = stored;
    }

    private async Task<JsonElement> RequestAsync(
        string method,
        IReadOnlyDictionary<string, object?> parameters,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        string? expectedNamespace = null)
    {
        var sessionNamespace = expectedNamespace ?? SessionNamespace;
        EnsureRemoteNamespace(sessionNamespace);
        await ConnectAsync(cancellationToken).ConfigureAwait(false);
        EnsureRemoteNamespace(sessionNamespace);
        (method, parameters) = PrepareCanonicalRequest(method, parameters);
        var socket = _socket ?? throw new InvalidOperationException("The remote gateway is disconnected.");
        var lifetime = _connectionLifetime?.Token ?? throw new InvalidOperationException("The remote gateway is disconnected.");
        var id = Interlocked.Increment(ref _nextRequestId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = new PendingRpc(completion, method);
        using var timeoutCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime);
        timeoutCancellation.CancelAfter(timeout);
        using var registration = timeoutCancellation.Token.Register(() =>
        {
            if (_pending.TryRemove(id, out var pending))
            {
                pending.Completion.TrySetException(cancellationToken.IsCancellationRequested
                    || lifetime.IsCancellationRequested ? new OperationCanceledException(timeoutCancellation.Token)
                    : new TimeoutException($"Remote Agent gateway request timed out: {method}"));
            }
        });

        var frame = JsonSerializer.SerializeToUtf8Bytes(new
        {
            jsonrpc = "2.0",
            id,
            method,
            @params = parameters,
        });
        await _sendGate.WaitAsync(timeoutCancellation.Token).ConfigureAwait(false);
        try
        {
            EnsureRemoteNamespace(sessionNamespace);
            await socket.SendAsync(frame, WebSocketMessageType.Text, true, timeoutCancellation.Token).ConfigureAwait(false);
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }
        finally
        {
            _sendGate.Release();
        }
        var response = await completion.Task.ConfigureAwait(false);
        EnsureRemoteNamespace(sessionNamespace);
        return response;
    }

    private async Task ReceiveAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[32 * 1024];
        var writer = new MemoryStream();
        try
        {
            while (!cancellationToken.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                var received = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (received.MessageType == WebSocketMessageType.Close) break;
                writer.Write(buffer, 0, received.Count);
                if (!received.EndOfMessage) continue;
                var payload = writer.ToArray();
                writer.SetLength(0);
                if (received.MessageType != WebSocketMessageType.Text) continue;
                using var document = JsonDocument.Parse(payload);
                var root = document.RootElement;
                if (root.TryGetProperty("id", out var idValue) && idValue.TryGetInt64(out var id))
                {
                    if (_pending.TryRemove(id, out var pending))
                    {
                        if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                        {
                            pending.Completion.TrySetException(new RemoteAgentRpcException(
                                (int)ReadLong(error, "code", 0),
                                ReadString(error, "message") is { Length: > 0 } message ? message : "Remote Agent RPC failed"));
                        }
                        else
                        {
                            pending.Completion.TrySetResult(root.TryGetProperty("result", out var result)
                                ? result.Clone()
                                : JsonSerializer.SerializeToElement(new { }));
                        }
                    }
                    continue;
                }

                if (ReadString(root, "method") != "event"
                    || !root.TryGetProperty("params", out var eventValue)
                    || eventValue.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                var type = ReadString(eventValue, "type");
                var rawSession = ReadString(eventValue, "session_id");
                var session = _storedByRuntime.TryGetValue(rawSession, out var stored) ? stored : rawSession;
                JsonElement? eventPayload = eventValue.TryGetProperty("payload", out var inner)
                    ? inner.Clone()
                    : null;
                if (type == "gateway.ready")
                    _protocolReady?.TrySetResult(eventPayload is { ValueKind: JsonValueKind.Object } ready
                        && ready.TryGetProperty("session_authority", out var authority) && authority.ValueKind == JsonValueKind.True);
                if (_canonicalWire && session.Length > 0 && eventPayload is { ValueKind: JsonValueKind.Object } canonicalPayload)
                {
                    var generation = ReadLong(eventValue, "execution_generation", ReadLong(canonicalPayload, "execution_generation", -1));
                    ObserveCanonicalFence(session, canonicalPayload, ReadString(eventValue, "profile"), generation);
                    eventPayload = NormalizeCanonicalEvent(type, session, canonicalPayload, generation);
                    if (type is "approval.settled" or "clarify.settled") type = type.Replace(".settled", ".expire", StringComparison.Ordinal);
                }
                if (string.Equals(type, "btw.complete", StringComparison.Ordinal))
                {
                    CompleteSideQuestion(session, eventPayload);
                    continue;
                }
                if (!AgentEventType.TryParse(type, out var eventType)) continue;
                await _events.PublishAsync(new AgentEvent(eventType, session.Length == 0 ? null : session, eventPayload), cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _lastErrorType = exception.GetType().Name;
        }
        finally
        {
            writer.Dispose();
            _protocolReady?.TrySetResult(false);
            foreach (var pair in _pending.ToArray())
                if (_pending.TryRemove(pair.Key, out var pending))
                    pending.Completion.TrySetException(new IOException("The remote Agent gateway gateway connection closed."));
            FailPendingSideQuestions(new IOException("The remote Agent gateway gateway connection closed."));
            if (!cancellationToken.IsCancellationRequested)
            {
                _connectionLifetime?.Cancel();
                SetState(AgentHostState.Faulted);
            }
        }
    }

    private void CompleteSideQuestion(string sessionId, JsonElement? payload)
    {
        if (payload is not { ValueKind: JsonValueKind.Object } value)
        {
            return;
        }

        var taskId = ReadString(value, "task_id");
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return;
        }

        var completion = new RemoteSideQuestionCompletion(
            sessionId,
            ReadString(value, "question"),
            ReadString(value, "text"),
            DateTimeOffset.UtcNow);
        if (_sideQuestions.TryRemove(taskId, out var waiter))
        {
            waiter.TrySetResult(completion);
            return;
        }

        PruneEarlySideQuestions();
        _earlySideQuestions[taskId] = completion;
    }

    private void PruneEarlySideQuestions()
    {
        var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(5);
        foreach (var pair in _earlySideQuestions)
        {
            if (pair.Value.ReceivedAt < cutoff)
            {
                _earlySideQuestions.TryRemove(pair.Key, out _);
            }
        }

        while (_earlySideQuestions.Count >= 64)
        {
            var oldest = _earlySideQuestions.MinBy(pair => pair.Value.ReceivedAt);
            if (string.IsNullOrEmpty(oldest.Key)
                || !_earlySideQuestions.TryRemove(oldest.Key, out _))
            {
                break;
            }
        }
    }

    private void FailPendingSideQuestions(Exception exception)
    {
        foreach (var pair in _sideQuestions.ToArray())
        {
            if (_sideQuestions.TryRemove(pair.Key, out var waiter))
            {
                waiter.TrySetException(exception);
            }
        }

        _earlySideQuestions.Clear();
    }

    private async Task<HttpResponseMessage> PatchSessionAsync(
        string sessionId, Dictionary<string, object?> payload, CancellationToken cancellationToken,
        string? expectedNamespace = null)
    {
        var sessionNamespace = expectedNamespace ?? SessionNamespace;
        await _sessionMutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!string.Equals(sessionNamespace, SessionNamespace, StringComparison.Ordinal))
                throw new InvalidOperationException("The remote session source changed.");

            var path = $"/api/sessions/{Uri.EscapeDataString(sessionId)}";
            try
            {
                var snapshot = await GetJsonAsync(path + "/mutation-snapshot", cancellationToken, sessionNamespace).ConfigureAwait(false);
                if (!ReadBoolean(snapshot, "exists", false))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                payload["request_id"] = Guid.NewGuid().ToString("N");
                payload["expected_revision"] = ReadNullableLong(snapshot, "runtime_revision")
                    ?? throw new InvalidDataException("The remote gateway did not return a session revision.");
                if (ReadNullableLong(snapshot, "runtime_generation") is { } generation)
                {
                    payload["expected_generation"] = generation;
                }
            }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            {
            }

            if (!string.Equals(sessionNamespace, SessionNamespace, StringComparison.Ordinal))
                throw new InvalidOperationException("The remote session source changed.");

            return await SendJsonAsync(HttpMethod.Patch, path, payload, cancellationToken, sessionNamespace).ConfigureAwait(false);
        }
        finally
        {
            _sessionMutationGate.Release();
        }
    }

    private async Task<JsonElement> GetJsonAsync(string path, CancellationToken cancellationToken, string? expectedNamespace = null)
    {
        var sessionNamespace = expectedNamespace ?? SessionNamespace;
        using var response = await SendJsonAsync(HttpMethod.Get, path, null, cancellationToken, sessionNamespace).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false));
        EnsureRemoteNamespace(sessionNamespace);
        return document.RootElement.Clone();
    }

    private async Task<HttpResponseMessage> SendJsonAsync(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellationToken,
        string? expectedNamespace = null)
    {
        var sessionNamespace = expectedNamespace ?? SessionNamespace;
        EnsureRemoteNamespace(sessionNamespace);
        await ConnectAsync(cancellationToken).ConfigureAwait(false);
        EnsureRemoteNamespace(sessionNamespace);
        var baseUri = _baseUri ?? throw new InvalidOperationException("The remote gateway URL is unavailable.");
        var connectionToken = _connectionToken;
        var lifetime = _connectionLifetime?.Token ?? throw new InvalidOperationException("The remote gateway is disconnected.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime);
        EnsureRemoteNamespace(sessionNamespace);
        var response = await _connections.SendGatewayAsync(
            method,
            AgentGatewayConnectionService.Endpoint(baseUri, path),
            body,
            connectionToken,
            linked.Token).ConfigureAwait(false);
        if (!string.Equals(sessionNamespace, SessionNamespace, StringComparison.Ordinal))
        {
            response.Dispose();
            EnsureRemoteNamespace(sessionNamespace);
        }
        return response;
    }

    private static IReadOnlyList<AgentSessionSnapshot> ParseSessionArray(JsonElement root)
    {
        var array = FindArray(root, "sessions", "data", "results");
        if (array is null && root.ValueKind == JsonValueKind.Array) array = root;
        if (array is null) return [];
        return array.Value.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.Object)
            .Select(item => ParseSession(item, ReadString(item, "id"), "Untitled session"))
            .Where(item => item.Id.Length > 0)
            .ToArray();
    }

    private static AgentSessionSnapshot ParseSession(JsonElement item, string fallbackId, string fallbackTitle)
    {
        var id = ReadString(item, "stored_session_id");
        if (id.Length == 0) id = ReadString(item, "id");
        if (id.Length == 0) id = ReadString(item, "session_id");
        if (id.Length == 0) id = fallbackId;
        var model = ReadString(item, "model");
        var provider = ReadString(item, "provider");
        if (provider.Length == 0 && model.Contains('/')) provider = model[..model.IndexOf('/')];
        var startedAt = ReadDateTimeOffset(item, "startedAt");
        var started = ReadDouble(item, "started_at");
        if (started <= 0) started = ReadDouble(item, "last_active");
        startedAt ??= started > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(started * 1000d))
            : null;
        var title = ReadString(item, "title");
        if (title.Length == 0) title = ReadString(item, "preview");
        if (title.Length == 0) title = fallbackTitle;
        var activity = ParseActivity(item);
        var updatedAt = ReadDateTimeOffset(item, "updatedAt")
            ?? ReadDateTimeOffset(item, "updated_at")
            ?? ReadDateTimeOffset(item, "last_active")
            ?? activity.LastActivityAt
            ?? startedAt;
        var inputTokens = ReadLong(item, "inputTokens", ReadLong(item, "input_tokens", 0));
        var outputTokens = ReadLong(item, "outputTokens", ReadLong(item, "output_tokens", 0));
        var totalTokens = ReadLong(item, "totalTokens", 0);
        if (totalTokens <= 0)
        {
            totalTokens = inputTokens
                + ReadLong(item, "cacheReadTokens", ReadLong(item, "cache_read_tokens", 0))
                + ReadLong(item, "cacheWriteTokens", ReadLong(item, "cache_write_tokens", 0))
                + outputTokens;
        }
        var estimatedCost = ReadDouble(item, "estimatedCostUsd");
        if (estimatedCost <= 0) estimatedCost = ReadDouble(item, "estimated_cost_usd");
        var actualCost = ReadDouble(item, "actualCostUsd");
        if (actualCost <= 0) actualCost = ReadDouble(item, "actual_cost_usd");
        return new AgentSessionSnapshot(
            id,
            title,
            model,
            provider,
            startedAt ?? DateTimeOffset.UtcNow,
            inputTokens,
            outputTokens,
            totalTokens,
            ReadNullableString(item, "personality"),
            ReadNullableString(item, "parent_session_id"),
            ReadString(item, "reasoning_effort") is { Length: > 0 } effort
                ? effort
                : ReadString(item, "reasoningEffort") is { Length: > 0 } camelEffort ? camelEffort : "auto",
            ReadBoolean(item, "fast", false)
                || ReadBoolean(item, "fast_mode", false)
                || ReadBoolean(item, "fastMode", false),
            ReadNullableString(item, "cwd") ?? ReadNullableString(item, "workingDirectory"),
            ReadNullableString(item, "git_branch") ?? ReadNullableString(item, "gitBranch"),
            ReadNullableString(item, "git_repo_root") ?? ReadNullableString(item, "gitRepoRoot"),
            ReadNullableString(item, "source")
                ?? (ReadBoolean(item, "isSubagent", false) ? "subagent" : null),
            Activity: activity,
            UpdatedAt: updatedAt,
            EstimatedCostUsd: estimatedCost,
            ActualCostUsd: actualCost,
            ProfileName: ReadNullableString(item, "profileName")
                ?? ReadNullableString(item, "profile_name") ?? ReadNullableString(item, "profile"),
            IsPinned: ReadBoolean(item, "isPinned", ReadBoolean(item, "pinned", false)),
            IsRead: ReadBoolean(item, "isRead", ReadBoolean(item, "sidebar_read", !ReadBoolean(item, "unread", false))),
            IsSidebarArchived: ReadBoolean(
                item,
                "isSidebarArchived",
                ReadBoolean(item, "sidebar_archived", ReadBoolean(item, "archived", false))),
            PinnedOrder: ReadNullableLong(item, "pinnedOrder")
                ?? ReadNullableLong(item, "pinned_order"),
            ManualOrder: ReadNullableLong(item, "manualOrder")
                ?? ReadNullableLong(item, "manual_order"),
            ProjectId: ReadProjectMembership(item));
    }

    private static SessionActivitySnapshot ParseActivity(JsonElement item)
    {
        DateTimeOffset? timestamp = null;
        var camel = ReadNullableString(item, "lastActivityAt");
        if (camel is not null
            && DateTimeOffset.TryParse(
                camel,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsed))
        {
            timestamp = parsed;
        }
        else
        {
            var unix = ReadDouble(item, "last_activity_at");
            if (unix <= 0)
            {
                unix = ReadDouble(item, "lastActivityAt");
            }

            if (unix > 0)
            {
                timestamp = DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(unix * 1000d));
            }
        }

        var description = ReadNullableString(item, "lastActivityDescription")
                          ?? ReadNullableString(item, "last_activity_description")
                          ?? string.Empty;
        var provenanceText = ReadNullableString(item, "lastActivityProvenance")
                             ?? ReadNullableString(item, "last_activity_provenance");
        var provenance = SessionActivityProvenanceWire.Parse(provenanceText);
        return new SessionActivitySnapshot(timestamp, description, provenance);
    }

    private static IReadOnlyList<SlashCommandEntry> ParseCommandEntries(JsonElement? array)
    {
        if (array is null) return [];
        return array.Value.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.Object)
            .Select(item => new SlashCommandEntry(
                ReadString(item, "command") is { Length: > 0 } command ? command : ReadString(item, "name"),
                ReadString(item, "description"),
                ReadString(item, "category"),
                ReadString(item, "kind")))
            .ToArray();
    }

    private static JsonElement? FindArray(JsonElement root, params string[] names)
    {
        foreach (var name in names)
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.Array)
                return value;
        return null;
    }

    private static string ReadString(JsonElement root, string name)
        => ReadNullableString(root, name) ?? string.Empty;

    private static string? ReadNullableString(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var value)
            || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
    }

    private static string? ReadRaw(JsonElement root, string name)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value)
           && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            ? value.GetRawText()
            : null;

    private static long ReadLong(JsonElement root, string name, long fallback)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var value)) return fallback;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)) return number;
        return long.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number) ? number : fallback;
    }

    private static long? ReadNullableLong(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty(name, out var value)
            || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)) return number;
        return long.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number)
            ? number
            : null;
    }

    private static DateTimeOffset? ReadDateTimeOffset(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty(name, out var value)
            || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(
                value.GetString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var timestamp))
        {
            return timestamp;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var unix) && unix > 0)
        {
            return unix > 10_000_000_000d
                ? DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(unix))
                : DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(unix * 1000d));
        }

        return null;
    }

    private static double ReadDouble(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var value)) return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)) return number;
        return double.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number) ? number : 0;
    }

    private static bool ReadBoolean(JsonElement root, string name, bool defaultValue)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var value)) return defaultValue;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when value.TryGetInt32(out var number) => number != 0,
            JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
            _ => defaultValue,
        };
    }

    private void SetState(AgentHostState state)
    {
        if (_state == state) return;
        _state = state;
        StateChanged?.Invoke(state);
    }

    private async Task DisconnectCoreAsync()
    {
        var lifetime = Interlocked.Exchange(ref _connectionLifetime, null);
        lifetime?.Cancel();
        var socket = Interlocked.Exchange(ref _socket, null);
        if (socket is not null)
        {
            try
            {
                if (socket.State == WebSocketState.Open)
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "switch gateway", CancellationToken.None)
                        .ConfigureAwait(false);
            }
            catch { }
            socket.Dispose();
        }
        if (_receivePump is { } pump)
        {
            try { await pump.ConfigureAwait(false); } catch { }
        }
        _receivePump = null;
        _baseUri = null;
        _connectionToken = null;
        _connectedNamespace = null;
        lifetime?.Dispose();
        foreach (var pair in _runtimeByStored.ToArray())
        {
            if (!_canonicalWire && _draftSessions.ContainsKey(pair.Key)) continue;
            _runtimeByStored.TryRemove(pair.Key, out _);
            _storedByRuntime.TryRemove(pair.Value, out _);
        }
        FailPendingSideQuestions(new IOException("The remote Agent gateway gateway disconnected."));
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        await _events.DisposeAsync().ConfigureAwait(false);
        _connectGate.Dispose();
        _sendGate.Dispose();
        _sessionMutationGate.Dispose();
    }

    private sealed record PendingRpc(TaskCompletionSource<JsonElement> Completion, string Method);
    private sealed record RemoteDeletedSession(string Id, bool Archived, bool Pinned, bool UsedHidden);
    private sealed record RemoteUndo(IReadOnlyList<RemoteDeletedSession> Sessions, DateTimeOffset ExpiresAt, string SessionNamespace);
    private sealed record RemoteSideQuestionCompletion(
        string SessionId,
        string Question,
        string Text,
        DateTimeOffset ReceivedAt);
}

public sealed class RemoteAgentRpcException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
}
