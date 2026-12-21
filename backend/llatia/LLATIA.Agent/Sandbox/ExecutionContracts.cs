using System.Diagnostics;

namespace LLATIA.Agent.Sandbox;

[Flags]
public enum ExecutionCapability
{
    None = 0,
    WorkspaceRead = 1 << 0,
    WorkspaceWrite = 1 << 1,
    ExecuteProcess = 1 << 2,
    Network = 1 << 3,
    HostRead = 1 << 4,
    HostWrite = 1 << 5,
    Docker = 1 << 6,
    Wsl2 = 1 << 7,

    WorkspaceWriteDefault = WorkspaceRead | WorkspaceWrite | ExecuteProcess,

    ApprovalRequired = Network | HostRead | HostWrite | Docker | Wsl2,
}

public sealed record ExecutionCapabilityRequest(
    string SessionId,
    string ToolCallId,
    string ToolName,
    string WorkspaceRoot,
    string WorkingDirectory,
    ExecutionCapability Capabilities,
    string BaseProfileId = ExecutionProfile.WorkspaceWriteProfileId,
    TimeSpan? MaximumLeaseLifetime = null)
{
    internal ExecutionCapabilityRequest NormalizeAndValidate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(ToolCallId);
        ArgumentException.ThrowIfNullOrWhiteSpace(ToolName);
        ArgumentException.ThrowIfNullOrWhiteSpace(WorkspaceRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(WorkingDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(BaseProfileId);

        if (Capabilities == ExecutionCapability.None)
        {
            throw new ArgumentOutOfRangeException(
                nameof(Capabilities),
                "At least one approval-required capability must be requested.");
        }

        var unsupported = Capabilities & ~ExecutionCapability.ApprovalRequired;
        if (unsupported != ExecutionCapability.None)
        {
            throw new ArgumentOutOfRangeException(
                nameof(Capabilities),
                $"The capability request contains non-elevated or unknown flags: {unsupported}.");
        }

        var baseProfileId = BaseProfileId.Trim();
        if (string.Equals(baseProfileId, "full-host", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                "The full-host profile cannot be used as a base profile; request exact capabilities instead.",
                nameof(BaseProfileId));
        }
        if (MaximumLeaseLifetime is { } maximumLeaseLifetime
            && maximumLeaseLifetime <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(MaximumLeaseLifetime));
        }

        return this with
        {
            SessionId = SessionId.Trim(),
            ToolCallId = ToolCallId.Trim(),
            ToolName = ToolName.Trim(),
            WorkspaceRoot = NormalizePath(WorkspaceRoot),
            WorkingDirectory = NormalizePath(WorkingDirectory),
            BaseProfileId = baseProfileId,
        };
    }

    private static string NormalizePath(string value) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(value.Trim()));
}

public sealed record ExecutionLeaseRequest(
    string SessionId,
    string ToolCallId,
    string ToolName,
    string WorkspaceRoot,
    string WorkingDirectory,
    string BaseProfileId,
    ExecutionCapability ElevatedCapabilities,
    ExecutionCapabilityGrant Grant,
    TimeSpan? Lifetime = null)
{
    internal ExecutionCapabilityRequest ToCapabilityRequest() => new(
        SessionId,
        ToolCallId,
        ToolName,
        WorkspaceRoot,
        WorkingDirectory,
        ElevatedCapabilities,
        BaseProfileId,
        Lifetime);
}

[Flags]
public enum ExecutionPathAccess
{
    Read = 1 << 0,
    Write = 1 << 1,
    Delete = 1 << 2,
    MoveSource = 1 << 3,
    MoveDestination = 1 << 4,
}

public enum ExecutionBackendKind
{
    LocalProcess,
    WindowsJobObject,
    WindowsAppContainer,
    Docker,
    Wsl2,
}

public enum ExecutionTerminationReason
{
    Completed,
    Failed,
    Cancelled,
    TimedOut,
    CpuLimitExceeded,
    MemoryLimitExceeded,
    ProcessLimitExceeded,
    OutputLimitExceeded,
    LeaseExpired,
    BrokerDisposed,
    Killed,
    StartFailed,
}

public sealed record ExecutionQuota
{
    public static ExecutionQuota Default { get; } = new();

    public TimeSpan MaxExecutionTime { get; init; } = TimeSpan.FromHours(24);

    public TimeSpan MaxCpuTime { get; init; } = TimeSpan.FromHours(24);

    public long MaxMemoryBytes { get; init; } = 1L * 1024 * 1024 * 1024;

    public int MaxProcessCount { get; init; } = 8;

    public long MaxOutputBytes { get; init; } = 4L * 1024 * 1024;

    internal void Validate()
    {
        if (MaxExecutionTime <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxExecutionTime));
        }
        if (MaxCpuTime <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxCpuTime));
        }
        if (MaxMemoryBytes < 16L * 1024 * 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxMemoryBytes));
        }
        if (MaxProcessCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxProcessCount));
        }
        if (MaxOutputBytes < 1_024)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxOutputBytes));
        }
    }
}

public sealed record ExecutionProfile
{
    public const string WorkspaceWriteProfileId = "workspace-write";

    public static ExecutionProfile WorkspaceWrite { get; } = new();

    public string Id { get; init; } = WorkspaceWriteProfileId;

    public ExecutionCapability Capabilities { get; init; } =
        ExecutionCapability.WorkspaceWriteDefault;

    public ExecutionQuota Quota { get; init; } = ExecutionQuota.Default;

    public TimeSpan LeaseLifetime { get; init; } = TimeSpan.FromHours(24);

    public ExecutionBackendKind PreferredBackend { get; init; } =
        OperatingSystem.IsWindows()
            ? ExecutionBackendKind.WindowsAppContainer
            : ExecutionBackendKind.LocalProcess;

    public IReadOnlySet<string> AllowedEnvironmentVariables { get; init; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Id);
        if (LeaseLifetime <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(LeaseLifetime));
        }
        Quota.Validate();
    }
}

public sealed record ExecutionProcessOptions
{
    public ExecutionCapability RequiredCapabilities { get; init; } =
        ExecutionCapability.ExecuteProcess;

    public TimeSpan? Timeout { get; init; }

    public long? MaxOutputBytes { get; init; }
}

public sealed record ExecutionBackendDescriptor(
    ExecutionBackendKind Kind,
    string Id,
    bool IsAvailable,
    bool EnforcesProcessIsolation,
    bool EnforcesNetworkIsolation,
    string? Diagnostic = null);

public sealed record ExecutionReceipt
{
    public string ReceiptId { get; init; } = $"exec_{Guid.NewGuid():N}";

    public string? LeaseId { get; init; }

    public string ProfileId { get; init; } = ExecutionProfile.WorkspaceWriteProfileId;

    public string Operation { get; init; } = "process";

    public ExecutionBackendKind Backend { get; init; } = ExecutionBackendKind.LocalProcess;

    public ExecutionCapability RequiredCapabilities { get; init; }

    public string WorkingDirectory { get; init; } = string.Empty;

    public string? TargetPath { get; init; }

    public string? Executable { get; init; }

    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.UtcNow;

    public DateTimeOffset CompletedAt { get; init; } = DateTimeOffset.UtcNow;

    public int? ExitCode { get; init; }

    public ExecutionTerminationReason Reason { get; init; } =
        ExecutionTerminationReason.Completed;

    public long OutputBytes { get; init; }

    public long OutputLimitBytes { get; init; }

    public long MemoryLimitBytes { get; init; }

    public TimeSpan CpuLimit { get; init; }

    public int ProcessLimit { get; init; }

    public bool NetworkAllowed { get; init; }

    public string? GrantId { get; init; }

    public string? ApprovalRequestId { get; init; }

    public string? Detail { get; init; }

    public bool Succeeded => Reason == ExecutionTerminationReason.Completed
                             && (ExitCode is null or 0);

    public static ExecutionReceipt ForOperation(
        SandboxLease lease,
        string operation,
        string? targetPath,
        bool succeeded,
        string? detail = null) => new()
        {
            LeaseId = lease.Id,
            ProfileId = lease.Profile.Id,
            Operation = operation,
            Backend = lease.Backend,
            WorkingDirectory = lease.WorkspaceRoot,
            TargetPath = targetPath,
            StartedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
            Reason = succeeded
                ? ExecutionTerminationReason.Completed
                : ExecutionTerminationReason.Failed,
            NetworkAllowed = lease.Profile.Capabilities.HasFlag(ExecutionCapability.Network),
            GrantId = lease.GrantId,
            ApprovalRequestId = lease.ApprovalRequestId,
            Detail = detail,
        };
}

public interface IExecutionBroker : IAsyncDisposable
{
    event Action<ExecutionReceipt>? ReceiptRecorded;

    ExecutionProfile DefaultProfile { get; }

    IReadOnlyList<ExecutionProfile> Profiles { get; }

    IReadOnlyList<ExecutionBackendDescriptor> Backends { get; }

    IReadOnlyList<ExecutionReceipt> RecentReceipts { get; }

    IReadOnlyList<string> ActiveWorkspaceRoots { get; }

    ExecutionProfile ResolveProfile(string? profileId);

    bool HasCapability(
        string workingDirectory,
        string? profileId,
        ExecutionCapability capability);

    bool IsPathAllowed(
        string workingDirectory,
        string? profileId,
        string path,
        ExecutionPathAccess access);

    string NormalizeAndAuthorizePath(
        string workingDirectory,
        string? profileId,
        string path,
        ExecutionPathAccess access);

    SandboxLease AcquireLease(
        string workingDirectory,
        string? profileId = null,
        TimeSpan? lifetime = null);

    SandboxLease AcquireLease(ExecutionLeaseRequest request);

    ValueTask<BrokeredProcess> StartProcessAsync(
        ProcessStartInfo startInfo,
        SandboxLease lease,
        CancellationToken cancellationToken = default);

    ValueTask<BrokeredProcess> StartProcessAsync(
        ProcessStartInfo startInfo,
        SandboxLease lease,
        ExecutionProcessOptions options,
        CancellationToken cancellationToken = default);

    ValueTask<BrokeredProcess> StartProcessAsync(
        ProcessStartInfo startInfo,
        string workingDirectory,
        string? profileId = null,
        CancellationToken cancellationToken = default);

    ExecutionReceipt RecordReceipt(ExecutionReceipt receipt);

    int CleanupStaleLeases();
}
