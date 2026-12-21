using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Events;
using LLATIA.Agent.State;

namespace LLATIA.Services.Agent;

public sealed partial class AgentEngineHost
{
    public bool SupportsProjectManagement => true;
    public bool SupportsSessionProjectMove => true;

    public async Task<AgentProjectOverviewResult> GetProjectOverviewAsync(CancellationToken cancellationToken = default)
    {
        await EnsureWorkspaceReadyAsync(cancellationToken).ConfigureAwait(false);
        var state = _workspaceProjectStore.Load();
        var rows = await Sessions.ListProjectSessionRowsAsync(cancellationToken).ConfigureAwait(false);
        var definitions = state.Projects.Select(project => new SessionProjectDefinition(
            project.Id, project.Name, project.Folders, project.UpdatedAt, project.Color, project.Icon, project.CreatedAt)).ToArray();
        var projected = SessionProjectProjector.Build(definitions, rows);
        return new AgentProjectOverviewResult(true, projected.Select(group =>
            AgentWorkspaceProjectCatalog.Snapshot(state,
                AgentWorkspaceProjectCatalog.Find(state, group.Definition.Id)!, group.LastActive)).ToArray());
    }

    public Task<AgentProjectOverviewSnapshot> CreateProjectAsync(
        AgentProjectEdit edit, bool activate, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(AgentWorkspaceProjectCatalog.Create(_workspaceProjectStore, edit, activate));
    }

    public Task<AgentProjectOverviewSnapshot> UpdateProjectAsync(
        string projectId, AgentProjectEdit edit, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(AgentWorkspaceProjectCatalog.Update(_workspaceProjectStore, projectId, edit));
    }

    public Task DeleteProjectAsync(string projectId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AgentWorkspaceProjectCatalog.Delete(_workspaceProjectStore, projectId);
        return Task.CompletedTask;
    }

    public Task SetActiveProjectAsync(string? projectId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AgentWorkspaceProjectCatalog.SetActive(_workspaceProjectStore, projectId);
        return Task.CompletedTask;
    }

    public async Task<AgentSessionMoveResult> SetSessionProjectAsync(
        string sessionId, string? projectId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return new(AgentSessionMoveStatus.SessionNotFound);
        await EnsureWorkspaceReadyAsync(cancellationToken).ConfigureAwait(false);

        AgentSessionSnapshot snapshot;
        var rehomed = false;
        await _engineGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var record = await Sessions.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
            if (record is null || record.Archived != 0)
                return new(AgentSessionMoveStatus.SessionNotFound);
            var project = string.IsNullOrEmpty(projectId) ? null
                : AgentWorkspaceProjectCatalog.Find(_workspaceProjectStore.Load(), projectId);
            if (!string.IsNullOrEmpty(projectId) && project is null)
                return new(AgentSessionMoveStatus.InvalidTarget, Message: "The project no longer exists.");

            string? destination = null;
            string? repositoryRoot = null;
            string? branch = null;
            var primary = project?.Folders.FirstOrDefault();
            if (!Directory.Exists(record.Cwd) && Directory.Exists(primary))
            {
                if (_engines.TryGetValue(sessionId, out var running)
                    && running.State is AgentEngineState.Running or AgentEngineState.Interrupting)
                    return new(AgentSessionMoveStatus.SessionRunning, ToSnapshot(record),
                        "Stop the session before repairing its missing working directory.");

                destination = primary;
                repositoryRoot = await _worktreeManager.TryResolveRepositoryRootAsync(destination!, cancellationToken)
                    .ConfigureAwait(false);
                branch = repositoryRoot is null ? null
                    : await _worktreeManager.TryResolveBranchAsync(destination!, cancellationToken).ConfigureAwait(false);
                _sessionSkillScopes.TryRemove(sessionId, out _);
                if (_engines.TryRemove(sessionId, out var removed))
                {
                    await DisposeKanbanDispatcherAsync(sessionId).ConfigureAwait(false);
                    await removed.DisposeAsync().ConfigureAwait(false);
                    await DisposeSubagentCoordinatorAsync(sessionId).ConfigureAwait(false);
                }
            }

            if (!await Sessions.SetSessionProjectAsync(sessionId, projectId, destination,
                    repositoryRoot, branch, cancellationToken).ConfigureAwait(false))
                return new(AgentSessionMoveStatus.SessionNotFound);
            rehomed = destination is not null;
            var current = await Sessions.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
            if (current is null) return new(AgentSessionMoveStatus.SessionNotFound);
            snapshot = ToSnapshot(current);
        }
        finally
        {
            _engineGate.Release();
        }

        if (rehomed) await _worktreeManager.ReleaseOwnerAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
        await _eventBus.PublishAsync(new AgentEvent(AgentEventType.SessionInfo, sessionId,
            JsonSerializer.SerializeToElement(new
            {
                project_id = snapshot.ProjectId,
                cwd = snapshot.Cwd,
                git_repo_root = snapshot.GitRepoRoot,
                git_branch = snapshot.GitBranch,
            })), CancellationToken.None).ConfigureAwait(false);
        return new(AgentSessionMoveStatus.Moved, snapshot);
    }
}
