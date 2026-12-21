using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using LLATIA.Agent.Subagents;

namespace LLATIA.Agent.Kanban;

public sealed record KanbanDispatcherOptions
{
    public string Board { get; init; } = KanbanConstants.DefaultBoard;

    public int MaximumConcurrentWorkers { get; init; } = 2;

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromMinutes(4);

    public TimeSpan ClaimTimeToLive { get; init; } = KanbanConstants.ClaimTimeToLive;

    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Board);
        if (MaximumConcurrentWorkers <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaximumConcurrentWorkers));
        }

        if (PollInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(PollInterval));
        }

        if (HeartbeatInterval <= TimeSpan.Zero || HeartbeatInterval >= ClaimTimeToLive)
        {
            throw new ArgumentOutOfRangeException(nameof(HeartbeatInterval));
        }

        if (ClaimTimeToLive <= TimeSpan.Zero || ClaimTimeToLive > TimeSpan.FromDays(1))
        {
            throw new ArgumentOutOfRangeException(nameof(ClaimTimeToLive));
        }
    }
}

public sealed record KanbanWorkerRequest(
    string Board,
    KanbanTaskDetails Details,
    KanbanClaimRecord Claim,
    KanbanWorkspaceRecord Workspace);

public sealed record KanbanWorkerResult(
    string Status,
    string? Summary = null,
    string? Error = null,
    string? ChildSessionId = null);

public sealed record KanbanDispatchCycleResult(
    bool IsLeader,
    IReadOnlyList<string> StartedTaskIds,
    int ActiveWorkers,
    KanbanRecoveryResult Recovery);

public interface IKanbanWorker
{
    Task<KanbanWorkerResult> RunAsync(
        KanbanWorkerRequest request,
        CancellationToken cancellationToken = default);
}

public interface IKanbanDispatcher : IAsyncDisposable
{
    bool IsLeader { get; }

    int ActiveWorkerCount { get; }

    Task StartAsync(CancellationToken cancellationToken = default);

    Task<KanbanDispatchCycleResult> DispatchOnceAsync(
        CancellationToken cancellationToken = default);

    Task WaitForIdleAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default);
}

public sealed class KanbanDispatcher : IKanbanDispatcher
{
    private readonly IKanbanService _kanban;
    private readonly IKanbanWorkspaceManager _workspaces;
    private readonly IKanbanWorker _worker;
    private readonly KanbanDispatcherOptions _options;
    private readonly string _claimOwner;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _cycleGate = new(1, 1);
    private readonly ConcurrentDictionary<string, Task> _active = new(StringComparer.Ordinal);
    private readonly object _startGate = new();
    private FileStream? _leadershipLease;
    private Task? _loop;
    private bool _disposed;

    public KanbanDispatcher(
        IKanbanService kanban,
        IKanbanWorkspaceManager workspaces,
        IKanbanWorker worker,
        KanbanDispatcherOptions? options = null,
        string? instanceId = null)
    {
        _kanban = kanban ?? throw new ArgumentNullException(nameof(kanban));
        _workspaces = workspaces ?? throw new ArgumentNullException(nameof(workspaces));
        _worker = worker ?? throw new ArgumentNullException(nameof(worker));
        _options = options ?? new KanbanDispatcherOptions();
        _options.Validate();
        _claimOwner = KanbanClaimOwner.CreateCurrent(instanceId);
    }

    public bool IsLeader => _leadershipLease is not null;

    public int ActiveWorkerCount => _active.Count;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_startGate)
        {
            _loop ??= Task.Run(RunLoopAsync, CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    public async Task<KanbanDispatchCycleResult> DispatchOnceAsync(
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _lifetime.Token);
        await _cycleGate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            if (!await TryAcquireLeadershipAsync(linked.Token).ConfigureAwait(false))
            {
                return new KanbanDispatchCycleResult(
                    false,
                    [],
                    _active.Count,
                    new KanbanRecoveryResult([], []));
            }

            var recovery = await _kanban.RecoverStaleClaimsAsync(
                _options.Board,
                linked.Token).ConfigureAwait(false);
            var capacity = _options.MaximumConcurrentWorkers - _active.Count;
            if (capacity <= 0)
            {
                return new KanbanDispatchCycleResult(true, [], _active.Count, recovery);
            }

            var candidates = await _kanban.ListTasksAsync(
                _options.Board,
                new KanbanTaskFilter
                {
                    Status = "ready",
                    Limit = Math.Max(capacity * 4, 16),
                    Sort = "priority",
                },
                linked.Token).ConfigureAwait(false);
            var started = new List<string>(capacity);
            foreach (var task in candidates)
            {
                if (started.Count >= capacity)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(task.Assignee)
                    || _active.ContainsKey(task.Id))
                {
                    continue;
                }

                var claim = await _kanban.ClaimTaskAsync(
                    _options.Board,
                    task.Id,
                    _claimOwner,
                    _options.ClaimTimeToLive,
                    linked.Token).ConfigureAwait(false);
                if (claim is null)
                {
                    continue;
                }

                try
                {
                    var workspace = await _workspaces.PrepareAsync(
                        _options.Board,
                        task.Id,
                        linked.Token).ConfigureAwait(false);
                    var details = await _kanban.GetTaskDetailsAsync(
                        _options.Board,
                        task.Id,
                        linked.Token).ConfigureAwait(false)
                        ?? throw new KanbanConcurrencyException(
                            $"Claimed Kanban task '{task.Id}' disappeared.");
                    if (!await _kanban.SetWorkerProcessAsync(
                            _options.Board,
                            task.Id,
                            claim.ClaimLock,
                            claim.RunId,
                            Environment.ProcessId,
                            linked.Token).ConfigureAwait(false))
                    {
                        await _kanban.ReleaseClaimAsync(
                            _options.Board,
                            task.Id,
                            claim.ClaimLock,
                            claim.RunId,
                            "worker_process_rejected",
                            CancellationToken.None).ConfigureAwait(false);
                        continue;
                    }

                    var request = new KanbanWorkerRequest(
                        _options.Board,
                        details,
                        claim,
                        workspace);
                    var workerTask = RunWorkerAsync(request);
                    if (!_active.TryAdd(task.Id, workerTask))
                    {
                        await _kanban.ReleaseClaimAsync(
                            _options.Board,
                            task.Id,
                            claim.ClaimLock,
                            claim.RunId,
                            "duplicate_dispatch",
                            CancellationToken.None).ConfigureAwait(false);
                        continue;
                    }

                    _ = workerTask.ContinueWith(
                        completedTask => _active.TryRemove(task.Id, out _),
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                    started.Add(task.Id);
                }
                catch (OperationCanceledException)
                {
                    await _kanban.ReleaseClaimAsync(
                        _options.Board,
                        task.Id,
                        claim.ClaimLock,
                        claim.RunId,
                        "dispatch_cancelled",
                        CancellationToken.None).ConfigureAwait(false);
                    throw;
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    await _kanban.RecordFailureAsync(
                        _options.Board,
                        task.Id,
                        claim.ClaimLock,
                        claim.RunId,
                        "spawn_failed",
                        SafeError(exception),
                        CancellationToken.None).ConfigureAwait(false);
                }
            }

            return new KanbanDispatchCycleResult(true, started, _active.Count, recovery);
        }
        finally
        {
            _cycleGate.Release();
        }
    }

    public async Task WaitForIdleAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        var stopwatch = Stopwatch.StartNew();
        while (_active.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (stopwatch.Elapsed >= timeout)
            {
                throw new TimeoutException("Kanban workers did not become idle before the timeout.");
            }

            var snapshot = _active.Values.ToArray();
            if (snapshot.Length == 0)
            {
                break;
            }

            await Task.WhenAny(
                Task.WhenAll(snapshot),
                Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken)).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _lifetime.CancelAsync().ConfigureAwait(false);
        Task? loop;
        lock (_startGate)
        {
            loop = _loop;
        }

        if (loop is not null)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        var workers = _active.Values.ToArray();
        if (workers.Length > 0)
        {
            try
            {
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        _leadershipLease?.Dispose();
        _leadershipLease = null;
        _cycleGate.Dispose();
        _lifetime.Dispose();
    }

    private async Task RunLoopAsync()
    {
        while (!_lifetime.IsCancellationRequested)
        {
            try
            {
                await DispatchOnceAsync(_lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                break;
            }
            catch
            {
            }

            try
            {
                await Task.Delay(_options.PollInterval, _lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task<bool> TryAcquireLeadershipAsync(CancellationToken cancellationToken)
    {
        if (_leadershipLease is not null)
        {
            return true;
        }

        var board = await _kanban.GetBoardAsync(_options.Board, cancellationToken)
            .ConfigureAwait(false);
        if (board is null)
        {
            await _kanban.InitializeBoardAsync(_options.Board, cancellationToken).ConfigureAwait(false);
            board = await _kanban.GetBoardAsync(_options.Board, cancellationToken)
                .ConfigureAwait(false);
        }

        if (board is null)
        {
            return false;
        }

        var lockPath = board.DatabasePath + ".dispatcher.lock";
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        try
        {
            _leadershipLease = new FileStream(
                lockPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 1,
                FileOptions.Asynchronous);
            return true;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task RunWorkerAsync(KanbanWorkerRequest request)
    {
        using var timeout = request.Details.Task.MaximumRuntimeSeconds is > 0 and var seconds
            ? new CancellationTokenSource(TimeSpan.FromSeconds(seconds))
            : null;
        using var run = timeout is null
            ? CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, timeout.Token);
        var leaseLost = 0;
        var heartbeat = HeartbeatAsync(request, run, () => Interlocked.Exchange(ref leaseLost, 1));
        KanbanWorkerResult? result = null;
        Exception? failure = null;
        try
        {
            result = await _worker.RunAsync(request, run.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            await run.CancelAsync().ConfigureAwait(false);
            try
            {
                await heartbeat.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        if (Volatile.Read(ref leaseLost) != 0)
        {
            return;
        }

        var current = await _kanban.GetTaskAsync(
            request.Board,
            request.Details.Task.Id,
            CancellationToken.None).ConfigureAwait(false);
        if (current?.Status is "done" or "archived")
        {
            await _workspaces.CleanupScratchAsync(
                request.Board,
                request.Details.Task.Id,
                CancellationToken.None).ConfigureAwait(false);
            return;
        }

        if (current?.Status is "blocked" or "triage" or "review")
        {
            return;
        }

        if (_lifetime.IsCancellationRequested
            || result?.Status == "interrupted" && timeout?.IsCancellationRequested != true)
        {
            await _kanban.ReleaseClaimAsync(
                request.Board,
                request.Details.Task.Id,
                request.Claim.ClaimLock,
                request.Claim.RunId,
                "interrupted",
                CancellationToken.None).ConfigureAwait(false);
            return;
        }

        var outcome = timeout?.IsCancellationRequested == true
            ? "timed_out"
            : result?.Status switch
            {
                "completed" => "protocol_violation",
                "rejected" => "spawn_failed",
                _ => "worker_failed",
            };
        var error = timeout?.IsCancellationRequested == true
            ? "Kanban worker exceeded its maximum runtime."
            : failure is not null
                ? SafeError(failure)
                : result?.Status == "completed"
                    ? "Worker returned without calling kanban_complete or kanban_block."
                    : result?.Error ?? "Kanban worker ended without a durable task transition.";
        await _kanban.RecordFailureAsync(
            request.Board,
            request.Details.Task.Id,
            request.Claim.ClaimLock,
            request.Claim.RunId,
            outcome,
            LLATIA.Trust.SecretRedactor.Redact(error),
            CancellationToken.None).ConfigureAwait(false);
    }

    private async Task HeartbeatAsync(
        KanbanWorkerRequest request,
        CancellationTokenSource run,
        Action onLeaseLost)
    {
        using var timer = new PeriodicTimer(_options.HeartbeatInterval);
        while (await timer.WaitForNextTickAsync(run.Token).ConfigureAwait(false))
        {
            var renewed = await _kanban.HeartbeatTaskAsync(
                request.Board,
                request.Details.Task.Id,
                request.Claim.ClaimLock,
                request.Claim.RunId,
                "dispatcher heartbeat",
                _options.ClaimTimeToLive,
                run.Token).ConfigureAwait(false);
            if (renewed)
            {
                continue;
            }

            onLeaseLost();
            await run.CancelAsync().ConfigureAwait(false);
            return;
        }
    }

    private static string SafeError(Exception exception)
        => $"{exception.GetType().Name}: "
           + LLATIA.Trust.SecretRedactor.Redact(exception.Message);
}

public sealed class SubagentKanbanWorker : IKanbanWorker
{
    private static readonly IReadOnlyList<string> WorkerToolsets =
    [
        "file", "terminal", "web", "skills", "todo",
        "kanban_show", "kanban_complete", "kanban_block", "kanban_heartbeat",
        "kanban_comment", "kanban_attach", "kanban_attach_url",
        "kanban_attachments", "kanban_create", "kanban_link",
    ];

    private readonly SubagentCoordinator _coordinator;

    public SubagentKanbanWorker(SubagentCoordinator coordinator)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
    }

    public async Task<KanbanWorkerResult> RunAsync(
        KanbanWorkerRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var task = request.Details.Task;
        var metadata = new JsonObject
        {
            ["_kanban_board"] = request.Board,
            ["_kanban_task"] = task.Id,
            ["_kanban_claim_lock"] = request.Claim.ClaimLock,
            ["_kanban_run_id"] = request.Claim.RunId,
        };
        var result = await _coordinator.RunAsync(
            new SubagentTaskRequest(BuildGoal(request), BuildContext(request), WorkerToolsets)
            {
                Name = task.Title,
                GoalSummary = $"Complete {task.Id}: {task.Title}",
                ProfileName = task.Assignee,
                WorkingDirectory = request.Workspace.Path,
                InternalSessionMetadata = metadata,
                Requirements = new SubagentResourceRequirements
                {
                    Capabilities = ["coding", "tool-use"],
                    DataLocality = SubagentDataLocality.PreferLocal,
                    DeadlineUtc = task.MaximumRuntimeSeconds is > 0 and var seconds
                        ? DateTimeOffset.UtcNow.AddSeconds(seconds)
                        : null,
                    Network = SubagentNetworkRequirement.Optional,
                    WriteScope = SubagentWriteScope.Workspace,
                    SideEffectPolicy = SubagentSideEffectPolicy.Unknown,
                    Priority = task.Priority,
                    PreferredModel = task.ModelOverride,
                    MaximumMigrations = 0,
                },
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return new KanbanWorkerResult(
            result.Status,
            result.Summary,
            result.Error,
            result.ChildSessionId);
    }

    private static string BuildGoal(KanbanWorkerRequest request)
    {
        var task = request.Details.Task;
        var builder = new StringBuilder();
        builder.Append("Complete Kanban task ").Append(task.Id).Append(": ").Append(task.Title);
        if (!string.IsNullOrWhiteSpace(task.Body))
        {
            builder.AppendLine().AppendLine().Append(task.Body.Trim());
        }

        builder.AppendLine().AppendLine()
            .Append("You own an active claim. Before ending, call kanban_complete with a concise result, ")
            .Append("or kanban_block with the concrete blocker. Use kanban_heartbeat during long work.");
        return builder.ToString();
    }

    private static string BuildContext(KanbanWorkerRequest request)
    {
        var builder = new StringBuilder();
        builder.Append("Board: ").AppendLine(request.Board)
            .Append("Workspace: ").AppendLine(request.Workspace.Path)
            .Append("Workspace kind: ").AppendLine(request.Workspace.Kind);
        if (request.Details.Parents.Count > 0)
        {
            builder.AppendLine("Dependencies:");
            foreach (var parent in request.Details.Parents.Take(20))
            {
                builder.Append("- ").Append(parent.Id).Append(" [")
                    .Append(parent.Status).Append("] ").AppendLine(parent.Title);
            }
        }

        if (request.Details.Comments.Count > 0)
        {
            builder.AppendLine("Recent comments:");
            foreach (var comment in request.Details.Comments.TakeLast(20))
            {
                builder.Append("- ").Append(comment.Author).Append(": ")
                    .AppendLine(comment.Body);
            }
        }

        if (request.Details.Attachments.Count > 0)
        {
            builder.AppendLine("Attachments:");
            foreach (var attachment in request.Details.Attachments.Take(50))
            {
                builder.Append("- ").Append(attachment.Id).Append(": ")
                    .Append(attachment.Filename).Append(" (")
                    .Append(attachment.Size).AppendLine(" bytes)");
            }
        }

        return builder.ToString();
    }
}
