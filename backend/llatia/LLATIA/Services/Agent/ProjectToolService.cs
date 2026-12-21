
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Engine;
using LLATIA.Agent.State;
using LLATIA.Agent.Tools;

namespace LLATIA.Services.Agent;

internal sealed class ProjectToolService
{
    public const int MaximumNameCharacters = 200;
    public const int MaximumPathCharacters = 32_767;

    private readonly IAgentWorkspaceProjectStore _store;
    private readonly SessionDb _sessions;
    private readonly Func<
        string,
        string,
        IReadOnlyList<string>,
        CancellationToken,
        ValueTask>? _applyWorkspace;

    public ProjectToolService(
        IAgentWorkspaceProjectStore store,
        SessionDb sessions,
        Func<string, string, IReadOnlyList<string>, CancellationToken, ValueTask>? applyWorkspace = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _applyWorkspace = applyWorkspace;
    }

    public void Register(ToolRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.Register(new ToolEntry(
            "project_list",
            "project",
            ListSchema(),
            ListAsync,
            IsAsync: false,
            Description: "List desktop Workspace projects and the active project.",
            Emoji: "🗂️",
            MaxResultSizeCharacters: 100_000,
            Parallelism: ToolParallelismKind.Sequential));
        registry.Register(new ToolEntry(
            "project_create",
            "project",
            CreateSchema(),
            CreateAsync,
            IsAsync: true,
            Description: "Create and activate a Workspace project rooted at a folder.",
            Emoji: "🗂️",
            MaxResultSizeCharacters: 20_000,
            Parallelism: ToolParallelismKind.Sequential));
        registry.Register(new ToolEntry(
            "project_switch",
            "project",
            SwitchSchema(),
            SwitchAsync,
            IsAsync: true,
            Description: "Switch this session and its filesystem boundary to an existing Workspace project.",
            Emoji: "🗂️",
            MaxResultSizeCharacters: 20_000,
            Parallelism: ToolParallelismKind.Sequential));
        registry.Register(new ToolEntry(
            "project_rename",
            "project",
            RenameSchema(),
            RenameAsync,
            IsAsync: false,
            Description: "Rename a desktop Workspace project.",
            Emoji: "🗂️",
            MaxResultSizeCharacters: 20_000,
            Parallelism: ToolParallelismKind.Sequential));
        registry.Register(new ToolEntry(
            "project_add_folder",
            "project",
            AddFolderSchema(),
            AddFolderAsync,
            IsAsync: true,
            Description: "Add an unowned folder as another root of a desktop Workspace project.",
            Emoji: "🗂️",
            MaxResultSizeCharacters: 20_000,
            Parallelism: ToolParallelismKind.Sequential));
        registry.Register(new ToolEntry(
            "project_remove_folder",
            "project",
            RemoveFolderSchema(),
            RemoveFolderAsync,
            IsAsync: true,
            Description: "Remove a folder from a desktop Workspace project.",
            Emoji: "🗂️",
            MaxResultSizeCharacters: 20_000,
            Parallelism: ToolParallelismKind.Sequential));
        registry.Register(new ToolEntry(
            "project_set_primary",
            "project",
            SetPrimarySchema(),
            SetPrimaryAsync,
            IsAsync: false,
            Description: "Choose the default folder for new sessions in a Workspace project.",
            Emoji: "🗂️",
            MaxResultSizeCharacters: 20_000,
            Parallelism: ToolParallelismKind.Sequential));
    }

    private ValueTask<ToolResult> ListAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        _ = context;
        cancellationToken.ThrowIfCancellationRequested();
        if (call.Arguments.Count > 0)
        {
            return ValueTask.FromResult(Error(
                "invalid_arguments",
                "project_list does not accept arguments."));
        }

        var state = _store.Load();
        var projects = new JsonArray();
        foreach (var project in state.Projects
                     .Where(IsUsable)
                     .OrderByDescending(project => project.UpdatedAt))
        {
            projects.Add(ProjectJson(
                project,
                string.Equals(
                    state.ActiveProjectId,
                    project.Id,
                    StringComparison.OrdinalIgnoreCase)));
        }

        return ValueTask.FromResult(Json(new JsonObject
        {
            ["success"] = true,
            ["active_id"] = state.ActiveProjectId,
            ["projects"] = projects,
        }));
    }

    private async ValueTask<ToolResult> CreateAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (call.Arguments.Any(pair => pair.Key is not ("name" or "path")))
        {
            return Error("invalid_arguments", "project_create contains an unsupported argument.");
        }

        var name = Text(call.Arguments, "name")?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaximumNameCharacters)
        {
            return Error(
                "invalid_arguments",
                $"name must contain 1 to {MaximumNameCharacters} characters.");
        }

        var path = ResolveDirectory(
            Text(call.Arguments, "path"),
            context.WorkingDirectory,
            out var pathError);
        if (pathError is not null)
        {
            return Error("invalid_project_path", pathError);
        }

        var state = _store.Load();
        if (state.Projects.Any(project =>
                string.Equals(project.Name.Trim(), name, StringComparison.OrdinalIgnoreCase)))
        {
            return Error("project_exists", $"A Workspace project named '{Safe(name)}' already exists.");
        }

        var owner = FindFolderOwner(state, path!);
        if (owner is not null)
        {
            return FolderOwnedError(path!, owner);
        }

        var project = new AgentWorkspaceSavedProject
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = name,
            Folders = [path!],
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

        try
        {
            var created = AgentWorkspaceProjectCatalog.Create(_store, new AgentProjectEdit(name, [path!]), true);
            project.Id = created.Id;
            project.Folders = created.Folders.ToList();
            if (!await _sessions.SetSessionProjectAsync(
                    context.SessionId, project.Id, path!, cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                return Error(
                    "session_not_found",
                    "The project was created, but the current session no longer exists.");
            }

            await ApplyWorkspaceAsync(
                context.SessionId,
                path!,
                project.Folders,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return Error("project_save_failed", "The Workspace project could not be saved.");
        }

        return Json(new JsonObject
        {
            ["success"] = true,
            ["project"] = ProjectJson(project, active: true),
            ["session_cwd"] = path,
            ["workspace_roots"] = PathsJson(project.Folders),
        });
    }

    private async ValueTask<ToolResult> SwitchAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (call.Arguments.Any(pair => pair.Key is not ("project" or "path")))
        {
            return Error("invalid_arguments", "project_switch contains an unsupported argument.");
        }

        var token = Text(call.Arguments, "project")?.Trim();
        if (string.IsNullOrWhiteSpace(token) || token.Length > MaximumNameCharacters)
        {
            return Error("invalid_arguments", "project_switch requires a project name, slug, or id.");
        }

        var state = _store.Load();
        var project = Resolve(state.Projects, token);
        if (project is null)
        {
            return Error("project_not_found", $"No Workspace project matches '{Safe(token)}'.");
        }

        project.Folders = project.Folders
            .Select(folder => ResolveDirectory(folder, context.WorkingDirectory, out _))
            .Where(folder => folder is not null)
            .Select(folder => folder!)
            .Distinct(OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal)
            .ToList();
        if (project.Folders.Count == 0)
        {
            return Error(
                "project_path_unavailable",
                "The selected project has no available folder. Edit it in the Projects sidebar.");
        }

        var requestedPath = Text(call.Arguments, "path");
        string path;
        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            path = project.Folders[0];
        }
        else
        {
            var resolvedPath = ResolveDirectory(
                requestedPath,
                context.WorkingDirectory,
                out var pathError);
            if (pathError is not null)
            {
                return Error("invalid_project_path", pathError);
            }

            if (!project.Folders.Any(folder => IsPathWithin(resolvedPath!, folder)))
            {
                return Error(
                    "project_folder_not_found",
                    "The requested path is not inside the selected Workspace project. " +
                    "Use project_list to inspect its folders.");
            }

            path = resolvedPath!;
        }

        try
        {
            if (!await _sessions.SetSessionProjectAsync(
                    context.SessionId, project.Id, path, cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                return Error("session_not_found", "The current session no longer exists.");
            }

            AgentWorkspaceProjectCatalog.SetActive(_store, project.Id);
            await ApplyWorkspaceAsync(
                context.SessionId,
                path,
                project.Folders,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return Error("project_switch_failed", "The Workspace project could not be activated.");
        }

        return Json(new JsonObject
        {
            ["success"] = true,
            ["project"] = ProjectJson(project, active: true),
            ["session_cwd"] = path,
            ["workspace_roots"] = PathsJson(project.Folders),
        });
    }

    private ValueTask<ToolResult> RenameAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        _ = context;
        cancellationToken.ThrowIfCancellationRequested();
        if (call.Arguments.Any(pair => pair.Key is not ("project" or "name")))
        {
            return ValueTask.FromResult(Error(
                "invalid_arguments",
                "project_rename contains an unsupported argument."));
        }

        var token = Text(call.Arguments, "project")?.Trim();
        var name = Text(call.Arguments, "name")?.Trim();
        if (string.IsNullOrWhiteSpace(token) || token.Length > MaximumNameCharacters)
        {
            return ValueTask.FromResult(Error(
                "invalid_arguments",
                "project_rename requires a project name, slug, or id."));
        }

        if (string.IsNullOrWhiteSpace(name) || name.Length > MaximumNameCharacters)
        {
            return ValueTask.FromResult(Error(
                "invalid_arguments",
                $"name must contain 1 to {MaximumNameCharacters} characters."));
        }

        var state = _store.Load();
        var project = Resolve(state.Projects, token);
        if (project is null)
        {
            return ValueTask.FromResult(Error(
                "project_not_found",
                $"No Workspace project matches '{Safe(token)}'."));
        }

        if (state.Projects.Any(candidate =>
                !string.Equals(candidate.Id, project.Id, StringComparison.OrdinalIgnoreCase)
                && string.Equals(candidate.Name.Trim(), name, StringComparison.OrdinalIgnoreCase)))
        {
            return ValueTask.FromResult(Error(
                "project_exists",
                $"A Workspace project named '{Safe(name)}' already exists."));
        }

        project.Name = name;
        var expectedUpdatedAt = project.UpdatedAt;
        project.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            AgentWorkspaceProjectCatalog.Update(_store, project.Id,
                new AgentProjectEdit(project.Name, project.Folders, project.Color, project.Icon), expectedUpdatedAt);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return ValueTask.FromResult(Error(
                "project_save_failed",
                "The Workspace project could not be renamed."));
        }

        return ValueTask.FromResult(Json(new JsonObject
        {
            ["success"] = true,
            ["project"] = ProjectJson(project, IsActive(state, project)),
        }));
    }

    private async ValueTask<ToolResult> AddFolderAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (call.Arguments.Any(pair => pair.Key is not ("project" or "path" or "primary")))
        {
            return Error(
                "invalid_arguments",
                "project_add_folder contains an unsupported argument.");
        }

        var token = Text(call.Arguments, "project")?.Trim();
        var requestedPath = Text(call.Arguments, "path");
        var makePrimary = Boolean(call.Arguments, "primary");
        if (string.IsNullOrWhiteSpace(token) || token.Length > MaximumNameCharacters)
        {
            return Error(
                "invalid_arguments",
                "project_add_folder requires a project name, slug, or id.");
        }

        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            return Error(
                "invalid_arguments",
                "project_add_folder requires a folder path.");
        }

        if (call.Arguments.ContainsKey("primary") && makePrimary is null)
        {
            return Error(
                "invalid_arguments",
                "primary must be true or false.");
        }

        var path = ResolveDirectory(requestedPath, context.WorkingDirectory, out var pathError);
        if (pathError is not null)
        {
            return Error("invalid_project_path", pathError);
        }

        var state = _store.Load();
        var project = Resolve(state.Projects, token);
        if (project is null)
        {
            return Error(
                "project_not_found",
                $"No Workspace project matches '{Safe(token)}'.");
        }

        project.Folders = NormalizeFolders(project.Folders);
        var sessionUsesProject = project.Folders.Any(folder =>
            IsPathWithin(context.WorkingDirectory, folder));
        if (!project.Folders.Any(folder => SamePath(folder, path!)))
        {
            var owner = FindFolderOwner(state, path!, exceptProjectId: project.Id);
            if (owner is not null)
            {
                return FolderOwnedError(path!, owner);
            }

            project.Folders.Add(path!);
        }

        if (makePrimary is true)
        {
            project.Folders.RemoveAll(folder => SamePath(folder, path!));
            project.Folders.Insert(0, path!);
        }

        var expectedUpdatedAt = project.UpdatedAt;
        project.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            AgentWorkspaceProjectCatalog.Update(_store, project.Id,
                new AgentProjectEdit(project.Name, project.Folders, project.Color, project.Icon), expectedUpdatedAt);
            if (sessionUsesProject)
            {
                await ApplyWorkspaceAsync(
                    context.SessionId,
                    context.WorkingDirectory,
                    project.Folders,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return Error(
                "project_save_failed",
                "The project folder could not be added.");
        }

        return Json(new JsonObject
        {
            ["success"] = true,
            ["project"] = ProjectJson(project, IsActive(state, project)),
            ["added_path"] = path,
            ["workspace_rebound"] = sessionUsesProject,
            ["workspace_roots"] = PathsJson(project.Folders),
        });
    }

    private async ValueTask<ToolResult> RemoveFolderAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (call.Arguments.Any(pair => pair.Key is not ("project" or "path")))
        {
            return Error(
                "invalid_arguments",
                "project_remove_folder contains an unsupported argument.");
        }

        var token = Text(call.Arguments, "project")?.Trim();
        var requestedPath = Text(call.Arguments, "path");
        if (string.IsNullOrWhiteSpace(token) || token.Length > MaximumNameCharacters)
        {
            return Error(
                "invalid_arguments",
                "project_remove_folder requires a project name, slug, or id.");
        }

        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            return Error(
                "invalid_arguments",
                "project_remove_folder requires a folder path.");
        }

        var path = ResolveDirectory(requestedPath, context.WorkingDirectory, out var pathError, requireExisting: false);
        if (pathError is not null)
        {
            return Error("invalid_project_path", pathError);
        }

        var state = _store.Load();
        var project = Resolve(state.Projects, token);
        if (project is null)
        {
            return Error(
                "project_not_found",
                $"No Workspace project matches '{Safe(token)}'.");
        }

        project.Folders = NormalizeFolders(project.Folders);
        if (!project.Folders.Any(folder => SamePath(folder, path!)))
        {
            return Error(
                "project_folder_not_found",
                "That folder is not part of the selected Workspace project.");
        }

        var sessionUsesProject = project.Folders.Any(folder =>
            IsPathWithin(context.WorkingDirectory, folder));
        project.Folders.RemoveAll(folder => SamePath(folder, path!));
        var expectedUpdatedAt = project.UpdatedAt;
        project.UpdatedAt = DateTimeOffset.UtcNow;
        IReadOnlyList<string> workspaceRoots = project.Folders.Any(folder => IsPathWithin(context.WorkingDirectory, folder))
            ? project.Folders : [context.WorkingDirectory];
        try
        {
            AgentWorkspaceProjectCatalog.Update(_store, project.Id,
                new AgentProjectEdit(project.Name, project.Folders, project.Color, project.Icon), expectedUpdatedAt);
            if (sessionUsesProject)
            {
                await ApplyWorkspaceAsync(
                    context.SessionId,
                    context.WorkingDirectory,
                    workspaceRoots,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return Error(
                "project_save_failed",
                "The project folder could not be removed.");
        }

        return Json(new JsonObject
        {
            ["success"] = true,
            ["project"] = ProjectJson(project, IsActive(state, project)),
            ["removed_path"] = path,
            ["session_cwd"] = sessionUsesProject ? context.WorkingDirectory : null,
            ["workspace_rebound"] = sessionUsesProject,
            ["workspace_roots"] = PathsJson(sessionUsesProject ? workspaceRoots : project.Folders),
        });
    }

    private ValueTask<ToolResult> SetPrimaryAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (call.Arguments.Any(pair => pair.Key is not ("project" or "path")))
        {
            return ValueTask.FromResult(Error(
                "invalid_arguments",
                "project_set_primary contains an unsupported argument."));
        }

        var token = Text(call.Arguments, "project")?.Trim();
        var requestedPath = Text(call.Arguments, "path");
        if (string.IsNullOrWhiteSpace(token) || token.Length > MaximumNameCharacters)
        {
            return ValueTask.FromResult(Error(
                "invalid_arguments",
                "project_set_primary requires a project name, slug, or id."));
        }

        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            return ValueTask.FromResult(Error(
                "invalid_arguments",
                "project_set_primary requires a folder path."));
        }

        var path = ResolveDirectory(requestedPath, context.WorkingDirectory, out var pathError);
        if (pathError is not null)
        {
            return ValueTask.FromResult(Error("invalid_project_path", pathError));
        }

        var state = _store.Load();
        var project = Resolve(state.Projects, token);
        if (project is null)
        {
            return ValueTask.FromResult(Error(
                "project_not_found",
                $"No Workspace project matches '{Safe(token)}'."));
        }

        project.Folders = NormalizeFolders(project.Folders);
        var primary = project.Folders.FirstOrDefault(folder => SamePath(folder, path!));
        if (primary is null)
        {
            return ValueTask.FromResult(Error(
                "project_folder_not_found",
                "That folder is not part of the selected Workspace project."));
        }

        project.Folders.RemoveAll(folder => SamePath(folder, primary));
        project.Folders.Insert(0, primary);
        var expectedUpdatedAt = project.UpdatedAt;
        project.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            AgentWorkspaceProjectCatalog.Update(_store, project.Id,
                new AgentProjectEdit(project.Name, project.Folders, project.Color, project.Icon), expectedUpdatedAt);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return ValueTask.FromResult(Error(
                "project_save_failed",
                "The primary project folder could not be updated."));
        }

        return ValueTask.FromResult(Json(new JsonObject
        {
            ["success"] = true,
            ["project"] = ProjectJson(project, IsActive(state, project)),
            ["primary_path"] = primary,
        }));
    }

    private static AgentWorkspaceSavedProject? Resolve(
        IEnumerable<AgentWorkspaceSavedProject> projects,
        string token)
    {
        var entries = projects.Where(IsUsable).ToArray();
        return entries.FirstOrDefault(project =>
                   string.Equals(project.Id, token, StringComparison.Ordinal)
                   || string.Equals(project.Name, token, StringComparison.Ordinal)
                   || string.Equals(Slug(project.Name), token, StringComparison.Ordinal))
               ?? entries.FirstOrDefault(project =>
                   string.Equals(project.Name, token, StringComparison.OrdinalIgnoreCase)
                   || string.Equals(Slug(project.Name), token, StringComparison.OrdinalIgnoreCase));
    }

    private static AgentWorkspaceSavedProject? FindFolderOwner(
        AgentWorkspaceProjectState state,
        string folder,
        string? exceptProjectId = null)
        => state.Projects.FirstOrDefault(project =>
            !string.Equals(project.Id, exceptProjectId, StringComparison.OrdinalIgnoreCase)
            && project.Folders.Any(existing => SamePath(existing, folder)));

    private static ToolResult FolderOwnedError(
        string path,
        AgentWorkspaceSavedProject owner)
        => Error(
            "project_folder_owned",
            $"'{Safe(path)}' already belongs to Workspace project '{Safe(owner.Name)}'. " +
            $"Use project_switch with project '{Safe(owner.Name)}' to access it; " +
            "project_add_folder does not move folders between projects.");

    private ValueTask ApplyWorkspaceAsync(
        string sessionId,
        string workingDirectory,
        IReadOnlyList<string> workspaceRoots,
        CancellationToken cancellationToken)
        => _applyWorkspace is null
            ? ValueTask.CompletedTask
            : _applyWorkspace(
                sessionId,
                workingDirectory,
                workspaceRoots,
                cancellationToken);

    private static bool IsActive(
        AgentWorkspaceProjectState state,
        AgentWorkspaceSavedProject project) =>
        string.Equals(state.ActiveProjectId, project.Id, StringComparison.OrdinalIgnoreCase);

    private static List<string> NormalizeFolders(IEnumerable<string>? folders) =>
        (folders ?? Enumerable.Empty<string>())
            .Select(NormalizeFolder)
            .Where(folder => folder.Length > 0)
            .Distinct(OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal)
            .ToList();

    private static string NormalizeFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return string.Empty;
        }

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder.Trim()));
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Empty;
        }
    }

    private static string? ResolveDirectory(
        string? requested,
        string workingDirectory,
        out string? error,
        bool requireExisting = true)
    {
        error = null;
        var input = string.IsNullOrWhiteSpace(requested) ? workingDirectory : requested.Trim();
        if (input.Length > MaximumPathCharacters)
        {
            error = "The project path is too long.";
            return null;
        }

        try
        {
            var path = Path.GetFullPath(input, workingDirectory);
            if (requireExisting && !Directory.Exists(path))
            {
                error = "The project folder does not exist.";
                return null;
            }

            return Path.TrimEndingDirectorySeparator(path);
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = "The project path is invalid.";
            return null;
        }
    }

    private static bool SamePath(string left, string right)
    {
        try
        {
            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
                OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsPathWithin(string candidate, string root)
    {
        var normalizedCandidate = NormalizeFolder(candidate);
        var normalizedRoot = NormalizeFolder(root);
        if (normalizedCandidate.Length == 0 || normalizedRoot.Length == 0)
        {
            return false;
        }

        if (string.Equals(
                normalizedCandidate,
                normalizedRoot,
                OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal))
        {
            return true;
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return normalizedCandidate.Length > normalizedRoot.Length
               && normalizedCandidate.StartsWith(normalizedRoot, comparison)
               && normalizedCandidate[normalizedRoot.Length] is '/' or '\\';
    }

    private static bool IsUsable(AgentWorkspaceSavedProject project) =>
        !string.IsNullOrWhiteSpace(project.Id)
        && !string.IsNullOrWhiteSpace(project.Name);

    private static JsonObject ProjectJson(AgentWorkspaceSavedProject project, bool active) => new()
    {
        ["id"] = project.Id,
        ["slug"] = Slug(project.Name),
        ["name"] = project.Name,
        ["primary_path"] = project.Folders.FirstOrDefault(),
        ["folders"] = new JsonArray(project.Folders.Select(value => (JsonNode)value).ToArray()),
        ["active"] = active,
    };

    private static JsonArray PathsJson(IEnumerable<string> paths)
        => new(paths.Select(value => (JsonNode)value).ToArray());

    private static string Slug(string name)
    {
        var builder = new StringBuilder(name.Length);
        var separatorPending = false;
        foreach (var character in name.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(character))
            {
                if (separatorPending && builder.Length > 0)
                {
                    builder.Append('-');
                }

                builder.Append(character);
                separatorPending = false;
            }
            else
            {
                separatorPending = true;
            }
        }

        return builder.ToString();
    }

    private static string? Text(JsonObject values, string name) =>
        values[name] is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;

    private static bool? Boolean(JsonObject values, string name) =>
        values[name] is JsonValue value && value.TryGetValue<bool>(out var result)
            ? result
            : null;

    private static string Safe(string value)
    {
        var normalized = value.Replace('\r', ' ').Replace('\n', ' ');
        return normalized.Length <= 120 ? normalized : normalized[..120] + "…";
    }

    private static JsonObject ListSchema() => new()
    {
        ["name"] = "project_list",
        ["description"] = "List desktop Workspace projects and identify the active project.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject(),
            ["additionalProperties"] = false,
        },
    };

    private static JsonObject CreateSchema() => new()
    {
        ["name"] = "project_create",
        ["description"] =
            "Create a desktop Workspace project and move this session to its folder. " +
            "If path is omitted, use the session's current workspace.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["name"] = new JsonObject { ["type"] = "string", ["maxLength"] = MaximumNameCharacters },
                ["path"] = new JsonObject { ["type"] = "string", ["maxLength"] = MaximumPathCharacters },
            },
            ["required"] = new JsonArray("name"),
            ["additionalProperties"] = false,
        },
    };

    private static JsonObject SwitchSchema() => new()
    {
        ["name"] = "project_switch",
        ["description"] =
            "Switch this chat into an existing desktop Workspace project by name, slug, or id. " +
            "This intentionally rebinds the live filesystem boundary; use it instead of cd or " +
            "project_add_folder when the target already belongs to another project. If path is " +
            "omitted, the project's primary folder is selected.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["project"] = new JsonObject
                {
                    ["type"] = "string",
                    ["maxLength"] = MaximumNameCharacters,
                    ["description"] = "Project name, slug, or id.",
                },
                ["path"] = new JsonObject
                {
                    ["type"] = "string",
                    ["maxLength"] = MaximumPathCharacters,
                    ["description"] = "Optional project folder or a directory inside one of its roots.",
                },
            },
            ["required"] = new JsonArray("project"),
            ["additionalProperties"] = false,
        },
    };

    private static JsonObject RenameSchema() => new()
    {
        ["name"] = "project_rename",
        ["description"] = "Rename a desktop Workspace project by name, slug, or id.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["project"] = new JsonObject { ["type"] = "string", ["maxLength"] = MaximumNameCharacters },
                ["name"] = new JsonObject { ["type"] = "string", ["maxLength"] = MaximumNameCharacters },
            },
            ["required"] = new JsonArray("project", "name"),
            ["additionalProperties"] = false,
        },
    };

    private static JsonObject AddFolderSchema() => new()
    {
        ["name"] = "project_add_folder",
        ["description"] =
            "Add an existing, currently unowned folder as another filesystem root of a desktop " +
            "Workspace project. If this session is already in that project, the new root becomes " +
            "available immediately without changing cwd. A folder owned by another project is not " +
            "moved; use project_switch to access it. Set primary to true to make an unowned folder " +
            "the default for future project switches and new sessions.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["project"] = new JsonObject { ["type"] = "string", ["maxLength"] = MaximumNameCharacters },
                ["path"] = new JsonObject { ["type"] = "string", ["maxLength"] = MaximumPathCharacters },
                ["primary"] = new JsonObject { ["type"] = "boolean" },
            },
            ["required"] = new JsonArray("project", "path"),
            ["additionalProperties"] = false,
        },
    };

    private static JsonObject RemoveFolderSchema() => new()
    {
        ["name"] = "project_remove_folder",
        ["description"] =
            "Remove a folder from a desktop Workspace project while keeping the current session directory.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["project"] = new JsonObject { ["type"] = "string", ["maxLength"] = MaximumNameCharacters },
                ["path"] = new JsonObject { ["type"] = "string", ["maxLength"] = MaximumPathCharacters },
            },
            ["required"] = new JsonArray("project", "path"),
            ["additionalProperties"] = false,
        },
    };

    private static JsonObject SetPrimarySchema() => new()
    {
        ["name"] = "project_set_primary",
        ["description"] =
            "Set an existing Workspace project folder as the default location for new sessions.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["project"] = new JsonObject { ["type"] = "string", ["maxLength"] = MaximumNameCharacters },
                ["path"] = new JsonObject { ["type"] = "string", ["maxLength"] = MaximumPathCharacters },
            },
            ["required"] = new JsonArray("project", "path"),
            ["additionalProperties"] = false,
        },
    };

    private static ToolResult Json(JsonObject payload) => new(payload.ToJsonString());

    private static ToolResult Error(string code, string message) => new(
        new JsonObject
        {
            ["success"] = false,
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message,
            },
        }.ToJsonString(),
        IsError: true);
}
