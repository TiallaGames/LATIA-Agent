using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.Engine;
using LLATIA.Agent.State;
using LLATIA.Agent.Tools;

namespace LLATIA.Agent.Kanban;

public sealed class KanbanToolService
{
    public const string ToolsetName = "kanban";

    public static readonly IReadOnlyList<string> ToolNames =
    [
        "kanban_show",
        "kanban_list",
        "kanban_create",
        "kanban_complete",
        "kanban_block",
        "kanban_unblock",
        "kanban_heartbeat",
        "kanban_comment",
        "kanban_link",
        "kanban_attach",
        "kanban_attach_url",
        "kanban_attachments",
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = false,
    };

    private readonly IKanbanService _kanban;
    private readonly SessionDb _sessions;
    private readonly IKanbanAttachmentDownloader _downloader;
    private readonly FileSafetyPolicy _fileSafety;
    private readonly Func<bool> _isExplicitlyEnabled;
    private readonly IKanbanGoalJudge? _goalJudge;

    public KanbanToolService(
        IKanbanService kanban,
        SessionDb sessions,
        IKanbanAttachmentDownloader downloader,
        FileSafetyPolicy fileSafety,
        Func<bool>? isExplicitlyEnabled = null,
        IKanbanGoalJudge? goalJudge = null)
    {
        _kanban = kanban ?? throw new ArgumentNullException(nameof(kanban));
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _downloader = downloader ?? throw new ArgumentNullException(nameof(downloader));
        _fileSafety = fileSafety ?? throw new ArgumentNullException(nameof(fileSafety));
        _isExplicitlyEnabled = isExplicitlyEnabled ?? (static () => false);
        _goalJudge = goalJudge;
    }

    public void Register(ToolRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        foreach (var name in ToolNames)
        {
            registry.Register(new ToolEntry(
                name,
                ToolsetName,
                Schema(name),
                HandleAsync,
                Check: _ => _isExplicitlyEnabled(),
                IsAsync: true,
                Emoji: "▦",
                Parallelism: name is "kanban_show" or "kanban_list" or "kanban_attachments"
                    ? ToolParallelismKind.ParallelSafe
                    : ToolParallelismKind.Sequential));
        }
    }

    private async ValueTask<ToolResult> HandleAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            return call.Name switch
            {
                "kanban_show" => await ShowAsync(call, cancellationToken).ConfigureAwait(false),
                "kanban_list" => await ListAsync(call, cancellationToken).ConfigureAwait(false),
                "kanban_create" => await CreateAsync(call, context, cancellationToken).ConfigureAwait(false),
                "kanban_complete" => await CompleteAsync(call, context, cancellationToken).ConfigureAwait(false),
                "kanban_block" => await BlockAsync(call, context, cancellationToken).ConfigureAwait(false),
                "kanban_unblock" => await UnblockAsync(call, cancellationToken).ConfigureAwait(false),
                "kanban_heartbeat" => await HeartbeatAsync(call, context, cancellationToken).ConfigureAwait(false),
                "kanban_comment" => await CommentAsync(call, context, cancellationToken).ConfigureAwait(false),
                "kanban_link" => await LinkAsync(call, cancellationToken).ConfigureAwait(false),
                "kanban_attach" => await AttachAsync(call, context, cancellationToken).ConfigureAwait(false),
                "kanban_attach_url" => await AttachUrlAsync(call, context, cancellationToken).ConfigureAwait(false),
                "kanban_attachments" => await AttachmentsAsync(call, cancellationToken).ConfigureAwait(false),
                _ => Error("unknown_tool", $"Unknown Kanban tool '{call.Name}'."),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or InvalidOperationException
                or IOException
                or UnauthorizedAccessException
                or HttpRequestException
                or JsonException)
        {
            return Error(
                exception is KanbanConcurrencyException ? "stale_claim" : "kanban_error",
                LLATIA.Trust.SecretRedactor.Redact(exception.Message));
        }
    }

    private async Task<ToolResult> ShowAsync(ToolCall call, CancellationToken cancellationToken)
    {
        var taskId = RequiredString(call.Arguments, "task_id");
        var details = await _kanban.GetTaskDetailsAsync(
            OptionalString(call.Arguments, "board"),
            taskId,
            cancellationToken).ConfigureAwait(false);
        return details is null
            ? Error("not_found", $"Kanban task '{taskId}' was not found.")
            : Success("details", details);
    }

    private async Task<ToolResult> ListAsync(ToolCall call, CancellationToken cancellationToken)
    {
        var tasks = await _kanban.ListTasksAsync(
            OptionalString(call.Arguments, "board"),
            new KanbanTaskFilter
            {
                Assignee = OptionalString(call.Arguments, "assignee"),
                Status = OptionalString(call.Arguments, "status"),
                Tenant = OptionalString(call.Arguments, "tenant"),
                SessionId = OptionalString(call.Arguments, "session_id"),
                IncludeArchived = OptionalBool(call.Arguments, "include_archived") ?? false,
                Limit = OptionalInt(call.Arguments, "limit"),
                Sort = OptionalString(call.Arguments, "sort") ?? "priority",
            },
            cancellationToken).ConfigureAwait(false);
        return Success("tasks", tasks, ("count", JsonValue.Create(tasks.Count)));
    }

    private async Task<ToolResult> CreateAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var workspaceKind = (OptionalString(call.Arguments, "workspace_kind") ?? "scratch")
            .ToLowerInvariant();
        var workspacePath = ResolveWorkspacePath(
            workspaceKind,
            OptionalString(call.Arguments, "workspace_path"),
            context);
        var task = await _kanban.CreateTaskAsync(
            OptionalString(call.Arguments, "board"),
            new KanbanTaskCreate
            {
                Title = RequiredString(call.Arguments, "title"),
                Body = OptionalString(call.Arguments, "body"),
                Assignee = OptionalString(call.Arguments, "assignee"),
                CreatedBy = await ResolveAuthorAsync(context.SessionId, cancellationToken).ConfigureAwait(false),
                WorkspaceKind = workspaceKind,
                WorkspacePath = workspacePath,
                BranchName = OptionalString(call.Arguments, "branch_name"),
                ProjectId = OptionalString(call.Arguments, "project_id"),
                Tenant = OptionalString(call.Arguments, "tenant"),
                Priority = OptionalInt(call.Arguments, "priority") ?? 0,
                ParentIds = StringArray(call.Arguments["parent_ids"]),
                Triage = OptionalBool(call.Arguments, "triage") ?? false,
                InitiallyBlocked = OptionalBool(call.Arguments, "initially_blocked") ?? false,
                IdempotencyKey = OptionalString(call.Arguments, "idempotency_key"),
                MaximumRuntimeSeconds = OptionalInt(call.Arguments, "maximum_runtime_seconds"),
                Skills = StringArrayOrNull(call.Arguments["skills"]),
                ModelOverride = OptionalString(call.Arguments, "model_override"),
                MaximumRetries = OptionalInt(call.Arguments, "maximum_retries"),
                GoalMode = OptionalBool(call.Arguments, "goal_mode") ?? false,
                GoalMaximumTurns = OptionalInt(call.Arguments, "goal_maximum_turns"),
                SessionId = OptionalString(call.Arguments, "session_id"),
            },
            cancellationToken).ConfigureAwait(false);
        return Success("task", task);
    }

    private async Task<ToolResult> CompleteAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var lease = await RequireWorkerLeaseAsync(context.SessionId, call.Arguments, cancellationToken)
            .ConfigureAwait(false);
        if (lease.Error is not null)
        {
            return lease.Error;
        }

        var current = await _kanban.GetTaskAsync(lease.Board, lease.TaskId, cancellationToken)
            .ConfigureAwait(false);
        if (current is null
            || !string.Equals(current.Status, "running", StringComparison.Ordinal)
            || !string.Equals(current.ClaimLock, lease.ClaimLock, StringComparison.Ordinal)
            || current.CurrentRunId != lease.RunId)
        {
            return Error("stale_claim", "The Kanban claim is no longer active.");
        }

        var result = OptionalString(call.Arguments, "result");
        var summary = OptionalString(call.Arguments, "summary");
        if (current.GoalMode && _goalJudge is not null)
        {
            var evidence = string.IsNullOrWhiteSpace(summary) ? result ?? string.Empty : summary;
            var judgement = await _goalJudge.JudgeCompletionAsync(current, evidence, cancellationToken)
                .ConfigureAwait(false);
            if (judgement.WasEvaluated && !judgement.ShouldComplete)
            {
                return Error(
                    "goal_not_met",
                    $"Goal completion was rejected: {judgement.Reason} " +
                    "Provide concrete acceptance evidence in summary/result and try again.");
            }
        }

        var metadataNode = call.Arguments["metadata"] is JsonObject supplied
            ? (JsonObject)supplied.DeepClone()
            : new JsonObject();
        metadataNode["worker_session_id"] = context.SessionId;
        JsonElement? metadata = JsonSerializer.SerializeToElement(metadataNode, JsonOptions);
        var task = await _kanban.CompleteTaskAsync(
            lease.Board,
            lease.TaskId,
            new KanbanCompletionRequest
            {
                Result = result,
                Summary = summary,
                Metadata = metadata,
                ExpectedClaimLock = lease.ClaimLock,
                ExpectedRunId = lease.RunId,
            },
            cancellationToken).ConfigureAwait(false);
        return task is null
            ? Error("stale_claim", "The Kanban claim is no longer active.")
            : Success("task", task);
    }

    private async Task<ToolResult> BlockAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var lease = await RequireWorkerLeaseAsync(context.SessionId, call.Arguments, cancellationToken)
            .ConfigureAwait(false);
        if (lease.Error is not null)
        {
            return lease.Error;
        }

        var task = await _kanban.BlockTaskAsync(
            lease.Board,
            lease.TaskId,
            new KanbanBlockRequest
            {
                Reason = RequiredString(call.Arguments, "reason"),
                Kind = OptionalString(call.Arguments, "kind"),
                ExpectedClaimLock = lease.ClaimLock,
                ExpectedRunId = lease.RunId,
            },
            cancellationToken).ConfigureAwait(false);
        return task is null
            ? Error("stale_claim", "The Kanban claim is no longer active.")
            : Success("task", task);
    }

    private async Task<ToolResult> UnblockAsync(ToolCall call, CancellationToken cancellationToken)
    {
        var taskId = RequiredString(call.Arguments, "task_id");
        var task = await _kanban.UnblockTaskAsync(
            OptionalString(call.Arguments, "board"),
            taskId,
            cancellationToken).ConfigureAwait(false);
        return task is null
            ? Error("not_found", $"Blocked Kanban task '{taskId}' was not found.")
            : Success("task", task);
    }

    private async Task<ToolResult> HeartbeatAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var lease = await RequireWorkerLeaseAsync(context.SessionId, call.Arguments, cancellationToken)
            .ConfigureAwait(false);
        if (lease.Error is not null)
        {
            return lease.Error;
        }

        var renewed = await _kanban.HeartbeatTaskAsync(
            lease.Board,
            lease.TaskId,
            lease.ClaimLock,
            lease.RunId,
            OptionalString(call.Arguments, "note"),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return renewed
            ? Success("task_id", JsonValue.Create(lease.TaskId), ("renewed", JsonValue.Create(true)))
            : Error("stale_claim", "The Kanban claim is no longer active.");
    }

    private async Task<ToolResult> CommentAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var comment = await _kanban.AddCommentAsync(
            OptionalString(call.Arguments, "board"),
            RequiredString(call.Arguments, "task_id"),
            await ResolveAuthorAsync(context.SessionId, cancellationToken).ConfigureAwait(false),
            RequiredString(call.Arguments, "body"),
            cancellationToken).ConfigureAwait(false);
        return Success("comment", comment);
    }

    private async Task<ToolResult> LinkAsync(ToolCall call, CancellationToken cancellationToken)
    {
        var board = OptionalString(call.Arguments, "board");
        var parent = RequiredString(call.Arguments, "parent_id");
        var child = RequiredString(call.Arguments, "child_id");
        var unlink = OptionalBool(call.Arguments, "unlink") ?? false;
        if (unlink)
        {
            var removed = await _kanban.UnlinkTasksAsync(
                board,
                parent,
                child,
                cancellationToken).ConfigureAwait(false);
            return Success("removed", JsonValue.Create(removed));
        }

        await _kanban.LinkTasksAsync(board, parent, child, cancellationToken).ConfigureAwait(false);
        return Success(
            "link",
            new JsonObject { ["parent_id"] = parent, ["child_id"] = child });
    }

    private async Task<ToolResult> AttachAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var ownershipError = await RejectForeignWorkerTargetAsync(
            context.SessionId,
            call.Arguments,
            cancellationToken).ConfigureAwait(false);
        if (ownershipError is not null)
        {
            return ownershipError;
        }

        var original = RequiredString(call.Arguments, "path");
        var resolved = _fileSafety.ResolvePath(original, context.WorkingDirectory);
        var block = _fileSafety.GetReadBlockError(original, resolved);
        if (block is not null)
        {
            return Error("path_denied", block);
        }

        if (!IsInsideWorkingDirectory(resolved, context.WorkingDirectory))
        {
            return Error(
                "path_denied",
                "Kanban attachments must be inside the current task workspace.");
        }

        if (!File.Exists(resolved))
        {
            return Error("not_found", $"Attachment file '{original}' was not found.");
        }

        await using var stream = new FileStream(
            resolved,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var attachment = await _kanban.AddAttachmentAsync(
            OptionalString(call.Arguments, "board"),
            RequiredString(call.Arguments, "task_id"),
            OptionalString(call.Arguments, "filename") ?? Path.GetFileName(resolved),
            stream,
            OptionalString(call.Arguments, "content_type"),
            await ResolveAuthorAsync(context.SessionId, cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
        return Success("attachment", attachment);
    }

    private async Task<ToolResult> AttachUrlAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var ownershipError = await RejectForeignWorkerTargetAsync(
            context.SessionId,
            call.Arguments,
            cancellationToken).ConfigureAwait(false);
        if (ownershipError is not null)
        {
            return ownershipError;
        }

        if (!Uri.TryCreate(RequiredString(call.Arguments, "url"), UriKind.Absolute, out var source))
        {
            return Error("invalid_url", "Provide an absolute HTTP(S) attachment URL.");
        }

        var attachment = await _downloader.AttachAsync(
            OptionalString(call.Arguments, "board"),
            RequiredString(call.Arguments, "task_id"),
            source,
            OptionalString(call.Arguments, "filename"),
            await ResolveAuthorAsync(context.SessionId, cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
        return Success("attachment", attachment);
    }

    private async Task<ToolResult> AttachmentsAsync(ToolCall call, CancellationToken cancellationToken)
    {
        var attachments = await _kanban.ListAttachmentsAsync(
            OptionalString(call.Arguments, "board"),
            RequiredString(call.Arguments, "task_id"),
            cancellationToken).ConfigureAwait(false);
        return Success(
            "attachments",
            attachments,
            ("count", JsonValue.Create(attachments.Count)));
    }

    private async Task<WorkerLeaseResolution> RequireWorkerLeaseAsync(
        string sessionId,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var session = await _sessions.GetSessionAsync(sessionId, cancellationToken)
            .ConfigureAwait(false);
        if (session is null
            || !string.Equals(session.Source, "subagent", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(session.ModelConfig))
        {
            return WorkerLeaseResolution.Failed(Error(
                "worker_lease_required",
                "This transition is available only to the claimed Kanban worker session."));
        }

        JsonObject? config;
        try
        {
            config = JsonNode.Parse(session.ModelConfig) as JsonObject;
        }
        catch (JsonException)
        {
            config = null;
        }

        var board = OptionalString(config, "_kanban_board");
        var taskId = OptionalString(config, "_kanban_task");
        var claimLock = OptionalString(config, "_kanban_claim_lock");
        var runId = OptionalLong(config, "_kanban_run_id");
        if (board is null || taskId is null || claimLock is null || runId is null)
        {
            return WorkerLeaseResolution.Failed(Error(
                "worker_lease_required",
                "The child session does not carry an active Kanban lease."));
        }

        var requestedTask = OptionalString(arguments, "task_id");
        var requestedBoard = OptionalString(arguments, "board");
        if (requestedTask is not null
            && !string.Equals(requestedTask, taskId, StringComparison.Ordinal)
            || requestedBoard is not null
            && !string.Equals(requestedBoard, board, StringComparison.Ordinal))
        {
            return WorkerLeaseResolution.Failed(Error(
                "stale_claim",
                "The requested task does not match this worker's claim."));
        }

        return new WorkerLeaseResolution(board, taskId, claimLock, runId.Value, null);
    }

    private async Task<ToolResult?> RejectForeignWorkerTargetAsync(
        string sessionId,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var session = await _sessions.GetSessionAsync(sessionId, cancellationToken)
            .ConfigureAwait(false);
        if (session is null
            || !string.Equals(session.Source, "subagent", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(session.ModelConfig))
        {
            return null;
        }

        JsonObject? config;
        try
        {
            config = JsonNode.Parse(session.ModelConfig) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }

        var claimedTask = OptionalString(config, "_kanban_task");
        if (claimedTask is null)
        {
            return null;
        }

        var claimedBoard = OptionalString(config, "_kanban_board")
            ?? KanbanConstants.DefaultBoard;
        var requestedTask = RequiredString(arguments, "task_id");
        var requestedBoard = OptionalString(arguments, "board")
            ?? claimedBoard;
        return string.Equals(claimedTask, requestedTask, StringComparison.Ordinal)
            && string.Equals(claimedBoard, requestedBoard, StringComparison.Ordinal)
                ? null
                : Error(
                    "stale_claim",
                    "A Kanban worker may attach files only to its own claimed task.");
    }

    private async Task<string> ResolveAuthorAsync(
        string sessionId,
        CancellationToken cancellationToken)
    {
        var session = await _sessions.GetSessionAsync(sessionId, cancellationToken)
            .ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(session?.ProfileName)
            ? "agent"
            : session.ProfileName;
    }

    private static ToolResult Success(
        string key,
        object? value,
        params (string Key, JsonNode? Value)[] extras)
    {
        var response = new JsonObject
        {
            ["success"] = true,
            [key] = value is JsonNode node
                ? node.DeepClone()
                : JsonSerializer.SerializeToNode(value, JsonOptions),
        };
        foreach (var extra in extras)
        {
            response[extra.Key] = extra.Value?.DeepClone();
        }

        return new ToolResult(response.ToJsonString(JsonOptions));
    }

    private static ToolResult Error(string code, string message)
        => new(
            new JsonObject
            {
                ["success"] = false,
                ["error"] = new JsonObject
                {
                    ["code"] = code,
                    ["message"] = LLATIA.Trust.SecretRedactor.Redact(message),
                },
            }.ToJsonString(JsonOptions),
            IsError: true);

    private static bool IsInsideWorkingDirectory(string path, string workingDirectory)
    {
        var root = Path.GetFullPath(workingDirectory);
        var relative = Path.GetRelativePath(root, Path.GetFullPath(path));
        return !Path.IsPathFullyQualified(relative)
            && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static string? ResolveWorkspacePath(
        string workspaceKind,
        string? requested,
        ToolExecutionContext context)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(context.SandboxRoot));
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException(
                $"The immutable workspace root does not exist: {root}");
        }
        RejectReparsePath(root);

        if (workspaceKind == "scratch")
        {
            if (requested is not null)
            {
                throw new ArgumentException(
                    "workspace_path is not accepted for scratch workspaces; scratch storage is host-managed.");
            }

            return null;
        }

        if (workspaceKind is not ("dir" or "worktree"))
        {
            return requested;
        }

        var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(context.WorkingDirectory));
        if (!IsInsideWorkingDirectory(current, root))
        {
            throw new UnauthorizedAccessException(
                "The current working directory is outside the immutable workspace root.");
        }

        if (workspaceKind == "dir" && requested is null)
        {
            throw new ArgumentException("workspace_path is required for dir workspaces.");
        }

        var candidate = requested is null
            ? root
            : Path.TrimEndingDirectorySeparator(
                Path.IsPathFullyQualified(requested)
                    ? Path.GetFullPath(requested)
                    : Path.GetFullPath(requested, current));
        if (!IsInsideWorkingDirectory(candidate, root))
        {
            throw new UnauthorizedAccessException(
                "Kanban dir/worktree paths must remain inside the immutable workspace root.");
        }

        if (workspaceKind == "dir")
        {
            if (!Directory.Exists(candidate))
            {
                throw new DirectoryNotFoundException(
                    $"Kanban dir workspace does not exist: {candidate}");
            }
            RejectReparsePath(candidate);
            return candidate;
        }

        if (File.Exists(candidate))
        {
            throw new ArgumentException(
                $"Kanban worktree target is an existing file: {candidate}");
        }

        var existingAnchor = FindExistingDirectory(candidate);
        if (!IsInsideWorkingDirectory(existingAnchor, root))
        {
            throw new UnauthorizedAccessException(
                "The nearest existing worktree ancestor is outside the immutable workspace root.");
        }
        RejectReparsePath(existingAnchor);
        return candidate;
    }

    private static string FindExistingDirectory(string candidate)
    {
        var current = new DirectoryInfo(candidate);
        while (!current.Exists && current.Parent is not null)
        {
            current = current.Parent;
        }

        if (!current.Exists)
        {
            throw new DirectoryNotFoundException(
                "No existing ancestor was found for the Kanban worktree target.");
        }

        return Path.TrimEndingDirectorySeparator(current.FullName);
    }

    private static void RejectReparsePath(string path)
    {
        for (var current = new DirectoryInfo(path); current is not null; current = current.Parent)
        {
            if (current.Exists
                && current.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new UnauthorizedAccessException(
                    $"Kanban workspace cannot traverse a reparse point: {current.FullName}");
            }
        }
    }

    private static string RequiredString(JsonObject arguments, string name)
        => OptionalString(arguments, name)
           ?? throw new ArgumentException($"'{name}' is required.");

    private static string? OptionalString(JsonObject? arguments, string name)
    {
        if (arguments?[name] is not JsonValue value
            || !value.TryGetValue<string>(out var text)
            || string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return text.Trim();
    }

    private static int? OptionalInt(JsonObject arguments, string name)
        => arguments[name] is JsonValue value && value.TryGetValue<int>(out var number)
            ? number
            : null;

    private static long? OptionalLong(JsonObject? arguments, string name)
        => arguments?[name] is JsonValue value && value.TryGetValue<long>(out var number)
            ? number
            : null;

    private static bool? OptionalBool(JsonObject arguments, string name)
        => arguments[name] is JsonValue value && value.TryGetValue<bool>(out var flag)
            ? flag
            : null;

    private static IReadOnlyList<string> StringArray(JsonNode? node)
        => node is JsonArray array
            ? array.OfType<JsonValue>()
                .Select(value => value.TryGetValue<string>(out var text) ? text?.Trim() : null)
                .Where(text => !string.IsNullOrWhiteSpace(text))
                .Cast<string>()
                .Distinct(StringComparer.Ordinal)
                .ToArray()
            : [];

    private static IReadOnlyList<string>? StringArrayOrNull(JsonNode? node)
    {
        var values = StringArray(node);
        return values.Count == 0 ? null : values;
    }

    private static JsonObject Schema(string name)
    {
        var properties = CommonBoardProperties();
        string description;
        string[] required;
        switch (name)
        {
            case "kanban_show":
                description = "Show one Kanban task with dependencies, comments, runs, events, and attachments.";
                properties["task_id"] = StringProperty("Task id.");
                required = ["task_id"];
                break;
            case "kanban_list":
                description = "List Kanban tasks with optional status, assignee, tenant, session, and sort filters.";
                properties["status"] = StringProperty("Exact task status.");
                properties["assignee"] = StringProperty("Assigned agent profile.");
                properties["tenant"] = StringProperty("Tenant filter.");
                properties["session_id"] = StringProperty("Owning session filter.");
                properties["include_archived"] = BooleanProperty("Include archived tasks.");
                properties["limit"] = IntegerProperty("Maximum rows.", 1, 1000);
                properties["sort"] = StringProperty("Sort mode: priority, created, or updated.");
                required = [];
                break;
            case "kanban_create":
                description = "Create a Kanban task. Assigned ready tasks may be claimed by the dispatcher.";
                properties["title"] = StringProperty("Task title.");
                properties["body"] = StringProperty("Detailed objective and acceptance criteria.");
                properties["assignee"] = StringProperty("Agent profile that should execute the task.");
                properties["priority"] = IntegerProperty("Higher values run first.", -1000, 1000);
                properties["parent_ids"] = StringArrayProperty("Dependency task ids.");
                properties["workspace_kind"] = EnumProperty("Workspace mode.", "scratch", "worktree", "dir");
                properties["workspace_path"] = StringProperty(
                    "Workspace-relative (or in-root absolute) path for dir/worktree mode.");
                properties["branch_name"] = StringProperty("Optional worktree branch.");
                properties["project_id"] = StringProperty("Project identity.");
                properties["tenant"] = StringProperty("Tenant identity.");
                properties["triage"] = BooleanProperty("Create in triage.");
                properties["initially_blocked"] = BooleanProperty("Create blocked.");
                properties["idempotency_key"] = StringProperty("Creation deduplication key.");
                properties["maximum_runtime_seconds"] = IntegerProperty("Worker timeout.", 1, 86400);
                properties["skills"] = StringArrayProperty("Relevant skill names.");
                properties["model_override"] = StringProperty("Optional model override metadata.");
                properties["maximum_retries"] = IntegerProperty("Failure fuse override.", 1, 100);
                properties["goal_mode"] = BooleanProperty("Enable goal mode metadata.");
                properties["goal_maximum_turns"] = IntegerProperty("Goal turn limit.", 1, 10000);
                properties["session_id"] = StringProperty("Owning session id.");
                required = ["title"];
                break;
            case "kanban_complete":
                description = "Complete the task claimed by this hidden worker session.";
                properties["task_id"] = StringProperty("Optional assertion of the claimed task id.");
                properties["result"] = StringProperty("Durable task result.");
                properties["summary"] = StringProperty("Concise completion summary.");
                properties["metadata"] = new JsonObject { ["type"] = "object" };
                required = [];
                break;
            case "kanban_block":
                description = "Block the task claimed by this worker with a concrete reason.";
                properties["task_id"] = StringProperty("Optional assertion of the claimed task id.");
                properties["reason"] = StringProperty("Concrete blocker and needed action.");
                properties["kind"] = EnumProperty(
                    "Block category.",
                    "dependency", "needs_input", "capability", "transient");
                required = ["reason"];
                break;
            case "kanban_unblock":
                description = "Manually return a blocked task to ready state.";
                properties["task_id"] = StringProperty("Task id.");
                required = ["task_id"];
                break;
            case "kanban_heartbeat":
                description = "Renew this worker session's active Kanban claim.";
                properties["task_id"] = StringProperty("Optional assertion of the claimed task id.");
                properties["note"] = StringProperty("Short progress note.");
                required = [];
                break;
            case "kanban_comment":
                description = "Add a durable comment to a Kanban task.";
                properties["task_id"] = StringProperty("Task id.");
                properties["body"] = StringProperty("Comment body.");
                required = ["task_id", "body"];
                break;
            case "kanban_link":
                description = "Add or remove a parent dependency link between two tasks.";
                properties["parent_id"] = StringProperty("Dependency task id.");
                properties["child_id"] = StringProperty("Dependent task id.");
                properties["unlink"] = BooleanProperty("Remove instead of add.");
                required = ["parent_id", "child_id"];
                break;
            case "kanban_attach":
                description = "Attach a file from inside the current task workspace (maximum 25 MiB).";
                properties["task_id"] = StringProperty("Task id.");
                properties["path"] = StringProperty("Workspace-relative file path.");
                properties["filename"] = StringProperty("Optional stored filename.");
                properties["content_type"] = StringProperty("Optional MIME type.");
                required = ["task_id", "path"];
                break;
            case "kanban_attach_url":
                description = "Safely download and attach an HTTP(S) URL (five redirects, maximum 25 MiB).";
                properties["task_id"] = StringProperty("Task id.");
                properties["url"] = StringProperty("Absolute HTTP(S) URL.");
                properties["filename"] = StringProperty("Optional stored filename.");
                required = ["task_id", "url"];
                break;
            case "kanban_attachments":
                description = "List attachment metadata for a Kanban task.";
                properties["task_id"] = StringProperty("Task id.");
                required = ["task_id"];
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(name));
        }

        return new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["required"] = new JsonArray(
                    required.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()),
                ["additionalProperties"] = false,
            },
        };
    }

    private static JsonObject CommonBoardProperties()
        => new()
        {
            ["board"] = StringProperty("Board slug; defaults to the current/default board."),
        };

    private static JsonObject StringProperty(string description)
        => new() { ["type"] = "string", ["description"] = description };

    private static JsonObject BooleanProperty(string description)
        => new() { ["type"] = "boolean", ["description"] = description };

    private static JsonObject IntegerProperty(string description, int minimum, int maximum)
        => new()
        {
            ["type"] = "integer",
            ["description"] = description,
            ["minimum"] = minimum,
            ["maximum"] = maximum,
        };

    private static JsonObject StringArrayProperty(string description)
        => new()
        {
            ["type"] = "array",
            ["description"] = description,
            ["items"] = new JsonObject { ["type"] = "string" },
        };

    private static JsonObject EnumProperty(string description, params string[] values)
        => new()
        {
            ["type"] = "string",
            ["description"] = description,
            ["enum"] = new JsonArray(
                values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()),
        };

    private sealed record WorkerLeaseResolution(
        string Board,
        string TaskId,
        string ClaimLock,
        long RunId,
        ToolResult? Error)
    {
        public static WorkerLeaseResolution Failed(ToolResult error)
            => new(string.Empty, string.Empty, string.Empty, 0, error);
    }
}
