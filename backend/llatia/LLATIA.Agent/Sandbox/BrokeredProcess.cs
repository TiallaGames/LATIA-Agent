using System.Diagnostics;
using System.Text;

namespace LLATIA.Agent.Sandbox;

public sealed class BrokeredProcess : IAsyncDisposable
{
    private readonly ExecutionQuota _quota;
    private readonly ExecutionCapability _requiredCapabilities;
    private readonly WindowsJobObject? _job;
    private readonly WindowsAppContainerProcess? _appContainer;
    private readonly TimeProvider _timeProvider;
    private readonly Action<ExecutionReceipt> _onCompleted;
    private readonly CancellationTokenRegistration _cancellationRegistration;
    private readonly DateTimeOffset _startedAt;
    private readonly string _workingDirectory;
    private readonly string _executable;
    private Task<ExecutionReceipt>? _completion;
    private long _outputBytes;
    private int _requestedReason = -1;
    private int _monitorStarted;
    private int _ownsLease;
    private int _disposed;

    internal BrokeredProcess(
        Process process,
        SandboxLease lease,
        ExecutionQuota quota,
        ExecutionCapability requiredCapabilities,
        WindowsJobObject? job,
        WindowsAppContainerProcess? appContainer,
        string workingDirectory,
        string executable,
        TimeProvider timeProvider,
        CancellationToken cancellationToken,
        Action<ExecutionReceipt> onCompleted)
    {
        Process = process;
        Lease = lease;
        Profile = lease.Profile;
        Backend = appContainer?.IsAppContainer == true
            ? ExecutionBackendKind.WindowsAppContainer
            : appContainer is not null || job is not null
                ? ExecutionBackendKind.WindowsJobObject
                : ExecutionBackendKind.LocalProcess;
        _quota = quota;
        _requiredCapabilities = requiredCapabilities;
        _job = job;
        _appContainer = appContainer;
        _workingDirectory = Path.GetFullPath(workingDirectory);
        _executable = executable;
        _timeProvider = timeProvider;
        _onCompleted = onCompleted;
        _startedAt = timeProvider.GetUtcNow();
        _cancellationRegistration = cancellationToken.Register(
            static state => ((BrokeredProcess)state!).RequestTermination(
                ExecutionTerminationReason.Cancelled),
            this);
    }

    public Process Process { get; }

    public StreamWriter StandardInput =>
        _appContainer?.StandardInput ?? Process.StandardInput;

    public StreamReader StandardOutput =>
        _appContainer?.StandardOutput ?? Process.StandardOutput;

    public StreamReader StandardError =>
        _appContainer?.StandardError ?? Process.StandardError;

    public SandboxLease Lease { get; }

    public ExecutionProfile Profile { get; }

    public ExecutionBackendKind Backend { get; }

    public Task<ExecutionReceipt> Completion =>
        Volatile.Read(ref _completion)
        ?? throw new InvalidOperationException("Process monitoring has not started.");

    public long OutputBytes => Interlocked.Read(ref _outputBytes);

    public long OutputLimitBytes => _quota.MaxOutputBytes;

    public bool OutputQuotaExceeded => OutputBytes > OutputLimitBytes;

    public bool HasExited
    {
        get
        {
            try
            {
                return Process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }
    }

    public bool AccountOutput(long byteCount)
    {
        if (byteCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteCount));
        }
        if (byteCount == 0)
        {
            return !OutputQuotaExceeded;
        }

        var total = Interlocked.Add(ref _outputBytes, byteCount);
        if (total <= _quota.MaxOutputBytes)
        {
            return true;
        }

        RequestTermination(ExecutionTerminationReason.OutputLimitExceeded);
        return false;
    }

    public bool AccountOutput(string text, Encoding? encoding = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        return AccountOutput((encoding ?? Encoding.UTF8).GetByteCount(text));
    }

    internal bool TryResetOutputAccountingForNextOperation()
    {
        if (HasExited || Volatile.Read(ref _requestedReason) >= 0)
        {
            return false;
        }

        Interlocked.Exchange(ref _outputBytes, 0);
        return true;
    }

    public ValueTask<ExecutionReceipt> CompleteAsync(
        CancellationToken cancellationToken = default) =>
        new(Completion.WaitAsync(cancellationToken));

    public void Kill() => RequestTermination(ExecutionTerminationReason.Killed);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (!HasExited)
        {
            RequestTermination(ExecutionTerminationReason.Killed);
        }
        try
        {
            await Completion.ConfigureAwait(false);
        }
        catch
        {
        }
        if (_appContainer is not null)
        {
            await _appContainer.DisposeAsync().ConfigureAwait(false);
        }
        else
        {
            Process.Dispose();
        }
    }

    internal void TerminateForBrokerDisposal() =>
        RequestTermination(ExecutionTerminationReason.BrokerDisposed);

    internal void StartMonitoring()
    {
        if (Interlocked.Exchange(ref _monitorStarted, 1) != 0)
        {
            throw new InvalidOperationException("Process monitoring has already started.");
        }
        Volatile.Write(ref _completion, MonitorAsync());
    }

    internal void TakeLeaseOwnership()
    {
        if (Interlocked.Exchange(ref _ownsLease, 1) == 0)
        {
            _ = ReleaseOwnedLeaseAsync();
        }
    }

    private async Task ReleaseOwnedLeaseAsync()
    {
        try
        {
            await Completion.ConfigureAwait(false);
        }
        catch
        {
        }
        try
        {
            await Lease.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task<ExecutionReceipt> MonitorAsync()
    {
        var exitTask = WaitForExitAsync(Process);
        var deadline = _startedAt + _quota.MaxExecutionTime;
        try
        {
            while (!exitTask.IsCompleted)
            {
                var now = _timeProvider.GetUtcNow();
                if (Lease.IsExpired)
                {
                    RequestTermination(ExecutionTerminationReason.LeaseExpired);
                }
                else if (now >= deadline)
                {
                    RequestTermination(ExecutionTerminationReason.TimedOut);
                }
                else if (TryReadCpuTime(Process, out var cpuTime)
                         && cpuTime > _quota.MaxCpuTime)
                {
                    RequestTermination(ExecutionTerminationReason.CpuLimitExceeded);
                }
                else if (TryReadWorkingSet(Process, out var bytes)
                         && bytes > _quota.MaxMemoryBytes)
                {
                    RequestTermination(ExecutionTerminationReason.MemoryLimitExceeded);
                }

                var remaining = deadline - now;
                var delay = remaining <= TimeSpan.Zero
                    ? TimeSpan.FromMilliseconds(1)
                    : TimeSpan.FromMilliseconds(Math.Min(200, remaining.TotalMilliseconds));
                await Task.WhenAny(exitTask, Task.Delay(delay)).ConfigureAwait(false);
            }

            await exitTask.ConfigureAwait(false);
        }
        catch
        {
            RequestTermination(ExecutionTerminationReason.Failed);
            try
            {
                await WaitForExitAsync(Process).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        var completedAt = _timeProvider.GetUtcNow();
        var exitCode = TryGetExitCode(Process);
        var requested = Volatile.Read(ref _requestedReason);
        var reason = requested >= 0
            ? (ExecutionTerminationReason)requested
            : _job?.TryGetLimitTerminationReason() is { } limitReason
                ? limitReason
            : exitCode == 0
                ? ExecutionTerminationReason.Completed
                : ExecutionTerminationReason.Failed;
        var receipt = new ExecutionReceipt
        {
            LeaseId = Lease.Id,
            ProfileId = Profile.Id,
            Operation = "process",
            Backend = Backend,
            RequiredCapabilities = _requiredCapabilities,
            WorkingDirectory = _workingDirectory,
            Executable = _executable,
            StartedAt = _startedAt,
            CompletedAt = completedAt,
            ExitCode = exitCode,
            Reason = reason,
            OutputBytes = OutputBytes,
            OutputLimitBytes = _quota.MaxOutputBytes,
            MemoryLimitBytes = _quota.MaxMemoryBytes,
            CpuLimit = _quota.MaxCpuTime,
            ProcessLimit = _quota.MaxProcessCount,
            NetworkAllowed = Profile.Capabilities.HasFlag(ExecutionCapability.Network),
            GrantId = Lease.GrantId,
            ApprovalRequestId = Lease.ApprovalRequestId,
            Detail = BuildDetail(reason),
        };

        try
        {
            _cancellationRegistration.Dispose();
        }
        catch
        {
        }
        try
        {
            _job?.Dispose();
        }
        catch
        {
        }
        try
        {
            Lease.UnregisterProcess();
        }
        catch
        {
        }
        try
        {
            _onCompleted(receipt);
        }
        catch
        {
        }
        return receipt;
    }

    private void RequestTermination(ExecutionTerminationReason reason)
    {
        _ = Interlocked.CompareExchange(
            ref _requestedReason,
            (int)reason,
            -1);
        try
        {
            _job?.Terminate((uint)(128 + Math.Max(1, (int)reason)));
        }
        catch
        {
        }
        try
        {
            if (!Process.HasExited)
            {
                Process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }
    }

    private string? BuildDetail(ExecutionTerminationReason reason)
    {
        var details = new List<string>();
        var reasonDetail = reason switch
        {
            ExecutionTerminationReason.TimedOut =>
                $"Execution exceeded {_quota.MaxExecutionTime}.",
            ExecutionTerminationReason.MemoryLimitExceeded =>
                $"Execution exceeded {_quota.MaxMemoryBytes:N0} bytes of memory.",
            ExecutionTerminationReason.CpuLimitExceeded =>
                $"Execution exceeded {_quota.MaxCpuTime} of CPU time.",
            ExecutionTerminationReason.ProcessLimitExceeded =>
                $"Execution exceeded {_quota.MaxProcessCount} processes.",
            ExecutionTerminationReason.OutputLimitExceeded =>
                $"Execution exceeded {_quota.MaxOutputBytes:N0} output bytes.",
            ExecutionTerminationReason.LeaseExpired => "The sandbox lease expired.",
            _ => null,
        };
        if (reasonDetail is not null)
        {
            details.Add(reasonDetail);
        }
        if (Lease.SupplementaryScopes.Count > 0)
        {
            details.Add(
                "Supplementary scopes: "
                + string.Join(", ", Lease.SupplementaryScopes.Select(scope => scope.Path)));
        }
        if (_appContainer?.RuntimeDependencyRoots.Count > 0)
        {
            details.Add(
                "Read-only runtime scopes: "
                + string.Join(", ", _appContainer.RuntimeDependencyRoots));
        }
        if (_appContainer is { IsAppContainer: false })
        {
            details.Add(
                "AppContainer ACL preparation was unavailable; Windows Job Object compatibility isolation was used.");
        }
        return details.Count == 0 ? null : string.Join(" ", details);
    }

    private static async Task WaitForExitAsync(Process process)
    {
        try
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static bool TryReadWorkingSet(Process process, out long bytes)
    {
        bytes = 0;
        try
        {
            if (process.HasExited)
            {
                return false;
            }
            process.Refresh();
            bytes = process.WorkingSet64;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryReadCpuTime(Process process, out TimeSpan cpuTime)
    {
        cpuTime = TimeSpan.Zero;
        try
        {
            if (process.HasExited)
            {
                return false;
            }
            process.Refresh();
            cpuTime = process.TotalProcessorTime;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static int? TryGetExitCode(Process process)
    {
        try
        {
            return process.HasExited ? process.ExitCode : null;
        }
        catch
        {
            return null;
        }
    }
}
