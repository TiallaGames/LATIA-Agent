namespace LLATIA.Agent.Kanban;

public sealed partial class KanbanService
{
    public async Task<KanbanTaskRecord?> TransitionTaskAsync(
        string? board,
        string taskId,
        KanbanTaskTransitionRequest transition,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transition);
        var normalizedTaskId = _paths.ValidateTaskId(taskId);
        var status = transition.Status?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!KanbanConstants.Statuses.Contains(status))
        {
            throw new ArgumentException(
                $"Status must be one of {string.Join(", ", KanbanConstants.Statuses)}.",
                nameof(transition));
        }

        if (status == "running")
        {
            throw new InvalidOperationException(
                "Running is dispatcher-owned; assign and move the task to ready instead.");
        }

        var reason = NormalizeOptionalText(transition.Reason, 100_000);
        if (status == "done")
        {
            var current = await GetTaskAsync(board, normalizedTaskId, cancellationToken)
                .ConfigureAwait(false);
            if (current?.Status == "done")
            {
                return current;
            }

            return await CompleteTaskAsync(
                board,
                normalizedTaskId,
                new KanbanCompletionRequest
                {
                    Summary = reason is null
                        ? "Completed from Workspace Board."
                        : reason,
                },
                cancellationToken).ConfigureAwait(false);
        }

        if (status == "archived")
        {
            _ = await ArchiveTaskAsync(board, normalizedTaskId, cancellationToken)
                .ConfigureAwait(false);
            return await GetTaskAsync(board, normalizedTaskId, cancellationToken)
                .ConfigureAwait(false);
        }

        if (status == "blocked" && reason is null)
        {
            throw new ArgumentException(
                "A concrete reason is required when blocking a task.",
                nameof(transition));
        }

        return await WriteAsync<KanbanTaskRecord?>(
            board,
            async (connection, transaction, ignoredBoard, token) =>
            {
                var current = await ReadTaskByIdAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    token).ConfigureAwait(false);
                if (current is null)
                {
                    return null;
                }

                if (current.Status == "running" || current.ClaimLock is not null)
                {
                    throw new InvalidOperationException(
                        "A running or claimed task must be stopped by its dispatcher before a manual transition.");
                }

                if (current.Status == "archived")
                {
                    throw new InvalidOperationException("Archived tasks cannot be reopened from the Board.");
                }

                if (current.Status == "done")
                {
                    throw new InvalidOperationException(
                        "Completed tasks may be archived, but cannot be reopened from the Board.");
                }

                var requestedStatus = status;
                if (requestedStatus == "ready"
                    && !await ParentsAreCompleteAsync(
                        connection,
                        transaction,
                        normalizedTaskId,
                        token).ConfigureAwait(false))
                {
                    requestedStatus = "todo";
                }

                if (current.Status == requestedStatus)
                {
                    return current;
                }

                await using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText =
                    "UPDATE tasks SET status=$status,block_kind=$block_kind,"
                    + "last_failure_error=NULL,consecutive_failures=0 "
                    + "WHERE id=$id AND status=$old_status AND claim_lock IS NULL;";
                AddParameter(update, "$status", requestedStatus);
                AddParameter(update, "$block_kind", requestedStatus == "blocked" ? "needs_input" : null);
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
                    "manual_transition",
                    new
                    {
                        from = current.Status,
                        to = requestedStatus,
                        requested = status,
                        reason,
                    },
                    token).ConfigureAwait(false);
                return await ReadTaskByIdAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    token).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

}
