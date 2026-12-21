namespace LLATIA.Agent.Sandbox;

public sealed class SandboxLease : IAsyncDisposable
{
    private readonly Func<SandboxLease, ValueTask> _release;
    private readonly TimeProvider _timeProvider;
    private long _lastTouchedTimestamp;
    private int _activeProcesses;
    private int _released;
    private int _cleanupStarted;

    internal SandboxLease(
        string id,
        string brokerId,
        ExecutionProfile profile,
        string workspaceRoot,
        string privateRoot,
        ExecutionBackendKind backend,
        DateTimeOffset createdAt,
        DateTimeOffset expiresAt,
        TimeProvider timeProvider,
        Func<SandboxLease, ValueTask> release,
        IReadOnlyList<SandboxSupplementaryScope>? supplementaryScopes = null,
        string? authorizedWorkingDirectory = null,
        string? grantId = null,
        string? approvalRequestId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(privateRoot);
        Id = id;
        BrokerId = brokerId;
        Profile = profile;
        WorkspaceRoot = workspaceRoot;
        PrivateRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(privateRoot));
        Backend = backend;
        CreatedAt = createdAt;
        ExpiresAt = expiresAt;
        AuthorizedWorkingDirectory = authorizedWorkingDirectory;
        GrantId = grantId;
        ApprovalRequestId = approvalRequestId;
        SupplementaryScopes = supplementaryScopes ?? [];
        _timeProvider = timeProvider;
        _release = release;
        _lastTouchedTimestamp = createdAt.UtcTicks;
    }

    public string Id { get; }

    internal string BrokerId { get; }

    public ExecutionProfile Profile { get; }

    public string WorkspaceRoot { get; }

    public string PrivateRoot { get; }

    public string? AuthorizedWorkingDirectory { get; }

    public string? GrantId { get; }

    public bool IsFullAccess => GrantId is not null && Profile.Id == DefaultExecutionBroker.FullHostProfileId;

    public string? ApprovalRequestId { get; }

    internal IReadOnlyList<SandboxSupplementaryScope> SupplementaryScopes { get; }

    public ExecutionBackendKind Backend { get; }

    public DateTimeOffset CreatedAt { get; }

    public DateTimeOffset ExpiresAt { get; private set; }

    public DateTimeOffset LastTouchedAt =>
        new(Interlocked.Read(ref _lastTouchedTimestamp), TimeSpan.Zero);

    public int ActiveProcessCount => Volatile.Read(ref _activeProcesses);

    public bool IsReleased => Volatile.Read(ref _released) != 0;

    public bool IsExpired => IsReleased || _timeProvider.GetUtcNow() >= ExpiresAt;

    public bool HasCapability(ExecutionCapability capability) =>
        (Profile.Capabilities & capability) == capability;

    public void Touch()
    {
        ObjectDisposedException.ThrowIf(IsReleased, this);
        Interlocked.Exchange(
            ref _lastTouchedTimestamp,
            _timeProvider.GetUtcNow().UtcTicks);
    }

    public void Renew(TimeSpan lifetime)
    {
        ObjectDisposedException.ThrowIf(IsReleased, this);
        if (lifetime <= TimeSpan.Zero || lifetime > Profile.LeaseLifetime)
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime));
        }

        ExpiresAt = _timeProvider.GetUtcNow() + lifetime;
        Touch();
    }

    internal bool TryRegisterProcess()
    {
        if (IsExpired)
        {
            return false;
        }

        while (true)
        {
            var current = Volatile.Read(ref _activeProcesses);
            if (current >= 1)
            {
                return false;
            }
            if (Interlocked.CompareExchange(
                    ref _activeProcesses,
                    current + 1,
                    current) == current)
            {
                Touch();
                return true;
            }
        }
    }

    internal void UnregisterProcess()
    {
        var remaining = Interlocked.Decrement(ref _activeProcesses);
        if (remaining < 0)
        {
            Interlocked.Exchange(ref _activeProcesses, 0);
            remaining = 0;
        }
        if (IsReleased && remaining == 0)
        {
            _ = ReleaseOnceAsync();
        }
        else if (!IsReleased)
        {
            Touch();
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }
        return ActiveProcessCount == 0
            ? ReleaseOnceAsync()
            : ValueTask.CompletedTask;
    }

    private ValueTask ReleaseOnceAsync() =>
        Interlocked.Exchange(ref _cleanupStarted, 1) == 0
            ? _release(this)
            : ValueTask.CompletedTask;
}
