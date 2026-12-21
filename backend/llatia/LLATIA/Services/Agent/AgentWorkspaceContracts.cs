using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Events;
using LLATIA.Agent.Skills;
using LLATIA.Agent.State;

namespace LLATIA.Services.Agent;

public sealed record AgentSessionSnapshot(
    string Id,
    string Title,
    string Model,
    string Provider,
    DateTimeOffset StartedAt,
    long InputTokens = 0,
    long OutputTokens = 0,
    long TotalTokens = 0,
    string? Personality = null,
    string? ParentSessionId = null,
    string ReasoningEffort = "auto",
    bool FastMode = false,
    string? Cwd = null,
    string? GitBranch = null,
    string? GitRepoRoot = null,
    string? Source = null,
    AgentSubagentCardSnapshot? SubagentCard = null,
    SessionActivitySnapshot? Activity = null,
    DateTimeOffset? UpdatedAt = null,
    double EstimatedCostUsd = 0,
    double ActualCostUsd = 0,
    string? ProfileName = null,
    bool IsPinned = false,
    bool IsRead = true,
    bool IsSidebarArchived = false,
    long? PinnedOrder = null,
    long? ManualOrder = null,
    string? ProjectId = null)
{
    public bool IsSubagent => string.Equals(Source, "subagent", StringComparison.OrdinalIgnoreCase)
        || Id.StartsWith("subagent_", StringComparison.OrdinalIgnoreCase);
}

public sealed record AgentSubagentCardSnapshot(
    string Id,
    string Name,
    string Goal,
    string GoalSummary,
    string Status,
    string Summary,
    string? Error = null,
    double? DurationSeconds = null,
    int ToolCount = 0,
    IReadOnlyList<string>? FilesRead = null,
    IReadOnlyList<string>? FilesWritten = null,
    string? PlacementText = null,
    string? BlockerText = null,
    string? MergeProposalText = null,
    string? RuntimeNotice = null);

public sealed record AgentHistoryEntry(
    long Id,
    string SessionId,
    string Role,
    string? Content,
    string? Reasoning,
    string? ToolCallId,
    string? ToolName,
    string? ToolCalls,
    string? FinishReason,
    DateTimeOffset Timestamp,
    IReadOnlyList<AgentImageAttachment>? Images = null,
    string? ReasoningDetails = null,
    bool IsCompressedSummary = false,
    string? ProviderStateItems = null);

public enum AgentHistoryPagingMode
{
    CompleteOnly,
    Available,
    Preferred,
}

public sealed record AgentHistoryPage(
    string RequestedSessionId,
    string ResolvedSessionId,
    IReadOnlyList<AgentHistoryEntry> Entries,
    bool HasMore,
    string? NextCursor);

public sealed record AgentSideQuestionResult(
    string Answer,
    string Provider,
    string Model,
    DateTimeOffset SnapshotAt);

public sealed record AgentImageAttachment(
    string Id,
    string Path,
    string Name,
    string MediaType,
    long Length);

public sealed record AgentFileAttachment(
    string Path,
    string Name,
    string RefText,
    bool Uploaded,
    long Length);

public sealed record AgentSessionDeleteResult(
    bool Deleted,
    string UndoToken,
    DateTimeOffset ExpiresAt,
    IReadOnlyList<string> SessionIds);

public sealed record AgentSessionDeleteUndoResult(
    bool Restored,
    bool Expired,
    string Message,
    IReadOnlyList<string> SessionIds);

public sealed record AgentCodingSessionOptions(
    bool IsolateGitWorktree = false,
    string? ProjectId = null);

public enum AgentSessionMoveStatus
{
    Moved,
    SessionNotFound,
    SessionRunning,
    InvalidTarget,
    Unsupported,
}

public sealed record AgentSessionMoveResult(
    AgentSessionMoveStatus Status,
    AgentSessionSnapshot? Session = null,
    string? Message = null)
{
    public bool Moved => Status == AgentSessionMoveStatus.Moved && Session is not null;
}

public sealed record AgentSessionSidebarStateUpdate(
    string SessionId,
    bool? IsPinned = null,
    bool? IsRead = null,
    bool? IsArchived = null,
    long? PinnedOrder = null,
    bool ClearPinnedOrder = false);

public enum AgentSessionSidebarOrderKind
{
    Pinned,
    Manual,
}

public sealed record AgentProjectEdit(
    string Name,
    IReadOnlyList<string> Folders,
    string? Color = null,
    string? Icon = null);

public sealed record AgentProjectOverviewSnapshot(
    string Id,
    string Label,
    string Path,
    IReadOnlyList<string> Folders,
    DateTimeOffset LastActive,
    bool IsActive,
    string? Color,
    string? Icon,
    DateTimeOffset? CreatedAt = null);

public sealed record AgentProjectOverviewResult(
    bool IsAuthoritative,
    IReadOnlyList<AgentProjectOverviewSnapshot> Projects,
    string? Message = null)
{
    public static AgentProjectOverviewResult Unsupported(string? message = null)
        => new(false, [], message);
}

public enum AgentInteractionKind
{
    Approval,
    Clarify,
    Secret,
    Sudo,
    TerminalRead,
}

public interface IAgentWorkspaceGateway
{
    string SessionNamespace { get; }

    AgentHostState State { get; }

    string? LastErrorType { get; }

    AgentHistoryPagingMode HistoryPagingMode => AgentHistoryPagingMode.CompleteOnly;

    event Action<AgentHostState>? StateChanged;

    IAgentEventSubscription Subscribe();

    Task<IReadOnlyList<AgentSessionSnapshot>> ListSessionsAsync(
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentSessionSnapshot>> SearchSessionsAsync(
        string query,
        CancellationToken cancellationToken = default);

    Task<AgentProjectOverviewResult> GetProjectOverviewAsync(
        CancellationToken cancellationToken = default)
        => Task.FromResult(AgentProjectOverviewResult.Unsupported(
            "This Workspace gateway does not expose a project projection."));

    bool SupportsProjectManagement => false;
    bool IsRemoteWorkspace => false;

    Task<AgentProjectOverviewSnapshot> CreateProjectAsync(
        AgentProjectEdit edit, bool activate, CancellationToken cancellationToken = default)
        => Task.FromException<AgentProjectOverviewSnapshot>(new NotSupportedException("Project creation is unavailable."));

    Task<AgentProjectOverviewSnapshot> UpdateProjectAsync(
        string projectId, AgentProjectEdit edit, CancellationToken cancellationToken = default)
        => Task.FromException<AgentProjectOverviewSnapshot>(new NotSupportedException("Project editing is unavailable."));

    Task DeleteProjectAsync(string projectId, CancellationToken cancellationToken = default)
        => Task.FromException(new NotSupportedException("Project deletion is unavailable."));

    Task SetActiveProjectAsync(string? projectId, CancellationToken cancellationToken = default)
        => Task.FromException(new NotSupportedException("Project activation is unavailable."));

    Task<AgentSessionSnapshot> CreateSessionAsync(
        string? title = null,
        string? personality = null,
        CancellationToken cancellationToken = default,
        string? workingDirectory = null);

    Task<AgentSessionSnapshot> CreateCodingSessionAsync(
        AgentCodingSessionOptions options,
        string? title = null,
        string? personality = null,
        CancellationToken cancellationToken = default,
        string? workingDirectory = null)
        => CreateSessionAsync(title, personality, cancellationToken, workingDirectory);

    Task<bool> RenameSessionAsync(
        string sessionId,
        string title,
        CancellationToken cancellationToken = default);

    bool SupportsSessionProjectMove => false;

    Task<AgentSessionMoveResult> SetSessionProjectAsync(
        string sessionId,
        string? projectId,
        CancellationToken cancellationToken = default)
        => Task.FromResult(new AgentSessionMoveResult(
            AgentSessionMoveStatus.Unsupported,
            Message: "This Workspace gateway cannot move sessions between projects."));

    Task UpdateSessionSidebarStatesAsync(
        IReadOnlyCollection<AgentSessionSidebarStateUpdate> updates,
        CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    Task SaveSessionSidebarOrderAsync(
        AgentSessionSidebarOrderKind kind,
        IReadOnlyList<string> orderedSessionIds,
        CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    Task<bool> DeleteSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default);

    Task<AgentSessionDeleteResult> SoftDeleteSessionsAsync(
        IReadOnlyCollection<string> sessionIds,
        TimeSpan? undoWindow = null,
        CancellationToken cancellationToken = default);

    Task<AgentSessionDeleteUndoResult> UndoSessionDeleteAsync(
        string undoToken,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentHistoryEntry>> GetHistoryAsync(
        string sessionId,
        CancellationToken cancellationToken = default);

    async Task<AgentHistoryPage> GetHistoryPageAsync(
        string sessionId,
        string? cursor = null,
        int limit = 200,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            throw new NotSupportedException(
                "This Workspace gateway does not support transcript history cursors.");
        }

        if (limit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit));
        }

        var entries = await GetHistoryAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return new AgentHistoryPage(
            sessionId,
            sessionId,
            entries,
            HasMore: false,
            NextCursor: null);
    }

    Task SubmitPromptAsync(
        string sessionId,
        string prompt,
        CancellationToken cancellationToken = default);

    Task<AgentSideQuestionResult> AskSideQuestionAsync(
        string sessionId,
        string question,
        CancellationToken cancellationToken = default)
        => Task.FromException<AgentSideQuestionResult>(
            new NotSupportedException(
                "This Workspace gateway does not support read-only side questions."));

    Task<AgentImageAttachment> AttachImageAsync(
        string sessionId,
        string path,
        CancellationToken cancellationToken = default)
        => Task.FromException<AgentImageAttachment>(
            new NotSupportedException("This Workspace gateway does not support image attachments."));

    Task<AgentFileAttachment> AttachFileAsync(
        string sessionId,
        string path,
        CancellationToken cancellationToken = default)
        => Task.FromException<AgentFileAttachment>(
            new NotSupportedException("This Workspace gateway does not support file attachments."));

    Task<AgentImageAttachment> AttachImageBytesAsync(
        string sessionId,
        ReadOnlyMemory<byte> bytes,
        string? fileName = null,
        CancellationToken cancellationToken = default)
        => Task.FromException<AgentImageAttachment>(
            new NotSupportedException("This Workspace gateway does not support pasted images."));

    Task<bool> DetachImageAsync(
        string sessionId,
        string attachmentIdOrPath,
        CancellationToken cancellationToken = default)
        => Task.FromResult(false);

    Task RewindPromptAsync(
        string sessionId,
        int userOrdinal,
        string prompt,
        CancellationToken cancellationToken = default);

    Task RewindTurnsAsync(
        string sessionId,
        int userTurnCount,
        CancellationToken cancellationToken = default);

    Task<AgentSessionSnapshot?> ForkMessageAsync(
        string parentSessionId,
        string role,
        string content,
        CancellationToken cancellationToken = default);

    bool Interrupt(string sessionId, string? message = null);

    Task<bool> RespondAsync(
        AgentInteractionKind kind,
        string requestId,
        string response,
        CancellationToken cancellationToken = default);

    Task<bool> RespondAsync(
        AgentInteractionKind kind,
        string sessionId,
        string? requestId,
        string response,
        CancellationToken cancellationToken = default)
        => RespondAsync(kind, requestId ?? string.Empty, response, cancellationToken);

    Task<bool> RespondClarifyQuestionAsync(
        string sessionId,
        string requestId,
        string questionId,
        string response,
        CancellationToken cancellationToken = default)
        => RespondAsync(
            AgentInteractionKind.Clarify,
            sessionId,
            requestId,
            response,
            cancellationToken);

    Task<bool> SetApprovalModeAsync(
        string mode,
        CancellationToken cancellationToken = default)
        => Task.FromResult(false);

    Task<bool> SetPersonalityAsync(
        string sessionId,
        string? personality,
        CancellationToken cancellationToken = default);

    Task<AgentSessionSnapshot?> SetSessionModelAsync(
        string sessionId,
        string model,
        string provider,
        string reasoningEffort = "auto",
        CancellationToken cancellationToken = default);

    Task<AgentSessionSnapshot?> SetSessionModelOptionsAsync(
        string sessionId,
        string model,
        string provider,
        string reasoningEffort,
        bool fastMode,
        CancellationToken cancellationToken = default);

    Task<CommandsCatalogResult> GetCommandsCatalogAsync(
        CancellationToken cancellationToken = default);

    Task<SlashCompletionResult> CompleteSlashAsync(
        string text,
        int limit = 30,
        CancellationToken cancellationToken = default);

    Task<SlashCompletionResult> CompleteSlashForSessionAsync(
        string sessionId,
        string text,
        int limit = 30,
        CancellationToken cancellationToken = default)
        => CompleteSlashAsync(text, limit, cancellationToken);

    Task<SlashCompletionResult> CompleteContextReferencesAsync(
        string sessionId,
        string word,
        int limit = 30,
        CancellationToken cancellationToken = default)
        => Task.FromResult(new SlashCompletionResult([]));
}
