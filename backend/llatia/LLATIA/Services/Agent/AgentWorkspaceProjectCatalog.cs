using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LLATIA.Agent.State;

namespace LLATIA.Services.Agent;

internal static class AgentWorkspaceProjectCatalog
{
    public static AgentWorkspaceSavedProject? Find(AgentWorkspaceProjectState state, string? id)
        => state.Projects.FirstOrDefault(project => string.Equals(project.Id, id, StringComparison.Ordinal));

    public static AgentProjectOverviewSnapshot Snapshot(
        AgentWorkspaceProjectState state, AgentWorkspaceSavedProject project, DateTimeOffset? lastActive = null)
        => new(project.Id, project.Name, project.Folders.FirstOrDefault() ?? string.Empty,
            project.Folders.ToArray(), lastActive ?? project.UpdatedAt,
            string.Equals(project.Id, state.ActiveProjectId, StringComparison.Ordinal), project.Color, project.Icon, project.CreatedAt);

    public static AgentProjectOverviewSnapshot Create(
        IAgentWorkspaceProjectStore store, AgentProjectEdit edit, bool activate)
        => store.Update(state =>
        {
            var now = DateTimeOffset.UtcNow;
            var project = new AgentWorkspaceSavedProject
            {
                Id = "p_" + Guid.NewGuid().ToString("N"),
                CreatedAt = now,
                UpdatedAt = now,
            };
            ApplyEdit(state, project, edit);
            state.Projects.Add(project);
            if (activate) state.ActiveProjectId = project.Id;
            return Snapshot(state, project);
        });

    public static AgentProjectOverviewSnapshot Update(
        IAgentWorkspaceProjectStore store, string projectId, AgentProjectEdit edit,
        DateTimeOffset? expectedUpdatedAt = null)
        => store.Update(state =>
        {
            var project = Find(state, projectId)
                ?? throw new InvalidOperationException("The project no longer exists.");
            if (expectedUpdatedAt is { } expected && project.UpdatedAt != expected)
                throw new InvalidOperationException("The project changed while it was being edited. Refresh and try again.");
            ApplyEdit(state, project, edit);
            var now = DateTimeOffset.UtcNow;
            project.UpdatedAt = now > project.UpdatedAt ? now : project.UpdatedAt.AddTicks(1);
            return Snapshot(state, project);
        });

    public static void Delete(IAgentWorkspaceProjectStore store, string projectId)
        => store.Update(state =>
        {
            state.Projects.RemoveAll(project => string.Equals(project.Id, projectId, StringComparison.Ordinal));
            if (string.Equals(state.ActiveProjectId, projectId, StringComparison.Ordinal))
                state.ActiveProjectId = null;
            state.SidebarView.CollapsedProjectIds.RemoveAll(id => string.Equals(id, projectId, StringComparison.Ordinal));
            return true;
        });

    public static void SetActive(IAgentWorkspaceProjectStore store, string? projectId)
        => store.Update(state =>
        {
            if (projectId is not null && Find(state, projectId) is null)
                throw new InvalidOperationException("The project no longer exists.");
            state.ActiveProjectId = projectId;
            return true;
        });

    private static void ApplyEdit(AgentWorkspaceProjectState state, AgentWorkspaceSavedProject project, AgentProjectEdit edit)
    {
        var name = edit.Name.Trim();
        if (name.Length is 0 or > 200) throw new ArgumentException("Project name must contain 1–200 characters.");
        var folders = new List<string>();
        foreach (var folder in edit.Folders)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder))
                throw new ArgumentException("Project folders must be absolute local paths.");
            var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            if (folders.Any(existing => SessionProjectProjector.PathsEqual(existing, normalized))) continue;
            if (!project.Folders.Any(existing => SessionProjectProjector.PathsEqual(existing, normalized))
                && !Directory.Exists(normalized))
                throw new DirectoryNotFoundException("A project folder is unavailable.");
            if (state.Projects.Any(other => other.Id != project.Id
                && other.Folders.Any(existing => SessionProjectProjector.PathsEqual(existing, normalized))))
                throw new InvalidOperationException("A folder already belongs to another project.");
            folders.Add(normalized);
        }
        project.Name = name;
        project.Folders = folders;
        project.Color = string.IsNullOrWhiteSpace(edit.Color) ? null : edit.Color;
        project.Icon = string.IsNullOrWhiteSpace(edit.Icon) ? null : edit.Icon;
    }
}
