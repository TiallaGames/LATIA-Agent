using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLATIA.Agent.Sandbox;

namespace LLATIA.Agent.Git;

public enum WorktreeLeaseState
{
    Active,
    Released,
    Orphaned,
    Archived,
}

public sealed record WorktreeCreateRequest(
    string SourceDirectory,
    string OwnerSessionId,
    string? BranchName = null,
    string? BaseReference = null,
    string OwnerKind = "session");

public sealed record WorktreeRegistration
{
    public required string Id { get; init; }

    public required string RepositoryRoot { get; init; }

    public required string GitCommonDirectory { get; init; }

    public required string WorktreePath { get; init; }

    public required string BaseCommit { get; init; }

    public required string BaseBranch { get; init; }

    public required string Branch { get; init; }

    public required string OwnerSessionId { get; init; }

    public required string OwnerKind { get; init; }

    public required string LeaseId { get; init; }

    public WorktreeLeaseState LeaseState { get; init; } = WorktreeLeaseState.Active;

    public bool Managed { get; init; } = true;

    public bool Dirty { get; init; }

    public bool HasConflicts { get; init; }

    public int OwnerProcessId { get; init; }

    public DateTimeOffset OwnerProcessStartedAt { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }

    public DateTimeOffset LastHeartbeat { get; init; }

    public DateTimeOffset? ArchivedAt { get; init; }
}

public sealed record WorktreeStatusSnapshot(
    WorktreeRegistration Registration,
    string CurrentCommit,
    string Branch,
    int Ahead,
    int Behind,
    bool Dirty,
    bool HasConflicts,
    IReadOnlyList<string> ConflictPaths,
    string StatusText,
    string ManualResolutionPath)
{
    public bool InspectionSucceeded { get; init; } = true;

    public IReadOnlyList<string> UnmeasuredFields { get; init; } = Array.Empty<string>();

    public string? InspectionNote { get; init; }

    public bool IsManaged => Registration.Managed;

    public bool CanMutate => Registration.LeaseState is not WorktreeLeaseState.Archived
                             && InspectionSucceeded;

    public bool IsOrphaned => Registration.LeaseState == WorktreeLeaseState.Orphaned;

    public bool CanCleanOrphan => IsOrphaned
                                  && Registration.Managed
                                  && InspectionSucceeded
                                  && !Dirty
                                  && !HasConflicts;
}

public sealed record WorktreeOperationResult(
    bool Succeeded,
    string Message,
    WorktreeStatusSnapshot? Status = null,
    bool RequiresManualResolution = false);

public sealed record WorktreeOrphanDiscovery(
    IReadOnlyList<WorktreeRegistration> Orphans,
    int ActiveLeaseCount);

public sealed class WorktreeManager : IAsyncDisposable
{
    private const int RegistryVersion = 1;
    private const int MaximumGitOutputCharacters = 4 * 1024 * 1024;
    private static readonly TimeSpan GitTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RegistryLockTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultOrphanHeartbeatAge = TimeSpan.FromMinutes(2);
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly string _root;
    private readonly string _treesRoot;
    private readonly string _registryPath;
    private readonly string _registryLockPath;
    private readonly string _disabledHooksRoot;
    private readonly IExecutionBroker _executionBroker;
    private readonly bool _ownsExecutionBroker;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _ownedRegistrationIds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _operationGates = new(StringComparer.Ordinal);
    private readonly Timer _heartbeatTimer;
    private readonly int _processId = Environment.ProcessId;
    private readonly DateTimeOffset _processStartedAt;
    private int _disposed;

    public WorktreeManager(
        string? storageRoot = null,
        IExecutionBroker? executionBroker = null)
    {
        _root = Path.GetFullPath(string.IsNullOrWhiteSpace(storageRoot)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "LLATIA",
                "AgentHome",
                "worktrees")
            : storageRoot);
        _treesRoot = Path.Combine(_root, "trees");
        _registryPath = Path.Combine(_root, "registry.json");
        _registryLockPath = Path.Combine(_root, "registry.lock");
        _disabledHooksRoot = Path.Combine(_root, "disabled-hooks");
        _executionBroker = executionBroker ?? new DefaultExecutionBroker();
        _ownsExecutionBroker = executionBroker is null;
        Directory.CreateDirectory(_treesRoot);
        Directory.CreateDirectory(_disabledHooksRoot);
        _processStartedAt = ReadProcessStartedAt(Process.GetCurrentProcess());
        _heartbeatTimer = new Timer(
            static state => _ = ((WorktreeManager)state!).HeartbeatOwnedAsync(),
            this,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromSeconds(30));
    }

    public string ManagedRoot => _treesRoot;

    public async Task<string?> TryResolveRepositoryRootAsync(
        string? sourceDirectory,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceDirectory) || !Directory.Exists(sourceDirectory))
        {
            return null;
        }

        var result = await RunGitAsync(
            Path.GetFullPath(sourceDirectory),
            ["rev-parse", "--show-toplevel"],
            requireSuccess: false,
            cancellationToken).ConfigureAwait(false);
        var value = FirstLine(result.Output);
        return result.ExitCode == 0 && !string.IsNullOrWhiteSpace(value) && Directory.Exists(value)
            ? Path.GetFullPath(value)
            : null;
    }

    public async Task<string?> TryResolveBranchAsync(
        string? sourceDirectory,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceDirectory) || !Directory.Exists(sourceDirectory))
        {
            return null;
        }

        var result = await RunGitAsync(
            Path.GetFullPath(sourceDirectory),
            ["branch", "--show-current"],
            requireSuccess: false,
            cancellationToken).ConfigureAwait(false);
        var value = FirstLine(result.Output);
        return result.ExitCode == 0 && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : null;
    }

    public async Task<WorktreeRegistration?> TryCreateIsolatedAsync(
        WorktreeCreateRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.OwnerSessionId);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var repository = await ResolveRepositoryAsync(request.SourceDirectory, cancellationToken)
            .ConfigureAwait(false);
        if (repository is null)
        {
            return null;
        }

        var baseReference = string.IsNullOrWhiteSpace(request.BaseReference)
            ? "HEAD"
            : request.BaseReference.Trim();
        var baseCommitResult = await RunGitAsync(
            repository.SourceRoot,
            ["rev-parse", "--verify", $"{baseReference}^{{commit}}"],
            requireSuccess: true,
            cancellationToken).ConfigureAwait(false);
        var baseCommit = FirstLine(baseCommitResult.Output);
        if (string.IsNullOrWhiteSpace(baseCommit))
        {
            throw new InvalidOperationException("Git did not resolve a base commit for the isolated worktree.");
        }

        var requestedBranch = string.IsNullOrWhiteSpace(request.BranchName)
            ? $"llatia/{NormalizeBranchComponent(request.OwnerKind)}-{ShortOwner(request.OwnerSessionId)}"
            : request.BranchName.Trim();
        var branch = await SelectAvailableBranchAsync(
            repository.SourceRoot,
            requestedBranch,
            cancellationToken).ConfigureAwait(false);
        var id = $"wt_{Guid.NewGuid():N}";
        var repositoryKey = RepositoryKey(repository.GitCommonDirectory);
        var targetParent = Path.Combine(_treesRoot, repositoryKey);
        var target = Path.GetFullPath(Path.Combine(targetParent, id));
        EnsureManagedTarget(target);
        EnsureNoReparsePoint(_root, allowMissingLeaf: false);
        Directory.CreateDirectory(targetParent);
        EnsureNoReparsePoint(targetParent, allowMissingLeaf: false);
        if (Directory.Exists(target) || File.Exists(target))
        {
            throw new IOException("The generated managed worktree target already exists.");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var registryLock = await AcquireRegistryLockAsync(cancellationToken)
                .ConfigureAwait(false);
            var registry = LoadRegistry();
            EnsureSingleWriter(registry, target, request.OwnerSessionId);

            await RunGitAsync(
                repository.SourceRoot,
                ["worktree", "add", "-b", branch, target, baseCommit],
                requireSuccess: true,
                cancellationToken).ConfigureAwait(false);

            var verified = await IsExactLinkedWorktreeAsync(
                repository.SourceRoot,
                target,
                repository.GitCommonDirectory,
                cancellationToken).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            var registration = new WorktreeRegistration
            {
                Id = id,
                RepositoryRoot = repository.IntegrationRoot,
                GitCommonDirectory = repository.GitCommonDirectory,
                WorktreePath = target,
                BaseCommit = baseCommit,
                BaseBranch = repository.BaseBranch,
                Branch = branch,
                OwnerSessionId = request.OwnerSessionId.Trim(),
                OwnerKind = NormalizeOwnerKind(request.OwnerKind),
                LeaseId = $"lease_{Guid.NewGuid():N}",
                LeaseState = verified ? WorktreeLeaseState.Active : WorktreeLeaseState.Orphaned,
                Managed = true,
                OwnerProcessId = _processId,
                OwnerProcessStartedAt = _processStartedAt,
                CreatedAt = now,
                UpdatedAt = now,
                LastHeartbeat = now,
            };
            registry.Worktrees.Add(registration);
            SaveRegistry(registry);
            if (!verified)
            {
                throw new InvalidOperationException(
                    $"Git created '{target}', but ownership verification failed. It was retained as a visible orphan and was not deleted.");
            }
            _ownedRegistrationIds[registration.Id] = 0;
            return registration;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<WorktreeRegistration> RegisterExternalWriterAsync(
        string worktreePath,
        string ownerSessionId,
        string ownerKind,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(worktreePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerSessionId);
        var resolved = Path.GetFullPath(worktreePath);
        var repository = await ResolveRepositoryAsync(resolved, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("The external writer path is not a Git worktree.");
        var branchResult = await RunGitAsync(
            resolved,
            ["branch", "--show-current"],
            requireSuccess: true,
            cancellationToken).ConfigureAwait(false);
        var commitResult = await RunGitAsync(
            resolved,
            ["rev-parse", "HEAD"],
            requireSuccess: true,
            cancellationToken).ConfigureAwait(false);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var registryLock = await AcquireRegistryLockAsync(cancellationToken)
                .ConfigureAwait(false);
            var registry = LoadRegistry();
            var existing = registry.Worktrees.FirstOrDefault(item =>
                item.LeaseState != WorktreeLeaseState.Archived
                && PathsEqual(item.WorktreePath, resolved));
            if (existing is not null
                && !string.Equals(existing.OwnerSessionId, ownerSessionId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Worktree already has writer '{existing.OwnerSessionId}' (lease {existing.LeaseId}).");
            }

            var now = DateTimeOffset.UtcNow;
            var registration = existing is null
                ? new WorktreeRegistration
                {
                    Id = $"wt_{Guid.NewGuid():N}",
                    RepositoryRoot = repository.IntegrationRoot,
                    GitCommonDirectory = repository.GitCommonDirectory,
                    WorktreePath = resolved,
                    BaseCommit = FirstLine(commitResult.Output),
                    BaseBranch = repository.BaseBranch,
                    Branch = FirstLine(branchResult.Output),
                    OwnerSessionId = ownerSessionId.Trim(),
                    OwnerKind = NormalizeOwnerKind(ownerKind),
                    LeaseId = $"lease_{Guid.NewGuid():N}",
                    LeaseState = WorktreeLeaseState.Active,
                    Managed = false,
                    OwnerProcessId = _processId,
                    OwnerProcessStartedAt = _processStartedAt,
                    CreatedAt = now,
                    UpdatedAt = now,
                    LastHeartbeat = now,
                }
                : existing with
                {
                    LeaseId = $"lease_{Guid.NewGuid():N}",
                    LeaseState = WorktreeLeaseState.Active,
                    OwnerProcessId = _processId,
                    OwnerProcessStartedAt = _processStartedAt,
                    UpdatedAt = now,
                    LastHeartbeat = now,
                };
            ReplaceOrAdd(registry, registration);
            SaveRegistry(registry);
            _ownedRegistrationIds[registration.Id] = 0;
            return registration;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<WorktreeRegistration>> ListAsync(
        bool includeArchived = false,
        CancellationToken cancellationToken = default)
    {
        await DiscoverOrphansAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var registryLock = await AcquireRegistryLockAsync(cancellationToken)
                .ConfigureAwait(false);
            return LoadRegistry().Worktrees
                .Where(item => includeArchived || item.LeaseState != WorktreeLeaseState.Archived)
                .OrderByDescending(item => item.UpdatedAt)
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<WorktreeRegistration?> FindByPathAsync(
        string? path,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var resolved = Path.GetFullPath(path);
        var registrations = await ListAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        return registrations
            .Where(item => IsWithin(resolved, item.WorktreePath))
            .OrderByDescending(item => item.WorktreePath.Length)
            .FirstOrDefault();
    }

    public async Task<WorktreeStatusSnapshot?> InspectByPathAsync(
        string? path,
        CancellationToken cancellationToken = default)
    {
        var registration = await FindByPathAsync(path, cancellationToken).ConfigureAwait(false);
        return registration is null
            ? null
            : await InspectAsync(registration.Id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<WorktreeStatusSnapshot?> InspectAsync(
        string registrationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registrationId);
        var registration = await ReadRegistrationAsync(registrationId, cancellationToken)
            .ConfigureAwait(false);
        if (registration is null || registration.LeaseState == WorktreeLeaseState.Archived)
        {
            return registration is null ? null : ArchivedSnapshot(registration);
        }
        if (!Directory.Exists(registration.WorktreePath))
        {
            return MissingSnapshot(registration);
        }

        Task<GitResult> statusTask;
        Task<GitResult> branchTask;
        Task<GitResult> commitTask;
        Task<CommitCountProbe> aheadTask;
        Task<CommitCountProbe> behindTask;
        Task<GitResult> conflictsTask;
        Task<GitResult> integrationConflictsTask;
        try
        {
            statusTask = RunGitAsync(
                registration.WorktreePath,
                ["status", "--porcelain=v1", "-z", "--untracked-files=all"],
                requireSuccess: false,
                cancellationToken);
            branchTask = RunGitAsync(
                registration.WorktreePath,
                ["branch", "--show-current"],
                requireSuccess: false,
                cancellationToken);
            commitTask = RunGitAsync(
                registration.WorktreePath,
                ["rev-parse", "HEAD"],
                requireSuccess: false,
                cancellationToken);
            aheadTask = CountCommitsAsync(
                registration.WorktreePath,
                $"{registration.BaseCommit}..HEAD",
                cancellationToken);
            behindTask = CountCommitsAsync(
                registration.WorktreePath,
                $"HEAD..{registration.BaseCommit}",
                cancellationToken);
            conflictsTask = RunGitAsync(
                registration.WorktreePath,
                ["diff", "--name-only", "--diff-filter=U", "-z"],
                requireSuccess: false,
                cancellationToken);
            integrationConflictsTask = Directory.Exists(registration.RepositoryRoot)
                ? RunGitAsync(
                    registration.RepositoryRoot,
                    ["diff", "--name-only", "--diff-filter=U", "-z"],
                    requireSuccess: false,
                    cancellationToken)
                : Task.FromResult(new GitResult(-1, string.Empty, string.Empty));
            await Task.WhenAll(
                    statusTask,
                    branchTask,
                    commitTask,
                    aheadTask,
                    behindTask,
                    conflictsTask,
                    integrationConflictsTask)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return UnprovenSnapshot(
                registration,
                "A Git inspection probe ended before producing a result.",
                ["current-commit", "branch", "ahead", "behind", "dirty", "conflicts"]);
        }
        catch (Exception exception) when (IsInspectionFailure(exception))
        {
            return UnprovenSnapshot(
                registration,
                $"Git inspection raised {exception.GetType().Name}.",
                ["current-commit", "branch", "ahead", "behind", "dirty", "conflicts"]);
        }

        var status = await statusTask.ConfigureAwait(false);
        var branch = await branchTask.ConfigureAwait(false);
        var commit = await commitTask.ConfigureAwait(false);
        var aheadProbe = await aheadTask.ConfigureAwait(false);
        var behindProbe = await behindTask.ConfigureAwait(false);
        var conflictResult = await conflictsTask.ConfigureAwait(false);
        var integrationConflictResult = await integrationConflictsTask.ConfigureAwait(false);
        var unmeasured = new List<string>(6);
        AddUnmeasured(unmeasured, "dirty", status.ExitCode != 0);
        AddUnmeasured(unmeasured, "branch", branch.ExitCode != 0 || string.IsNullOrWhiteSpace(FirstLine(branch.Output)));
        AddUnmeasured(unmeasured, "current-commit", commit.ExitCode != 0 || string.IsNullOrWhiteSpace(FirstLine(commit.Output)));
        AddUnmeasured(unmeasured, "ahead", !aheadProbe.Succeeded);
        AddUnmeasured(unmeasured, "behind", !behindProbe.Succeeded);
        AddUnmeasured(unmeasured, "conflicts", conflictResult.ExitCode != 0 || integrationConflictResult.ExitCode != 0);
        var conflicts = SplitNull(conflictResult.Output)
            .Concat(SplitNull(integrationConflictResult.Output))
            .Distinct(PathComparer)
            .ToArray();
        var safety = EvaluateInspectionSafety(
            status.ExitCode,
            status.Output.Length > 0,
            conflictResult.ExitCode,
            integrationConflictResult.ExitCode,
            conflicts.Length > 0);
        var dirty = safety.Dirty;
        var hasConflicts = safety.HasConflicts;
        var updated = registration with
        {
            Branch = ValueOrFallback(FirstLine(branch.Output), registration.Branch),
            Dirty = dirty,
            HasConflicts = hasConflicts,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        await PersistStatusAsync(updated, cancellationToken).ConfigureAwait(false);
        var inspectionSucceeded = unmeasured.Count == 0;
        var inspectionNote = inspectionSucceeded
            ? null
            : BuildInspectionNote(unmeasured);
        var summary = BuildStatusText(
            updated,
            aheadProbe.Count,
            behindProbe.Count,
            dirty,
            hasConflicts,
            inspectionSucceeded);
        return new WorktreeStatusSnapshot(
            updated,
            FirstLine(commit.Output),
            updated.Branch,
            aheadProbe.Count,
            behindProbe.Count,
            dirty,
            hasConflicts,
            conflicts,
            summary,
            BuildManualResolutionPath(updated, hasConflicts))
        {
            InspectionSucceeded = inspectionSucceeded,
            UnmeasuredFields = unmeasured,
            InspectionNote = inspectionNote,
        };
    }

    public Task<WorktreeOperationResult> CheckoutChangesAsync(
        string registrationId,
        CancellationToken cancellationToken = default)
        => ExecuteOperationAsync(
            registrationId,
            "checkout changes",
            async (registration, token) =>
            {
                if (!registration.Managed)
                {
                    return new WorktreeOperationResult(
                        false,
                        "External worktrees are inspect-only in the LLATIA collaboration manager.");
                }
                var sourceStatus = await InspectRequiredAsync(registration.Id, token).ConfigureAwait(false);
                if (RequireCompleteInspection("Checkout", sourceStatus) is { } incomplete)
                {
                    return incomplete;
                }
                if (sourceStatus.Dirty || sourceStatus.HasConflicts)
                {
                    return Failure(
                        "Commit or discard the worktree's pending changes before checking them out.",
                        sourceStatus);
                }

                var targetCheck = await ValidateCleanIntegrationTargetAsync(registration, token)
                    .ConfigureAwait(false);
                if (targetCheck is not null)
                {
                    return targetCheck;
                }

                var patchDirectory = Path.Combine(_root, "operations");
                Directory.CreateDirectory(patchDirectory);
                EnsureNoReparsePoint(patchDirectory, allowMissingLeaf: false);
                var patchPath = Path.Combine(patchDirectory, $"{registration.Id}-{Guid.NewGuid():N}.patch");
                try
                {
                    await RunGitAsync(
                        registration.WorktreePath,
                        [
                            "diff",
                            "--binary",
                            "--full-index",
                            $"--output={patchPath}",
                            $"{registration.BaseCommit}..HEAD",
                        ],
                        requireSuccess: true,
                        token).ConfigureAwait(false);
                    if (!File.Exists(patchPath) || new FileInfo(patchPath).Length == 0)
                    {
                        return new WorktreeOperationResult(
                            true,
                            "The worktree has no committed delta to check out.",
                            sourceStatus);
                    }

                    var apply = await RunGitAsync(
                        registration.RepositoryRoot,
                        ["apply", "--3way", "--index", patchPath],
                        requireSuccess: false,
                        token).ConfigureAwait(false);
                    if (apply.ExitCode != 0)
                    {
                        return Failure(
                            "Checkout could not be applied cleanly. The integration tree was left for human review.",
                            sourceStatus,
                            requiresManualResolution: true);
                    }

                    return new WorktreeOperationResult(
                        true,
                        "Committed worktree changes were checked out and staged in the integration tree.",
                        sourceStatus);
                }
                finally
                {
                    TryDeleteOperationFile(patchPath);
                }
            },
            cancellationToken);

    public Task<WorktreeOperationResult> MergeAsync(
        string registrationId,
        CancellationToken cancellationToken = default)
        => ExecuteOperationAsync(
            registrationId,
            "merge",
            async (registration, token) =>
            {
                if (!registration.Managed)
                {
                    return new WorktreeOperationResult(
                        false,
                        "External worktrees are inspect-only in the LLATIA collaboration manager.");
                }
                var sourceStatus = await InspectRequiredAsync(registration.Id, token).ConfigureAwait(false);
                if (RequireCompleteInspection("Merge", sourceStatus) is { } incomplete)
                {
                    return incomplete;
                }
                if (sourceStatus.Dirty || sourceStatus.HasConflicts)
                {
                    return Failure("Commit or discard pending worktree changes before merging.", sourceStatus);
                }

                var targetCheck = await ValidateCleanIntegrationTargetAsync(registration, token)
                    .ConfigureAwait(false);
                if (targetCheck is not null)
                {
                    return targetCheck;
                }

                var merge = await RunGitAsync(
                    registration.RepositoryRoot,
                    ["merge", "--no-edit", "--no-ff", registration.Branch],
                    requireSuccess: false,
                    token).ConfigureAwait(false);
                var refreshed = await InspectRequiredAsync(registration.Id, token).ConfigureAwait(false);
                if (merge.ExitCode != 0)
                {
                    return Failure(
                        "Merge stopped with conflicts. Resolve or abort it in the integration tree.",
                        refreshed,
                        requiresManualResolution: true);
                }

                return new WorktreeOperationResult(true, "Worktree branch merged into the integration tree.", refreshed);
            },
            cancellationToken);

    public Task<WorktreeOperationResult> RebaseAsync(
        string registrationId,
        CancellationToken cancellationToken = default)
        => ExecuteOperationAsync(
            registrationId,
            "rebase",
            async (registration, token) =>
            {
                if (!registration.Managed)
                {
                    return new WorktreeOperationResult(
                        false,
                        "External worktrees are inspect-only in the LLATIA collaboration manager.");
                }
                var sourceStatus = await InspectRequiredAsync(registration.Id, token).ConfigureAwait(false);
                if (RequireCompleteInspection("Rebase", sourceStatus) is { } incomplete)
                {
                    return incomplete;
                }
                if (sourceStatus.Dirty || sourceStatus.HasConflicts)
                {
                    return Failure("Commit or discard pending worktree changes before rebasing.", sourceStatus);
                }

                var common = await ReadGitCommonDirectoryAsync(registration.RepositoryRoot, token)
                    .ConfigureAwait(false);
                if (!PathsEqual(common, registration.GitCommonDirectory))
                {
                    return Failure("The integration target no longer belongs to this repository.", sourceStatus);
                }

                var onto = await RunGitAsync(
                    registration.RepositoryRoot,
                    ["rev-parse", "HEAD"],
                    requireSuccess: true,
                    token).ConfigureAwait(false);
                var ontoCommit = FirstLine(onto.Output);
                var rebase = await RunGitAsync(
                    registration.WorktreePath,
                    ["rebase", ontoCommit],
                    requireSuccess: false,
                    token).ConfigureAwait(false);
                if (rebase.ExitCode != 0)
                {
                    var conflicted = await InspectRequiredAsync(registration.Id, token).ConfigureAwait(false);
                    return Failure(
                        "Rebase stopped with conflicts. Continue or abort it from the worktree path shown below.",
                        conflicted,
                        requiresManualResolution: true);
                }

                await UpdateBaseCommitAsync(registration.Id, ontoCommit, token).ConfigureAwait(false);
                var refreshed = await InspectRequiredAsync(registration.Id, token).ConfigureAwait(false);
                return new WorktreeOperationResult(true, "Worktree rebased onto the integration tree's current HEAD.", refreshed);
            },
            cancellationToken);

    public Task<WorktreeOperationResult> DiscardChangesAsync(
        string registrationId,
        CancellationToken cancellationToken = default)
        => ExecuteOperationAsync(
            registrationId,
            "discard",
            async (registration, token) =>
            {
                var status = await InspectRequiredAsync(registration.Id, token).ConfigureAwait(false);
                if (RequireCompleteInspection("Discard", status) is { } incomplete)
                {
                    return incomplete;
                }
                var verification = await VerifyManagedLinkedWorktreeAsync(registration, token)
                    .ConfigureAwait(false);
                if (verification is not null)
                {
                    return verification;
                }

                await RunGitAsync(
                    registration.WorktreePath,
                    ["reset", "--hard", "HEAD"],
                    requireSuccess: true,
                    token).ConfigureAwait(false);
                await RunGitAsync(
                    registration.WorktreePath,
                    ["clean", "-fd"],
                    requireSuccess: true,
                    token).ConfigureAwait(false);
                var refreshed = await InspectRequiredAsync(registration.Id, token).ConfigureAwait(false);
                return new WorktreeOperationResult(
                    true,
                    "Uncommitted tracked and untracked worktree changes were discarded.",
                    refreshed);
            },
            cancellationToken);

    public Task<WorktreeOperationResult> ArchiveAsync(
        string registrationId,
        CancellationToken cancellationToken = default)
        => ExecuteOperationAsync(
            registrationId,
            "archive",
            async (registration, token) =>
            {
                if (registration.LeaseState == WorktreeLeaseState.Active)
                {
                    return new WorktreeOperationResult(
                        false,
                        "Archive refused while the writer lease is active. Close or release the owning thread first.");
                }
                var status = await InspectRequiredAsync(registration.Id, token).ConfigureAwait(false);
                if (RequireCompleteInspection("Archive", status) is { } incomplete)
                {
                    return incomplete;
                }
                if (status.Dirty || status.HasConflicts)
                {
                    return Failure(
                        "Archive refused because this worktree still has uncommitted or conflicted changes.",
                        status);
                }

                var verification = await VerifyManagedLinkedWorktreeAsync(registration, token)
                    .ConfigureAwait(false);
                if (verification is not null)
                {
                    return verification;
                }

                var remove = await RunGitAsync(
                    registration.RepositoryRoot,
                    ["worktree", "remove", registration.WorktreePath],
                    requireSuccess: false,
                    token).ConfigureAwait(false);
                if (remove.ExitCode != 0)
                {
                    return Failure("Git refused to archive the worktree; no directory was deleted by LLATIA.", status);
                }

                DeleteDirectoryOnlyWhenEmpty(registration.WorktreePath);
                await MarkArchivedAsync(registration.Id, token).ConfigureAwait(false);
                _ownedRegistrationIds.TryRemove(registration.Id, out _);
                var archived = (await ReadRegistrationAsync(registration.Id, token).ConfigureAwait(false))!;
                return new WorktreeOperationResult(
                    true,
                    "Worktree archived. Its branch was retained for manual inspection or deletion.",
                    ArchivedSnapshot(archived));
            },
            cancellationToken);

    public async Task<WorktreeOperationResult> CleanupOrphanAsync(
        string registrationId,
        CancellationToken cancellationToken = default)
    {
        var registration = await ReadRegistrationAsync(registrationId, cancellationToken)
            .ConfigureAwait(false);
        if (registration?.LeaseState != WorktreeLeaseState.Orphaned)
        {
            return new WorktreeOperationResult(false, "Only a verified orphan lease can be cleaned up.");
        }

        return await ArchiveAsync(registrationId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<WorktreeRegistration> RecoverAsync(
        string registrationId,
        string ownerSessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registrationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerSessionId);
        var registration = await ReadRegistrationAsync(registrationId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new KeyNotFoundException("The worktree registration no longer exists.");
        if (registration.LeaseState == WorktreeLeaseState.Archived
            || !Directory.Exists(registration.WorktreePath))
        {
            throw new InvalidOperationException("An archived or missing worktree cannot be recovered.");
        }
        if (registration.LeaseState == WorktreeLeaseState.Active)
        {
            if (IsOwnedByThisProcess(registration)
                && string.Equals(registration.OwnerSessionId, ownerSessionId, StringComparison.Ordinal))
            {
                _ownedRegistrationIds[registration.Id] = 0;
                return registration;
            }
            if (IsLeaseProcessAlive(registration, DateTimeOffset.UtcNow, DefaultOrphanHeartbeatAge))
            {
                throw new InvalidOperationException(
                    "The worktree writer lease belongs to another running LLATIA process.");
            }
        }
        if (!await IsExactLinkedWorktreeAsync(
                registration.RepositoryRoot,
                registration.WorktreePath,
                registration.GitCommonDirectory,
                cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The worktree failed linked-worktree verification.");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var registryLock = await AcquireRegistryLockAsync(cancellationToken)
                .ConfigureAwait(false);
            var registry = LoadRegistry();
            EnsureSingleWriter(registry, registration.WorktreePath, ownerSessionId, registration.Id);
            var now = DateTimeOffset.UtcNow;
            var recovered = registration with
            {
                OwnerSessionId = ownerSessionId.Trim(),
                LeaseId = $"lease_{Guid.NewGuid():N}",
                LeaseState = WorktreeLeaseState.Active,
                OwnerProcessId = _processId,
                OwnerProcessStartedAt = _processStartedAt,
                LastHeartbeat = now,
                UpdatedAt = now,
            };
            ReplaceOrAdd(registry, recovered);
            SaveRegistry(registry);
            _ownedRegistrationIds[recovered.Id] = 0;
            return recovered;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ReleaseOwnerAsync(
        string ownerSessionId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerSessionId))
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var registryLock = await AcquireRegistryLockAsync(cancellationToken)
                .ConfigureAwait(false);
            var registry = LoadRegistry();
            var now = DateTimeOffset.UtcNow;
            var changed = false;
            for (var index = 0; index < registry.Worktrees.Count; index++)
            {
                var item = registry.Worktrees[index];
                if (item.LeaseState == WorktreeLeaseState.Active
                    && string.Equals(item.OwnerSessionId, ownerSessionId, StringComparison.Ordinal))
                {
                    registry.Worktrees[index] = item with
                    {
                        LeaseState = WorktreeLeaseState.Released,
                        UpdatedAt = now,
                        LastHeartbeat = now,
                    };
                    _ownedRegistrationIds.TryRemove(item.Id, out _);
                    changed = true;
                }
            }

            if (changed)
            {
                SaveRegistry(registry);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<WorktreeOrphanDiscovery> DiscoverOrphansAsync(
        TimeSpan? maximumHeartbeatAge = null,
        CancellationToken cancellationToken = default)
    {
        var maximumAge = maximumHeartbeatAge ?? DefaultOrphanHeartbeatAge;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var registryLock = await AcquireRegistryLockAsync(cancellationToken)
                .ConfigureAwait(false);
            var registry = LoadRegistry();
            var now = DateTimeOffset.UtcNow;
            var changed = false;
            for (var index = 0; index < registry.Worktrees.Count; index++)
            {
                var item = registry.Worktrees[index];
                if (item.LeaseState != WorktreeLeaseState.Active
                    || IsOwnedByThisProcess(item)
                    || IsLeaseProcessAlive(item, now, maximumAge))
                {
                    continue;
                }

                registry.Worktrees[index] = item with
                {
                    LeaseState = WorktreeLeaseState.Orphaned,
                    UpdatedAt = now,
                };
                changed = true;
            }

            if (changed)
            {
                SaveRegistry(registry);
            }

            var orphans = registry.Worktrees
                .Where(item => item.LeaseState == WorktreeLeaseState.Orphaned)
                .OrderByDescending(item => item.LastHeartbeat)
                .ToArray();
            return new WorktreeOrphanDiscovery(
                orphans,
                registry.Worktrees.Count(item => item.LeaseState == WorktreeLeaseState.Active));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _heartbeatTimer.DisposeAsync().ConfigureAwait(false);
        await ReleaseOwnedRegistrationsAsync().ConfigureAwait(false);
        foreach (var operationGate in _operationGates.Values)
        {
            operationGate.Dispose();
        }
        _gate.Dispose();
        if (_ownsExecutionBroker)
        {
            await _executionBroker.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal static (bool Dirty, bool HasConflicts) EvaluateInspectionSafety(
        int statusExitCode,
        bool statusHasChanges,
        int conflictExitCode,
        int integrationConflictExitCode,
        bool hasListedConflicts)
        => (
            Dirty: statusExitCode != 0 || statusHasChanges,
            HasConflicts: conflictExitCode != 0
                          || integrationConflictExitCode != 0
                          || hasListedConflicts);

    private async Task<WorktreeOperationResult> ExecuteOperationAsync(
        string registrationId,
        string operation,
        Func<WorktreeRegistration, CancellationToken, Task<WorktreeOperationResult>> action,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registrationId);
        var operationGate = _operationGates.GetOrAdd(registrationId, static _ => new SemaphoreSlim(1, 1));
        await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var registration = await ReadRegistrationAsync(registrationId, cancellationToken)
                .ConfigureAwait(false);
            if (registration is null)
            {
                return new WorktreeOperationResult(false, $"Cannot {operation}: registration was not found.");
            }
            if (registration.LeaseState == WorktreeLeaseState.Archived)
            {
                return new WorktreeOperationResult(false, $"Cannot {operation}: worktree is archived.");
            }
            if (registration.LeaseState == WorktreeLeaseState.Active
                && !IsOwnedByThisProcess(registration)
                && IsLeaseProcessAlive(registration, DateTimeOffset.UtcNow, DefaultOrphanHeartbeatAge))
            {
                return new WorktreeOperationResult(
                    false,
                    $"Cannot {operation}: writer lease belongs to another running LLATIA process.");
            }

            return await action(registration, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException
                                          or UnauthorizedAccessException
                                          or InvalidOperationException
                                          or System.ComponentModel.Win32Exception)
        {
            return new WorktreeOperationResult(
                false,
                $"Git {operation} failed ({exception.GetType().Name}). Use the manual path shown in Review.",
                RequiresManualResolution: true);
        }
        finally
        {
            operationGate.Release();
        }
    }

    private async Task<WorktreeOperationResult?> ValidateCleanIntegrationTargetAsync(
        WorktreeRegistration registration,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(registration.RepositoryRoot))
        {
            return new WorktreeOperationResult(false, "The integration worktree no longer exists.");
        }
        var common = await ReadGitCommonDirectoryAsync(registration.RepositoryRoot, cancellationToken)
            .ConfigureAwait(false);
        if (!PathsEqual(common, registration.GitCommonDirectory))
        {
            return new WorktreeOperationResult(false, "The integration target belongs to a different repository.");
        }
        var status = await RunGitAsync(
            registration.RepositoryRoot,
            ["status", "--porcelain=v1", "-z", "--untracked-files=all"],
            requireSuccess: true,
            cancellationToken).ConfigureAwait(false);
        return status.Output.Length == 0
            ? null
            : new WorktreeOperationResult(
                false,
                "The integration tree is dirty. Commit, stash, or discard its changes manually first.");
    }

    private async Task<WorktreeOperationResult?> VerifyManagedLinkedWorktreeAsync(
        WorktreeRegistration registration,
        CancellationToken cancellationToken)
    {
        if (!registration.Managed)
        {
            return new WorktreeOperationResult(
                false,
                "This external worktree is tracked for writer safety but can only be removed by its owning subsystem or a human.");
        }
        try
        {
            EnsureManagedTarget(registration.WorktreePath);
            EnsureNoReparsePoint(Path.GetDirectoryName(registration.WorktreePath)!, allowMissingLeaf: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new WorktreeOperationResult(
                false,
                $"Managed-path verification failed ({exception.GetType().Name}); no directory was removed.");
        }

        if (!await IsExactLinkedWorktreeAsync(
                registration.RepositoryRoot,
                registration.WorktreePath,
                registration.GitCommonDirectory,
                cancellationToken).ConfigureAwait(false))
        {
            return new WorktreeOperationResult(
                false,
                "Linked-worktree verification failed; no directory was removed.");
        }
        return null;
    }

    private async Task<RepositoryIdentity?> ResolveRepositoryAsync(
        string sourceDirectory,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(sourceDirectory))
        {
            return null;
        }
        var source = Path.GetFullPath(sourceDirectory);
        var topLevel = await TryResolveRepositoryRootAsync(source, cancellationToken).ConfigureAwait(false);
        if (topLevel is null)
        {
            return null;
        }

        var common = await ReadGitCommonDirectoryAsync(topLevel, cancellationToken).ConfigureAwait(false);
        var branchResult = await RunGitAsync(
            topLevel,
            ["branch", "--show-current"],
            requireSuccess: false,
            cancellationToken).ConfigureAwait(false);
        var branch = ValueOrFallback(FirstLine(branchResult.Output), "detached");
        var inherited = await FindByPathWithoutDiscoveryAsync(topLevel, cancellationToken).ConfigureAwait(false);
        return new RepositoryIdentity(
            topLevel,
            inherited?.RepositoryRoot ?? topLevel,
            common,
            inherited?.BaseBranch ?? branch,
            branch);
    }

    private async Task<WorktreeRegistration?> FindByPathWithoutDiscoveryAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var resolved = Path.GetFullPath(path);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var registryLock = await AcquireRegistryLockAsync(cancellationToken)
                .ConfigureAwait(false);
            return LoadRegistry().Worktrees
                .Where(item => item.LeaseState != WorktreeLeaseState.Archived
                               && IsWithin(resolved, item.WorktreePath))
                .OrderByDescending(item => item.WorktreePath.Length)
                .FirstOrDefault();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string> ReadGitCommonDirectoryAsync(
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        var result = await RunGitAsync(
            workingDirectory,
            ["rev-parse", "--path-format=absolute", "--git-common-dir"],
            requireSuccess: true,
            cancellationToken).ConfigureAwait(false);
        var path = FirstLine(result.Output);
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException("Git did not return its common directory.");
        }
        return Path.GetFullPath(path);
    }

    private async Task<bool> IsExactLinkedWorktreeAsync(
        string commandRoot,
        string worktreePath,
        string expectedCommonDirectory,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(worktreePath))
        {
            return false;
        }
        var common = await RunGitAsync(
            worktreePath,
            ["rev-parse", "--path-format=absolute", "--git-common-dir"],
            requireSuccess: false,
            cancellationToken).ConfigureAwait(false);
        if (common.ExitCode != 0
            || !PathsEqual(FirstLine(common.Output), expectedCommonDirectory))
        {
            return false;
        }

        var list = await RunGitAsync(
            commandRoot,
            ["worktree", "list", "--porcelain", "-z"],
            requireSuccess: false,
            cancellationToken).ConfigureAwait(false);
        if (list.ExitCode != 0)
        {
            return false;
        }
        return ParseWorktreePaths(list.Output).Any(path => PathsEqual(path, worktreePath));
    }

    private async Task<string> SelectAvailableBranchAsync(
        string repositoryRoot,
        string requested,
        CancellationToken cancellationToken)
    {
        var normalized = NormalizeBranchName(requested);
        await RunGitAsync(
            repositoryRoot,
            ["check-ref-format", "--branch", normalized],
            requireSuccess: true,
            cancellationToken).ConfigureAwait(false);
        for (var suffix = 1; suffix <= 100; suffix++)
        {
            var candidate = suffix == 1 ? normalized : $"{normalized}-{suffix}";
            var exists = await RunGitAsync(
                repositoryRoot,
                ["show-ref", "--verify", "--quiet", $"refs/heads/{candidate}"],
                requireSuccess: false,
                cancellationToken).ConfigureAwait(false);
            if (exists.ExitCode != 0)
            {
                return candidate;
            }
        }
        throw new InvalidOperationException("Could not allocate a unique LLATIA worktree branch.");
    }

    private async Task<CommitCountProbe> CountCommitsAsync(
        string workingDirectory,
        string range,
        CancellationToken cancellationToken)
    {
        var result = await RunGitAsync(
            workingDirectory,
            ["rev-list", "--count", range],
            requireSuccess: false,
            cancellationToken).ConfigureAwait(false);
        return result.ExitCode == 0 && int.TryParse(FirstLine(result.Output), out var value)
            ? new CommitCountProbe(Math.Max(0, value), true)
            : new CommitCountProbe(0, false);
    }

    private async Task<WorktreeStatusSnapshot> InspectRequiredAsync(
        string registrationId,
        CancellationToken cancellationToken)
        => await InspectAsync(registrationId, cancellationToken).ConfigureAwait(false)
           ?? throw new InvalidOperationException("The worktree registration disappeared.");

    private async Task<WorktreeRegistration?> ReadRegistrationAsync(
        string registrationId,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var registryLock = await AcquireRegistryLockAsync(cancellationToken)
                .ConfigureAwait(false);
            return LoadRegistry().Worktrees.FirstOrDefault(item =>
                string.Equals(item.Id, registrationId, StringComparison.Ordinal));
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task PersistStatusAsync(
        WorktreeRegistration registration,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var registryLock = await AcquireRegistryLockAsync(cancellationToken)
                .ConfigureAwait(false);
            var registry = LoadRegistry();
            var current = registry.Worktrees.FirstOrDefault(item => item.Id == registration.Id);
            if (current is null)
            {
                return;
            }
            ReplaceOrAdd(registry, registration with
            {
                LeaseState = current.LeaseState,
                LeaseId = current.LeaseId,
                LastHeartbeat = current.LastHeartbeat,
                OwnerProcessId = current.OwnerProcessId,
                OwnerProcessStartedAt = current.OwnerProcessStartedAt,
            });
            SaveRegistry(registry);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task UpdateBaseCommitAsync(
        string registrationId,
        string baseCommit,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var registryLock = await AcquireRegistryLockAsync(cancellationToken)
                .ConfigureAwait(false);
            var registry = LoadRegistry();
            var current = registry.Worktrees.FirstOrDefault(item => item.Id == registrationId)
                ?? throw new KeyNotFoundException("The worktree registration disappeared.");
            ReplaceOrAdd(registry, current with
            {
                BaseCommit = baseCommit,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            SaveRegistry(registry);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task MarkArchivedAsync(string registrationId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var registryLock = await AcquireRegistryLockAsync(cancellationToken)
                .ConfigureAwait(false);
            var registry = LoadRegistry();
            var current = registry.Worktrees.FirstOrDefault(item => item.Id == registrationId)
                ?? throw new KeyNotFoundException("The worktree registration disappeared.");
            var now = DateTimeOffset.UtcNow;
            ReplaceOrAdd(registry, current with
            {
                LeaseState = WorktreeLeaseState.Archived,
                Dirty = false,
                HasConflicts = false,
                ArchivedAt = now,
                UpdatedAt = now,
            });
            SaveRegistry(registry);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task HeartbeatOwnedAsync()
    {
        if (Volatile.Read(ref _disposed) != 0 || _ownedRegistrationIds.IsEmpty)
        {
            return;
        }
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                await using var registryLock = await AcquireRegistryLockAsync(CancellationToken.None)
                    .ConfigureAwait(false);
                var registry = LoadRegistry();
                var now = DateTimeOffset.UtcNow;
                var changed = false;
                for (var index = 0; index < registry.Worktrees.Count; index++)
                {
                    var item = registry.Worktrees[index];
                    if (_ownedRegistrationIds.ContainsKey(item.Id)
                        && item.LeaseState == WorktreeLeaseState.Active
                        && IsOwnedByThisProcess(item))
                    {
                        registry.Worktrees[index] = item with
                        {
                            LastHeartbeat = now,
                            UpdatedAt = now,
                        };
                        changed = true;
                    }
                }
                if (changed)
                {
                    SaveRegistry(registry);
                }
            }
            finally
            {
                _gate.Release();
            }
        }
        catch
        {
        }
    }

    private async Task ReleaseOwnedRegistrationsAsync()
    {
        if (_ownedRegistrationIds.IsEmpty)
        {
            return;
        }
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                await using var registryLock = await AcquireRegistryLockAsync(CancellationToken.None)
                    .ConfigureAwait(false);
                var registry = LoadRegistry();
                var now = DateTimeOffset.UtcNow;
                var changed = false;
                for (var index = 0; index < registry.Worktrees.Count; index++)
                {
                    var item = registry.Worktrees[index];
                    if (_ownedRegistrationIds.ContainsKey(item.Id)
                        && item.LeaseState == WorktreeLeaseState.Active
                        && IsOwnedByThisProcess(item))
                    {
                        registry.Worktrees[index] = item with
                        {
                            LeaseState = WorktreeLeaseState.Released,
                            LastHeartbeat = now,
                            UpdatedAt = now,
                        };
                        changed = true;
                    }
                }
                if (changed)
                {
                    SaveRegistry(registry);
                }
            }
            finally
            {
                _gate.Release();
            }
        }
        catch
        {
        }
    }

    private async Task<FileStream> AcquireRegistryLockAsync(CancellationToken cancellationToken)
    {
        var started = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(
                    _registryLockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.Asynchronous);
            }
            catch (IOException) when (started.Elapsed < RegistryLockTimeout)
            {
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private WorktreeRegistry LoadRegistry()
    {
        try
        {
            if (!File.Exists(_registryPath))
            {
                return new WorktreeRegistry();
            }
            var registry = JsonSerializer.Deserialize<WorktreeRegistry>(
                File.ReadAllText(_registryPath, Encoding.UTF8),
                JsonOptions) ?? new WorktreeRegistry();
            registry.Worktrees ??= [];
            return registry;
        }
        catch (Exception exception) when (exception is IOException
                                          or UnauthorizedAccessException
                                          or JsonException
                                          or DecoderFallbackException)
        {
            throw new InvalidDataException("The LLATIA worktree registry is unreadable.", exception);
        }
    }

    private void SaveRegistry(WorktreeRegistry registry)
    {
        registry.Version = RegistryVersion;
        registry.Worktrees ??= [];
        var temporary = _registryPath + $".{_processId}.tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(registry, JsonOptions), new UTF8Encoding(false));
        File.Move(temporary, _registryPath, overwrite: true);
    }

    private static void ReplaceOrAdd(WorktreeRegistry registry, WorktreeRegistration registration)
    {
        var index = registry.Worktrees.FindIndex(item =>
            string.Equals(item.Id, registration.Id, StringComparison.Ordinal));
        if (index < 0)
        {
            registry.Worktrees.Add(registration);
        }
        else
        {
            registry.Worktrees[index] = registration;
        }
    }

    private static void EnsureSingleWriter(
        WorktreeRegistry registry,
        string path,
        string ownerSessionId,
        string? exceptRegistrationId = null)
    {
        var collision = registry.Worktrees.FirstOrDefault(item =>
            item.LeaseState is WorktreeLeaseState.Active or WorktreeLeaseState.Orphaned
            && !string.Equals(item.Id, exceptRegistrationId, StringComparison.Ordinal)
            && PathsEqual(item.WorktreePath, path)
            && !string.Equals(item.OwnerSessionId, ownerSessionId, StringComparison.Ordinal));
        if (collision is not null)
        {
            throw new InvalidOperationException(
                $"Writer lease collision for '{path}': owner '{collision.OwnerSessionId}', lease '{collision.LeaseId}'.");
        }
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
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GCM_INTERACTIVE"] = "Never";
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        foreach (var name in start.Environment.Keys
                     .Where(IsSensitiveEnvironmentName)
                     .ToArray())
        {
            start.Environment.Remove(name);
        }
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add($"core.hooksPath={_disabledHooksRoot}");
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("Git could not be started.");
            }
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            throw new InvalidOperationException("Git is required for worktree collaboration.", exception);
        }

        using var timeout = new CancellationTokenSource(GitTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeout.Token);
        var stdoutTask = ReadBoundedAsync(process.StandardOutput, linked.Token);
        var stderrTask = ReadBoundedAsync(process.StandardError, linked.Token);
        try
        {
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            TryKillProcessTree(process);
            throw new TimeoutException($"Git exceeded the {GitTimeout.TotalSeconds:0}-second limit.");
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            throw;
        }

        var output = await stdoutTask.ConfigureAwait(false);
        var error = await stderrTask.ConfigureAwait(false);
        var result = new GitResult(process.ExitCode, output, error);
        if (requireSuccess && result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Git failed with exit code {result.ExitCode}: {SafeGitError(result.Error)}");
        }
        return result;
    }

    private static async Task<string> ReadBoundedAsync(
        StreamReader reader,
        CancellationToken cancellationToken)
    {
        var output = new StringBuilder();
        var buffer = new char[4_096];
        var truncated = false;
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            var remaining = MaximumGitOutputCharacters - output.Length;
            if (remaining > 0)
            {
                var keep = Math.Min(read, remaining);
                output.Append(buffer, 0, keep);
                truncated |= keep < read;
            }
            else
            {
                truncated = true;
            }
        }
        return truncated ? output.AppendLine().Append("[output truncated]").ToString() : output.ToString();
    }

    private static string SafeGitError(string error)
    {
        var normalized = string.IsNullOrWhiteSpace(error) ? "no diagnostic" : error.Trim();
        return normalized.Length <= 2_000 ? normalized : normalized[..2_000] + " [truncated]";
    }

    private static bool IsSensitiveEnvironmentName(string name)
    {
        var normalized = name.Trim().ToUpperInvariant();
        return normalized is "API_KEY" or "TOKEN" or "SECRET" or "PASSWORD" or "CREDENTIAL"
               || normalized.EndsWith("_API_KEY", StringComparison.Ordinal)
               || normalized.EndsWith("_TOKEN", StringComparison.Ordinal)
               || normalized.EndsWith("_SECRET", StringComparison.Ordinal)
               || normalized.EndsWith("_PASSWORD", StringComparison.Ordinal)
               || normalized.EndsWith("_CREDENTIAL", StringComparison.Ordinal)
               || normalized.EndsWith("_PRIVATE_KEY", StringComparison.Ordinal)
               || normalized.EndsWith("_CONNECTION_STRING", StringComparison.Ordinal);
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }
    }

    internal static IReadOnlyList<string> ParseWorktreePaths(string porcelain)
    {
        var fields = porcelain.Contains('\0')
            ? porcelain.Split('\0', StringSplitOptions.None)
            : porcelain.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var paths = new List<string>();
        foreach (var rawField in fields)
        {
            var field = rawField.TrimEnd('\r');
            if (!field.StartsWith("worktree ", StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(field[9..])) continue;
            try
            {
                paths.Add(Path.GetFullPath(field[9..]));
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }
        return paths;
    }

    private static IReadOnlyList<string> SplitNull(string value)
        => value.Split('\0', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private void EnsureManagedTarget(string target)
    {
        if (!IsWithin(target, _treesRoot) || PathsEqual(target, _treesRoot))
        {
            throw new UnauthorizedAccessException("A managed worktree target escaped the LLATIA worktree root.");
        }
    }

    private static void EnsureNoReparsePoint(string path, bool allowMissingLeaf)
    {
        var resolved = Path.GetFullPath(path);
        for (var current = new DirectoryInfo(resolved); current is not null; current = current.Parent)
        {
            if (!current.Exists)
            {
                if (allowMissingLeaf)
                {
                    continue;
                }
                throw new DirectoryNotFoundException($"Managed path component does not exist: {current.FullName}");
            }
            if (current.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new UnauthorizedAccessException(
                    $"Managed worktree paths cannot traverse a reparse point: {current.FullName}");
            }
        }
    }

    private static bool IsWithin(string path, string root)
    {
        var relative = Path.GetRelativePath(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
        return !Path.IsPathFullyQualified(relative)
               && !string.Equals(relative, "..", StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool PathsEqual(string? left, string? right)
        => !string.IsNullOrWhiteSpace(left)
           && !string.IsNullOrWhiteSpace(right)
           && PathComparer.Equals(
               Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
               Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)));

    private bool IsOwnedByThisProcess(WorktreeRegistration registration)
        => registration.OwnerProcessId == _processId
           && Math.Abs((registration.OwnerProcessStartedAt - _processStartedAt).TotalSeconds) < 2;

    private static bool IsLeaseProcessAlive(
        WorktreeRegistration registration,
        DateTimeOffset now,
        TimeSpan maximumHeartbeatAge)
    {
        if (registration.OwnerProcessId <= 0)
        {
            return now - registration.LastHeartbeat <= maximumHeartbeatAge;
        }
        try
        {
            using var process = Process.GetProcessById(registration.OwnerProcessId);
            if (process.HasExited)
            {
                return false;
            }
            var started = ReadProcessStartedAt(process);
            return Math.Abs((started - registration.OwnerProcessStartedAt).TotalSeconds) < 2;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return false;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception
                                          or NotSupportedException)
        {
            return now - registration.LastHeartbeat <= maximumHeartbeatAge;
        }
    }

    private static DateTimeOffset ReadProcessStartedAt(Process process)
        => new(process.StartTime.ToUniversalTime(), TimeSpan.Zero);

    private static string NormalizeBranchName(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value.Trim())
        {
            builder.Append(char.IsLetterOrDigit(character) || character is '/' or '-' or '_' or '.'
                ? character
                : '-');
        }
        var normalized = builder.ToString().Trim('.', '/', '-').Replace("..", ".", StringComparison.Ordinal);
        return string.IsNullOrWhiteSpace(normalized) ? "llatia/worktree" : normalized;
    }

    private static string NormalizeBranchComponent(string value)
        => NormalizeBranchName(string.IsNullOrWhiteSpace(value) ? "session" : value).Replace('/', '-');

    private static string NormalizeOwnerKind(string value)
        => string.IsNullOrWhiteSpace(value) ? "session" : value.Trim().ToLowerInvariant();

    private static string ShortOwner(string owner)
    {
        var normalized = NormalizeBranchComponent(owner);
        return normalized.Length <= 20 ? normalized : normalized[..20];
    }

    private static string RepositoryKey(string gitCommonDirectory)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(gitCommonDirectory)));
        return Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
    }

    private static string FirstLine(string? value)
        => value?.Replace("\r", string.Empty, StringComparison.Ordinal)
               .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
               .FirstOrDefault()
           ?? string.Empty;

    private static string ValueOrFallback(string value, string fallback)
        => string.IsNullOrWhiteSpace(value) ? fallback : value;

    private static string BuildStatusText(
        WorktreeRegistration registration,
        int ahead,
        int behind,
        bool dirty,
        bool conflicts,
        bool inspectionSucceeded = true)
    {
        var state = registration.LeaseState.ToString().ToLowerInvariant();
        var dirtyText = dirty ? "dirty" : "clean";
        var conflictText = conflicts ? " · conflicts" : string.Empty;
        var inspectionText = inspectionSucceeded ? string.Empty : " · inspection incomplete";
        return $"{registration.Branch} · +{ahead}/-{behind} from base · {dirtyText}{conflictText}{inspectionText} · lease {state}";
    }

    private static void AddUnmeasured(List<string> fields, string field, bool unmeasured)
    {
        if (unmeasured)
        {
            fields.Add(field);
        }
    }

    private static string BuildInspectionNote(IReadOnlyList<string> unmeasured)
        => "Git inspection was incomplete; "
           + string.Join(", ", unmeasured)
           + " are unknown rather than zero/clean. The worktree was preserved for manual review.";

    private static WorktreeStatusSnapshot UnprovenSnapshot(
        WorktreeRegistration registration,
        string reason,
        IReadOnlyList<string> unmeasured)
    {
        var note = reason.Trim() + " " + BuildInspectionNote(unmeasured);
        var updated = registration with
        {
            Dirty = true,
            HasConflicts = true,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        return new WorktreeStatusSnapshot(
            updated,
            string.Empty,
            updated.Branch,
            0,
            0,
            true,
            true,
            [],
            $"{updated.Branch} · inspection incomplete · state unknown · lease {updated.LeaseState.ToString().ToLowerInvariant()}",
            $"Worktree: {updated.WorktreePath}\nIntegration target: {updated.RepositoryRoot}\n{note}")
        {
            InspectionSucceeded = false,
            UnmeasuredFields = unmeasured,
            InspectionNote = note,
        };
    }

    private static bool IsInspectionFailure(Exception exception)
        => exception is TimeoutException
            or IOException
            or UnauthorizedAccessException
            or InvalidOperationException
            or System.ComponentModel.Win32Exception;

    private static string BuildManualResolutionPath(WorktreeRegistration registration, bool conflicts)
    {
        var action = conflicts
            ? "Conflict detected. Check git status in both paths; resolve/continue or abort the rebase in the worktree, or finish/abort the merge in the integration target."
            : "Review and commit there, then choose Checkout changes, Rebase, or Merge. Automatic push is never performed.";
        return $"Worktree: {registration.WorktreePath}\nIntegration target: {registration.RepositoryRoot}\n{action}";
    }

    private static WorktreeStatusSnapshot ArchivedSnapshot(WorktreeRegistration registration)
        => new(
            registration,
            string.Empty,
            registration.Branch,
            0,
            0,
            false,
            false,
            [],
            $"{registration.Branch} · archived · branch retained",
            $"Archived branch: {registration.Branch}\nIntegration target: {registration.RepositoryRoot}");

    private static WorktreeStatusSnapshot MissingSnapshot(WorktreeRegistration registration)
        => new(
            registration,
            string.Empty,
            registration.Branch,
            0,
            0,
            registration.Dirty,
            registration.HasConflicts,
            [],
            "Registered worktree directory is missing; cleanup is blocked pending human review.",
            $"Expected worktree: {registration.WorktreePath}\nIntegration target: {registration.RepositoryRoot}")
        {
            InspectionSucceeded = false,
            UnmeasuredFields = ["current-commit", "branch", "ahead", "behind", "dirty", "conflicts"],
            InspectionNote = "The registered worktree directory is missing, so its Git state is unknown. Cleanup remains blocked.",
        };

    private static WorktreeOperationResult Failure(
        string message,
        WorktreeStatusSnapshot? status,
        bool requiresManualResolution = false)
        => new(false, message, status, requiresManualResolution);

    private static WorktreeOperationResult? RequireCompleteInspection(
        string operation,
        WorktreeStatusSnapshot status)
        => status.InspectionSucceeded
            ? null
            : Failure(
                $"{operation} refused because Git could not prove the complete worktree state. "
                + (status.InspectionNote ?? "Inspect the preserved worktree manually."),
                status,
                requiresManualResolution: true);

    private static void TryDeleteOperationFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static void DeleteDirectoryOnlyWhenEmpty(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
            {
                Directory.Delete(path, recursive: false);
            }
        }
        catch
        {
        }
    }

    private sealed class WorktreeRegistry
    {
        public int Version { get; set; } = RegistryVersion;

        public List<WorktreeRegistration> Worktrees { get; set; } = [];
    }

    private sealed record RepositoryIdentity(
        string SourceRoot,
        string IntegrationRoot,
        string GitCommonDirectory,
        string BaseBranch,
        string Branch);

    private sealed record CommitCountProbe(int Count, bool Succeeded);

    private sealed record GitResult(int ExitCode, string Output, string Error);
}
