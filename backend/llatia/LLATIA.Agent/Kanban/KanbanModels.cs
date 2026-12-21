
using System.Text.Json;

namespace LLATIA.Agent.Kanban;

public static class KanbanConstants
{
    public const string DefaultBoard = "default";
    public const int AttachmentMaximumBytes = 25 * 1024 * 1024;
    public const int SchemaVersion = 1;
    public const int DefaultFailureLimit = 2;
    public const int BlockRecurrenceLimit = 2;
    public static readonly TimeSpan ClaimTimeToLive = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan HeartbeatMaximumStale = TimeSpan.FromHours(1);
    public static readonly TimeSpan ReclaimGrace = TimeSpan.FromSeconds(120);

    public static IReadOnlySet<string> Statuses { get; } = new HashSet<string>(
        [
            "triage",
            "todo",
            "scheduled",
            "ready",
            "running",
            "blocked",
            "review",
            "done",
            "archived",
        ],
        StringComparer.Ordinal);

    public static IReadOnlySet<string> WorkspaceKinds { get; } = new HashSet<string>(
        ["scratch", "worktree", "dir"],
        StringComparer.Ordinal);

    public static IReadOnlySet<string> BlockKinds { get; } = new HashSet<string>(
        ["dependency", "needs_input", "capability", "transient"],
        StringComparer.Ordinal);
}

public sealed record KanbanBoardRecord(
    string Slug,
    string Name,
    string Description,
    string Icon,
    string Color,
    string? DefaultWorkdir,
    DateTimeOffset? CreatedAt,
    bool Archived,
    string DatabasePath);

public sealed record KanbanBoardCreate
{
    public required string Slug { get; init; }

    public string? Name { get; init; }

    public string? Description { get; init; }

    public string? Icon { get; init; }

    public string? Color { get; init; }

    public string? DefaultWorkdir { get; init; }
}

public sealed record KanbanBoardUpdate
{
    public required string Name { get; init; }

    public string Description { get; init; } = string.Empty;

    public string Icon { get; init; } = string.Empty;

    public string Color { get; init; } = string.Empty;

    public string? DefaultWorkdir { get; init; }

    public bool Archived { get; init; }
}

public sealed record KanbanBoardExportResult(
    string Board,
    string ArchivePath,
    long ArchiveBytes,
    int AttachmentFiles,
    int DroppedAttachmentRows);

public sealed record KanbanBoardImportResult(
    string Board,
    string RequestedBoard,
    bool Renamed,
    string Name,
    int AttachmentFiles,
    int DroppedAttachmentRows,
    int TasksParked,
    IReadOnlyList<string> Warnings);

public sealed record KanbanTaskRecord(
    string Id,
    string Title,
    string? Body,
    string? Assignee,
    string Status,
    int Priority,
    string? CreatedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    string WorkspaceKind,
    string? WorkspacePath,
    string? BranchName,
    string? ProjectId,
    string? ClaimLock,
    DateTimeOffset? ClaimExpires,
    string? Tenant,
    string? Result,
    string? IdempotencyKey,
    int ConsecutiveFailures,
    int? WorkerProcessId,
    string? LastFailureError,
    int? MaximumRuntimeSeconds,
    DateTimeOffset? LastHeartbeatAt,
    long? CurrentRunId,
    string? WorkflowTemplateId,
    string? CurrentStepKey,
    IReadOnlyList<string>? Skills,
    string? ModelOverride,
    int? MaximumRetries,
    bool GoalMode,
    int? GoalMaximumTurns,
    string? SessionId,
    string? BlockKind,
    int BlockRecurrences);

public sealed record KanbanTaskCreate
{
    public required string Title { get; init; }

    public string? Body { get; init; }

    public string? Assignee { get; init; }

    public string? CreatedBy { get; init; }

    public string WorkspaceKind { get; init; } = "scratch";

    public string? WorkspacePath { get; init; }

    public string? BranchName { get; init; }

    public string? ProjectId { get; init; }

    public string? Tenant { get; init; }

    public int Priority { get; init; }

    public IReadOnlyList<string> ParentIds { get; init; } = [];

    public bool Triage { get; init; }

    public bool InitiallyBlocked { get; init; }

    public string? IdempotencyKey { get; init; }

    public int? MaximumRuntimeSeconds { get; init; }

    public IReadOnlyList<string>? Skills { get; init; }

    public string? ModelOverride { get; init; }

    public int? MaximumRetries { get; init; }

    public bool GoalMode { get; init; }

    public int? GoalMaximumTurns { get; init; }

    public string? SessionId { get; init; }
}

public sealed record KanbanTaskEdit
{
    public required string Title { get; init; }

    public string? Body { get; init; }

    public string? Assignee { get; init; }

    public int Priority { get; init; }

    public string WorkspaceKind { get; init; } = "scratch";

    public string? WorkspacePath { get; init; }

    public string? BranchName { get; init; }

    public string? ProjectId { get; init; }

    public string? Tenant { get; init; }

    public int? MaximumRuntimeSeconds { get; init; }

    public IReadOnlyList<string>? Skills { get; init; }

    public string? ModelOverride { get; init; }

    public int? MaximumRetries { get; init; }

    public bool GoalMode { get; init; }

    public int? GoalMaximumTurns { get; init; }
}

public sealed record KanbanTaskFilter
{
    public string? Assignee { get; init; }

    public string? Status { get; init; }

    public string? Tenant { get; init; }

    public string? SessionId { get; init; }

    public string? WorkflowTemplateId { get; init; }

    public string? CurrentStepKey { get; init; }

    public bool IncludeArchived { get; init; }

    public int? Limit { get; init; }

    public string Sort { get; init; } = "priority";
}

public sealed record KanbanRunRecord(
    long Id,
    string TaskId,
    string? Profile,
    string? StepKey,
    string Status,
    string? ClaimLock,
    DateTimeOffset? ClaimExpires,
    int? WorkerProcessId,
    int? MaximumRuntimeSeconds,
    DateTimeOffset? LastHeartbeatAt,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    string? Outcome,
    string? Summary,
    JsonElement? Metadata,
    string? Error);

public sealed record KanbanTaskLinkRecord(string ParentId, string ChildId);

public sealed record KanbanCommentRecord(
    long Id,
    string TaskId,
    string Author,
    string Body,
    DateTimeOffset CreatedAt);

public sealed record KanbanEventRecord(
    long Id,
    string TaskId,
    long? RunId,
    string Kind,
    JsonElement? Payload,
    DateTimeOffset CreatedAt);

public sealed record KanbanAttachmentRecord(
    long Id,
    string TaskId,
    string Filename,
    string StoredPath,
    string? ContentType,
    long Size,
    string? UploadedBy,
    DateTimeOffset CreatedAt);

public sealed record KanbanTaskDetails(
    KanbanTaskRecord Task,
    IReadOnlyList<KanbanTaskRecord> Parents,
    IReadOnlyList<KanbanTaskRecord> Children,
    IReadOnlyList<KanbanCommentRecord> Comments,
    IReadOnlyList<KanbanEventRecord> Events,
    IReadOnlyList<KanbanRunRecord> Runs,
    IReadOnlyList<KanbanAttachmentRecord> Attachments);

public sealed record KanbanClaimRecord(
    KanbanTaskRecord Task,
    long RunId,
    string ClaimLock,
    DateTimeOffset ExpiresAt);

public sealed record KanbanCompletionRequest
{
    public string? Result { get; init; }

    public string? Summary { get; init; }

    public JsonElement? Metadata { get; init; }

    public string? ExpectedClaimLock { get; init; }

    public long? ExpectedRunId { get; init; }
}

public sealed record KanbanBlockRequest
{
    public required string Reason { get; init; }

    public string? Kind { get; init; }

    public string? ExpectedClaimLock { get; init; }

    public long? ExpectedRunId { get; init; }
}

public sealed record KanbanTaskTransitionRequest
{
    public required string Status { get; init; }

    public string? Reason { get; init; }
}

public sealed record KanbanFailureResult(
    bool Updated,
    bool CircuitBreakerTripped,
    int ConsecutiveFailures,
    int EffectiveFailureLimit,
    string Status);

public sealed record KanbanRecoveryResult(
    IReadOnlyList<string> ReclaimedTaskIds,
    IReadOnlyList<string> DeferredTaskIds);

public sealed record KanbanWorkspaceRecord(
    string TaskId,
    string Board,
    string Kind,
    string Path,
    string? BranchName,
    bool Created);

public sealed class KanbanAttachmentTooLargeException(int maximumBytes)
    : IOException($"Attachment exceeds the {maximumBytes}-byte limit.")
{
    public int MaximumBytes { get; } = maximumBytes;
}

public sealed class KanbanConcurrencyException(string message) : InvalidOperationException(message);

public interface IKanbanService
{
    Task InitializeBoardAsync(
        string? board = null,
        CancellationToken cancellationToken = default);

    Task<KanbanBoardRecord> CreateBoardAsync(
        KanbanBoardCreate create,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<KanbanBoardRecord>> ListBoardsAsync(
        bool includeArchived = true,
        CancellationToken cancellationToken = default);

    Task<KanbanBoardRecord?> GetBoardAsync(
        string? board = null,
        CancellationToken cancellationToken = default);

    Task<KanbanBoardRecord> UpdateBoardAsync(
        string board,
        KanbanBoardUpdate update,
        CancellationToken cancellationToken = default);

    Task<KanbanBoardExportResult> ExportBoardAsync(
        string board,
        string destinationPath,
        bool includeAttachments = true,
        CancellationToken cancellationToken = default);

    Task<KanbanBoardImportResult> ImportBoardAsync(
        string archivePath,
        string? requestedSlug = null,
        bool activate = true,
        CancellationToken cancellationToken = default);

    Task<string> GetCurrentBoardAsync(CancellationToken cancellationToken = default);

    Task SetCurrentBoardAsync(
        string board,
        CancellationToken cancellationToken = default);

    Task<KanbanTaskRecord> CreateTaskAsync(
        string? board,
        KanbanTaskCreate create,
        CancellationToken cancellationToken = default);

    Task<KanbanTaskRecord?> GetTaskAsync(
        string? board,
        string taskId,
        CancellationToken cancellationToken = default);

    Task<KanbanTaskDetails?> GetTaskDetailsAsync(
        string? board,
        string taskId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<KanbanTaskRecord>> ListTasksAsync(
        string? board,
        KanbanTaskFilter? filter = null,
        CancellationToken cancellationToken = default);

    Task<KanbanTaskRecord?> EditTaskAsync(
        string? board,
        string taskId,
        KanbanTaskEdit edit,
        CancellationToken cancellationToken = default);

    Task<bool> ArchiveTaskAsync(
        string? board,
        string taskId,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteArchivedTaskAsync(
        string? board,
        string taskId,
        CancellationToken cancellationToken = default);

    Task LinkTasksAsync(
        string? board,
        string parentId,
        string childId,
        CancellationToken cancellationToken = default);

    Task<bool> UnlinkTasksAsync(
        string? board,
        string parentId,
        string childId,
        CancellationToken cancellationToken = default);

    Task<KanbanCommentRecord> AddCommentAsync(
        string? board,
        string taskId,
        string author,
        string body,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<KanbanCommentRecord>> ListCommentsAsync(
        string? board,
        string taskId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<KanbanEventRecord>> ListEventsAsync(
        string? board,
        string taskId,
        int limit = 500,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<KanbanRunRecord>> ListRunsAsync(
        string? board,
        string taskId,
        int limit = 100,
        CancellationToken cancellationToken = default);

    Task<KanbanAttachmentRecord> AddAttachmentAsync(
        string? board,
        string taskId,
        string filename,
        Stream content,
        string? contentType = null,
        string? uploadedBy = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<KanbanAttachmentRecord>> ListAttachmentsAsync(
        string? board,
        string taskId,
        CancellationToken cancellationToken = default);

    Task<Stream> OpenAttachmentReadAsync(
        string? board,
        long attachmentId,
        CancellationToken cancellationToken = default);

    Task<KanbanAttachmentRecord?> DeleteAttachmentAsync(
        string? board,
        long attachmentId,
        CancellationToken cancellationToken = default);

    Task<KanbanClaimRecord?> ClaimTaskAsync(
        string? board,
        string taskId,
        string claimLock,
        TimeSpan? timeToLive = null,
        CancellationToken cancellationToken = default);

    Task<bool> SetWorkerProcessAsync(
        string? board,
        string taskId,
        string claimLock,
        long runId,
        int processId,
        CancellationToken cancellationToken = default);

    Task<bool> HeartbeatTaskAsync(
        string? board,
        string taskId,
        string claimLock,
        long runId,
        string? note = null,
        TimeSpan? timeToLive = null,
        CancellationToken cancellationToken = default);

    Task<KanbanTaskRecord?> CompleteTaskAsync(
        string? board,
        string taskId,
        KanbanCompletionRequest completion,
        CancellationToken cancellationToken = default);

    Task<KanbanTaskRecord?> BlockTaskAsync(
        string? board,
        string taskId,
        KanbanBlockRequest block,
        CancellationToken cancellationToken = default);

    Task<KanbanTaskRecord?> UnblockTaskAsync(
        string? board,
        string taskId,
        CancellationToken cancellationToken = default);

    Task<KanbanTaskRecord?> TransitionTaskAsync(
        string? board,
        string taskId,
        KanbanTaskTransitionRequest transition,
        CancellationToken cancellationToken = default);

    Task<KanbanFailureResult> RecordFailureAsync(
        string? board,
        string taskId,
        string claimLock,
        long runId,
        string outcome,
        string error,
        CancellationToken cancellationToken = default);

    Task<bool> ReleaseClaimAsync(
        string? board,
        string taskId,
        string claimLock,
        long runId,
        string reason,
        CancellationToken cancellationToken = default);

    Task<KanbanRecoveryResult> RecoverStaleClaimsAsync(
        string? board,
        CancellationToken cancellationToken = default);

    Task<KanbanTaskRecord?> SetTaskWorkspaceAsync(
        string? board,
        string taskId,
        string workspacePath,
        string? branchName = null,
        CancellationToken cancellationToken = default);
}

public interface IKanbanWorkspaceManager
{
    Task<KanbanWorkspaceRecord> PrepareAsync(
        string? board,
        string taskId,
        CancellationToken cancellationToken = default);

    Task<bool> CleanupScratchAsync(
        string? board,
        string taskId,
        CancellationToken cancellationToken = default);
}
