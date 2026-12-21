using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using LLATIA.Agent.Config;
using Microsoft.Data.Sqlite;

namespace LLATIA.Agent.Kanban;

public sealed partial class KanbanService
{
    private static readonly IReadOnlyDictionary<string, string> TaskSortOrders =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["created"] = "created_at ASC, id ASC",
            ["created-desc"] = "created_at DESC, id DESC",
            ["priority"] = "priority DESC, created_at ASC, id ASC",
            ["priority-desc"] = "priority ASC, created_at ASC, id ASC",
            ["status"] = "status ASC, created_at ASC, id ASC",
            ["assignee"] = "assignee ASC, created_at ASC, id ASC",
            ["title"] = "title COLLATE NOCASE ASC, id ASC",
            ["updated"] = "started_at DESC NULLS LAST, created_at DESC, id DESC",
        };

    public async Task<KanbanTaskRecord> CreateTaskAsync(
        string? board,
        KanbanTaskCreate create,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(create);
        var title = NormalizeRequiredText(create.Title, nameof(create.Title), 500);
        var workspaceKind = NormalizeWorkspaceKind(create.WorkspaceKind);
        var branchName = NormalizeOptionalText(create.BranchName, 500);
        if (branchName is not null && workspaceKind != "worktree")
        {
            throw new ArgumentException(
                "BranchName is only valid for worktree workspaces.",
                nameof(create));
        }

        ValidateNonNegative(create.MaximumRuntimeSeconds, nameof(create.MaximumRuntimeSeconds));
        ValidateNonNegative(create.MaximumRetries, nameof(create.MaximumRetries));
        ValidatePositive(create.GoalMaximumTurns, nameof(create.GoalMaximumTurns));

        var slug = await ResolveBoardAsync(board, cancellationToken).ConfigureAwait(false);
        var metadata = await ReadBoardMetadataAsync(slug, cancellationToken).ConfigureAwait(false);
        var workspacePath = NormalizeWorkspacePath(
            create.WorkspacePath
                ?? (workspaceKind is "dir" or "worktree" ? metadata.DefaultWorkdir : null));
        var parents = create.ParentIds
            .Select(_paths.ValidateTaskId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var assignee = NormalizeAssignee(create.Assignee);
        var skills = NormalizeSkills(create.Skills);
        var skillsJson = skills is null ? null : JsonSerializer.Serialize(skills);
        var idempotencyKey = NormalizeOptionalText(create.IdempotencyKey, 500);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        return await WriteAsync(
            slug,
            async (connection, transaction, ignoredBoard, token) =>
            {
                if (idempotencyKey is not null)
                {
                    await using var existing = connection.CreateCommand();
                    existing.Transaction = transaction;
                    existing.CommandText =
                        "SELECT * FROM tasks WHERE idempotency_key=$key "
                        + "AND status!='archived' ORDER BY created_at DESC, id DESC LIMIT 1;";
                    AddParameter(existing, "$key", idempotencyKey);
                    await using var reader = await existing.ExecuteReaderAsync(token).ConfigureAwait(false);
                    if (await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        return ReadTask(reader);
                    }
                }

                var parentStatuses = await ReadParentStatusesAsync(
                    connection,
                    transaction,
                    parents,
                    token).ConfigureAwait(false);
                var missingParents = parents.Where(parent => !parentStatuses.ContainsKey(parent)).ToArray();
                if (missingParents.Length > 0)
                {
                    throw new ArgumentException(
                        $"Unknown parent task(s): {string.Join(", ", missingParents)}.",
                        nameof(create));
                }

                var status = create.InitiallyBlocked
                    ? "blocked"
                    : create.Triage
                        ? "triage"
                        : parentStatuses.Values.Any(value => value is not ("done" or "archived"))
                            ? "todo"
                            : "ready";
                var taskId = await CreateUniqueTaskIdAsync(
                    connection,
                    transaction,
                    token).ConfigureAwait(false);

                await using (var command = connection.CreateCommand())
                {
                    command.Transaction = transaction;
                    command.CommandText =
                        """
                        INSERT INTO tasks (
                            id, title, body, assignee, status, priority,
                            created_by, created_at, workspace_kind, workspace_path,
                            branch_name, project_id, tenant, idempotency_key,
                            max_runtime_seconds, skills, model_override, max_retries,
                            goal_mode, goal_max_turns, session_id, block_kind
                        ) VALUES (
                            $id, $title, $body, $assignee, $status, $priority,
                            $created_by, $created_at, $workspace_kind, $workspace_path,
                            $branch_name, $project_id, $tenant, $idempotency_key,
                            $max_runtime_seconds, $skills, $model_override, $max_retries,
                            $goal_mode, $goal_max_turns, $session_id, $block_kind
                        );
                        """;
                    AddParameter(command, "$id", taskId);
                    AddParameter(command, "$title", title);
                    AddParameter(command, "$body", NormalizeOptionalText(create.Body, 1_000_000));
                    AddParameter(command, "$assignee", assignee);
                    AddParameter(command, "$status", status);
                    AddParameter(command, "$priority", create.Priority);
                    AddParameter(command, "$created_by", NormalizeOptionalText(create.CreatedBy, 200));
                    AddParameter(command, "$created_at", now);
                    AddParameter(command, "$workspace_kind", workspaceKind);
                    AddParameter(command, "$workspace_path", workspacePath);
                    AddParameter(command, "$branch_name", branchName);
                    AddParameter(command, "$project_id", NormalizeOptionalText(create.ProjectId, 200));
                    AddParameter(command, "$tenant", NormalizeOptionalText(create.Tenant, 200));
                    AddParameter(command, "$idempotency_key", idempotencyKey);
                    AddParameter(command, "$max_runtime_seconds", create.MaximumRuntimeSeconds);
                    AddParameter(command, "$skills", skillsJson);
                    AddParameter(command, "$model_override", NormalizeOptionalText(create.ModelOverride, 200));
                    AddParameter(command, "$max_retries", create.MaximumRetries);
                    AddParameter(command, "$goal_mode", create.GoalMode ? 1 : 0);
                    AddParameter(command, "$goal_max_turns", create.GoalMaximumTurns);
                    AddParameter(command, "$session_id", NormalizeOptionalText(create.SessionId, 500));
                    AddParameter(command, "$block_kind", create.InitiallyBlocked ? "needs_input" : null);
                    _ = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                foreach (var parentId in parents)
                {
                    await using var link = connection.CreateCommand();
                    link.Transaction = transaction;
                    link.CommandText =
                        "INSERT OR IGNORE INTO task_links(parent_id, child_id) VALUES($parent, $child);";
                    AddParameter(link, "$parent", parentId);
                    AddParameter(link, "$child", taskId);
                    _ = await link.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                await AppendEventAsync(
                    connection,
                    transaction,
                    taskId,
                    "created",
                    new
                    {
                        assignee,
                        status,
                        parents,
                        tenant = NormalizeOptionalText(create.Tenant, 200),
                        branch_name = branchName,
                        skills,
                        goal_mode = create.GoalMode ? true : (bool?)null,
                    },
                    token).ConfigureAwait(false);

                return (await ReadTaskByIdAsync(connection, transaction, taskId, token)
                    .ConfigureAwait(false))!;
            },
            cancellationToken).ConfigureAwait(false);
    }

    public Task<KanbanTaskRecord?> GetTaskAsync(
        string? board,
        string taskId,
        CancellationToken cancellationToken = default)
    {
        var normalizedTaskId = _paths.ValidateTaskId(taskId);
        return ReadAsync(
            board,
            (connection, _, token) => ReadTaskByIdAsync(
                connection,
                transaction: null,
                normalizedTaskId,
                token),
            cancellationToken);
    }

    public Task<KanbanTaskDetails?> GetTaskDetailsAsync(
        string? board,
        string taskId,
        CancellationToken cancellationToken = default)
    {
        var normalizedTaskId = _paths.ValidateTaskId(taskId);
        return ReadAsync<KanbanTaskDetails?>(
            board,
            async (connection, _, token) =>
            {
                var task = await ReadTaskByIdAsync(
                    connection,
                    transaction: null,
                    normalizedTaskId,
                    token).ConfigureAwait(false);
                if (task is null)
                {
                    return null;
                }

                var parents = await ReadRelatedTasksAsync(
                    connection,
                    normalizedTaskId,
                    parentDirection: true,
                    token).ConfigureAwait(false);
                var children = await ReadRelatedTasksAsync(
                    connection,
                    normalizedTaskId,
                    parentDirection: false,
                    token).ConfigureAwait(false);
                var comments = await ReadCommentsAsync(connection, normalizedTaskId, token)
                    .ConfigureAwait(false);
                var events = await ReadEventsAsync(connection, normalizedTaskId, 500, token)
                    .ConfigureAwait(false);
                var runs = await ReadRunsAsync(connection, normalizedTaskId, 100, token)
                    .ConfigureAwait(false);
                var attachments = await ReadAttachmentsAsync(connection, normalizedTaskId, token)
                    .ConfigureAwait(false);
                return new KanbanTaskDetails(
                    task,
                    parents,
                    children,
                    comments,
                    events,
                    runs,
                    attachments);
            },
            cancellationToken);
    }

    public Task<IReadOnlyList<KanbanTaskRecord>> ListTasksAsync(
        string? board,
        KanbanTaskFilter? filter = null,
        CancellationToken cancellationToken = default)
    {
        filter ??= new KanbanTaskFilter();
        if (filter.Status is not null && !KanbanConstants.Statuses.Contains(filter.Status))
        {
            throw new ArgumentException(
                $"Status must be one of {string.Join(", ", KanbanConstants.Statuses)}.",
                nameof(filter));
        }

        var sort = filter.Sort.Trim().ToLowerInvariant();
        if (!TaskSortOrders.TryGetValue(sort, out var orderBy))
        {
            throw new ArgumentException(
                $"Sort must be one of {string.Join(", ", TaskSortOrders.Keys)}.",
                nameof(filter));
        }

        if (filter.Limit is <= 0 or > 5_000)
        {
            throw new ArgumentOutOfRangeException(
                nameof(filter),
                "Task list limit must be between 1 and 5000.");
        }

        return ReadAsync<IReadOnlyList<KanbanTaskRecord>>(
            board,
            async (connection, _, token) =>
            {
                await using var command = connection.CreateCommand();
                var clauses = new List<string> { "1=1" };
                if (filter.Assignee is not null)
                {
                    clauses.Add("assignee=$assignee");
                    AddParameter(command, "$assignee", NormalizeAssignee(filter.Assignee));
                }

                if (filter.Status is not null)
                {
                    clauses.Add("status=$status");
                    AddParameter(command, "$status", filter.Status);
                }

                AddOptionalFilter(command, clauses, "tenant", "$tenant", filter.Tenant);
                AddOptionalFilter(command, clauses, "session_id", "$session_id", filter.SessionId);
                AddOptionalFilter(
                    command,
                    clauses,
                    "workflow_template_id",
                    "$workflow_template_id",
                    filter.WorkflowTemplateId);
                AddOptionalFilter(
                    command,
                    clauses,
                    "current_step_key",
                    "$current_step_key",
                    filter.CurrentStepKey);
                if (!filter.IncludeArchived && filter.Status != "archived")
                {
                    clauses.Add("status!='archived'");
                }

                command.CommandText = $"SELECT * FROM tasks WHERE {string.Join(" AND ", clauses)} ORDER BY {orderBy}";
                if (filter.Limit is { } limit)
                {
                    command.CommandText += " LIMIT $limit";
                    AddParameter(command, "$limit", limit);
                }

                command.CommandText += ";";
                return await ReadTaskListAsync(command, token).ConfigureAwait(false);
            },
            cancellationToken);
    }

    public async Task<KanbanTaskRecord?> EditTaskAsync(
        string? board,
        string taskId,
        KanbanTaskEdit edit,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(edit);
        var normalizedTaskId = _paths.ValidateTaskId(taskId);
        var title = NormalizeRequiredText(edit.Title, nameof(edit.Title), 500);
        var workspaceKind = NormalizeWorkspaceKind(edit.WorkspaceKind);
        var branchName = NormalizeOptionalText(edit.BranchName, 500);
        if (branchName is not null && workspaceKind != "worktree")
        {
            throw new ArgumentException(
                "BranchName is only valid for worktree workspaces.",
                nameof(edit));
        }

        ValidateNonNegative(edit.MaximumRuntimeSeconds, nameof(edit.MaximumRuntimeSeconds));
        ValidateNonNegative(edit.MaximumRetries, nameof(edit.MaximumRetries));
        ValidatePositive(edit.GoalMaximumTurns, nameof(edit.GoalMaximumTurns));

        var slug = await ResolveBoardAsync(board, cancellationToken).ConfigureAwait(false);
        var metadata = await ReadBoardMetadataAsync(slug, cancellationToken).ConfigureAwait(false);
        var workspacePath = NormalizeWorkspacePath(
            edit.WorkspacePath
                ?? (workspaceKind is "dir" or "worktree" ? metadata.DefaultWorkdir : null));
        var assignee = NormalizeAssignee(edit.Assignee);
        var skills = NormalizeSkills(edit.Skills);
        var skillsJson = skills is null ? null : JsonSerializer.Serialize(skills);

        return await WriteAsync<KanbanTaskRecord?>(
            slug,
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

                if (current.Status == "running"
                    && current.ClaimLock is not null
                    && !string.Equals(current.Assignee, assignee, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Cannot reassign {normalizedTaskId} while its worker owns the claim.");
                }

                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText =
                    """
                    UPDATE tasks SET
                        title=$title,
                        body=$body,
                        assignee=$assignee,
                        priority=$priority,
                        workspace_kind=$workspace_kind,
                        workspace_path=$workspace_path,
                        branch_name=$branch_name,
                        project_id=$project_id,
                        tenant=$tenant,
                        max_runtime_seconds=$max_runtime_seconds,
                        skills=$skills,
                        model_override=$model_override,
                        max_retries=$max_retries,
                        goal_mode=$goal_mode,
                        goal_max_turns=$goal_max_turns
                    WHERE id=$id;
                    """;
                AddParameter(command, "$title", title);
                AddParameter(command, "$body", NormalizeOptionalText(edit.Body, 1_000_000));
                AddParameter(command, "$assignee", assignee);
                AddParameter(command, "$priority", edit.Priority);
                AddParameter(command, "$workspace_kind", workspaceKind);
                AddParameter(command, "$workspace_path", workspacePath);
                AddParameter(command, "$branch_name", branchName);
                AddParameter(command, "$project_id", NormalizeOptionalText(edit.ProjectId, 200));
                AddParameter(command, "$tenant", NormalizeOptionalText(edit.Tenant, 200));
                AddParameter(command, "$max_runtime_seconds", edit.MaximumRuntimeSeconds);
                AddParameter(command, "$skills", skillsJson);
                AddParameter(command, "$model_override", NormalizeOptionalText(edit.ModelOverride, 200));
                AddParameter(command, "$max_retries", edit.MaximumRetries);
                AddParameter(command, "$goal_mode", edit.GoalMode ? 1 : 0);
                AddParameter(command, "$goal_max_turns", edit.GoalMaximumTurns);
                AddParameter(command, "$id", normalizedTaskId);
                _ = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);

                await AppendEventAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    "edited",
                    new { assignee, priority = edit.Priority, workspace_kind = workspaceKind },
                    token).ConfigureAwait(false);
                return await ReadTaskByIdAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    token).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> ArchiveTaskAsync(
        string? board,
        string taskId,
        CancellationToken cancellationToken = default)
    {
        var normalizedTaskId = _paths.ValidateTaskId(taskId);
        return WriteAsync(
            board,
            async (connection, transaction, ignoredBoard, token) =>
            {
                var current = await ReadTaskByIdAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    token).ConfigureAwait(false);
                if (current is null || current.Status == "archived")
                {
                    return false;
                }

                if (current.Status == "running" || current.ClaimLock is not null)
                {
                    throw new InvalidOperationException(
                        "A running or claimed task must be stopped before it can be archived.");
                }

                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText =
                    "UPDATE tasks SET status='archived', claim_lock=NULL, claim_expires=NULL, "
                    + "worker_pid=NULL WHERE id=$id;";
                AddParameter(command, "$id", normalizedTaskId);
                _ = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                await AppendEventAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    "archived",
                    payload: null,
                    token).ConfigureAwait(false);
                await RecomputeDirectChildrenAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    token).ConfigureAwait(false);
                return true;
            },
            cancellationToken);
    }

    public async Task<bool> DeleteArchivedTaskAsync(
        string? board,
        string taskId,
        CancellationToken cancellationToken = default)
    {
        var normalizedTaskId = _paths.ValidateTaskId(taskId);
        var result = await WriteAsync(
            board,
            async (connection, transaction, slug, token) =>
            {
                var current = await ReadTaskByIdAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    token).ConfigureAwait(false);
                if (current?.Status != "archived")
                {
                    return (Deleted: false, Board: slug, Attachments: Array.Empty<KanbanAttachmentRecord>());
                }

                var attachments = await ReadAttachmentsAsync(
                    connection,
                    normalizedTaskId,
                    token,
                    transaction).ConfigureAwait(false);
                var children = new List<string>();
                await using (var readChildren = connection.CreateCommand())
                {
                    readChildren.Transaction = transaction;
                    readChildren.CommandText =
                        "SELECT child_id FROM task_links WHERE parent_id=$id;";
                    AddParameter(readChildren, "$id", normalizedTaskId);
                    await using var reader = await readChildren.ExecuteReaderAsync(token)
                        .ConfigureAwait(false);
                    while (await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        children.Add(reader.GetString(0));
                    }
                }

                foreach (var table in new[]
                {
                    "task_links",
                    "task_comments",
                    "task_events",
                    "task_runs",
                    "task_attachments",
                    "kanban_notify_subs",
                })
                {
                    await using var delete = connection.CreateCommand();
                    delete.Transaction = transaction;
                    if (table == "task_links")
                    {
                        delete.CommandText =
                            "DELETE FROM task_links WHERE parent_id=$id OR child_id=$id;";
                    }
                    else
                    {
                        delete.CommandText = $"DELETE FROM {table} WHERE task_id=$id;";
                    }

                    AddParameter(delete, "$id", normalizedTaskId);
                    _ = await delete.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                await using (var deleteTask = connection.CreateCommand())
                {
                    deleteTask.Transaction = transaction;
                    deleteTask.CommandText = "DELETE FROM tasks WHERE id=$id;";
                    AddParameter(deleteTask, "$id", normalizedTaskId);
                    _ = await deleteTask.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                foreach (var child in children)
                {
                    await RecomputeTaskReadinessAsync(
                        connection,
                        transaction,
                        child,
                        token).ConfigureAwait(false);
                }

                return (Deleted: true, Board: slug, Attachments: attachments.ToArray());
            },
            cancellationToken).ConfigureAwait(false);

        if (!result.Deleted)
        {
            return false;
        }

        foreach (var attachment in result.Attachments)
        {
            DeleteManagedAttachmentFile(result.Board, attachment);
        }

        TryDeleteEmptyTaskAttachmentDirectory(result.Board, normalizedTaskId);
        return true;
    }

    public async Task LinkTasksAsync(
        string? board,
        string parentId,
        string childId,
        CancellationToken cancellationToken = default)
    {
        var parent = _paths.ValidateTaskId(parentId);
        var child = _paths.ValidateTaskId(childId);
        if (string.Equals(parent, child, StringComparison.Ordinal))
        {
            throw new ArgumentException("A task cannot depend on itself.", nameof(parentId));
        }

        _ = await WriteAsync<object?>(
            board,
            async (connection, transaction, _, token) =>
            {
                foreach (var task in new[] { parent, child })
                {
                    if (await ReadTaskByIdAsync(connection, transaction, task, token)
                        .ConfigureAwait(false) is null)
                    {
                        throw new ArgumentException($"Unknown task '{task}'.");
                    }
                }

                await using (var cycle = connection.CreateCommand())
                {
                    cycle.Transaction = transaction;
                    cycle.CommandText =
                        """
                        WITH RECURSIVE descendants(id) AS (
                            SELECT child_id FROM task_links WHERE parent_id=$child
                            UNION
                            SELECT links.child_id
                            FROM task_links links
                            JOIN descendants ON links.parent_id=descendants.id
                        )
                        SELECT 1 FROM descendants WHERE id=$parent LIMIT 1;
                        """;
                    AddParameter(cycle, "$child", child);
                    AddParameter(cycle, "$parent", parent);
                    if (await cycle.ExecuteScalarAsync(token).ConfigureAwait(false) is not null)
                    {
                        throw new ArgumentException(
                            $"Linking {parent} to {child} would create a dependency cycle.");
                    }
                }

                await using var link = connection.CreateCommand();
                link.Transaction = transaction;
                link.CommandText =
                    "INSERT OR IGNORE INTO task_links(parent_id, child_id) VALUES($parent, $child);";
                AddParameter(link, "$parent", parent);
                AddParameter(link, "$child", child);
                var inserted = await link.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                if (inserted > 0)
                {
                    await AppendEventAsync(
                        connection,
                        transaction,
                        child,
                        "linked",
                        new { parent_id = parent },
                        token).ConfigureAwait(false);
                    await RecomputeTaskReadinessAsync(
                        connection,
                        transaction,
                        child,
                        token).ConfigureAwait(false);
                }

                return null;
            },
            cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> UnlinkTasksAsync(
        string? board,
        string parentId,
        string childId,
        CancellationToken cancellationToken = default)
    {
        var parent = _paths.ValidateTaskId(parentId);
        var child = _paths.ValidateTaskId(childId);
        return WriteAsync(
            board,
            async (connection, transaction, _, token) =>
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText =
                    "DELETE FROM task_links WHERE parent_id=$parent AND child_id=$child;";
                AddParameter(command, "$parent", parent);
                AddParameter(command, "$child", child);
                var deleted = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) > 0;
                if (deleted)
                {
                    await AppendEventAsync(
                        connection,
                        transaction,
                        child,
                        "unlinked",
                        new { parent_id = parent },
                        token).ConfigureAwait(false);
                    await RecomputeTaskReadinessAsync(
                        connection,
                        transaction,
                        child,
                        token).ConfigureAwait(false);
                }

                return deleted;
            },
            cancellationToken);
    }

    public Task<KanbanCommentRecord> AddCommentAsync(
        string? board,
        string taskId,
        string author,
        string body,
        CancellationToken cancellationToken = default)
    {
        var normalizedTaskId = _paths.ValidateTaskId(taskId);
        var normalizedAuthor = NormalizeRequiredText(author, nameof(author), 200);
        var normalizedBody = NormalizeRequiredText(body, nameof(body), 1_000_000);
        return WriteAsync(
            board,
            async (connection, transaction, _, token) =>
            {
                if (await ReadTaskByIdAsync(connection, transaction, normalizedTaskId, token)
                    .ConfigureAwait(false) is null)
                {
                    throw new ArgumentException($"Unknown task '{normalizedTaskId}'.", nameof(taskId));
                }

                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText =
                    "INSERT INTO task_comments(task_id, author, body, created_at) "
                    + "VALUES($task_id, $author, $body, $created_at); SELECT last_insert_rowid();";
                AddParameter(command, "$task_id", normalizedTaskId);
                AddParameter(command, "$author", normalizedAuthor);
                AddParameter(command, "$body", normalizedBody);
                AddParameter(command, "$created_at", now);
                var id = Convert.ToInt64(
                    await command.ExecuteScalarAsync(token).ConfigureAwait(false),
                    CultureInfo.InvariantCulture);
                await AppendEventAsync(
                    connection,
                    transaction,
                    normalizedTaskId,
                    "commented",
                    new { author = normalizedAuthor, len = normalizedBody.Length },
                    token).ConfigureAwait(false);
                return new KanbanCommentRecord(
                    id,
                    normalizedTaskId,
                    normalizedAuthor,
                    normalizedBody,
                    FromUnixTime(now));
            },
            cancellationToken);
    }

    public Task<IReadOnlyList<KanbanCommentRecord>> ListCommentsAsync(
        string? board,
        string taskId,
        CancellationToken cancellationToken = default)
    {
        var normalizedTaskId = _paths.ValidateTaskId(taskId);
        return ReadAsync<IReadOnlyList<KanbanCommentRecord>>(
            board,
            (connection, _, token) => ReadCommentsAsync(connection, normalizedTaskId, token),
            cancellationToken);
    }

    public Task<IReadOnlyList<KanbanEventRecord>> ListEventsAsync(
        string? board,
        string taskId,
        int limit = 500,
        CancellationToken cancellationToken = default)
    {
        var normalizedTaskId = _paths.ValidateTaskId(taskId);
        ValidateLimit(limit, 5_000, nameof(limit));
        return ReadAsync<IReadOnlyList<KanbanEventRecord>>(
            board,
            (connection, _, token) => ReadEventsAsync(
                connection,
                normalizedTaskId,
                limit,
                token),
            cancellationToken);
    }

    public Task<IReadOnlyList<KanbanRunRecord>> ListRunsAsync(
        string? board,
        string taskId,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        var normalizedTaskId = _paths.ValidateTaskId(taskId);
        ValidateLimit(limit, 5_000, nameof(limit));
        return ReadAsync<IReadOnlyList<KanbanRunRecord>>(
            board,
            (connection, _, token) => ReadRunsAsync(
                connection,
                normalizedTaskId,
                limit,
                token),
            cancellationToken);
    }

    private static async Task<KanbanTaskRecord?> ReadTaskByIdAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string taskId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT * FROM tasks WHERE id=$id;";
        AddParameter(command, "$id", taskId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadTask(reader)
            : null;
    }

    private static async Task<IReadOnlyList<KanbanTaskRecord>> ReadTaskListAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        var tasks = new List<KanbanTaskRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            tasks.Add(ReadTask(reader));
        }

        return tasks;
    }

    private static async Task<IReadOnlyList<KanbanTaskRecord>> ReadRelatedTasksAsync(
        SqliteConnection connection,
        string taskId,
        bool parentDirection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = parentDirection
            ? "SELECT tasks.* FROM tasks JOIN task_links ON tasks.id=task_links.parent_id "
                + "WHERE task_links.child_id=$id ORDER BY tasks.created_at, tasks.id;"
            : "SELECT tasks.* FROM tasks JOIN task_links ON tasks.id=task_links.child_id "
                + "WHERE task_links.parent_id=$id ORDER BY tasks.created_at, tasks.id;";
        AddParameter(command, "$id", taskId);
        return await ReadTaskListAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<Dictionary<string, string>> ReadParentStatusesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<string> parentIds,
        CancellationToken cancellationToken)
    {
        var statuses = new Dictionary<string, string>(StringComparer.Ordinal);
        if (parentIds.Count == 0)
        {
            return statuses;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var parameters = new List<string>(parentIds.Count);
        for (var index = 0; index < parentIds.Count; index++)
        {
            var name = $"$parent{index}";
            parameters.Add(name);
            AddParameter(command, name, parentIds[index]);
        }

        command.CommandText =
            $"SELECT id, status FROM tasks WHERE id IN ({string.Join(",", parameters)});";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            statuses[reader.GetString(0)] = reader.GetString(1);
        }

        return statuses;
    }

    private static async Task<string> CreateUniqueTaskIdAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var id = "t_" + RandomNumberGenerator.GetHexString(8).ToLowerInvariant();
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT 1 FROM tasks WHERE id=$id LIMIT 1;";
            AddParameter(command, "$id", id);
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
            {
                return id;
            }
        }

        throw new InvalidOperationException("Unable to allocate a collision-free Kanban task id.");
    }

    private static async Task<IReadOnlyList<KanbanCommentRecord>> ReadCommentsAsync(
        SqliteConnection connection,
        string taskId,
        CancellationToken cancellationToken)
    {
        var comments = new List<KanbanCommentRecord>();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT id, task_id, author, body, created_at FROM task_comments "
            + "WHERE task_id=$task_id ORDER BY created_at ASC, id ASC;";
        AddParameter(command, "$task_id", taskId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            comments.Add(new KanbanCommentRecord(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                FromUnixTime(reader.GetInt64(4))));
        }

        return comments;
    }

    private static async Task<IReadOnlyList<KanbanEventRecord>> ReadEventsAsync(
        SqliteConnection connection,
        string taskId,
        int limit,
        CancellationToken cancellationToken)
    {
        var events = new List<KanbanEventRecord>();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT id, task_id, run_id, kind, payload, created_at FROM "
            + "(SELECT * FROM task_events WHERE task_id=$task_id "
            + "ORDER BY created_at DESC, id DESC LIMIT $limit) "
            + "ORDER BY created_at ASC, id ASC;";
        AddParameter(command, "$task_id", taskId);
        AddParameter(command, "$limit", limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            events.Add(new KanbanEventRecord(
                reader.GetInt64(0),
                reader.GetString(1),
                NullableInt64(reader, 2),
                reader.GetString(3),
                ParseJsonElement(NullableString(reader, 4)),
                FromUnixTime(reader.GetInt64(5))));
        }

        return events;
    }

    private static async Task<IReadOnlyList<KanbanRunRecord>> ReadRunsAsync(
        SqliteConnection connection,
        string taskId,
        int limit,
        CancellationToken cancellationToken)
    {
        var runs = new List<KanbanRunRecord>();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT * FROM (SELECT * FROM task_runs WHERE task_id=$task_id "
            + "ORDER BY started_at DESC, id DESC LIMIT $limit) "
            + "ORDER BY started_at ASC, id ASC;";
        AddParameter(command, "$task_id", taskId);
        AddParameter(command, "$limit", limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            runs.Add(new KanbanRunRecord(
                RequiredInt64(reader, "id"),
                RequiredString(reader, "task_id"),
                NullableString(reader, "profile"),
                NullableString(reader, "step_key"),
                RequiredString(reader, "status"),
                NullableString(reader, "claim_lock"),
                NullableTimestamp(reader, "claim_expires"),
                NullableInt32(reader, "worker_pid"),
                NullableInt32(reader, "max_runtime_seconds"),
                NullableTimestamp(reader, "last_heartbeat_at"),
                FromUnixTime(RequiredInt64(reader, "started_at")),
                NullableTimestamp(reader, "ended_at"),
                NullableString(reader, "outcome"),
                NullableString(reader, "summary"),
                ParseJsonElement(NullableString(reader, "metadata")),
                NullableString(reader, "error")));
        }

        return runs;
    }

    private static async Task AppendEventAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string taskId,
        string kind,
        object? payload,
        CancellationToken cancellationToken,
        long? runId = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "INSERT INTO task_events(task_id, run_id, kind, payload, created_at) "
            + "VALUES($task_id, $run_id, $kind, $payload, $created_at);";
        AddParameter(command, "$task_id", taskId);
        AddParameter(command, "$run_id", runId);
        AddParameter(command, "$kind", kind);
        AddParameter(command, "$payload", payload is null ? null : JsonSerializer.Serialize(payload));
        AddParameter(command, "$created_at", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task RecomputeDirectChildrenAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string parentId,
        CancellationToken cancellationToken)
    {
        var childIds = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT child_id FROM task_links WHERE parent_id=$parent_id;";
            AddParameter(command, "$parent_id", parentId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                childIds.Add(reader.GetString(0));
            }
        }

        foreach (var childId in childIds)
        {
            await RecomputeTaskReadinessAsync(
                connection,
                transaction,
                childId,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task RecomputeTaskReadinessAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string taskId,
        CancellationToken cancellationToken)
    {
        var task = await ReadTaskByIdAsync(connection, transaction, taskId, cancellationToken)
            .ConfigureAwait(false);
        if (task is null || task.Status is not ("ready" or "todo"))
        {
            return;
        }

        await using var blockers = connection.CreateCommand();
        blockers.Transaction = transaction;
        blockers.CommandText =
            "SELECT 1 FROM task_links links JOIN tasks parents ON parents.id=links.parent_id "
            + "WHERE links.child_id=$id AND parents.status NOT IN ('done','archived') LIMIT 1;";
        AddParameter(blockers, "$id", taskId);
        var desired = await blockers.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null
            ? "ready"
            : "todo";
        if (task.Status == desired)
        {
            return;
        }

        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE tasks SET status=$status WHERE id=$id AND status IN ('ready','todo');";
        AddParameter(update, "$status", desired);
        AddParameter(update, "$id", taskId);
        _ = await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await AppendEventAsync(
            connection,
            transaction,
            taskId,
            desired == "ready" ? "dependency_ready" : "dependency_waiting",
            payload: null,
            cancellationToken).ConfigureAwait(false);
    }

    private static KanbanTaskRecord ReadTask(SqliteDataReader reader)
        => new(
            RequiredString(reader, "id"),
            RequiredString(reader, "title"),
            NullableString(reader, "body"),
            NullableString(reader, "assignee"),
            RequiredString(reader, "status"),
            RequiredInt32(reader, "priority"),
            NullableString(reader, "created_by"),
            FromUnixTime(RequiredInt64(reader, "created_at")),
            NullableTimestamp(reader, "started_at"),
            NullableTimestamp(reader, "completed_at"),
            RequiredString(reader, "workspace_kind"),
            NullableString(reader, "workspace_path"),
            NullableString(reader, "branch_name"),
            NullableString(reader, "project_id"),
            NullableString(reader, "claim_lock"),
            NullableTimestamp(reader, "claim_expires"),
            NullableString(reader, "tenant"),
            NullableString(reader, "result"),
            NullableString(reader, "idempotency_key"),
            RequiredInt32(reader, "consecutive_failures"),
            NullableInt32(reader, "worker_pid"),
            NullableString(reader, "last_failure_error"),
            NullableInt32(reader, "max_runtime_seconds"),
            NullableTimestamp(reader, "last_heartbeat_at"),
            NullableInt64(reader, "current_run_id"),
            NullableString(reader, "workflow_template_id"),
            NullableString(reader, "current_step_key"),
            ParseStringList(NullableString(reader, "skills")),
            NullableString(reader, "model_override"),
            NullableInt32(reader, "max_retries"),
            RequiredInt32(reader, "goal_mode") == 1,
            NullableInt32(reader, "goal_max_turns"),
            NullableString(reader, "session_id"),
            NullableString(reader, "block_kind"),
            RequiredInt32(reader, "block_recurrences"));

    private static void AddOptionalFilter(
        SqliteCommand command,
        ICollection<string> clauses,
        string column,
        string parameter,
        string? value)
    {
        if (value is null)
        {
            return;
        }

        clauses.Add($"{column}={parameter}");
        AddParameter(command, parameter, value.Trim());
    }

    private static void AddParameter(SqliteCommand command, string name, object? value)
        => command.Parameters.AddWithValue(name, value ?? DBNull.Value);

    private static string NormalizeRequiredText(string? value, string parameterName, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("A non-empty value is required.", parameterName);
        }

        var normalized = value.Trim();
        if (normalized.Length > maximumLength)
        {
            throw new ArgumentException(
                $"Value cannot exceed {maximumLength} characters.",
                parameterName);
        }

        return normalized;
    }

    private static string? NormalizeOptionalText(string? value, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.Trim();
        if (normalized.Length > maximumLength)
        {
            throw new ArgumentException($"Value cannot exceed {maximumLength} characters.");
        }

        return normalized;
    }

    private static string? NormalizeAssignee(string? assignee)
        => string.IsNullOrWhiteSpace(assignee)
            ? null
            : AgentHome.NormalizeProfileName(assignee);

    private static string NormalizeWorkspaceKind(string? workspaceKind)
    {
        var normalized = string.IsNullOrWhiteSpace(workspaceKind)
            ? "scratch"
            : workspaceKind.Trim().ToLowerInvariant();
        if (!KanbanConstants.WorkspaceKinds.Contains(normalized))
        {
            throw new ArgumentException(
                $"WorkspaceKind must be one of {string.Join(", ", KanbanConstants.WorkspaceKinds)}.",
                nameof(workspaceKind));
        }

        return normalized;
    }

    private static string? NormalizeWorkspacePath(string? workspacePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath))
        {
            return null;
        }

        var trimmed = workspacePath.Trim();
        if (!Path.IsPathFullyQualified(trimmed))
        {
            throw new ArgumentException("WorkspacePath must be absolute.", nameof(workspacePath));
        }

        return Path.GetFullPath(trimmed);
    }

    private static IReadOnlyList<string>? NormalizeSkills(IReadOnlyList<string>? skills)
    {
        if (skills is null)
        {
            return null;
        }

        var normalized = new List<string>(skills.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var skill in skills)
        {
            if (string.IsNullOrWhiteSpace(skill))
            {
                continue;
            }

            var name = skill.Trim();
            if (name.Contains(','))
            {
                throw new ArgumentException(
                    $"Skill name '{name}' cannot contain a comma.",
                    nameof(skills));
            }

            if (name.Length > 200)
            {
                throw new ArgumentException("Skill names cannot exceed 200 characters.", nameof(skills));
            }

            if (seen.Add(name))
            {
                normalized.Add(name);
            }
        }

        return normalized;
    }

    private static void ValidateNonNegative(int? value, string parameterName)
    {
        if (value < 0)
        {
            throw new ArgumentOutOfRangeException(parameterName, "Value cannot be negative.");
        }
    }

    private static void ValidatePositive(int? value, string parameterName)
    {
        if (value is <= 0)
        {
            throw new ArgumentOutOfRangeException(parameterName, "Value must be positive when supplied.");
        }
    }

    private static void ValidateLimit(int value, int maximum, string parameterName)
    {
        if (value <= 0 || value > maximum)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                $"Value must be between 1 and {maximum}.");
        }
    }

    private static string RequiredString(SqliteDataReader reader, string name)
        => reader.GetString(reader.GetOrdinal(name));

    private static string? NullableString(SqliteDataReader reader, string name)
        => NullableString(reader, reader.GetOrdinal(name));

    private static string? NullableString(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static long RequiredInt64(SqliteDataReader reader, string name)
        => reader.GetInt64(reader.GetOrdinal(name));

    private static int RequiredInt32(SqliteDataReader reader, string name)
        => checked((int)RequiredInt64(reader, name));

    private static long? NullableInt64(SqliteDataReader reader, string name)
        => NullableInt64(reader, reader.GetOrdinal(name));

    private static long? NullableInt64(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);

    private static int? NullableInt32(SqliteDataReader reader, string name)
        => NullableInt64(reader, name) is { } value ? checked((int)value) : null;

    private static DateTimeOffset? NullableTimestamp(SqliteDataReader reader, string name)
        => NullableInt64(reader, name) is { } value ? FromUnixTime(value) : null;

    private static DateTimeOffset FromUnixTime(long seconds)
    {
        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return DateTimeOffset.UnixEpoch;
        }
    }

    private static JsonElement? ParseJsonElement(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IReadOnlyList<string>? ParseStringList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<string[]>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
