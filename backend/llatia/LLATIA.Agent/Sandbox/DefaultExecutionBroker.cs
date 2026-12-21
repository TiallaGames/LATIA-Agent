using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using LLATIA.Core.Text;
using LLATIA.Observability;
using LLATIA.Agent.Recovery;
using LLATIA.Agent.SafetyTwin;

namespace LLATIA.Agent.Sandbox;

public sealed class DefaultExecutionBroker : IExecutionBroker
{
    public event Action<ExecutionReceipt>? ReceiptRecorded;
    public const string ReadOnlyProfileId = "read-only";
    public const string PluginHostProfileId = "plugin-host";
    public const string FullHostProfileId = "full-host";
    private const int MaximumReceipts = 200;
    private const int MaximumWindowsProcessLaunchAttempts = 3;
    private const ExecutionCapability ApprovalRequiredCapabilities =
        ExecutionCapability.Network
        | ExecutionCapability.HostRead
        | ExecutionCapability.HostWrite
        | ExecutionCapability.Docker
        | ExecutionCapability.Wsl2;

    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;
    private static readonly string[] BaselineEnvironmentVariables =
    [
        "PATH", "PATHEXT", "SystemRoot", "WINDIR", "COMSPEC", "NUMBER_OF_PROCESSORS",
        "PROCESSOR_ARCHITECTURE", "PROCESSOR_IDENTIFIER", "LANG", "LC_ALL", "TERM",
        "DOTNET_ROOT", "DOTNET_CLI_TELEMETRY_OPTOUT", "GIT_CONFIG_NOSYSTEM",
    ];
    private static readonly string[] PluginHostEnvironmentVariables =
    [
        "SystemRoot", "WINDIR",
    ];
    private static readonly string[] SecretEnvironmentSuffixes =
    [
        "_API_KEY", "_TOKEN", "_SECRET", "_PASSWORD", "_CREDENTIAL", "_PRIVATE_KEY",
        "_CONNECTION_STRING",
    ];

    private readonly string _brokerId = $"broker_{Guid.NewGuid():N}";
    private readonly TimeProvider _timeProvider;
    private readonly IStandardTelemetry? _telemetry;
    private readonly IReadOnlyList<ExecutionProfile> _profiles;
    private readonly IReadOnlyDictionary<string, ExecutionProfile> _profilesById;
    private readonly ConcurrentDictionary<string, SandboxLease> _leases =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(int ProcessId, Guid InstanceId), BrokeredProcess>
        _processes = new();
    private readonly ConcurrentQueue<ExecutionReceipt> _receipts = new();
    private readonly SandboxStorage _sandboxStorage;
    private readonly SandboxLeaseJournal _leaseJournal;
    private readonly IOperationLedger? _operationLedger;
    private int _receiptCount;
    private int _disposed;
    private static int _legacyStartWarningWritten;

    public DefaultExecutionBroker(
        IEnumerable<ExecutionProfile>? profiles = null,
        TimeProvider? timeProvider = null,
        IStandardTelemetry? telemetry = null,
        IOperationLedger? operationLedger = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _telemetry = telemetry;
        _operationLedger = operationLedger;
        var configuredProfiles = profiles?.ToArray();
        var configured = configuredProfiles is { Length: > 0 }
            ? configuredProfiles
            : CreateBuiltInProfiles().ToArray();

        foreach (var profile in configured)
        {
            ArgumentNullException.ThrowIfNull(profile);
            profile.Validate();
            _ = ResolveSupportedBackend(profile.PreferredBackend);
            if (string.Equals(profile.Id, FullHostProfileId, StringComparison.OrdinalIgnoreCase)
                || (profile.Capabilities & ApprovalRequiredCapabilities) != 0)
            {
                throw new ArgumentException(
                    $"Execution profile '{profile.Id}' contains capabilities that require a per-call approval grant.",
                    nameof(profiles));
            }
        }

        _profilesById = configured.ToDictionary(profile => profile.Id, StringComparer.Ordinal);
        if (!_profilesById.TryGetValue(ExecutionProfile.WorkspaceWriteProfileId, out var defaultProfile))
        {
            throw new ArgumentException(
                $"The '{ExecutionProfile.WorkspaceWriteProfileId}' profile is required.",
                nameof(profiles));
        }

        _profiles = configured;
        DefaultProfile = defaultProfile;
        Backends = CreateBackendDescriptors();
        _sandboxStorage = new SandboxStorage();
        _leaseJournal = new SandboxLeaseJournal(_brokerId, _timeProvider, _sandboxStorage);
    }

    public ExecutionProfile DefaultProfile { get; }

    public IReadOnlyList<ExecutionProfile> Profiles => _profiles;

    public IReadOnlyList<ExecutionBackendDescriptor> Backends { get; }

    public IReadOnlyList<ExecutionReceipt> RecentReceipts => _receipts
        .Reverse()
        .Take(MaximumReceipts)
        .ToArray();

    public IReadOnlyList<string> ActiveWorkspaceRoots => _leases.Values
        .Where(lease => !lease.IsReleased)
        .Select(lease => lease.AuthorizedWorkingDirectory ?? lease.WorkspaceRoot)
        .Distinct(PathComparer)
        .OrderBy(path => path, PathComparer)
        .ToArray();

    public ExecutionProfile ResolveProfile(string? profileId)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var id = string.IsNullOrWhiteSpace(profileId)
            ? DefaultProfile.Id
            : profileId.Trim();
        return _profilesById.TryGetValue(id, out var profile)
            ? profile
            : throw new InvalidOperationException($"Unknown execution profile '{id}'.");
    }

    public bool HasCapability(
        string workingDirectory,
        string? profileId,
        ExecutionCapability capability)
    {
        try
        {
            _ = NormalizeWorkspaceRoot(workingDirectory);
            var profile = ResolveProfile(profileId);
            return (profile.Capabilities & capability) == capability;
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or IOException
                or UnauthorizedAccessException
                or InvalidOperationException)
        {
            return false;
        }
    }

    public bool IsPathAllowed(
        string workingDirectory,
        string? profileId,
        string path,
        ExecutionPathAccess access)
    {
        try
        {
            _ = NormalizeAndAuthorizePath(workingDirectory, profileId, path, access);
            return true;
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or IOException
                or UnauthorizedAccessException
                or InvalidOperationException)
        {
            return false;
        }
    }

    public string NormalizeAndAuthorizePath(
        string workingDirectory,
        string? profileId,
        string path,
        ExecutionPathAccess access)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (access == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(access));
        }

        var workspace = NormalizeWorkspaceRoot(workingDirectory);
        var candidate = Path.GetFullPath(
            Path.IsPathFullyQualified(path) ? path : Path.Combine(workspace, path));
        var profile = ResolveProfile(profileId);
        var requiresWrite = (access & (ExecutionPathAccess.Write
                                       | ExecutionPathAccess.Delete
                                       | ExecutionPathAccess.MoveSource
                                       | ExecutionPathAccess.MoveDestination)) != 0;
        var requiresRead = (access & (ExecutionPathAccess.Read
                                      | ExecutionPathAccess.MoveSource)) != 0;
        var insideWorkspace = IsWithin(candidate, workspace);

        if (requiresRead
            && !insideWorkspace
            && !profile.Capabilities.HasFlag(ExecutionCapability.HostRead))
        {
            throw new UnauthorizedAccessException("The execution profile cannot read outside the workspace.");
        }
        if (requiresWrite
            && !insideWorkspace
            && !profile.Capabilities.HasFlag(ExecutionCapability.HostWrite))
        {
            throw new UnauthorizedAccessException("The execution profile cannot write outside the workspace.");
        }
        if (insideWorkspace
            && requiresRead
            && !profile.Capabilities.HasFlag(ExecutionCapability.WorkspaceRead))
        {
            throw new UnauthorizedAccessException("The execution profile has no workspace read capability.");
        }
        if (insideWorkspace
            && requiresWrite
            && !profile.Capabilities.HasFlag(ExecutionCapability.WorkspaceWrite))
        {
            throw new UnauthorizedAccessException("The execution profile has no workspace write capability.");
        }

        RejectReparseEscape(workspace, candidate, requiresWrite);
        SafetyTwinRuntime.AuthorizePath(candidate, access);
        return candidate;
    }

    public SandboxLease AcquireLease(
        string workingDirectory,
        string? profileId = null,
        TimeSpan? lifetime = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var workspace = NormalizeWorkspaceRoot(workingDirectory);
        var profile = ResolveProfile(profileId);
        return CreateLease(workspace, profile, lifetime);
    }

    public SandboxLease AcquireLease(ExecutionLeaseRequest request)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Grant);

        var capabilityRequest = request.ToCapabilityRequest().NormalizeAndValidate();
        var workspace = NormalizeWorkspaceRoot(capabilityRequest.WorkspaceRoot);
        var workingDirectory = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(capabilityRequest.WorkingDirectory));
        if (!Directory.Exists(workingDirectory))
        {
            throw new DirectoryNotFoundException(
                $"Approved working directory does not exist: {workingDirectory}");
        }
        RejectReparsePathComponents(
            workingDirectory,
            "An approved working directory cannot traverse a reparse point.");

        var baseProfile = ResolveProfile(capabilityRequest.BaseProfileId);
        if ((baseProfile.Capabilities & ExecutionCapability.ApprovalRequired) != 0)
        {
            throw new InvalidOperationException(
                "A base execution profile cannot contain approval-required capabilities.");
        }
        if (capabilityRequest.Capabilities.HasFlag(ExecutionCapability.HostWrite)
            && !capabilityRequest.Capabilities.HasFlag(ExecutionCapability.HostRead))
        {
            throw new UnauthorizedAccessException(
                "Host write requires host read for the approved working-directory scope.");
        }
        if (!IsWithin(workingDirectory, workspace)
            && !capabilityRequest.Capabilities.HasFlag(ExecutionCapability.HostRead))
        {
            throw new UnauthorizedAccessException(
                "An external working directory requires a host-read capability grant.");
        }
        if (!request.Grant.TryConsume(capabilityRequest, out var consumed)
            || consumed is null)
        {
            throw new UnauthorizedAccessException(
                "The execution capability grant is invalid, expired, mismatched, or already consumed.");
        }

        var effectiveLifetime = request.Lifetime
                                ?? capabilityRequest.MaximumLeaseLifetime
                                ?? TimeSpan.FromMinutes(10);
        if (capabilityRequest.MaximumLeaseLifetime is { } approvedLifetime
            && effectiveLifetime > approvedLifetime)
        {
            throw new UnauthorizedAccessException(
                "The requested lease lifetime exceeds the approved capability scope.");
        }
        var effectiveProfile = baseProfile with
        {
            Capabilities = baseProfile.Capabilities | capabilityRequest.Capabilities,
            LeaseLifetime = Min(baseProfile.LeaseLifetime, effectiveLifetime),
        };
        if (consumed.Unrestricted)
        {
            effectiveProfile = effectiveProfile with
            {
                Id = FullHostProfileId,
                PreferredBackend = OperatingSystem.IsWindows()
                    ? ExecutionBackendKind.WindowsJobObject : ExecutionBackendKind.LocalProcess,
            };
        }
        return CreateLease(
            workspace,
            effectiveProfile,
            effectiveLifetime,
            workingDirectory,
            consumed.GrantId,
            consumed.ApprovalRequestId);
    }

    private SandboxLease CreateLease(
        string workspace,
        ExecutionProfile profile,
        TimeSpan? lifetime,
        string? authorizedWorkingDirectory = null,
        string? grantId = null,
        string? approvalRequestId = null)
    {
        CleanupStaleLeases();
        _ = _leaseJournal.CleanupStale(
            workspace,
            _leases.Keys.ToHashSet(StringComparer.Ordinal));
        var effectiveLifetime = lifetime ?? profile.LeaseLifetime;
        if (effectiveLifetime <= TimeSpan.Zero || effectiveLifetime > profile.LeaseLifetime)
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime));
        }

        var now = _timeProvider.GetUtcNow();
        var backend = ResolveSupportedBackend(profile.PreferredBackend);
        var leaseId = $"lease_{Guid.NewGuid():N}";
        var privateRoot = _sandboxStorage.ResolvePrivateRoot(workspace, leaseId);
        var supplementaryScopes = GitWorktreeMetadataResolver.Resolve(
            workspace,
            profile.Capabilities.HasFlag(ExecutionCapability.WorkspaceWrite));
        var lease = new SandboxLease(
            leaseId,
            _brokerId,
            profile,
            workspace,
            privateRoot,
            backend,
            now,
            now + effectiveLifetime,
            _timeProvider,
            ReleaseLeaseAsync,
            supplementaryScopes,
            authorizedWorkingDirectory,
            grantId,
            approvalRequestId);
        if (!_leases.TryAdd(lease.Id, lease))
        {
            throw new InvalidOperationException("A unique sandbox lease could not be allocated.");
        }

        OperationRecord? ledgerOperation = null;
        var journalStarted = false;
        try
        {
            if (_operationLedger is not null)
            {
                ledgerOperation = _operationLedger.PrepareAsync(new OperationPrepareRequest
                {
                    Kind = "sandbox-lease",
                    IdempotencyKey = leaseId,
                    LegacyReceiptId = leaseId,
                    RetryPolicy = OperationRetryPolicy.PreparedOnly,
                    SafetyRequirements = OperationSafetyRequirement.Sandbox
                                         | OperationSafetyRequirement.Permission,
                }).GetAwaiter().GetResult();
                ledgerOperation = _operationLedger.MarkStartedAsync(ledgerOperation.Id)
                    .GetAwaiter().GetResult();
            }
            RecoveryFaultInjector.Hit(RecoveryFaultInjector.SandboxBeforeLeaseJournal);
            journalStarted = true;
            _leaseJournal.Write(lease);
            RecoveryFaultInjector.Hit(RecoveryFaultInjector.SandboxAfterLeaseJournal);
            if (_operationLedger is not null && ledgerOperation is not null)
            {
                ledgerOperation = _operationLedger.MarkSideEffectCommittedAsync(
                        ledgerOperation.Id,
                        "lease-journal-written",
                        leaseId)
                    .GetAwaiter().GetResult();
                _ = _operationLedger.CompleteAsync(ledgerOperation.Id, "lease-active")
                    .GetAwaiter().GetResult();
            }
        }
        catch (Exception exception)
        {
            if (_operationLedger is not null && ledgerOperation is not null)
            {
                try
                {
                    _ = _operationLedger.FailAsync(
                            ledgerOperation.Id,
                            "sandbox-lease-" + exception.GetType().Name,
                            definitelyNotStarted: !journalStarted)
                        .GetAwaiter().GetResult();
                }
                catch { }
            }
            _leases.TryRemove(lease.Id, out _);
            lease.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }

        return lease;
    }

    public ValueTask<BrokeredProcess> StartProcessAsync(
        ProcessStartInfo startInfo,
        SandboxLease lease,
        CancellationToken cancellationToken = default) =>
        StartProcessCoreAsync(
            startInfo,
            lease,
            new ExecutionProcessOptions(),
            cancellationToken);

    public ValueTask<BrokeredProcess> StartProcessAsync(
        ProcessStartInfo startInfo,
        string workingDirectory,
        string? profileId = null,
        CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _legacyStartWarningWritten, 1) == 0)
        {
            Trace.TraceWarning(
                "IExecutionBroker.StartProcessAsync(startInfo, workingDirectory, profileId) is deprecated; acquire an explicit SandboxLease instead.");
        }
        var lease = AcquireLease(workingDirectory, profileId);
        return StartAndTransferLeaseAsync(startInfo, lease, cancellationToken);
    }

    public async ValueTask<BrokeredProcess> StartProcessAsync(
        ProcessStartInfo startInfo,
        SandboxLease lease,
        ExecutionProcessOptions options,
        CancellationToken cancellationToken = default) =>
        await StartProcessCoreAsync(
                startInfo,
                lease,
                options,
                cancellationToken)
            .ConfigureAwait(false);

    private async ValueTask<BrokeredProcess> StartProcessCoreAsync(
        ProcessStartInfo startInfo,
        SandboxLease lease,
        ExecutionProcessOptions options,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(startInfo);
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateLease(lease);
        ValidateProcessRequest(startInfo, options);
        var quota = ReduceQuota(lease.Profile.Quota, options);
        quota.Validate();

        if (!lease.HasCapability(options.RequiredCapabilities))
        {
            throw new UnauthorizedAccessException(
                $"Execution profile '{lease.Profile.Id}' does not grant {options.RequiredCapabilities}.");
        }
        SafetyTwinRuntime.AuthorizeProcess(startInfo.FileName, options.RequiredCapabilities, lease.IsFullAccess);
        if (!lease.TryRegisterProcess())
        {
            RecordReceipt(new ExecutionReceipt
            {
                LeaseId = lease.Id,
                ProfileId = lease.Profile.Id,
                Operation = "process",
                Backend = lease.Backend,
                RequiredCapabilities = options.RequiredCapabilities,
                WorkingDirectory = lease.AuthorizedWorkingDirectory ?? lease.WorkspaceRoot,
                Executable = startInfo.FileName,
                Reason = ExecutionTerminationReason.ProcessLimitExceeded,
                ProcessLimit = lease.Profile.Quota.MaxProcessCount,
                NetworkAllowed = lease.Profile.Capabilities.HasFlag(ExecutionCapability.Network),
                GrantId = lease.GrantId,
                ApprovalRequestId = lease.ApprovalRequestId,
            });
            throw new InvalidOperationException("The sandbox process quota has been reached.");
        }

        WindowsJobObject? job = null;
        WindowsAppContainerProcess? appContainer = null;
        Process? process = null;
        (int ProcessId, Guid InstanceId)? processKey = null;
        OperationRecord? ledgerOperation = null;
        var processStarted = false;
        try
        {
            if (_operationLedger is not null)
            {
                ledgerOperation = await _operationLedger.PrepareAsync(new OperationPrepareRequest
                {
                    Kind = "sandbox-process",
                    IdempotencyKey = $"{lease.Id}:process:{Guid.NewGuid():N}",
                    LegacyReceiptId = lease.Id,
                    RetryPolicy = OperationRetryPolicy.Never,
                    SafetyRequirements = OperationSafetyRequirement.Sandbox
                                         | OperationSafetyRequirement.Permission
                                         | (options.RequiredCapabilities.HasFlag(ExecutionCapability.Network)
                                             ? OperationSafetyRequirement.NetworkPolicy
                                             : OperationSafetyRequirement.None),
                }, cancellationToken).ConfigureAwait(false);
                ledgerOperation = await _operationLedger.MarkStartedAsync(
                    ledgerOperation.Id,
                    cancellationToken).ConfigureAwait(false);
            }
            PrepareStartInfo(startInfo, lease);
            RecoveryFaultInjector.Hit(RecoveryFaultInjector.SandboxBeforeProcessStart);
            if (lease.Backend == ExecutionBackendKind.WindowsAppContainer)
            {
                try
                {
                    appContainer = await LaunchWindowsProcessWithRetryAsync(
                            () => WindowsAppContainer.Launch(startInfo, lease, quota),
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (AppContainerAclUnavailableException) when (
                    !string.Equals(
                        lease.Profile.Id,
                        PluginHostProfileId,
                        StringComparison.Ordinal))
                {
                    appContainer = await LaunchWindowsProcessWithRetryAsync(
                            () => WindowsAppContainer.LaunchJobOnly(startInfo, lease, quota),
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                process = appContainer.Process;
                job = appContainer.Job;
                processStarted = true;
            }
            else if (lease.Backend == ExecutionBackendKind.WindowsJobObject)
            {
                appContainer = await LaunchWindowsProcessWithRetryAsync(
                        () => WindowsAppContainer.LaunchJobOnly(startInfo, lease, quota),
                        cancellationToken)
                    .ConfigureAwait(false);
                process = appContainer.Process;
                job = appContainer.Job;
                processStarted = true;
            }
            else if (lease.Backend == ExecutionBackendKind.LocalProcess)
            {
                process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
                if (!process.Start())
                {
                    throw new InvalidOperationException("The brokered process did not start.");
                }
                processStarted = true;
            }
            else
            {
                throw new InvalidOperationException(
                    $"Execution backend '{lease.Backend}' is not implemented.");
            }
            RecoveryFaultInjector.Hit(RecoveryFaultInjector.SandboxAfterProcessStart);
            if (_operationLedger is not null && ledgerOperation is not null)
            {
                ledgerOperation = await _operationLedger.MarkSideEffectCommittedAsync(
                    ledgerOperation.Id,
                    "process-started",
                    process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    CancellationToken.None).ConfigureAwait(false);
            }

            var registrationKey = (process.Id, Guid.NewGuid());
            processKey = registrationKey;
            var brokered = new BrokeredProcess(
                process,
                lease,
                quota,
                options.RequiredCapabilities,
                job,
                appContainer,
                startInfo.WorkingDirectory,
                startInfo.FileName,
                _timeProvider,
                cancellationToken,
                receipt =>
                {
                    _processes.TryRemove(registrationKey, out _);
                    RecordReceipt(receipt);
                    if (_operationLedger is not null && ledgerOperation is not null)
                    {
                        try
                        {
                            _ = _operationLedger.CompleteAsync(
                                    ledgerOperation.Id,
                                    receipt.Succeeded ? "process-completed" : "process-failed",
                                    CancellationToken.None)
                                .GetAwaiter().GetResult();
                        }
                        catch { }
                    }
                });
            if (!_processes.TryAdd(registrationKey, brokered))
            {
                throw new InvalidOperationException(
                    "The brokered process could not be registered.");
            }
            brokered.StartMonitoring();
            SafetyTwinRuntime.CommitProcess(startInfo.FileName);
            return brokered;
        }
        catch (Exception exception)
        {
            if (_operationLedger is not null && ledgerOperation is not null)
            {
                try
                {
                    _ = await _operationLedger.FailAsync(
                        ledgerOperation.Id,
                        "process-start-" + exception.GetType().Name,
                        definitelyNotStarted: !processStarted,
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            }
            if (processKey is { } registeredKey)
            {
                _processes.TryRemove(registeredKey, out _);
            }
            try
            {
                if (appContainer is not null)
                {
                    await appContainer.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    job?.Dispose();
                    process?.Dispose();
                }
            }
            catch
            {
            }
            finally
            {
                lease.UnregisterProcess();
                RecordReceipt(new ExecutionReceipt
                {
                    LeaseId = lease.Id,
                    ProfileId = lease.Profile.Id,
                    Operation = "process",
                    Backend = lease.Backend,
                    RequiredCapabilities = options.RequiredCapabilities,
                    WorkingDirectory = string.IsNullOrWhiteSpace(startInfo.WorkingDirectory)
                        ? lease.AuthorizedWorkingDirectory ?? lease.WorkspaceRoot
                        : startInfo.WorkingDirectory,
                    Executable = startInfo.FileName,
                    Reason = ExecutionTerminationReason.StartFailed,
                    OutputLimitBytes = quota.MaxOutputBytes,
                    MemoryLimitBytes = quota.MaxMemoryBytes,
                    ProcessLimit = quota.MaxProcessCount,
                    NetworkAllowed = lease.Profile.Capabilities.HasFlag(ExecutionCapability.Network),
                    GrantId = lease.GrantId,
                    ApprovalRequestId = lease.ApprovalRequestId,
                    Detail = exception.GetType().Name,
                });
            }
            throw;
        }
    }

    public ExecutionReceipt RecordReceipt(ExecutionReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        _receipts.Enqueue(receipt);
        Interlocked.Increment(ref _receiptCount);
        while (Volatile.Read(ref _receiptCount) > MaximumReceipts
               && _receipts.TryDequeue(out _))
        {
            Interlocked.Decrement(ref _receiptCount);
        }
        var duration = Math.Max(0, (receipt.CompletedAt - receipt.StartedAt).TotalMilliseconds);
        var attributes = new Dictionary<string, object?>
        {
            ["operation"] = receipt.Operation,
            ["backend"] = receipt.Backend,
            ["profile"] = receipt.ProfileId,
            ["reason"] = receipt.Reason,
            ["success"] = receipt.Succeeded,
            ["bytes"] = receipt.OutputBytes,
            ["duration.ms"] = duration,
        };
        _telemetry?.RecordEvent(
            StandardEventKind.Sandbox,
            "sandbox.receipt",
            "complete",
            receipt.Succeeded ? "ok" : "error",
            attributes: attributes);
        _telemetry?.RecordMetric(StandardMetricKind.SandboxLatencyMs, duration, attributes);
        try { ReceiptRecorded?.Invoke(receipt); } catch { }
        return receipt;
    }

    public int CleanupStaleLeases()
    {
        var removed = 0;
        foreach (var pair in _leases)
        {
            if (!pair.Value.IsExpired || !_leases.TryRemove(pair.Key, out var stale))
            {
                continue;
            }
            removed++;
            _ = stale.DisposeAsync();
        }
        return removed;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var processes = _processes.Values.ToArray();
        foreach (var process in processes)
        {
            try
            {
                process.TerminateForBrokerDisposal();
            }
            catch
            {
            }
        }
        foreach (var process in processes)
        {
            try
            {
                await process.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
        _processes.Clear();

        var leases = _leases.Values.ToArray();
        foreach (var lease in leases)
        {
            try
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
        _leases.Clear();
        try
        {
            _leaseJournal.Dispose();
        }
        catch
        {
        }
    }

    private static async ValueTask<WindowsAppContainerProcess> LaunchWindowsProcessWithRetryAsync(
        Func<WindowsAppContainerProcess> launch,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(launch);
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return launch();
            }
            catch (Win32Exception exception) when (
                attempt < MaximumWindowsProcessLaunchAttempts
                && IsTransientWindowsProcessLaunchFailure(exception.NativeErrorCode))
            {
                await Task.Delay(
                    TimeSpan.FromMilliseconds(50 * attempt),
                    cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static bool IsTransientWindowsProcessLaunchFailure(int nativeErrorCode) =>
        nativeErrorCode is
            4
            or 8
            or 170
            or 1450
            or 1451
            or 1816
            or 1237;

    private async ValueTask<BrokeredProcess> StartAndTransferLeaseAsync(
        ProcessStartInfo startInfo,
        SandboxLease lease,
        CancellationToken cancellationToken)
    {
        try
        {
            var process = await StartProcessAsync(startInfo, lease, cancellationToken)
                .ConfigureAwait(false);
            process.TakeLeaseOwnership();
            return process;
        }
        catch
        {
            await lease.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private ValueTask ReleaseLeaseAsync(SandboxLease lease)
    {
        _leases.TryRemove(lease.Id, out _);
        _leaseJournal.Release(lease);
        return ValueTask.CompletedTask;
    }

    private void ValidateLease(SandboxLease lease)
    {
        if (!string.Equals(lease.BrokerId, _brokerId, StringComparison.Ordinal)
            || !_leases.ContainsKey(lease.Id))
        {
            throw new InvalidOperationException("The sandbox lease belongs to another broker or is stale.");
        }
        if (lease.IsExpired)
        {
            throw new InvalidOperationException("The sandbox lease has expired.");
        }
    }

    private static ExecutionQuota ReduceQuota(
        ExecutionQuota profileQuota,
        ExecutionProcessOptions options) => new()
        {
            MaxExecutionTime = options.Timeout is { } timeout
                ? Min(timeout, profileQuota.MaxExecutionTime)
                : profileQuota.MaxExecutionTime,
            MaxCpuTime = profileQuota.MaxCpuTime,
            MaxMemoryBytes = profileQuota.MaxMemoryBytes,
            MaxProcessCount = profileQuota.MaxProcessCount,
            MaxOutputBytes = options.MaxOutputBytes is { } output
                ? Math.Min(output, profileQuota.MaxOutputBytes)
                : profileQuota.MaxOutputBytes,
        };

    private static void ValidateProcessRequest(
        ProcessStartInfo startInfo,
        ExecutionProcessOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(startInfo.FileName);
        if (!options.RequiredCapabilities.HasFlag(ExecutionCapability.ExecuteProcess))
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "Starting a process must require the ExecuteProcess capability.");
        }
        if (options.Timeout is { } timeout && timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "The process timeout must be positive.");
        }
        if (options.MaxOutputBytes is { } outputBytes && outputBytes < 1_024)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "The process output limit must be at least 1,024 bytes.");
        }
    }

    private static void PrepareStartInfo(ProcessStartInfo startInfo, SandboxLease lease)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(startInfo.FileName);
        startInfo.UseShellExecute = false;
        startInfo.CreateNoWindow = true;
        Utf8Text.ConfigureRedirectedStandardStreams(startInfo);
        var requestedCwd = string.IsNullOrWhiteSpace(startInfo.WorkingDirectory)
            ? lease.WorkspaceRoot
            : startInfo.WorkingDirectory;
        startInfo.WorkingDirectory = AuthorizeWorkingDirectory(lease, requestedCwd);

        var requested = startInfo.Environment
            .Where(pair => !string.IsNullOrWhiteSpace(pair.Key)
                           && pair.Value is not null
                           && !LooksSecret(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.OrdinalIgnoreCase);
        if (lease.IsFullAccess)
        {
            startInfo.Environment.Clear();
            foreach (var pair in requested)
                if (!pair.Key.StartsWith("LLATIA_EMBED_", StringComparison.OrdinalIgnoreCase))
                    startInfo.Environment[pair.Key] = pair.Value;
            return;
        }
        startInfo.Environment.Clear();
        var strictPluginHost = string.Equals(
            lease.Profile.Id,
            PluginHostProfileId,
            StringComparison.Ordinal);
        var allowedNames = strictPluginHost
            ? PluginHostEnvironmentVariables
            : BaselineEnvironmentVariables
                .Concat(lease.Profile.AllowedEnvironmentVariables)
                .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var name in allowedNames)
        {
            if (LooksSecret(name))
            {
                continue;
            }
            var value = requested.GetValueOrDefault(name)
                        ?? Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value))
            {
                startInfo.Environment[name] = value;
            }
        }

        var privateRoot = lease.PrivateRoot;
        if (!Directory.Exists(privateRoot) || IsReparsePoint(privateRoot))
        {
            throw new IOException(
                "The broker-owned sandbox private directory is missing or unsafe.");
        }
        startInfo.Environment["TMP"] = privateRoot;
        startInfo.Environment["TEMP"] = privateRoot;
        if (!strictPluginHost)
        {
            startInfo.Environment["HOME"] = privateRoot;
            startInfo.Environment["USERPROFILE"] = privateRoot;
            startInfo.Environment["LOCALAPPDATA"] = Path.Combine(privateRoot, "local");
            startInfo.Environment["APPDATA"] = Path.Combine(privateRoot, "roaming");
            startInfo.Environment["XDG_CONFIG_HOME"] = Path.Combine(privateRoot, "config");
            startInfo.Environment["XDG_CACHE_HOME"] = Path.Combine(privateRoot, "cache");
            startInfo.Environment["LLATIA_EXECUTION_PROFILE"] = lease.Profile.Id;
            startInfo.Environment["LLATIA_SANDBOX_LEASE"] = lease.Id;
            startInfo.Environment.TryAdd("PYTHONUTF8", "1");
            startInfo.Environment.TryAdd("PYTHONIOENCODING", "utf-8");
        }

        if (!strictPluginHost
            && !lease.Profile.Capabilities.HasFlag(ExecutionCapability.Network))
        {
            const string denyProxy = "http://127.0.0.1:9";
            startInfo.Environment["HTTP_PROXY"] = denyProxy;
            startInfo.Environment["HTTPS_PROXY"] = denyProxy;
            startInfo.Environment["ALL_PROXY"] = denyProxy;
            startInfo.Environment["NO_PROXY"] = string.Empty;
            startInfo.Environment["HF_HUB_OFFLINE"] = "1";
            startInfo.Environment["TRANSFORMERS_OFFLINE"] = "1";
            startInfo.Environment["PIP_NO_INDEX"] = "1";
            startInfo.Environment["NUGET_PACKAGES"] = Path.Combine(privateRoot, "nuget");
        }
    }

    private static string AuthorizeWorkingDirectory(SandboxLease lease, string value)
    {
        var candidate = Path.GetFullPath(
            Path.IsPathFullyQualified(value) ? value : Path.Combine(lease.WorkspaceRoot, value));
        if (!Directory.Exists(candidate))
        {
            throw new DirectoryNotFoundException($"Working directory does not exist: {candidate}");
        }
        if (!lease.IsFullAccess && !IsWithin(candidate, lease.WorkspaceRoot)
            && (!lease.HasCapability(ExecutionCapability.HostRead)
                || string.IsNullOrWhiteSpace(lease.AuthorizedWorkingDirectory)
                || !IsWithin(candidate, lease.AuthorizedWorkingDirectory)))
        {
            throw new UnauthorizedAccessException(
                "Process working directory is outside the approved sandbox scope.");
        }
        if (!lease.IsFullAccess) RejectReparseEscape(lease.WorkspaceRoot, candidate, write: false);
        return candidate;
    }

    private static string NormalizeWorkspaceRoot(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        if (!Directory.Exists(full))
        {
            throw new DirectoryNotFoundException($"Workspace does not exist: {full}");
        }
        RejectReparsePathComponents(
            full,
            "A sandbox workspace root cannot traverse a reparse point.");
        return full;
    }

    private static void RejectReparsePathComponents(string path, string message)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var volumeRoot = Path.GetPathRoot(full)
            ?? throw new IOException("A sandbox path has no filesystem root.");
        var current = Path.GetFullPath(volumeRoot);
        if (Directory.Exists(current) && IsReparsePoint(current))
        {
            throw new IOException(message);
        }
        foreach (var segment in Path.GetRelativePath(volumeRoot, full).Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if ((Directory.Exists(current) || File.Exists(current))
                && IsReparsePoint(current))
            {
                throw new IOException(message);
            }
        }
    }

    private static void RejectReparseEscape(string workspace, string candidate, bool write)
    {
        if (!IsWithin(candidate, workspace))
        {
            return;
        }

        var relative = Path.GetRelativePath(workspace, candidate);
        var current = workspace;
        var segments = relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < segments.Length; index++)
        {
            current = Path.Combine(current, segments[index]);
            var exists = File.Exists(current) || Directory.Exists(current);
            if (!exists)
            {
                if (write)
                {
                    return;
                }
                continue;
            }
            if (IsReparsePoint(current))
            {
                throw new IOException("Sandbox paths cannot traverse a reparse point or symbolic link.");
            }
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static bool IsWithin(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathFullyQualified(relative)
               && !string.Equals(relative, "..", StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool LooksSecret(string name)
    {
        var normalized = name.Trim().ToUpperInvariant();
        return normalized is "API_KEY" or "TOKEN" or "SECRET" or "PASSWORD" or "CREDENTIAL"
               || SecretEnvironmentSuffixes.Any(
                   suffix => normalized.EndsWith(suffix, StringComparison.Ordinal));
    }

    private static IReadOnlyList<ExecutionProfile> CreateBuiltInProfiles() =>
    [
        new ExecutionProfile
        {
            Id = ReadOnlyProfileId,
            Capabilities = ExecutionCapability.WorkspaceRead | ExecutionCapability.ExecuteProcess,
        },
        new ExecutionProfile
        {
            Id = PluginHostProfileId,
            Capabilities = ExecutionCapability.WorkspaceRead | ExecutionCapability.ExecuteProcess,
            LeaseLifetime = TimeSpan.FromHours(8),
            Quota = new ExecutionQuota
            {
                MaxExecutionTime = TimeSpan.FromHours(8),
                MaxCpuTime = TimeSpan.FromMinutes(30),
                MaxMemoryBytes = 256L * 1024 * 1024,
                MaxProcessCount = 1,
                MaxOutputBytes = 2L * 1024 * 1024,
            },
        },
        ExecutionProfile.WorkspaceWrite,
    ];

    private static ExecutionBackendKind ResolveSupportedBackend(
        ExecutionBackendKind preferredBackend) => preferredBackend switch
        {
            ExecutionBackendKind.WindowsAppContainer when OperatingSystem.IsWindows() =>
                ExecutionBackendKind.WindowsAppContainer,
            ExecutionBackendKind.WindowsAppContainer =>
                throw new PlatformNotSupportedException(
                    "The Windows AppContainer backend is available only on Windows."),
            ExecutionBackendKind.LocalProcess when !OperatingSystem.IsWindows() =>
                ExecutionBackendKind.LocalProcess,
            ExecutionBackendKind.LocalProcess =>
                throw new PlatformNotSupportedException(
                    "The uncontained local-process backend is disabled on Windows."),
            ExecutionBackendKind.WindowsJobObject when OperatingSystem.IsWindows() =>
                ExecutionBackendKind.WindowsJobObject,
            ExecutionBackendKind.WindowsJobObject =>
                throw new NotSupportedException(
                    "The Windows Job Object backend is available only on Windows."),
            ExecutionBackendKind.Docker =>
                throw new NotSupportedException("The Docker execution backend is not implemented."),
            ExecutionBackendKind.Wsl2 =>
                throw new NotSupportedException("The WSL2 execution backend is not implemented."),
            _ => throw new ArgumentOutOfRangeException(
                nameof(preferredBackend),
                preferredBackend,
                "The execution backend is unknown."),
        };

    private static IReadOnlyList<ExecutionBackendDescriptor> CreateBackendDescriptors() =>
    [
        new(
            ExecutionBackendKind.WindowsAppContainer,
            "windows-appcontainer-job",
            OperatingSystem.IsWindows(),
            EnforcesProcessIsolation: true,
            EnforcesNetworkIsolation: true,
            OperatingSystem.IsWindows() ? null : "Windows only"),
        new(
            ExecutionBackendKind.WindowsJobObject,
            "windows-job-object",
            OperatingSystem.IsWindows(),
            EnforcesProcessIsolation: true,
            EnforcesNetworkIsolation: false,
            OperatingSystem.IsWindows()
                ? "Compatibility backend for workspaces whose ACL cannot host a temporary AppContainer identity"
                : "Windows only"),
        new(
            ExecutionBackendKind.LocalProcess,
            "restricted-local",
            !OperatingSystem.IsWindows(),
            EnforcesProcessIsolation: false,
            EnforcesNetworkIsolation: false,
            OperatingSystem.IsWindows()
                ? "Disabled on Windows; use AppContainer"
                : "Minimal environment and broker path policy"),
        new(
            ExecutionBackendKind.Docker,
            "docker",
            false,
            EnforcesProcessIsolation: true,
            EnforcesNetworkIsolation: true,
            "Not implemented"),
        new(
            ExecutionBackendKind.Wsl2,
            "wsl2",
            false,
            EnforcesProcessIsolation: true,
            EnforcesNetworkIsolation: false,
            "Not implemented"),
    ];

    private static TimeSpan Min(TimeSpan left, TimeSpan right) => left <= right ? left : right;

    private static Exception MarshalError()
    {
        var code = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
        return code == 0 ? new InvalidOperationException("Unknown Win32 error.") : new Win32Exception(code);
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }
    }
}
