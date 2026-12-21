
using System;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Checkpoints;

public readonly record struct CheckpointId(Guid Value)
{
    public static CheckpointId New() => new(Guid.NewGuid());
    public override string ToString() => Value.ToString("N");
}

public enum CheckpointScope { Settings, Automations, Permissions, Unity, Other }

public enum CheckpointKind
{
    SettingsSave,
    AutomationCreate, AutomationUpdate, AutomationDelete,
    PermissionPolicyChange,
    UnityLaunch, UnityClose, UnityStateCommand,
    Other
}

public enum CheckpointStatus
{
    Created,
    Committed,
    RolledBack,
    Expired,
    Failed,
    RollbackFailed
}

public enum RollbackOutcome
{
    Succeeded,
    Failed,
    NotSupported,
    RequiresManualAction,
    Denied
}

public sealed record CheckpointTarget(string Type, string Id, string Summary)
{
    public static CheckpointTarget For(string type, string summary, string id = "") => new(type, id, summary);
}

public sealed record CheckpointArtifactRef(string ArtifactId, string Kind, string Title);

public sealed record CheckpointError(string Message, string? Detail = null);

public sealed record RollbackResult
{
    public RollbackOutcome Outcome { get; init; } = RollbackOutcome.Failed;
    public string Message { get; init; } = "";
    public string? Detail { get; init; }
    public bool RequiresRestart { get; init; }
    public CheckpointId CheckpointId { get; init; }

    public bool Succeeded => Outcome == RollbackOutcome.Succeeded;

    public static RollbackResult Ok(string message = "Rolled back.", bool requiresRestart = false) =>
        new() { Outcome = RollbackOutcome.Succeeded, Message = message, RequiresRestart = requiresRestart };
    public static RollbackResult Fail(string message, string? detail = null) =>
        new() { Outcome = RollbackOutcome.Failed, Message = message, Detail = detail };
    public static RollbackResult NotSupported(string message = "Rollback is not supported for this checkpoint.") =>
        new() { Outcome = RollbackOutcome.NotSupported, Message = message };
    public static RollbackResult Manual(string message) =>
        new() { Outcome = RollbackOutcome.RequiresManualAction, Message = message };
    public static RollbackResult Denied(string message = "Rollback was not permitted.") =>
        new() { Outcome = RollbackOutcome.Denied, Message = message };
}

public sealed class CheckpointRequest
{
    public required CheckpointScope Scope { get; init; }
    public required CheckpointKind Kind { get; init; }
    public required CheckpointTarget Target { get; init; }
    public string Source { get; init; } = "Host";
    public string? Description { get; init; }
    public string? CorrelationId { get; init; }
    public string? TaskId { get; init; }

    public TimeSpan? Ttl { get; init; }

    public long PayloadSizeBytes { get; init; }

    public Func<CancellationToken, Task<RollbackResult>>? Rollback { get; init; }
}

public sealed record CheckpointRecord(
    CheckpointId Id,
    DateTimeOffset CreatedUtc,
    string Source,
    string? CorrelationId,
    string? TaskId,
    CheckpointScope Scope,
    CheckpointKind Kind,
    CheckpointTarget Target,
    string Description,
    CheckpointStatus Status,
    DateTimeOffset? ExpiresUtc,
    bool CanRollback,
    string? RollbackError,
    long PayloadBytes,
    CheckpointArtifactRef? ArtifactRef);

public sealed record CheckpointRetentionConfig
{
    public int MaxCheckpoints { get; init; } = 100;
    public long MaxPayloadBytes { get; init; } = 1L * 1024 * 1024;
    public long MaxTotalBytes { get; init; } = 32L * 1024 * 1024;
    public TimeSpan MaxAge { get; init; } = TimeSpan.FromHours(24);
    public bool CleanupOnStartup { get; init; } = true;
}
