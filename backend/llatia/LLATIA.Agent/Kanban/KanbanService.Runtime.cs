using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LLATIA.Agent.Kanban;

public sealed partial class KanbanService
{
    public Task<KanbanClaimRecord?> ClaimTaskAsync(
        string? board,
        string taskId,
        string claimLock,
        TimeSpan? timeToLive = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedTaskId = _paths.ValidateTaskId(taskId);
        var normalizedLock = NormalizeClaimLock(claimLock);
        var ttl = NormalizeClaimTimeToLive(timeToLive);
        return WriteAsync<KanbanClaimRecord?>(
            board,
            async (connection, transaction, ignoredBoard, token) =>
            {
                var now = _timeProvider.GetUtcNow();
                var current = await ReadTaskByIdAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    token).ConfigureAwait(false);
                if (current is null || current.Status != "ready" || current.ClaimLock is not null)
                {
                    return null;
                }

                if (!await ParentsAreCompleteAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    token).ConfigureAwait(false))
                {
                    await using var demote = connection.CreateCommand();
                    demote.Transaction = transaction;
                    demote.CommandText =
                        "UPDATE tasks SET status='todo' WHERE id=$id AND status='ready' "
                        + "AND claim_lock IS NULL;";
                    AddParameter(demote, "$id", normalizedTaskId);
                    if (await demote.ExecuteNonQueryAsync(token).ConfigureAwait(false) > 0)
                    {
                        await AppendEventAsync(
                            connection,
                            transaction,
                            normalizedTaskId,
                            "claim_rejected",
                            new { reason = "parents_not_done" },
                            token).ConfigureAwait(false);
                    }

                    return null;
                }

                if (current.CurrentRunId is { } leakedRun)
                {
                    await EndRunAsync(
                        connection,
                        transaction,
                        leakedRun,
                        "reclaimed",
                        "reclaimed",
                        "Invariant recovery before a new claim.",
                        metadata: null,
                        error: null,
                        now,
                        token).ConfigureAwait(false);
                }

                var expires = now + ttl;
                await using (var claim = connection.CreateCommand())
                {
                    claim.Transaction = transaction;
                    claim.CommandText =
                        "UPDATE tasks SET status='running', claim_lock=$lock, claim_expires=$expires, "
                        + "started_at=COALESCE(started_at,$now), last_heartbeat_at=$now, "
                        + "current_run_id=NULL WHERE id=$id AND status='ready' AND claim_lock IS NULL;";
                    AddParameter(claim, "$lock", normalizedLock);
                    AddParameter(claim, "$expires", expires.ToUnixTimeSeconds());
                    AddParameter(claim, "$now", now.ToUnixTimeSeconds());
                    AddParameter(claim, "$id", normalizedTaskId);
                    if (await claim.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
                    {
                        return null;
                    }
                }

                long runId;
                await using (var run = connection.CreateCommand())
                {
                    run.Transaction = transaction;
                    run.CommandText =
                        "INSERT INTO task_runs(task_id, profile, step_key, status, claim_lock, "
                        + "claim_expires, max_runtime_seconds, last_heartbeat_at, started_at) "
                        + "VALUES($task_id,$profile,$step_key,'running',$lock,$expires,"
                        + "$max_runtime,$now,$now); SELECT last_insert_rowid();";
                    AddParameter(run, "$task_id", normalizedTaskId);
                    AddParameter(run, "$profile", current.Assignee);
                    AddParameter(run, "$step_key", current.CurrentStepKey);
                    AddParameter(run, "$lock", normalizedLock);
                    AddParameter(run, "$expires", expires.ToUnixTimeSeconds());
                    AddParameter(run, "$max_runtime", current.MaximumRuntimeSeconds);
                    AddParameter(run, "$now", now.ToUnixTimeSeconds());
                    runId = Convert.ToInt64(
                        await run.ExecuteScalarAsync(token).ConfigureAwait(false),
                        CultureInfo.InvariantCulture);
                }

                await using (var bindRun = connection.CreateCommand())
                {
                    bindRun.Transaction = transaction;
                    bindRun.CommandText =
                        "UPDATE tasks SET current_run_id=$run_id WHERE id=$id "
                        + "AND claim_lock=$lock AND status='running';";
                    AddParameter(bindRun, "$run_id", runId);
                    AddParameter(bindRun, "$id", normalizedTaskId);
                    AddParameter(bindRun, "$lock", normalizedLock);
                    _ = await bindRun.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                await AppendEventAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    "claimed",
                    new
                    {
                        @lock = normalizedLock,
                        expires = expires.ToUnixTimeSeconds(),
                        run_id = runId,
                    },
                    token,
                    runId).ConfigureAwait(false);
                var claimed = (await ReadTaskByIdAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    token).ConfigureAwait(false))!;
                return new KanbanClaimRecord(claimed, runId, normalizedLock, expires);
            },
            cancellationToken);
    }

    public Task<bool> SetWorkerProcessAsync(
        string? board,
        string taskId,
        string claimLock,
        long runId,
        int processId,
        CancellationToken cancellationToken = default)
    {
        var normalizedTaskId = _paths.ValidateTaskId(taskId);
        var normalizedLock = NormalizeClaimLock(claimLock);
        if (runId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(runId));
        }

        if (processId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(processId));
        }

        return WriteAsync(
            board,
            async (connection, transaction, ignoredBoard, token) =>
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText =
                    "UPDATE tasks SET worker_pid=$pid WHERE id=$id AND status='running' "
                    + "AND claim_lock=$lock AND current_run_id=$run_id;";
                AddParameter(command, "$pid", processId);
                AddParameter(command, "$id", normalizedTaskId);
                AddParameter(command, "$lock", normalizedLock);
                AddParameter(command, "$run_id", runId);
                if (await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
                {
                    return false;
                }

                await using var run = connection.CreateCommand();
                run.Transaction = transaction;
                run.CommandText =
                    "UPDATE task_runs SET worker_pid=$pid WHERE id=$run_id AND task_id=$task_id "
                    + "AND claim_lock=$lock AND ended_at IS NULL;";
                AddParameter(run, "$pid", processId);
                AddParameter(run, "$run_id", runId);
                AddParameter(run, "$task_id", normalizedTaskId);
                AddParameter(run, "$lock", normalizedLock);
                _ = await run.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                await AppendEventAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    "spawned",
                    new { pid = processId },
                    token,
                    runId).ConfigureAwait(false);
                return true;
            },
            cancellationToken);
    }

    public Task<bool> HeartbeatTaskAsync(
        string? board,
        string taskId,
        string claimLock,
        long runId,
        string? note = null,
        TimeSpan? timeToLive = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedTaskId = _paths.ValidateTaskId(taskId);
        var normalizedLock = NormalizeClaimLock(claimLock);
        if (runId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(runId));
        }

        var ttl = NormalizeClaimTimeToLive(timeToLive);
        var normalizedNote = NormalizeOptionalText(note, 2_000);
        return WriteAsync(
            board,
            async (connection, transaction, ignoredBoard, token) =>
            {
                var now = _timeProvider.GetUtcNow();
                var expires = now + ttl;
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText =
                    "UPDATE tasks SET claim_expires=$expires,last_heartbeat_at=$now "
                    + "WHERE id=$id AND status='running' AND claim_lock=$lock "
                    + "AND current_run_id=$run_id;";
                AddParameter(command, "$expires", expires.ToUnixTimeSeconds());
                AddParameter(command, "$now", now.ToUnixTimeSeconds());
                AddParameter(command, "$id", normalizedTaskId);
                AddParameter(command, "$lock", normalizedLock);
                AddParameter(command, "$run_id", runId);
                if (await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
                {
                    return false;
                }

                await using var run = connection.CreateCommand();
                run.Transaction = transaction;
                run.CommandText =
                    "UPDATE task_runs SET claim_expires=$expires,last_heartbeat_at=$now "
                    + "WHERE id=$run_id AND task_id=$task_id AND claim_lock=$lock "
                    + "AND ended_at IS NULL;";
                AddParameter(run, "$expires", expires.ToUnixTimeSeconds());
                AddParameter(run, "$now", now.ToUnixTimeSeconds());
                AddParameter(run, "$run_id", runId);
                AddParameter(run, "$task_id", normalizedTaskId);
                AddParameter(run, "$lock", normalizedLock);
                _ = await run.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                await AppendEventAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    "heartbeat",
                    normalizedNote is null ? null : new { note = normalizedNote },
                    token,
                    runId).ConfigureAwait(false);
                return true;
            },
            cancellationToken);
    }

    public Task<KanbanTaskRecord?> CompleteTaskAsync(
        string? board,
        string taskId,
        KanbanCompletionRequest completion,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(completion);
        var normalizedTaskId = _paths.ValidateTaskId(taskId);
        var result = NormalizeOptionalText(completion.Result, 1_000_000);
        var summary = NormalizeOptionalText(completion.Summary, 1_000_000);
        var expectedLock = completion.ExpectedClaimLock is null
            ? null
            : NormalizeClaimLock(completion.ExpectedClaimLock);
        ValidateRunId(completion.ExpectedRunId);
        var metadataJson = completion.Metadata?.GetRawText();
        return WriteAsync<KanbanTaskRecord?>(
            board,
            async (connection, transaction, ignoredBoard, token) =>
            {
                var current = await ReadTaskByIdAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    token).ConfigureAwait(false);
                if (current is null
                    || current.Status is not ("running" or "ready" or "blocked" or "review")
                    || !LeaseMatches(current, expectedLock, completion.ExpectedRunId))
                {
                    return null;
                }

                var now = _timeProvider.GetUtcNow();
                await using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText =
                    "UPDATE tasks SET status='done',result=$result,completed_at=$now,"
                    + "claim_lock=NULL,claim_expires=NULL,worker_pid=NULL,last_heartbeat_at=NULL,"
                    + "current_run_id=NULL,consecutive_failures=0,last_failure_error=NULL,"
                    + "block_kind=NULL,block_recurrences=0 WHERE id=$id AND status=$status "
                    + "AND ($expected_lock IS NULL OR claim_lock=$expected_lock) "
                    + "AND ($expected_run IS NULL OR current_run_id=$expected_run);";
                AddParameter(update, "$result", result);
                AddParameter(update, "$now", now.ToUnixTimeSeconds());
                AddParameter(update, "$id", normalizedTaskId);
                AddParameter(update, "$status", current.Status);
                AddParameter(update, "$expected_lock", expectedLock);
                AddParameter(update, "$expected_run", completion.ExpectedRunId);
                if (await update.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
                {
                    return null;
                }

                var runId = current.CurrentRunId;
                if (runId is { } activeRun)
                {
                    await EndRunAsync(
                        connection,
                        transaction,
                        activeRun,
                        "done",
                        "completed",
                        summary ?? result,
                        metadataJson,
                        error: null,
                        now,
                        token).ConfigureAwait(false);
                }
                else if (summary is not null || result is not null || metadataJson is not null)
                {
                    runId = await InsertEndedRunAsync(
                        connection,
                        transaction,
                        normalizedTaskId,
                        current.Assignee,
                        current.CurrentStepKey,
                        "done",
                        "completed",
                        summary ?? result,
                        metadataJson,
                        error: null,
                        now,
                        token).ConfigureAwait(false);
                }

                await AppendEventAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    "completed",
                    new
                    {
                        result_len = result?.Length ?? 0,
                        summary = FirstLine(summary ?? result, 400),
                    },
                    token,
                    runId).ConfigureAwait(false);
                await RecomputeDirectChildrenAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    token).ConfigureAwait(false);
                return await ReadTaskByIdAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    token).ConfigureAwait(false);
            },
            cancellationToken);
    }

    public Task<KanbanTaskRecord?> BlockTaskAsync(
        string? board,
        string taskId,
        KanbanBlockRequest block,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(block);
        var normalizedTaskId = _paths.ValidateTaskId(taskId);
        var reason = NormalizeRequiredText(block.Reason, nameof(block.Reason), 100_000);
        var kind = NormalizeBlockKind(block.Kind);
        var expectedLock = block.ExpectedClaimLock is null
            ? null
            : NormalizeClaimLock(block.ExpectedClaimLock);
        ValidateRunId(block.ExpectedRunId);
        return WriteAsync<KanbanTaskRecord?>(
            board,
            async (connection, transaction, ignoredBoard, token) =>
            {
                var current = await ReadTaskByIdAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    token).ConfigureAwait(false);
                if (current is null
                    || current.Status is not ("running" or "ready")
                    || !LeaseMatches(current, expectedLock, block.ExpectedRunId))
                {
                    return null;
                }

                var recurrence = string.Equals(current.BlockKind, kind, StringComparison.Ordinal)
                    ? current.BlockRecurrences + 1
                    : 1;
                var status = kind == "dependency"
                    ? "todo"
                    : recurrence >= KanbanConstants.BlockRecurrenceLimit
                        ? "triage"
                        : "blocked";
                var now = _timeProvider.GetUtcNow();
                await using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText =
                    "UPDATE tasks SET status=$new_status,claim_lock=NULL,claim_expires=NULL,"
                    + "worker_pid=NULL,last_heartbeat_at=NULL,current_run_id=NULL,"
                    + "block_kind=$kind,block_recurrences=$recurrences "
                    + "WHERE id=$id AND status=$status "
                    + "AND ($expected_lock IS NULL OR claim_lock=$expected_lock) "
                    + "AND ($expected_run IS NULL OR current_run_id=$expected_run);";
                AddParameter(update, "$new_status", status);
                AddParameter(update, "$kind", kind);
                AddParameter(update, "$recurrences", recurrence);
                AddParameter(update, "$id", normalizedTaskId);
                AddParameter(update, "$status", current.Status);
                AddParameter(update, "$expected_lock", expectedLock);
                AddParameter(update, "$expected_run", block.ExpectedRunId);
                if (await update.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
                {
                    return null;
                }

                var runId = current.CurrentRunId;
                if (runId is { } activeRun)
                {
                    await EndRunAsync(
                        connection,
                        transaction,
                        activeRun,
                        "blocked",
                        "blocked",
                        reason,
                        metadata: null,
                        error: null,
                        now,
                        token).ConfigureAwait(false);
                }
                else
                {
                    runId = await InsertEndedRunAsync(
                        connection,
                        transaction,
                        normalizedTaskId,
                        current.Assignee,
                        current.CurrentStepKey,
                        "blocked",
                        "blocked",
                        reason,
                        metadata: null,
                        error: null,
                        now,
                        token).ConfigureAwait(false);
                }

                var eventKind = kind == "dependency"
                    ? "dependency_wait"
                    : status == "triage"
                        ? "block_loop_detected"
                        : "blocked";
                await AppendEventAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    eventKind,
                    new
                    {
                        reason,
                        kind,
                        recurrences = recurrence,
                        limit = KanbanConstants.BlockRecurrenceLimit,
                        status,
                    },
                    token,
                    runId).ConfigureAwait(false);
                return await ReadTaskByIdAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    token).ConfigureAwait(false);
            },
            cancellationToken);
    }

    public Task<KanbanTaskRecord?> UnblockTaskAsync(
        string? board,
        string taskId,
        CancellationToken cancellationToken = default)
    {
        var normalizedTaskId = _paths.ValidateTaskId(taskId);
        return WriteAsync<KanbanTaskRecord?>(
            board,
            async (connection, transaction, ignoredBoard, token) =>
            {
                var current = await ReadTaskByIdAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    token).ConfigureAwait(false);
                if (current is null || current.Status is not ("blocked" or "scheduled"))
                {
                    return null;
                }

                var now = _timeProvider.GetUtcNow();
                if (current.CurrentRunId is { } staleRun)
                {
                    await EndRunAsync(
                        connection,
                        transaction,
                        staleRun,
                        "reclaimed",
                        "reclaimed",
                        "Invariant recovery while unblocking task.",
                        metadata: null,
                        error: null,
                        now,
                        token).ConfigureAwait(false);
                }

                var status = await ParentsAreCompleteAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    token).ConfigureAwait(false)
                    ? "ready"
                    : "todo";
                await using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText =
                    "UPDATE tasks SET status=$new_status,current_run_id=NULL,claim_lock=NULL,"
                    + "claim_expires=NULL,worker_pid=NULL,last_heartbeat_at=NULL,"
                    + "consecutive_failures=0,last_failure_error=NULL "
                    + "WHERE id=$id AND status=$old_status;";
                AddParameter(update, "$new_status", status);
                AddParameter(update, "$id", normalizedTaskId);
                AddParameter(update, "$old_status", current.Status);
                if (await update.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
                {
                    return null;
                }

                await AppendEventAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    "unblocked",
                    status == "ready" ? null : new { status },
                    token).ConfigureAwait(false);
                return await ReadTaskByIdAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    token).ConfigureAwait(false);
            },
            cancellationToken);
    }

    public Task<KanbanFailureResult> RecordFailureAsync(
        string? board,
        string taskId,
        string claimLock,
        long runId,
        string outcome,
        string error,
        CancellationToken cancellationToken = default)
    {
        var normalizedTaskId = _paths.ValidateTaskId(taskId);
        var normalizedLock = NormalizeClaimLock(claimLock);
        if (runId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(runId));
        }

        var normalizedOutcome = NormalizeOutcome(outcome);
        var safeError = NormalizeRequiredText(
            LLATIA.Trust.SecretRedactor.Redact(error),
            nameof(error),
            500);
        return WriteAsync(
            board,
            async (connection, transaction, ignoredBoard, token) =>
            {
                var current = await ReadTaskByIdAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    token).ConfigureAwait(false);
                if (current is null
                    || current.Status != "running"
                    || !LeaseMatches(current, normalizedLock, runId))
                {
                    return new KanbanFailureResult(
                        false,
                        false,
                        current?.ConsecutiveFailures ?? 0,
                        current?.MaximumRetries ?? KanbanConstants.DefaultFailureLimit,
                        current?.Status ?? "missing");
                }

                var failures = checked(current.ConsecutiveFailures + 1);
                var effectiveLimit = Math.Max(
                    1,
                    current.MaximumRetries ?? KanbanConstants.DefaultFailureLimit);
                var blocked = failures >= effectiveLimit;
                var status = blocked ? "blocked" : "ready";
                var now = _timeProvider.GetUtcNow();
                await using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText =
                    "UPDATE tasks SET status=$status,claim_lock=NULL,claim_expires=NULL,"
                    + "worker_pid=NULL,last_heartbeat_at=NULL,current_run_id=NULL,"
                    + "consecutive_failures=$failures,last_failure_error=$error "
                    + "WHERE id=$id AND status='running' AND claim_lock=$lock "
                    + "AND current_run_id=$run_id;";
                AddParameter(update, "$status", status);
                AddParameter(update, "$failures", failures);
                AddParameter(update, "$error", safeError);
                AddParameter(update, "$id", normalizedTaskId);
                AddParameter(update, "$lock", normalizedLock);
                AddParameter(update, "$run_id", runId);
                if (await update.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
                {
                    return new KanbanFailureResult(
                        false,
                        false,
                        current.ConsecutiveFailures,
                        effectiveLimit,
                        current.Status);
                }

                await EndRunAsync(
                    connection,
                    transaction,
                    runId,
                    blocked ? "gave_up" : normalizedOutcome,
                    blocked ? "gave_up" : normalizedOutcome,
                    summary: null,
                    metadata: JsonSerializer.Serialize(new { failures, effective_limit = effectiveLimit }),
                    safeError,
                    now,
                    token).ConfigureAwait(false);
                await AppendEventAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    normalizedOutcome,
                    new { error = safeError, failures },
                    token,
                    runId).ConfigureAwait(false);
                if (blocked)
                {
                    await AppendEventAsync(
                        connection,
                        transaction,
                        normalizedTaskId,
                        "gave_up",
                        new
                        {
                            failures,
                            effective_limit = effectiveLimit,
                            limit_source = current.MaximumRetries is null ? "dispatcher" : "task",
                            error = safeError,
                            trigger_outcome = normalizedOutcome,
                        },
                        token,
                        runId).ConfigureAwait(false);
                }

                return new KanbanFailureResult(true, blocked, failures, effectiveLimit, status);
            },
            cancellationToken);
    }

    public Task<bool> ReleaseClaimAsync(
        string? board,
        string taskId,
        string claimLock,
        long runId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        var normalizedTaskId = _paths.ValidateTaskId(taskId);
        var normalizedLock = NormalizeClaimLock(claimLock);
        if (runId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(runId));
        }

        var safeReason = NormalizeRequiredText(
            LLATIA.Trust.SecretRedactor.Redact(reason),
            nameof(reason),
            500);
        return WriteAsync(
            board,
            async (connection, transaction, ignoredBoard, token) =>
            {
                var status = await ParentsAreCompleteAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    token).ConfigureAwait(false)
                    ? "ready"
                    : "todo";
                var now = _timeProvider.GetUtcNow();
                await using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText =
                    "UPDATE tasks SET status=$status,claim_lock=NULL,claim_expires=NULL,"
                    + "worker_pid=NULL,last_heartbeat_at=NULL,current_run_id=NULL "
                    + "WHERE id=$id AND status='running' AND claim_lock=$lock "
                    + "AND current_run_id=$run_id;";
                AddParameter(update, "$status", status);
                AddParameter(update, "$id", normalizedTaskId);
                AddParameter(update, "$lock", normalizedLock);
                AddParameter(update, "$run_id", runId);
                if (await update.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
                {
                    return false;
                }

                await EndRunAsync(
                    connection,
                    transaction,
                    runId,
                    "reclaimed",
                    "reclaimed",
                    safeReason,
                    metadata: null,
                    error: null,
                    now,
                    token).ConfigureAwait(false);
                await AppendEventAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    "reclaimed",
                    new { reason = safeReason, status },
                    token,
                    runId).ConfigureAwait(false);
                return true;
            },
            cancellationToken);
    }

    public Task<KanbanRecoveryResult> RecoverStaleClaimsAsync(
        string? board,
        CancellationToken cancellationToken = default)
    {
        return WriteAsync(
            board,
            async (connection, transaction, ignoredBoard, token) =>
            {
                var now = _timeProvider.GetUtcNow();
                var candidates = new List<KanbanTaskRecord>();
                await using (var command = connection.CreateCommand())
                {
                    command.Transaction = transaction;
                    command.CommandText =
                        "SELECT * FROM tasks WHERE status='running' AND claim_lock IS NOT NULL "
                        + "AND claim_expires IS NOT NULL AND claim_expires<=$now "
                        + "ORDER BY claim_expires,id;";
                    AddParameter(command, "$now", now.ToUnixTimeSeconds());
                    await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                    while (await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        candidates.Add(ReadTask(reader));
                    }
                }

                var reclaimed = new List<string>();
                var deferred = new List<string>();
                foreach (var task in candidates)
                {
                    if (task.ClaimLock is null
                        || task.ClaimExpires is null
                        || task.CurrentRunId is null)
                    {
                        continue;
                    }

                    var lastActivity = task.LastHeartbeatAt ?? task.StartedAt ?? task.ClaimExpires.Value;
                    var heartbeatStale = now - lastActivity > KanbanConstants.HeartbeatMaximumStale;
                    if (KanbanClaimOwner.IsAlive(task.ClaimLock) && !heartbeatStale)
                    {
                        var grace = now + KanbanConstants.ReclaimGrace;
                        await using var extend = connection.CreateCommand();
                        extend.Transaction = transaction;
                        extend.CommandText =
                            "UPDATE tasks SET claim_expires=$grace WHERE id=$id AND status='running' "
                            + "AND claim_lock=$lock AND current_run_id=$run_id "
                            + "AND claim_expires<=$now;";
                        AddParameter(extend, "$grace", grace.ToUnixTimeSeconds());
                        AddParameter(extend, "$id", task.Id);
                        AddParameter(extend, "$lock", task.ClaimLock);
                        AddParameter(extend, "$run_id", task.CurrentRunId);
                        AddParameter(extend, "$now", now.ToUnixTimeSeconds());
                        if (await extend.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
                        {
                            continue;
                        }

                        await using var extendRun = connection.CreateCommand();
                        extendRun.Transaction = transaction;
                        extendRun.CommandText =
                            "UPDATE task_runs SET claim_expires=$grace WHERE id=$run_id "
                            + "AND claim_lock=$lock AND ended_at IS NULL;";
                        AddParameter(extendRun, "$grace", grace.ToUnixTimeSeconds());
                        AddParameter(extendRun, "$run_id", task.CurrentRunId);
                        AddParameter(extendRun, "$lock", task.ClaimLock);
                        _ = await extendRun.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                        await AppendEventAsync(
                            connection,
                            transaction,
                            task.Id,
                            "reclaim_deferred",
                            new
                            {
                                reason = "owner_alive",
                                claim_expires_now = grace.ToUnixTimeSeconds(),
                            },
                            token,
                            task.CurrentRunId).ConfigureAwait(false);
                        deferred.Add(task.Id);
                        continue;
                    }

                    var status = await ParentsAreCompleteAsync(
                        connection,
                        transaction,
                        task.Id,
                        token).ConfigureAwait(false)
                        ? "ready"
                        : "todo";
                    await using var release = connection.CreateCommand();
                    release.Transaction = transaction;
                    release.CommandText =
                        "UPDATE tasks SET status=$status,claim_lock=NULL,claim_expires=NULL,"
                        + "worker_pid=NULL,last_heartbeat_at=NULL,current_run_id=NULL "
                        + "WHERE id=$id AND status='running' AND claim_lock=$lock "
                        + "AND current_run_id=$run_id AND claim_expires<=$now;";
                    AddParameter(release, "$status", status);
                    AddParameter(release, "$id", task.Id);
                    AddParameter(release, "$lock", task.ClaimLock);
                    AddParameter(release, "$run_id", task.CurrentRunId);
                    AddParameter(release, "$now", now.ToUnixTimeSeconds());
                    if (await release.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
                    {
                        continue;
                    }

                    await EndRunAsync(
                        connection,
                        transaction,
                        task.CurrentRunId.Value,
                        "reclaimed",
                        "reclaimed",
                        summary: null,
                        metadata: JsonSerializer.Serialize(new
                        {
                            heartbeat_stale = heartbeatStale,
                            owner_alive = KanbanClaimOwner.IsAlive(task.ClaimLock),
                        }),
                        error: "Expired claim was reclaimed.",
                        now,
                        token).ConfigureAwait(false);
                    await AppendEventAsync(
                        connection,
                        transaction,
                        task.Id,
                        "reclaimed",
                        new
                        {
                            stale_lock = task.ClaimLock,
                            heartbeat_stale = heartbeatStale,
                            status,
                        },
                        token,
                        task.CurrentRunId).ConfigureAwait(false);
                    reclaimed.Add(task.Id);
                }

                return new KanbanRecoveryResult(reclaimed, deferred);
            },
            cancellationToken);
    }

    public Task<KanbanTaskRecord?> SetTaskWorkspaceAsync(
        string? board,
        string taskId,
        string workspacePath,
        string? branchName = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedTaskId = _paths.ValidateTaskId(taskId);
        var path = NormalizeWorkspacePath(workspacePath)
            ?? throw new ArgumentException("Workspace path is required.", nameof(workspacePath));
        var branch = NormalizeOptionalText(branchName, 500);
        return WriteAsync<KanbanTaskRecord?>(
            board,
            async (connection, transaction, ignoredBoard, token) =>
            {
                await using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText =
                    "UPDATE tasks SET workspace_path=$path,branch_name=COALESCE($branch,branch_name) "
                    + "WHERE id=$id;";
                AddParameter(update, "$path", path);
                AddParameter(update, "$branch", branch);
                AddParameter(update, "$id", normalizedTaskId);
                if (await update.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
                {
                    return null;
                }

                await AppendEventAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    "workspace_resolved",
                    new { path, branch_name = branch },
                    token).ConfigureAwait(false);
                return await ReadTaskByIdAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    token).ConfigureAwait(false);
            },
            cancellationToken);
    }

    private static async Task<bool> ParentsAreCompleteAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string taskId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "SELECT 1 FROM task_links links JOIN tasks parents ON parents.id=links.parent_id "
            + "WHERE links.child_id=$id AND parents.status NOT IN ('done','archived') LIMIT 1;";
        AddParameter(command, "$id", taskId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null;
    }

    private static async Task EndRunAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long runId,
        string status,
        string outcome,
        string? summary,
        string? metadata,
        string? error,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "UPDATE task_runs SET status=$status,outcome=$outcome,summary=COALESCE($summary,summary),"
            + "metadata=COALESCE($metadata,metadata),error=COALESCE($error,error),ended_at=$ended_at,"
            + "claim_lock=NULL,claim_expires=NULL,worker_pid=NULL WHERE id=$id AND ended_at IS NULL;";
        AddParameter(command, "$status", status);
        AddParameter(command, "$outcome", outcome);
        AddParameter(command, "$summary", summary);
        AddParameter(command, "$metadata", metadata);
        AddParameter(command, "$error", error);
        AddParameter(command, "$ended_at", now.ToUnixTimeSeconds());
        AddParameter(command, "$id", runId);
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<long> InsertEndedRunAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string taskId,
        string? profile,
        string? stepKey,
        string status,
        string outcome,
        string? summary,
        string? metadata,
        string? error,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "INSERT INTO task_runs(task_id,profile,step_key,status,started_at,ended_at,"
            + "outcome,summary,metadata,error) VALUES($task_id,$profile,$step_key,$status,$now,"
            + "$now,$outcome,$summary,$metadata,$error); SELECT last_insert_rowid();";
        AddParameter(command, "$task_id", taskId);
        AddParameter(command, "$profile", profile);
        AddParameter(command, "$step_key", stepKey);
        AddParameter(command, "$status", status);
        AddParameter(command, "$now", now.ToUnixTimeSeconds());
        AddParameter(command, "$outcome", outcome);
        AddParameter(command, "$summary", summary);
        AddParameter(command, "$metadata", metadata);
        AddParameter(command, "$error", error);
        return Convert.ToInt64(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture);
    }

    private static bool LeaseMatches(
        KanbanTaskRecord task,
        string? expectedClaimLock,
        long? expectedRunId)
        => (expectedClaimLock is null
                || string.Equals(task.ClaimLock, expectedClaimLock, StringComparison.Ordinal))
            && (expectedRunId is null || task.CurrentRunId == expectedRunId);

    private static string NormalizeClaimLock(string claimLock)
        => NormalizeRequiredText(claimLock, nameof(claimLock), 500);

    private static TimeSpan NormalizeClaimTimeToLive(TimeSpan? timeToLive)
    {
        var value = timeToLive ?? KanbanConstants.ClaimTimeToLive;
        if (value <= TimeSpan.Zero || value > TimeSpan.FromDays(1))
        {
            throw new ArgumentOutOfRangeException(
                nameof(timeToLive),
                "Claim TTL must be positive and no longer than one day.");
        }

        return value;
    }

    private static void ValidateRunId(long? runId)
    {
        if (runId is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(runId));
        }
    }

    private static string? NormalizeBlockKind(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
        {
            return null;
        }

        var normalized = kind.Trim().ToLowerInvariant();
        if (!KanbanConstants.BlockKinds.Contains(normalized))
        {
            throw new ArgumentException(
                $"Block kind must be one of {string.Join(", ", KanbanConstants.BlockKinds)}.",
                nameof(kind));
        }

        return normalized;
    }

    private static string NormalizeOutcome(string outcome)
    {
        var normalized = NormalizeRequiredText(outcome, nameof(outcome), 64)
            .ToLowerInvariant();
        if (normalized.Any(character => character is not (>= 'a' and <= 'z' or '_')))
        {
            throw new ArgumentException(
                "Failure outcome may contain only lowercase letters and underscores.",
                nameof(outcome));
        }

        return normalized;
    }

    private static string? FirstLine(string? value, int maximumCharacters)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var line = value.Trim().Split(['\r', '\n'], 2)[0];
        return line[..Math.Min(line.Length, maximumCharacters)];
    }
}
