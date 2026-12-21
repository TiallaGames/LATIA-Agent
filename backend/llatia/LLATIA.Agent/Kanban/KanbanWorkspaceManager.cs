using System.Diagnostics;
using System.Text;
using LLATIA.Agent.Config;
using LLATIA.Agent.Git;
using LLATIA.Agent.Sandbox;

namespace LLATIA.Agent.Kanban;

public sealed class KanbanWorkspaceManager : IKanbanWorkspaceManager
{
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(30);
    private const int MaxGitReturnedCharacters = 8_192;
    private readonly IKanbanService _kanban;
    private readonly KanbanPaths _paths;
    private readonly IExecutionBroker _executionBroker;
    private readonly WorktreeManager? _worktreeManager;

    public KanbanWorkspaceManager(
        IKanbanService kanban,
        AgentHome home,
        IExecutionBroker? executionBroker = null,
        WorktreeManager? worktreeManager = null)
    {
        _kanban = kanban ?? throw new ArgumentNullException(nameof(kanban));
        _paths = new KanbanPaths(home ?? throw new ArgumentNullException(nameof(home)));
        _executionBroker = executionBroker ?? new DefaultExecutionBroker();
        _worktreeManager = worktreeManager;
    }

    public async Task<KanbanWorkspaceRecord> PrepareAsync(
        string? board,
        string taskId,
        CancellationToken cancellationToken = default)
    {
        var normalizedTaskId = _paths.ValidateTaskId(taskId);
        var boardRecord = await _kanban.GetBoardAsync(board, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new KeyNotFoundException("Kanban board does not exist.");
        var task = await _kanban.GetTaskAsync(
            boardRecord.Slug,
            normalizedTaskId,
            cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Kanban task '{normalizedTaskId}' does not exist.");

        var resolution = task.WorkspaceKind switch
        {
            "scratch" => PrepareScratch(boardRecord.Slug, task),
            "dir" => PrepareDirectory(task),
            "worktree" => await PrepareWorktreeAsync(
                boardRecord,
                task,
                cancellationToken).ConfigureAwait(false),
            _ => throw new InvalidDataException(
                $"Task '{task.Id}' has unsupported workspace kind '{task.WorkspaceKind}'."),
        };
        var updated = await _kanban.SetTaskWorkspaceAsync(
            boardRecord.Slug,
            task.Id,
            resolution.Path,
            resolution.BranchName,
            cancellationToken).ConfigureAwait(false)
            ?? throw new KanbanConcurrencyException(
                $"Task '{task.Id}' disappeared while its workspace was being prepared.");
        var result = resolution with
        {
            Board = boardRecord.Slug,
            Kind = updated.WorkspaceKind,
            Path = updated.WorkspacePath ?? resolution.Path,
            BranchName = updated.BranchName,
        };
        if (result.Kind == "worktree" && _worktreeManager is not null)
        {
            _ = await _worktreeManager.RegisterExternalWriterAsync(
                result.Path,
                $"kanban:{boardRecord.Slug}:{task.Id}",
                "kanban",
                cancellationToken).ConfigureAwait(false);
        }
        return result;
    }

    public async Task<bool> CleanupScratchAsync(
        string? board,
        string taskId,
        CancellationToken cancellationToken = default)
    {
        var normalizedTaskId = _paths.ValidateTaskId(taskId);
        var boardRecord = await _kanban.GetBoardAsync(board, cancellationToken)
            .ConfigureAwait(false);
        if (boardRecord is null)
        {
            return false;
        }

        var task = await _kanban.GetTaskAsync(
            boardRecord.Slug,
            normalizedTaskId,
            cancellationToken).ConfigureAwait(false);
        if (task is null
            || task.WorkspaceKind != "scratch"
            || task.Status is not ("done" or "archived")
            || string.IsNullOrWhiteSpace(task.WorkspacePath))
        {
            return false;
        }

        var expected = Path.GetFullPath(Path.Combine(
            _paths.WorkspacesRoot(boardRecord.Slug),
            normalizedTaskId));
        var actual = Path.GetFullPath(task.WorkspacePath);
        if (!PathsEqual(actual, expected)
            || IsReparsePoint(actual)
            || IsReparsePoint(_paths.WorkspacesRoot(boardRecord.Slug)))
        {
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (!Directory.Exists(actual))
            {
                return true;
            }

            Directory.Delete(actual, recursive: true);
            return true;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private KanbanWorkspaceRecord PrepareScratch(string board, KanbanTaskRecord task)
    {
        var expected = Path.GetFullPath(Path.Combine(_paths.WorkspacesRoot(board), task.Id));
        var path = string.IsNullOrWhiteSpace(task.WorkspacePath)
            ? expected
            : Path.GetFullPath(task.WorkspacePath);
        if (!PathsEqual(path, expected))
        {
            throw new InvalidDataException(
                $"Scratch workspace for '{task.Id}' must remain inside its board-managed task directory.");
        }

        var existed = Directory.Exists(path);
        if (existed && IsReparsePoint(path))
        {
            throw new InvalidDataException("Scratch workspace cannot be a reparse point.");
        }

        Directory.CreateDirectory(path);
        return new KanbanWorkspaceRecord(
            task.Id,
            board,
            "scratch",
            path,
            task.BranchName,
            Created: !existed);
    }

    private static KanbanWorkspaceRecord PrepareDirectory(KanbanTaskRecord task)
    {
        if (string.IsNullOrWhiteSpace(task.WorkspacePath)
            || !Path.IsPathFullyQualified(task.WorkspacePath))
        {
            throw new InvalidDataException(
                $"Directory task '{task.Id}' requires an absolute workspace path.");
        }

        var path = Path.GetFullPath(task.WorkspacePath);
        if (!Directory.Exists(path))
        {
            throw new DirectoryNotFoundException(
                $"Directory workspace does not exist: {path}");
        }
        if (HasReparsePoint(path))
        {
            throw new InvalidDataException("Directory workspace cannot traverse a reparse point.");
        }

        return new KanbanWorkspaceRecord(
            task.Id,
            string.Empty,
            "dir",
            path,
            task.BranchName,
            Created: false);
    }

    private async Task<KanbanWorkspaceRecord> PrepareWorktreeAsync(
        KanbanBoardRecord board,
        KanbanTaskRecord task,
        CancellationToken cancellationToken)
    {
        var requested = string.IsNullOrWhiteSpace(task.WorkspacePath)
            ? null
            : Path.GetFullPath(task.WorkspacePath);
        if (requested is not null)
        {
            var requestedAnchor = Directory.Exists(requested)
                ? requested
                : FindExistingAncestor(Path.GetDirectoryName(requested)!);
            if (HasReparsePoint(requestedAnchor))
            {
                throw new InvalidDataException(
                    "Worktree workspace cannot traverse a reparse point.");
            }
        }
        var branch = string.IsNullOrWhiteSpace(task.BranchName)
            ? $"wt/{task.Id}"
            : task.BranchName.Trim();
        string repository;
        string target;

        if (requested is null)
        {
            if (string.IsNullOrWhiteSpace(board.DefaultWorkdir))
            {
                throw new InvalidDataException(
                    $"Worktree task '{task.Id}' requires workspace_path or board.default_workdir.");
            }

            repository = await RequireGitTopLevelAsync(
                board.DefaultWorkdir,
                cancellationToken).ConfigureAwait(false);
            target = Path.Combine(repository, ".worktrees", task.Id);
        }
        else if (Directory.Exists(requested)
                 && await IsLinkedWorktreeAsync(requested, cancellationToken).ConfigureAwait(false))
        {
            var existingBranch = await CurrentBranchAsync(requested, cancellationToken)
                .ConfigureAwait(false);
            return new KanbanWorkspaceRecord(
                task.Id,
                board.Slug,
                "worktree",
                requested,
                existingBranch ?? branch,
                Created: false);
        }
        else
        {
            var requestedRepository = Directory.Exists(requested)
                ? await TryGitTopLevelAsync(requested, cancellationToken).ConfigureAwait(false)
                : null;
            if (requestedRepository is not null && PathsEqual(requestedRepository, requested))
            {
                repository = requestedRepository;
                target = Path.Combine(repository, ".worktrees", task.Id);
            }
            else
            {
                var existingAncestor = FindExistingAncestor(Path.GetDirectoryName(requested)!);
                repository = await RequireGitTopLevelAsync(
                    existingAncestor,
                    cancellationToken).ConfigureAwait(false);
                target = requested;
            }
        }

        if (!IsWithinDirectory(target, repository))
        {
            throw new InvalidDataException(
                "Creating a worktree outside its repository requires an explicit host-write approval flow, which Kanban preparation does not provide. Use the repository-managed .worktrees directory or attach an existing linked worktree.");
        }

        if (Directory.Exists(target))
        {
            if (HasReparsePoint(target))
            {
                throw new InvalidDataException(
                    "Worktree target cannot traverse a reparse point.");
            }
            if (!await IsLinkedWorktreeAsync(target, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidDataException(
                    $"Worktree target '{target}' exists but is not a linked Git worktree.");
            }

            return new KanbanWorkspaceRecord(
                task.Id,
                board.Slug,
                "worktree",
                Path.GetFullPath(target),
                await CurrentBranchAsync(target, cancellationToken).ConfigureAwait(false) ?? branch,
                Created: false);
        }

        _ = await RunGitAsync(
            repository,
            ["check-ref-format", "--branch", branch],
            requireSuccess: true,
            cancellationToken).ConfigureAwait(false);
        var targetParent = FindExistingAncestor(Path.GetDirectoryName(target)!);
        if (HasReparsePoint(targetParent))
        {
            throw new InvalidDataException(
                "Worktree target parent cannot traverse a reparse point.");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var branchExists = (await RunGitAsync(
            repository,
            ["show-ref", "--verify", "--quiet", $"refs/heads/{branch}"],
            requireSuccess: false,
            cancellationToken).ConfigureAwait(false)).ExitCode == 0;
        var arguments = branchExists
            ? new[] { "worktree", "add", target, branch }
            : new[] { "worktree", "add", "-b", branch, target, "HEAD" };
        _ = await RunGitAsync(
            repository,
            arguments,
            requireSuccess: true,
            cancellationToken).ConfigureAwait(false);
        return new KanbanWorkspaceRecord(
            task.Id,
            board.Slug,
            "worktree",
            Path.GetFullPath(target),
            branch,
            Created: true);
    }

    private async Task<bool> IsLinkedWorktreeAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var result = await RunGitAsync(
            path,
            ["rev-parse", "--path-format=absolute", "--git-dir"],
            requireSuccess: false,
            cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.Output))
        {
            return false;
        }

        var gitDirectory = Path.GetFullPath(result.Output.Trim());
        var common = await RunGitAsync(
            path,
            ["rev-parse", "--path-format=absolute", "--git-common-dir"],
            requireSuccess: false,
            cancellationToken).ConfigureAwait(false);
        return common.ExitCode == 0
            && !PathsEqual(gitDirectory, Path.GetFullPath(common.Output.Trim()));
    }

    private async Task<string?> CurrentBranchAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var result = await RunGitAsync(
            path,
            ["branch", "--show-current"],
            requireSuccess: false,
            cancellationToken).ConfigureAwait(false);
        return result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.Output)
            ? result.Output.Trim()
            : null;
    }

    private async Task<string> RequireGitTopLevelAsync(
        string path,
        CancellationToken cancellationToken)
        => await TryGitTopLevelAsync(path, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException($"Workspace anchor '{path}' is not inside a Git repository.");

    private async Task<string?> TryGitTopLevelAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var result = await RunGitAsync(
            path,
            ["rev-parse", "--show-toplevel"],
            requireSuccess: false,
            cancellationToken).ConfigureAwait(false);
        return result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.Output)
            ? Path.GetFullPath(result.Output.Trim())
            : null;
    }

    private static string FindExistingAncestor(string path)
    {
        var current = new DirectoryInfo(Path.GetFullPath(path));
        while (!current.Exists && current.Parent is not null)
        {
            current = current.Parent;
        }

        if (!current.Exists)
        {
            throw new DirectoryNotFoundException("No existing workspace ancestor was found.");
        }

        return current.FullName;
    }

    private async Task<GitResult> RunGitAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        bool requireSuccess,
        CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = Path.GetFullPath(workingDirectory),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        var leaseRoot = ResolveRepositoryBoundary(start.WorkingDirectory);
        await using var lease = _executionBroker.AcquireLease(
            leaseRoot,
            ExecutionProfile.WorkspaceWriteProfileId);
        BrokeredProcess brokered;
        try
        {
            brokered = await _executionBroker.StartProcessAsync(
                start,
                lease,
                new ExecutionProcessOptions
                {
                    RequiredCapabilities = ExecutionCapability.ExecuteProcess,
                    Timeout = GitTimeout,
                    MaxOutputBytes = 16_384,
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is InvalidOperationException
                or System.ComponentModel.Win32Exception
                or UnauthorizedAccessException
                or IOException)
        {
            throw new InvalidOperationException("Git is required for Kanban worktree tasks.", exception);
        }

        await using (brokered)
        {
            var stdout = ReadGitOutputAsync(
                brokered.StandardOutput,
                brokered,
                cancellationToken);
            var stderr = ReadGitOutputAsync(
                brokered.StandardError,
                brokered,
                cancellationToken);
            var completion = brokered.CompleteAsync().AsTask();
            var output = await stdout.ConfigureAwait(false);
            var error = await stderr.ConfigureAwait(false);
            var receipt = await completion.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (receipt.Reason == ExecutionTerminationReason.TimedOut)
            {
                throw new TimeoutException($"Git command exceeded {GitTimeout.TotalSeconds:0} seconds.");
            }

            var result = new GitResult(receipt.ExitCode ?? -1, output, error);
            if (requireSuccess && !receipt.Succeeded)
            {
                throw new InvalidOperationException(
                    $"Git command failed with {receipt.Reason} (exit code {result.ExitCode}): {result.Error}");
            }

            return result;
        }
    }

    private static string ResolveRepositoryBoundary(string workingDirectory)
    {
        for (var current = new DirectoryInfo(Path.GetFullPath(workingDirectory));
             current is not null;
             current = current.Parent)
        {
            if (Directory.Exists(Path.Combine(current.FullName, ".git"))
                || File.Exists(Path.Combine(current.FullName, ".git")))
            {
                return current.FullName;
            }
        }
        return Path.GetFullPath(workingDirectory);
    }

    private static async Task<string> ReadGitOutputAsync(
        StreamReader reader,
        BrokeredProcess process,
        CancellationToken cancellationToken)
    {
        var retained = new StringBuilder();
        var buffer = new char[4_096];
        var truncated = false;
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (retained.Length < MaxGitReturnedCharacters)
            {
                var keep = Math.Min(read, MaxGitReturnedCharacters - retained.Length);
                retained.Append(buffer, 0, keep);
                truncated |= keep < read;
            }
            else
            {
                truncated = true;
            }

            var chunk = new string(buffer, 0, read);
            if (!process.AccountOutput(chunk, reader.CurrentEncoding))
            {
                truncated = true;
                break;
            }
        }

        return truncated
            ? retained.AppendLine().Append("[output truncated]").ToString()
            : retained.ToString();
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static bool HasReparsePoint(string path)
    {
        for (var current = new DirectoryInfo(Path.GetFullPath(path));
             current is not null;
             current = current.Parent)
        {
            if (current.Exists && IsReparsePoint(current.FullName))
            {
                return true;
            }
        }

        return false;
    }

    private static bool PathsEqual(string left, string right)
        => string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool IsWithinDirectory(string path, string root)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
        return !Path.IsPathFullyQualified(relative)
               && !string.Equals(relative, "..", StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    private sealed record GitResult(int ExitCode, string Output, string Error);
}
