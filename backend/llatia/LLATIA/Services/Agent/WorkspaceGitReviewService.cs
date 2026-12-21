using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Execution.Backends;
using LLATIA.Agent.Remote;
using LLATIA.Agent.Git;
using LLATIA.Agent.GitHub;
using LLATIA.Agent.Review;
using LLATIA.Agent.Sandbox;

namespace LLATIA.Services.Agent;

public enum WorkspaceGitChangeKind
{
    Modified,
    Added,
    Deleted,
    Renamed,
    Copied,
    Untracked,
    Conflicted,
    TypeChanged,
    Unknown,
}

public sealed record WorkspaceGitChange(
    string Path,
    string? OriginalPath,
    string StatusCode,
    WorkspaceGitChangeKind Kind,
    bool IsStaged,
    bool HasWorkingTreeChange,
    int Added,
    int Removed,
    bool IncludedFromBase = false)
{
    public string FileName => System.IO.Path.GetFileName(Path);

    public string DirectoryName => System.IO.Path.GetDirectoryName(Path)?.Replace('\\', '/') ?? string.Empty;

    public bool IsUntracked => Kind == WorkspaceGitChangeKind.Untracked;

    public bool HasAddedLines => Added > 0;

    public bool HasRemovedLines => Removed > 0;

    public string KindLabel => Kind switch
    {
        WorkspaceGitChangeKind.Modified => "Modified",
        WorkspaceGitChangeKind.Added => "Added",
        WorkspaceGitChangeKind.Deleted => "Deleted",
        WorkspaceGitChangeKind.Renamed => "Renamed",
        WorkspaceGitChangeKind.Copied => "Copied",
        WorkspaceGitChangeKind.Untracked => "Untracked",
        WorkspaceGitChangeKind.Conflicted => "Conflict",
        WorkspaceGitChangeKind.TypeChanged => "Type changed",
        _ => "Changed",
    };

    public string ChurnText => Added == 0 && Removed == 0 ? string.Empty : $"+{Added}  −{Removed}";
}

public sealed record WorkspaceGitReviewSnapshot(
    bool IsRepository,
    string RepositoryRoot,
    string Branch,
    IReadOnlyList<WorkspaceGitChange> Changes,
    string StatusText,
    WorktreeStatusSnapshot? Worktree = null,
    string HeadCommit = "",
    string DiffFingerprint = "",
    string ReviewFingerprint = "",
    ReviewWorkflowState? ReviewState = null,
    ReviewCheckpointContext? CheckpointContext = null);

public sealed partial class WorkspaceGitReviewService
{
    private const int MaximumFiles = 500;
    private const int MaximumCommandCharacters = 4 * 1024 * 1024;
    private const int MaximumDiffCharacters = 1024 * 1024;
    private const int MaximumUntrackedPreviewBytes = 512 * 1024;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(15);
    private readonly IExecutionBroker? _executionBroker;
    private readonly RemoteEnvironmentManager? _remoteEnvironments;
    private readonly WorktreeManager? _worktreeManager;
    private readonly ReviewWorkflowStore? _reviewStore;
    private readonly ValidationImpactPlanner _validationPlanner;
    private readonly IAgentWorkspaceGateway? _workspaceGateway;
    private readonly GitHubIntegrationService? _gitHub;

    public WorkspaceGitReviewService(
        IExecutionBroker? executionBroker = null,
        WorktreeManager? worktreeManager = null,
        RemoteEnvironmentManager? remoteEnvironments = null,
        ReviewWorkflowStore? reviewStore = null,
        ValidationImpactPlanner? validationPlanner = null,
        IAgentWorkspaceGateway? workspaceGateway = null,
        GitHubIntegrationService? gitHub = null)
    {
        _executionBroker = executionBroker;
        _worktreeManager = worktreeManager;
        _remoteEnvironments = remoteEnvironments;
        _reviewStore = reviewStore;
        _validationPlanner = validationPlanner ?? new ValidationImpactPlanner();
        _workspaceGateway = workspaceGateway;
        _gitHub = gitHub;
    }

    public async Task<WorkspaceGitReviewSnapshot> InspectAsync(
        string? workingDirectory,
        CancellationToken cancellationToken = default)
    {
        var remote = _remoteEnvironments?.IsRemoteActive == true;
        if (remote && _remoteEnvironments?.IsRemoteReady != true)
        {
            return NotRepository($"Remote environment is {_remoteEnvironments?.ActiveSnapshot.State}.");
        }
        if (!remote && (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory)))
        {
            return NotRepository("The session working directory is unavailable.");
        }

        var candidate = remote
            ? _remoteEnvironments!.ActiveSnapshot.Definition.WorkspaceRoot
            : Path.GetFullPath(workingDirectory!);
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return NotRepository("The selected execution environment has no workspace root.");
        }
        var rootResult = await RunGitAsync(
            candidate,
            ["-c", "core.quotepath=false", "-C", candidate, "rev-parse", "--show-toplevel"],
            MaximumCommandCharacters,
            cancellationToken).ConfigureAwait(false);
        if (!rootResult.Started)
        {
            return NotRepository("Git is not installed or could not be started.");
        }

        if (rootResult.ExitCode != 0)
        {
            return NotRepository("This session is not inside a Git repository.");
        }

        var rootLine = FirstLine(rootResult.StandardOutput);
        if (string.IsNullOrWhiteSpace(rootLine) || !remote && !Directory.Exists(rootLine))
        {
            return NotRepository("Git did not return a readable repository root.");
        }

        var root = remote ? NormalizeGitPath(rootLine) : Path.GetFullPath(rootLine);
        var statusTask = RunGitAsync(
            root,
            ["-c", "core.quotepath=false", "-C", root, "status", "--porcelain=v1", "-z", "--untracked-files=all"],
            MaximumCommandCharacters,
            cancellationToken);
        var branchTask = RunGitAsync(
            root,
            ["-C", root, "symbolic-ref", "--short", "-q", "HEAD"],
            16 * 1024,
            cancellationToken);
        var worktreeTask = _worktreeManager is null
            ? Task.FromResult<WorktreeStatusSnapshot?>(null)
            : _worktreeManager.InspectByPathAsync(root, cancellationToken);
        await Task.WhenAll(statusTask, branchTask, worktreeTask).ConfigureAwait(false);

        var status = await statusTask.ConfigureAwait(false);
        if (status.ExitCode != 0)
        {
            var reason = status.TimedOut ? "Git status timed out." : "Git status could not be read.";
            return new WorkspaceGitReviewSnapshot(true, root, string.Empty, [], reason);
        }

        var worktree = await worktreeTask.ConfigureAwait(false);
        var comparisonBase = worktree?.Registration.Managed == true
            ? worktree.Registration.BaseCommit
            : null;
        var countsTask = ReadNumStatAsync(root, comparisonBase, cancellationToken);
        var baseChangesTask = string.IsNullOrWhiteSpace(comparisonBase)
            ? Task.FromResult<IReadOnlyList<WorkspaceGitChange>>([])
            : ReadBaseChangesAsync(root, comparisonBase, cancellationToken);
        await Task.WhenAll(countsTask, baseChangesTask).ConfigureAwait(false);
        var counts = await countsTask.ConfigureAwait(false);
        var workingChanges = ParsePorcelain(status.StandardOutput);
        var changes = MergeReviewChanges(
                await baseChangesTask.ConfigureAwait(false),
                workingChanges)
            .Take(MaximumFiles)
            .Select(change => ApplyChurn(change, counts))
            .ToArray();
        var branchResult = await branchTask.ConfigureAwait(false);
        var branch = branchResult.ExitCode == 0 ? FirstLine(branchResult.StandardOutput) : "detached HEAD";
        var suffix = MergeReviewChanges(
                await baseChangesTask.ConfigureAwait(false),
                workingChanges)
            .Skip(MaximumFiles).Any()
            ? $" · showing first {MaximumFiles}"
            : string.Empty;
        var summary = changes.Length == 0
            ? $"{branch} · working tree clean"
            : $"{branch} · {changes.Length} changed file(s){suffix}";
        return await CompleteReviewSnapshotAsync(
            root,
            branch,
            changes,
            summary,
            worktree,
            cancellationToken).ConfigureAwait(false);
    }

    public Task<WorktreeOperationResult> CheckoutWorktreeChangesAsync(
        string registrationId,
        CancellationToken cancellationToken = default)
        => RequireWorktreeManager().CheckoutChangesAsync(registrationId, cancellationToken);

    public Task<WorktreeOperationResult> MergeWorktreeAsync(
        string registrationId,
        CancellationToken cancellationToken = default)
        => MergeReviewedWorktreeAsync(registrationId, cancellationToken);

    public Task<WorktreeOperationResult> RebaseWorktreeAsync(
        string registrationId,
        CancellationToken cancellationToken = default)
        => RequireWorktreeManager().RebaseAsync(registrationId, cancellationToken);

    public Task<WorktreeOperationResult> DiscardWorktreeChangesAsync(
        string registrationId,
        CancellationToken cancellationToken = default)
        => RequireWorktreeManager().DiscardChangesAsync(registrationId, cancellationToken);

    public Task<WorktreeOperationResult> ArchiveWorktreeAsync(
        string registrationId,
        CancellationToken cancellationToken = default)
        => RequireWorktreeManager().ArchiveAsync(registrationId, cancellationToken);

    public Task<WorktreeOperationResult> CleanupOrphanWorktreeAsync(
        string registrationId,
        CancellationToken cancellationToken = default)
        => RequireWorktreeManager().CleanupOrphanAsync(registrationId, cancellationToken);

    public async Task<IReadOnlyList<WorktreeStatusSnapshot>> ListOrphanWorktreesAsync(
        CancellationToken cancellationToken = default)
    {
        var manager = RequireWorktreeManager();
        var discovery = await manager.DiscoverOrphansAsync(cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var snapshots = new List<WorktreeStatusSnapshot>(discovery.Orphans.Count);
        foreach (var orphan in discovery.Orphans)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = await manager.InspectAsync(orphan.Id, cancellationToken).ConfigureAwait(false);
            if (snapshot is not null)
            {
                snapshots.Add(snapshot);
            }
        }
        return snapshots;
    }

    public Task<WorktreeRegistration> RecoverWorktreeAsync(
        string registrationId,
        string ownerSessionId,
        CancellationToken cancellationToken = default)
        => RequireWorktreeManager().RecoverAsync(registrationId, ownerSessionId, cancellationToken);

    private WorktreeManager RequireWorktreeManager()
        => _worktreeManager
           ?? throw new InvalidOperationException("Worktree collaboration service is unavailable.");

    public async Task<string> ReadDiffAsync(
        string repositoryRoot,
        WorkspaceGitChange change,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);
        ArgumentNullException.ThrowIfNull(change);
        var remote = _remoteEnvironments?.IsRemoteActive == true;
        var root = remote ? NormalizeGitPath(repositoryRoot) : Path.GetFullPath(repositoryRoot);
        if (!remote && !Directory.Exists(root))
        {
            return "The repository root is no longer available.";
        }

        if (change.IsUntracked)
        {
            return await ReadUntrackedDiffAsync(root, change.Path, cancellationToken).ConfigureAwait(false);
        }

        var hasHead = await RunGitAsync(
            root,
            ["-C", root, "rev-parse", "--verify", "HEAD"],
            16 * 1024,
            cancellationToken).ConfigureAwait(false);
        if (hasHead.ExitCode == 0)
        {
            var combined = await RunGitAsync(
                root,
                ["-c", "core.quotepath=false", "-C", root, "diff", "--no-color", "--no-ext-diff", "HEAD", "--", change.Path],
                MaximumDiffCharacters,
                cancellationToken).ConfigureAwait(false);
            return FormatDiffResult(combined);
        }

        var stagedTask = RunGitAsync(
            root,
            ["-c", "core.quotepath=false", "-C", root, "diff", "--no-color", "--no-ext-diff", "--cached", "--", change.Path],
            MaximumDiffCharacters / 2,
            cancellationToken);
        var workingTask = RunGitAsync(
            root,
            ["-c", "core.quotepath=false", "-C", root, "diff", "--no-color", "--no-ext-diff", "--", change.Path],
            MaximumDiffCharacters / 2,
            cancellationToken);
        await Task.WhenAll(stagedTask, workingTask).ConfigureAwait(false);
        var staged = FormatDiffResult(await stagedTask.ConfigureAwait(false));
        var working = FormatDiffResult(await workingTask.ConfigureAwait(false));
        return string.Join(
            Environment.NewLine,
            new[] { staged, working }.Where(value => !string.IsNullOrWhiteSpace(value)));
    }

    internal static IReadOnlyList<WorkspaceGitChange> ParsePorcelain(string output)
    {
        if (string.IsNullOrEmpty(output))
        {
            return [];
        }

        var tokens = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var changes = new List<WorkspaceGitChange>(Math.Min(tokens.Length, MaximumFiles));
        for (var index = 0; index < tokens.Length; index++)
        {
            var token = tokens[index];
            if (token.Length < 4 || token[2] != ' ')
            {
                continue;
            }

            var indexStatus = token[0];
            var worktreeStatus = token[1];
            var path = NormalizeGitPath(token[3..]);
            string? originalPath = null;
            if ((indexStatus is 'R' or 'C' || worktreeStatus is 'R' or 'C') && index + 1 < tokens.Length)
            {
                originalPath = NormalizeGitPath(tokens[++index]);
            }

            if (path.Length == 0)
            {
                continue;
            }

            changes.Add(new WorkspaceGitChange(
                path,
                originalPath,
                $"{indexStatus}{worktreeStatus}",
                ResolveKind(indexStatus, worktreeStatus),
                indexStatus is not (' ' or '?'),
                worktreeStatus != ' ' || indexStatus == '?',
                0,
                0));
        }

        return changes;
    }

    private async Task<IReadOnlyDictionary<string, Churn>> ReadNumStatAsync(
        string root,
        string? comparisonBase,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(comparisonBase))
        {
            var combined = await RunGitAsync(
                root,
                [
                    "-c", "core.quotepath=false", "-C", root,
                    "diff", "--numstat", "--no-renames", comparisonBase, "--",
                ],
                MaximumCommandCharacters,
                cancellationToken).ConfigureAwait(false);
            return ParseNumStat(combined.StandardOutput);
        }
        var head = await RunGitAsync(
            root,
            ["-C", root, "rev-parse", "--verify", "HEAD"],
            16 * 1024,
            cancellationToken).ConfigureAwait(false);
        if (head.ExitCode == 0)
        {
            var combined = await RunGitAsync(
                root,
                ["-c", "core.quotepath=false", "-C", root, "diff", "--numstat", "--no-renames", "HEAD", "--"],
                MaximumCommandCharacters,
                cancellationToken).ConfigureAwait(false);
            return ParseNumStat(combined.StandardOutput);
        }

        var cachedTask = RunGitAsync(
            root,
            ["-c", "core.quotepath=false", "-C", root, "diff", "--numstat", "--no-renames", "--cached", "--"],
            MaximumCommandCharacters / 2,
            cancellationToken);
        var workingTask = RunGitAsync(
            root,
            ["-c", "core.quotepath=false", "-C", root, "diff", "--numstat", "--no-renames", "--"],
            MaximumCommandCharacters / 2,
            cancellationToken);
        await Task.WhenAll(cachedTask, workingTask).ConfigureAwait(false);
        var result = new Dictionary<string, Churn>(StringComparer.Ordinal);
        MergeNumStat(result, ParseNumStat((await cachedTask.ConfigureAwait(false)).StandardOutput));
        MergeNumStat(result, ParseNumStat((await workingTask.ConfigureAwait(false)).StandardOutput));
        return result;
    }

    private async Task<IReadOnlyList<WorkspaceGitChange>> ReadBaseChangesAsync(
        string root,
        string comparisonBase,
        CancellationToken cancellationToken)
    {
        var result = await RunGitAsync(
            root,
            [
                "-c", "core.quotepath=false", "-C", root,
                "diff", "--name-status", "-z", "--find-renames", comparisonBase, "--",
            ],
            MaximumCommandCharacters,
            cancellationToken).ConfigureAwait(false);
        return result.ExitCode == 0 ? ParseBaseNameStatus(result.StandardOutput) : [];
    }

    private static IReadOnlyList<WorkspaceGitChange> ParseBaseNameStatus(string output)
    {
        var tokens = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var changes = new List<WorkspaceGitChange>(Math.Min(tokens.Length / 2, MaximumFiles));
        for (var index = 0; index < tokens.Length;)
        {
            var status = tokens[index++];
            if (status.Length == 0 || index >= tokens.Length)
            {
                break;
            }
            string? originalPath = null;
            string path;
            if (status[0] is 'R' or 'C')
            {
                if (index + 1 >= tokens.Length)
                {
                    break;
                }
                originalPath = NormalizeGitPath(tokens[index++]);
                path = NormalizeGitPath(tokens[index++]);
            }
            else
            {
                path = NormalizeGitPath(tokens[index++]);
            }
            if (path.Length == 0)
            {
                continue;
            }
            var kind = status[0] switch
            {
                'M' => WorkspaceGitChangeKind.Modified,
                'A' => WorkspaceGitChangeKind.Added,
                'D' => WorkspaceGitChangeKind.Deleted,
                'R' => WorkspaceGitChangeKind.Renamed,
                'C' => WorkspaceGitChangeKind.Copied,
                'T' => WorkspaceGitChangeKind.TypeChanged,
                _ => WorkspaceGitChangeKind.Unknown,
            };
            changes.Add(new WorkspaceGitChange(
                path,
                originalPath,
                status[0] + " ",
                kind,
                false,
                false,
                0,
                0,
                IncludedFromBase: true));
        }
        return changes;
    }

    private static IReadOnlyList<WorkspaceGitChange> MergeReviewChanges(
        IReadOnlyList<WorkspaceGitChange> baseChanges,
        IReadOnlyList<WorkspaceGitChange> workingChanges)
    {
        var result = baseChanges.ToDictionary(change => change.Path, StringComparer.Ordinal);
        foreach (var working in workingChanges)
        {
            if (result.TryGetValue(working.Path, out var fromBase))
            {
                result[working.Path] = working with
                {
                    OriginalPath = working.OriginalPath ?? fromBase.OriginalPath,
                    Kind = working.Kind == WorkspaceGitChangeKind.Unknown ? fromBase.Kind : working.Kind,
                    IncludedFromBase = true,
                };
            }
            else
            {
                result[working.Path] = working;
            }
        }
        return result.Values.OrderBy(change => change.Path, StringComparer.Ordinal).ToArray();
    }

    private static Dictionary<string, Churn> ParseNumStat(string output)
    {
        var result = new Dictionary<string, Churn>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.TrimEnd('\r').Split('\t');
            if (parts.Length < 3)
            {
                continue;
            }

            var path = NormalizeGitPath(string.Join('\t', parts.Skip(2)));
            if (path.Length == 0)
            {
                continue;
            }

            _ = int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var added);
            _ = int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var removed);
            result[path] = new Churn(added, removed);
        }

        return result;
    }

    private static WorkspaceGitChange ApplyChurn(
        WorkspaceGitChange change,
        IReadOnlyDictionary<string, Churn> counts)
    {
        _ = counts.TryGetValue(change.Path, out var current);
        if (!string.IsNullOrWhiteSpace(change.OriginalPath)
            && counts.TryGetValue(change.OriginalPath, out var original))
        {
            current = new Churn(current.Added + original.Added, current.Removed + original.Removed);
        }
        return change with { Added = current.Added, Removed = current.Removed };
    }

    private static void MergeNumStat(
        IDictionary<string, Churn> target,
        IReadOnlyDictionary<string, Churn> source)
    {
        foreach (var (path, churn) in source)
        {
            target[path] = target.TryGetValue(path, out var current)
                ? new Churn(current.Added + churn.Added, current.Removed + churn.Removed)
                : churn;
        }
    }

    private static WorkspaceGitChangeKind ResolveKind(char indexStatus, char worktreeStatus)
    {
        var pair = $"{indexStatus}{worktreeStatus}";
        if (pair is "DD" or "AU" or "UD" or "UA" or "DU" or "AA" or "UU")
        {
            return WorkspaceGitChangeKind.Conflicted;
        }

        var status = worktreeStatus != ' ' && worktreeStatus != '?' ? worktreeStatus : indexStatus;
        return status switch
        {
            '?' => WorkspaceGitChangeKind.Untracked,
            'M' => WorkspaceGitChangeKind.Modified,
            'A' => WorkspaceGitChangeKind.Added,
            'D' => WorkspaceGitChangeKind.Deleted,
            'R' => WorkspaceGitChangeKind.Renamed,
            'C' => WorkspaceGitChangeKind.Copied,
            'T' => WorkspaceGitChangeKind.TypeChanged,
            'U' => WorkspaceGitChangeKind.Conflicted,
            _ => WorkspaceGitChangeKind.Unknown,
        };
    }

    private async Task<string> ReadUntrackedDiffAsync(
        string root,
        string relativePath,
        CancellationToken cancellationToken)
    {
        if (_remoteEnvironments?.IsRemoteActive == true)
        {
            try
            {
                var path = CombineRemotePath(root, relativePath);
                var file = await _remoteEnvironments.ReadFileAsync(
                        new BackendFileRequest
                        {
                            Path = path,
                            MaximumBytes = MaximumUntrackedPreviewBytes,
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
                if (file.Content.AsSpan(0, Math.Min(file.Content.Length, 8192)).Contains((byte)0))
                {
                    return $"Binary untracked file · at least {file.Content.Length:N0} bytes";
                }
                var text = Encoding.UTF8.GetString(file.Content).Replace("\r\n", "\n", StringComparison.Ordinal);
                var prefixed = string.Join(Environment.NewLine, text.Split('\n').Select(line => "+" + line));
                var truncated = file.Truncated
                    ? Environment.NewLine + $"[… preview limited to {MaximumUntrackedPreviewBytes / 1024} KiB …]"
                    : string.Empty;
                return $"diff --git a/{relativePath} b/{relativePath}{Environment.NewLine}"
                       + $"new file mode 100644{Environment.NewLine}--- /dev/null{Environment.NewLine}+++ b/{relativePath}"
                       + $"{Environment.NewLine}@@ untracked file @@{Environment.NewLine}{prefixed}{truncated}";
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException)
            {
                return $"Remote untracked preview failed ({exception.GetType().Name}).";
            }
        }

        var fullPath = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!IsWithinRoot(root, fullPath) || !File.Exists(fullPath))
        {
            return "The untracked file is no longer available inside this repository.";
        }

        var broker = _executionBroker ?? new DefaultExecutionBroker();
        var ownsBroker = _executionBroker is null;
        SandboxLease? lease = null;
        SafePathOperationGuard? guard = null;
        var receiptRecorded = false;
        try
        {
            lease = broker.AcquireLease(
                root,
                DefaultExecutionBroker.ReadOnlyProfileId,
                CommandTimeout + TimeSpan.FromSeconds(5));
            guard = SafePathOperationGuard.OpenExistingFile(lease, fullPath);
            var stream = guard.Stream;
            var bytesToRead = (int)Math.Min(stream.Length, MaximumUntrackedPreviewBytes);
            var buffer = new byte[bytesToRead];
            var read = await stream.ReadAtLeastAsync(
                    buffer,
                    bytesToRead,
                    throwOnEndOfStream: false,
                    cancellationToken)
                .ConfigureAwait(false);
            string result;
            if (buffer.AsSpan(0, Math.Min(read, 8192)).Contains((byte)0))
            {
                result = $"Binary untracked file · {stream.Length:N0} bytes";
            }
            else
            {
                var text = Encoding.UTF8.GetString(buffer, 0, read)
                    .Replace("\r\n", "\n", StringComparison.Ordinal);
                var prefixed = string.Join(Environment.NewLine, text.Split('\n').Select(line => "+" + line));
                var truncated = stream.Length > read
                    ? Environment.NewLine + $"[… preview limited to {MaximumUntrackedPreviewBytes / 1024} KiB …]"
                    : string.Empty;
                result = $"diff --git a/{relativePath} b/{relativePath}{Environment.NewLine}"
                         + $"new file mode 100644{Environment.NewLine}--- /dev/null{Environment.NewLine}+++ b/{relativePath}"
                         + $"{Environment.NewLine}@@ untracked file @@{Environment.NewLine}{prefixed}{truncated}";
            }

            _ = broker.RecordReceipt(ExecutionReceipt.ForOperation(
                lease,
                "git-review-read",
                fullPath,
                succeeded: true) with
            {
                RequiredCapabilities = ExecutionCapability.WorkspaceRead,
            });
            receiptRecorded = true;
            return result;
        }
        catch (OperationCanceledException)
        {
            if (lease is not null)
            {
                _ = broker.RecordReceipt(ExecutionReceipt.ForOperation(
                    lease,
                    "git-review-read",
                    fullPath,
                    succeeded: false,
                    detail: "cancelled") with
                {
                    RequiredCapabilities = ExecutionCapability.WorkspaceRead,
                    Reason = ExecutionTerminationReason.Cancelled,
                });
                receiptRecorded = true;
            }
            throw;
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or InvalidOperationException)
        {
            if (lease is not null)
            {
                _ = broker.RecordReceipt(ExecutionReceipt.ForOperation(
                    lease,
                    "git-review-read",
                    fullPath,
                    succeeded: false,
                    detail: exception.GetType().Name) with
                {
                    RequiredCapabilities = ExecutionCapability.WorkspaceRead,
                });
                receiptRecorded = true;
            }
            return "Preview blocked because the untracked file path is outside the secured workspace boundary.";
        }
        finally
        {
            guard?.Dispose();
            if (lease is not null)
            {
                if (!receiptRecorded)
                {
                    _ = broker.RecordReceipt(ExecutionReceipt.ForOperation(
                        lease,
                        "git-review-read",
                        fullPath,
                        succeeded: false,
                        detail: "incomplete") with
                    {
                        RequiredCapabilities = ExecutionCapability.WorkspaceRead,
                    });
                }
                await lease.DisposeAsync().ConfigureAwait(false);
            }
            if (ownsBroker)
            {
                await broker.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static bool IsWithinRoot(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative != ".."
               && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
               && !Path.IsPathRooted(relative);
    }

    private static string FormatDiffResult(GitResult result)
    {
        if (!result.Started)
        {
            return "Git is not installed or could not be started.";
        }

        if (result.TimedOut)
        {
            return "Git diff timed out.";
        }

        if (result.ExitCode != 0)
        {
            return string.IsNullOrWhiteSpace(result.StandardError)
                ? "Git diff could not be read."
                : result.StandardError.Trim();
        }

        return string.IsNullOrEmpty(result.StandardOutput)
            ? "No textual diff is available for this change."
            : result.StandardOutput;
    }

    private static WorkspaceGitReviewSnapshot NotRepository(string status) =>
        new(false, string.Empty, string.Empty, [], status);

    private static string FirstLine(string value) =>
        value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? string.Empty;

    private static string NormalizeGitPath(string value) => value.Replace('\\', '/');

    private async Task<GitResult> RunGitAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        int maximumCharacters,
        CancellationToken cancellationToken,
        string profileId = DefaultExecutionBroker.ReadOnlyProfileId)
    {
        if (_remoteEnvironments?.IsRemoteActive == true)
        {
            try
            {
                var result = await _remoteEnvironments.ExecuteGitAsync(
                        new BackendCommandRequest
                        {
                            Operation = BackendOperationKind.Git,
                            Executable = "git",
                            Arguments = arguments,
                            WorkingDirectory = workingDirectory,
                            Timeout = CommandTimeout,
                            MaximumOutputBytes = checked((long)maximumCharacters * 4L + 256L * 1024L),
                            SideEffect = BackendSideEffectKind.None,
                            Environment = new Dictionary<string, string>(StringComparer.Ordinal)
                            {
                                ["GIT_TERMINAL_PROMPT"] = "0",
                                ["GIT_OPTIONAL_LOCKS"] = "0",
                                ["NO_COLOR"] = "1",
                            },
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
                return new GitResult(
                    true,
                    result.ExitCode,
                    Clip(result.StandardOutput, maximumCharacters),
                    Clip(result.StandardError, Math.Min(maximumCharacters, 64 * 1024)),
                    result.TimedOut);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException)
            {
                return new GitResult(false, -1, string.Empty, exception.GetType().Name, false);
            }
        }

        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        startInfo.Environment["NO_COLOR"] = "1";
        var workspaceRoot = ResolveRepositoryBoundary(workingDirectory);
        var broker = _executionBroker ?? new DefaultExecutionBroker();
        var ownsBroker = _executionBroker is null;
        SandboxLease? lease = null;
        BrokeredProcess? process = null;
        try
        {
            lease = broker.AcquireLease(
                workspaceRoot,
                profileId,
                CommandTimeout + TimeSpan.FromSeconds(5));
            process = await broker.StartProcessAsync(
                startInfo,
                lease,
                new ExecutionProcessOptions
                {
                    Timeout = CommandTimeout,
                    MaxOutputBytes = checked((long)maximumCharacters * 4L + 256L * 1024L),
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (lease is not null)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
            if (ownsBroker)
            {
                await broker.DisposeAsync().ConfigureAwait(false);
            }
            throw;
        }
        catch (Exception exception) when (
            exception is Win32Exception
                or InvalidOperationException
                or IOException
                or UnauthorizedAccessException)
        {
            if (lease is not null)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
            if (ownsBroker)
            {
                await broker.DisposeAsync().ConfigureAwait(false);
            }
            return new GitResult(false, -1, string.Empty, exception.GetType().Name, false);
        }
        catch
        {
            if (lease is not null)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
            if (ownsBroker)
            {
                await broker.DisposeAsync().ConfigureAwait(false);
            }
            throw;
        }

        try
        {
            process.StandardInput.Close();
            var outputTask = ReadBoundedAsync(
                process.StandardOutput,
                maximumCharacters,
                process,
                cancellationToken);
            var errorTask = ReadBoundedAsync(
                process.StandardError,
                Math.Min(maximumCharacters, 64 * 1024),
                process,
                cancellationToken);
            ExecutionReceipt receipt;
            try
            {
                receipt = await process.CompleteAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                process.Kill();
                try
                {
                    await process.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                }
                throw;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var output = await outputTask.ConfigureAwait(false);
            var error = await errorTask.ConfigureAwait(false);
            var timedOut = receipt.Reason is ExecutionTerminationReason.TimedOut
                or ExecutionTerminationReason.LeaseExpired;
            return new GitResult(
                true,
                timedOut ? 124 : receipt.ExitCode ?? -1,
                output,
                error,
                timedOut);
        }
        finally
        {
            if (process is not null)
            {
                await process.DisposeAsync().ConfigureAwait(false);
            }
            if (lease is not null)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
            if (ownsBroker)
            {
                await broker.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task<string> ReadBoundedAsync(
        StreamReader reader,
        int maximumCharacters,
        BrokeredProcess process,
        CancellationToken cancellationToken)
    {
        var output = new StringBuilder(Math.Min(maximumCharacters, 64 * 1024));
        var buffer = new char[16 * 1024];
        var truncated = false;
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            _ = process.AccountOutput(checked((long)read * 4L));
            var available = maximumCharacters - output.Length;
            if (available > 0)
            {
                output.Append(buffer, 0, Math.Min(read, available));
            }
            truncated |= read > available;
        }

        return truncated
            ? output + Environment.NewLine + "[… Git output truncated …]"
            : output.ToString();
    }

    private static string ResolveRepositoryBoundary(string workingDirectory)
    {
        var current = new DirectoryInfo(Path.GetFullPath(workingDirectory));
        while (current is not null)
        {
            if (Directory.Exists(Path.Combine(current.FullName, ".git"))
                || File.Exists(Path.Combine(current.FullName, ".git")))
            {
                return current.FullName;
            }
            current = current.Parent;
        }
        return Path.GetFullPath(workingDirectory);
    }

    private static string CombineRemotePath(string root, string relativePath) =>
        root.TrimEnd('/') + "/" + relativePath.TrimStart('/').Replace('\\', '/');

    private static string Clip(string value, int maximumCharacters)
    {
        if (value.Length <= maximumCharacters)
        {
            return value;
        }

        return value[..maximumCharacters] + Environment.NewLine + "[… Git output truncated …]";
    }

    private readonly record struct Churn(int Added, int Removed);

    private sealed record GitResult(
        bool Started,
        int ExitCode,
        string StandardOutput,
        string StandardError,
        bool TimedOut);
}
