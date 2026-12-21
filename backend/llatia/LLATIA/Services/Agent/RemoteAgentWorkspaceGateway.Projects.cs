using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.State;

namespace LLATIA.Services.Agent;

public sealed partial class RemoteAgentWorkspaceGateway
{
    private int _projectsAvailable;
    private int _membershipUnavailable;
    private readonly ConcurrentDictionary<string, AgentSessionSnapshot> _draftSessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PendingMembership> _pendingMembership = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AgentSessionSidebarStateUpdate> _draftSidebarWrites = new(StringComparer.Ordinal);
    private sealed record PendingMembership(string? ProjectId);

    public bool IsRemoteWorkspace => true;
    public bool SupportsProjectManagement => Volatile.Read(ref _projectsAvailable) == 1;
    public bool SupportsSessionProjectMove => SupportsProjectManagement && Volatile.Read(ref _membershipUnavailable) == 0;

    private void ResetRemoteProjectState()
    {
        Volatile.Write(ref _projectsAvailable, 0);
        Volatile.Write(ref _membershipUnavailable, 0);
        _draftSessions.Clear();
        _pendingMembership.Clear();
        _draftSidebarWrites.Clear();
    }

    private void EnsureRemoteNamespace(string expected)
    {
        if (!string.Equals(expected, SessionNamespace, StringComparison.Ordinal))
            throw new OperationCanceledException("The remote Gateway connection changed.");
    }

    public async Task<AgentProjectOverviewResult> GetProjectOverviewAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _projectsAvailable) == -1)
            return AgentProjectOverviewResult.Unsupported("The Gateway predates projects.list.");
        var ns = SessionNamespace;
        try
        {
            var result = await RequestAsync("projects.list", new Dictionary<string, object?>(), RequestTimeout, cancellationToken, ns)
                .ConfigureAwait(false);
            EnsureRemoteNamespace(ns);
            var active = ReadNullableString(result, "active_id");
            var rows = FindArray(result, "projects") ?? throw new InvalidDataException("The remote gateway did not return a project list.");
            Volatile.Write(ref _projectsAvailable, 1);
            return new AgentProjectOverviewResult(true, rows.EnumerateArray()
                .Where(row => row.ValueKind == JsonValueKind.Object && !ReadBoolean(row, "archived", false))
                .Select(row => ParseProject(row, active)).ToArray());
        }
        catch (RemoteAgentRpcException exception) when (exception.Code == -32601)
        {
            EnsureRemoteNamespace(ns);
            Volatile.Write(ref _projectsAvailable, -1);
            return AgentProjectOverviewResult.Unsupported("The Gateway predates projects.list.");
        }
    }

    private static AgentProjectOverviewSnapshot ParseProject(JsonElement row, string? activeId)
    {
        var id = ReadString(row, "id");
        if (id.Length == 0) throw new InvalidDataException("The remote gateway returned a project without an id.");
        var folders = FindArray(row, "folders")?.EnumerateArray()
            .Select(folder => folder.ValueKind == JsonValueKind.String ? folder.GetString() ?? string.Empty : ReadString(folder, "path"))
            .Where(path => path.Length > 0).ToList() ?? [];
        var primary = ReadNullableString(row, "primary_path") ?? folders.FirstOrDefault() ?? string.Empty;
        if (primary.Length > 0)
        {
            folders.RemoveAll(path => SessionProjectProjector.PathsEqual(path, primary));
            folders.Insert(0, primary);
        }
        var createdAt = ReadDateTimeOffset(row, "created_at");
        return new AgentProjectOverviewSnapshot(id, ReadString(row, "name"), primary, folders,
            createdAt ?? DateTimeOffset.MinValue,
            string.Equals(id, activeId, StringComparison.Ordinal), ReadNullableString(row, "color"), ReadNullableString(row, "icon"), createdAt);
    }

    public async Task<AgentProjectOverviewSnapshot> CreateProjectAsync(
        AgentProjectEdit edit, bool activate, CancellationToken cancellationToken = default)
    {
        var ns = SessionNamespace;
        var result = await RequestAsync("projects.create", new Dictionary<string, object?>
        {
            ["name"] = edit.Name, ["folders"] = edit.Folders, ["primary_path"] = edit.Folders.FirstOrDefault(),
            ["color"] = edit.Color, ["icon"] = edit.Icon, ["use"] = activate,
        }, RequestTimeout, cancellationToken, ns).ConfigureAwait(false);
        EnsureRemoteNamespace(ns);
        var row = result.GetProperty("project");
        return ParseProject(row, activate ? ReadString(row, "id") : null);
    }

    public async Task<AgentProjectOverviewSnapshot> UpdateProjectAsync(
        string projectId, AgentProjectEdit edit, CancellationToken cancellationToken = default)
    {
        var ns = SessionNamespace;
        var initial = await GetRemoteProjectAsync(projectId, cancellationToken, ns).ConfigureAwait(false);
        await EditRemoteProjectAsync("projects.update", new Dictionary<string, object?>
        {
            ["id"] = projectId, ["name"] = edit.Name, ["color"] = edit.Color ?? string.Empty, ["icon"] = edit.Icon ?? string.Empty,
        }, ns, cancellationToken).ConfigureAwait(false);

        foreach (var folder in edit.Folders.Where(folder => !initial.Folders.Any(path => SessionProjectProjector.PathsEqual(path, folder))))
            await EditRemoteProjectAsync("projects.add_folder", new Dictionary<string, object?>
            {
                ["id"] = projectId, ["path"] = folder,
            }, ns, cancellationToken).ConfigureAwait(false);

        if (edit.Folders.FirstOrDefault() is { } primary && !SessionProjectProjector.PathsEqual(initial.Path, primary))
            await EditRemoteProjectAsync("projects.set_primary", new Dictionary<string, object?>
            {
                ["id"] = projectId, ["path"] = primary,
            }, ns, cancellationToken).ConfigureAwait(false);

        foreach (var folder in initial.Folders.Where(folder => !edit.Folders.Any(path => SessionProjectProjector.PathsEqual(path, folder))))
            await EditRemoteProjectAsync("projects.remove_folder", new Dictionary<string, object?>
            {
                ["id"] = projectId, ["path"] = folder,
            }, ns, cancellationToken).ConfigureAwait(false);
        EnsureRemoteNamespace(ns);
        return await GetRemoteProjectAsync(projectId, cancellationToken, ns).ConfigureAwait(false);
    }

    private async Task<AgentProjectOverviewSnapshot> GetRemoteProjectAsync(string id, CancellationToken cancellationToken, string ns)
    {
        var result = await RequestAsync("projects.get", new Dictionary<string, object?> { ["id"] = id },
            RequestTimeout, cancellationToken, ns).ConfigureAwait(false);
        return ParseProject(result.GetProperty("project"), null);
    }

    private async Task EditRemoteProjectAsync(string method, Dictionary<string, object?> payload, string ns, CancellationToken cancellationToken)
    {
        EnsureRemoteNamespace(ns);
        await RequestAsync(method, payload, RequestTimeout, cancellationToken, ns).ConfigureAwait(false);
        EnsureRemoteNamespace(ns);
    }

    public Task DeleteProjectAsync(string projectId, CancellationToken cancellationToken = default)
        => EditRemoteProjectAsync("projects.delete", new() { ["id"] = projectId }, SessionNamespace, cancellationToken);

    public Task SetActiveProjectAsync(string? projectId, CancellationToken cancellationToken = default)
        => EditRemoteProjectAsync("projects.set_active", new() { ["id"] = projectId }, SessionNamespace, cancellationToken);

    private static string? ReadProjectMembership(JsonElement row)
        => row.ValueKind == JsonValueKind.Object && row.TryGetProperty("project_id", out var id)
            && id.ValueKind == JsonValueKind.String ? id.GetString() : null;

    private static Dictionary<string, object?> ProjectMembershipPayload(string? id)
        => new() { ["project_membership"] = id switch
        {
            null => new Dictionary<string, object?> { ["state"] = "auto" },
            "" => new Dictionary<string, object?> { ["state"] = "detached" },
            _ => new Dictionary<string, object?> { ["state"] = "assigned", ["project_id"] = id },
        } };

    public async Task<AgentSessionMoveResult> SetSessionProjectAsync(
        string sessionId, string? projectId, CancellationToken cancellationToken = default)
    {
        if (!SupportsSessionProjectMove) return new(AgentSessionMoveStatus.Unsupported);
        var ns = SessionNamespace;
        if (_draftSessions.TryGetValue(sessionId, out var draft))
        {
            var updated = draft with { ProjectId = projectId };
            _draftSessions[sessionId] = updated;
            _pendingMembership[sessionId] = new PendingMembership(projectId);
            return new(AgentSessionMoveStatus.Moved, updated);
        }

        using var response = await PatchSessionAsync(sessionId, ProjectMembershipPayload(projectId), cancellationToken, ns)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return new(AgentSessionMoveStatus.SessionNotFound);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
        {
            var detail = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (detail.Contains("invalid_project", StringComparison.Ordinal)) return new(AgentSessionMoveStatus.InvalidTarget);
            Volatile.Write(ref _membershipUnavailable, 1);
            return new(AgentSessionMoveStatus.Unsupported);
        }
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false));
        if (!document.RootElement.TryGetProperty("project_id", out _) && !document.RootElement.TryGetProperty("project_membership", out _))
        {
            Volatile.Write(ref _membershipUnavailable, 1);
            return new(AgentSessionMoveStatus.Unsupported);
        }
        EnsureRemoteNamespace(ns);
        var row = await GetJsonAsync($"/api/sessions/{Uri.EscapeDataString(sessionId)}", cancellationToken, ns).ConfigureAwait(false);
        if (row.TryGetProperty("session", out var nested)) row = nested;
        return new(AgentSessionMoveStatus.Moved, ApplySidebarOrder(ParseSession(row, sessionId, "New chat") with { Id = sessionId }));
    }

    private async Task<IReadOnlyList<AgentSessionSnapshot>> MergeRemoteDraftsAsync(
        Dictionary<string, AgentSessionSnapshot> sessions, CancellationToken cancellationToken, string ns)
    {
        foreach (var id in sessions.Keys.ToArray())
        {
            EnsureRemoteNamespace(ns);
            if (_pendingMembership.TryGetValue(id, out var membership))
            {
                var committed = await TryCommitPendingMembershipAsync(id, cancellationToken, ns).ConfigureAwait(false);
                if (committed) sessions[id] = sessions[id] with { ProjectId = membership.ProjectId };
                else if (_pendingMembership.TryGetValue(id, out var pending)) sessions[id] = sessions[id] with { ProjectId = pending.ProjectId };
            }
            if (_draftSidebarWrites.TryGetValue(id, out var sidebar))
            {
                try
                {
                    using var response = await PatchSessionAsync(id, SidebarPayload(sidebar), cancellationToken, ns).ConfigureAwait(false);
                    if (response.IsSuccessStatusCode)
                    {
                        sessions[id] = ApplyDraftSidebar(sessions[id], sidebar);
                        _draftSidebarWrites.TryRemove(new KeyValuePair<string, AgentSessionSidebarStateUpdate>(id, sidebar));
                    }
                    else if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity or HttpStatusCode.MethodNotAllowed)
                    {
                        _draftSidebarWrites.TryRemove(new KeyValuePair<string, AgentSessionSidebarStateUpdate>(id, sidebar));
                    }
                    else sessions[id] = ApplyDraftSidebar(sessions[id], sidebar);
                }
                catch (Exception exception) when (exception is HttpRequestException or IOException or TimeoutException)
                {
                    sessions[id] = ApplyDraftSidebar(sessions[id], sidebar);
                }
            }
            _draftSessions.TryRemove(id, out _);
        }
        EnsureRemoteNamespace(ns);
        foreach (var pair in _draftSessions) sessions.TryAdd(pair.Key, ApplySidebarOrder(pair.Value));
        return sessions.Values.ToArray();
    }

    private async Task<bool> TryCommitPendingMembershipAsync(string id, CancellationToken cancellationToken, string ns)
    {
        if (!_pendingMembership.TryGetValue(id, out var membership)) return false;
        if (Volatile.Read(ref _projectsAvailable) == -1 || Volatile.Read(ref _membershipUnavailable) != 0)
        {
            _pendingMembership.TryRemove(new KeyValuePair<string, PendingMembership>(id, membership));
            return false;
        }
        try
        {
            using var response = await PatchSessionAsync(id, ProjectMembershipPayload(membership.ProjectId), cancellationToken, ns).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity or HttpStatusCode.MethodNotAllowed)
                    _pendingMembership.TryRemove(new KeyValuePair<string, PendingMembership>(id, membership));
                return false;
            }
            EnsureRemoteNamespace(ns);
            using var result = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false));
            if (!result.RootElement.TryGetProperty("project_id", out _) && !result.RootElement.TryGetProperty("project_membership", out _))
            {
                Volatile.Write(ref _membershipUnavailable, 1);
                _pendingMembership.TryRemove(new KeyValuePair<string, PendingMembership>(id, membership));
                return false;
            }
            _pendingMembership.TryRemove(new KeyValuePair<string, PendingMembership>(id, membership));
            return true;
        }
        catch (InvalidOperationException) when (string.Equals(ns, SessionNamespace, StringComparison.Ordinal))
        {
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or IOException or TimeoutException) { }
        return false;
    }

    private static Dictionary<string, object?> SidebarPayload(AgentSessionSidebarStateUpdate update)
    {
        var payload = new Dictionary<string, object?>();
        if (update.IsPinned.HasValue) payload["pinned"] = update.IsPinned.Value;
        if (update.IsRead.HasValue) payload["unread"] = !update.IsRead.Value;
        if (update.IsArchived.HasValue) payload["archived"] = update.IsArchived.Value;
        return payload;
    }

    private static AgentSessionSnapshot ApplyDraftSidebar(AgentSessionSnapshot draft, AgentSessionSidebarStateUpdate update)
        => draft with
        {
            IsPinned = update.IsArchived == true ? false : update.IsPinned ?? draft.IsPinned,
            IsRead = update.IsRead ?? draft.IsRead,
            IsSidebarArchived = update.IsArchived ?? draft.IsSidebarArchived,
            PinnedOrder = update.ClearPinnedOrder ? null : update.PinnedOrder ?? draft.PinnedOrder,
        };

    private bool UpdateDraftSidebar(AgentSessionSidebarStateUpdate update)
    {
        if (!_draftSessions.TryGetValue(update.SessionId, out var draft)) return false;
        _draftSessions[update.SessionId] = ApplyDraftSidebar(draft, update);
        _draftSidebarWrites.AddOrUpdate(update.SessionId, update, (_, old) => new AgentSessionSidebarStateUpdate(
            update.SessionId, update.IsPinned ?? old.IsPinned, update.IsRead ?? old.IsRead,
            update.IsArchived ?? old.IsArchived, update.PinnedOrder ?? old.PinnedOrder,
            update.ClearPinnedOrder || (update.PinnedOrder is null && old.ClearPinnedOrder)));
        return true;
    }
}
