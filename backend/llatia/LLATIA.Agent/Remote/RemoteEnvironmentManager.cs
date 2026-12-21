using System.Collections.Concurrent;
using LLATIA.Agent.Execution.Backends;
using LLATIA.Agent.Network;
using LLATIA.Agent.Sandbox;
using LLATIA.Agent.Recovery;

namespace LLATIA.Agent.Remote;

public sealed class RemoteEnvironmentsChangedEventArgs : EventArgs
{
    public RemoteEnvironmentsChangedEventArgs(string environmentId, RemoteEnvironmentSnapshot snapshot)
    {
        EnvironmentId = environmentId;
        Snapshot = snapshot;
    }

    public string EnvironmentId { get; }

    public RemoteEnvironmentSnapshot Snapshot { get; }
}

public sealed class RemoteEnvironmentManager : IAsyncDisposable
{
    public const string LocalEnvironmentId = "local";
    private static readonly TimeSpan HeartbeatPeriod = TimeSpan.FromSeconds(20);
    private readonly IExecutionBroker _executionBroker;
    private readonly RemoteEnvironmentStorage _storage;
    private readonly RemoteOperationLedger _operationLedger;
    private readonly IOperationLedger? _globalOperationLedger;
    private readonly RemoteCapabilityAuthorizer _authorize;
    private readonly Func<INetworkPolicyBroker?> _networkPolicy;
    private readonly ConcurrentDictionary<string, RemoteEnvironmentDefinition> _definitions =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RemoteEnvironmentSnapshot> _snapshots =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, BackendRuntime> _runtimes =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _reconnects =
        new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly AsyncLocal<string?> _executionEnvironment = new();
    private string _activeEnvironmentId = LocalEnvironmentId;
    private int _disposed;

    public RemoteEnvironmentManager(
        IExecutionBroker executionBroker,
        string stateDirectory,
        RemoteCapabilityAuthorizer authorize,
        Func<INetworkPolicyBroker?>? networkPolicy = null,
        string? localWorkspaceRoot = null,
        IOperationLedger? operationLedger = null)
    {
        _executionBroker = executionBroker ?? throw new ArgumentNullException(nameof(executionBroker));
        _authorize = authorize ?? throw new ArgumentNullException(nameof(authorize));
        _networkPolicy = networkPolicy ?? (() => null);
        _storage = new RemoteEnvironmentStorage(stateDirectory);
        _operationLedger = new RemoteOperationLedger(_storage.Directory);
        _globalOperationLedger = operationLedger;

        var localRoot = ResolveLocalWorkspaceRoot(localWorkspaceRoot);
        var local = new RemoteEnvironmentDefinition
        {
            Id = LocalEnvironmentId,
            DisplayName = "Local sandbox",
            Kind = WorkspaceExecutionBackendKind.LocalSandbox,
            WorkspaceRoot = localRoot,
        }.NormalizeAndValidate();
        _definitions[local.Id] = local;
        var localBackend = new LocalSandboxExecutionBackend(_executionBroker, localRoot);
        _ = localBackend.ConnectAsync(local).AsTask().GetAwaiter().GetResult();
        var localSnapshot = new RemoteEnvironmentSnapshot(
            local,
            RemoteLifecycleState.Ready,
            "Execution Broker ready",
            DateTimeOffset.UtcNow,
            "execution-broker",
            [],
            IsActive: true,
            IsOfflineCache: false);
        _snapshots[local.Id] = localSnapshot;
        _runtimes[local.Id] = new BackendRuntime(localBackend);

        var cache = _storage.LoadCache().ToDictionary(item => item.EnvironmentId, StringComparer.Ordinal);
        foreach (var definition in _storage.LoadDefinitions())
        {
            _definitions[definition.Id] = definition;
            var cached = cache.GetValueOrDefault(definition.Id);
            _snapshots[definition.Id] = new RemoteEnvironmentSnapshot(
                definition,
                RemoteLifecycleState.Disconnected,
                cached is null
                    ? "Not connected"
                    : $"Offline cache · last {cached.LastState}: {cached.Detail}",
                cached?.UpdatedUtc ?? DateTimeOffset.UtcNow,
                cached?.HelperVersion,
                cached?.BackgroundTasks ?? [],
                IsActive: false,
                IsOfflineCache: cached is not null);
        }
    }

    public event EventHandler<RemoteEnvironmentsChangedEventArgs>? Changed;

    public async Task ReconcileOperationsAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await _operationLedger.InspectAsync(cancellationToken).ConfigureAwait(false);
        if (!snapshot.Healthy)
        {
            throw new RemoteOperationRecoveryRequiredException(
                "The remote-operation ledger requires manual reconciliation.");
        }
        if (_globalOperationLedger is null)
        {
            return;
        }
        foreach (var keyHash in snapshot.UncertainKeys)
        {
            var operation = await _globalOperationLedger.PrepareAsync(new OperationPrepareRequest
            {
                Kind = "remote-legacy",
                IdempotencyKey = "remote-legacy:" + keyHash,
                LegacyReceiptId = keyHash,
                RetryPolicy = OperationRetryPolicy.ReconcileThenRetry,
                SafetyRequirements = OperationSafetyRequirement.NetworkPolicy
                                     | OperationSafetyRequirement.Sandbox
                                     | OperationSafetyRequirement.Permission
                                     | OperationSafetyRequirement.IdempotentTarget
                                     | OperationSafetyRequirement.RemoteReconciliation,
            }, cancellationToken).ConfigureAwait(false);
            if (operation.State == OperationState.Prepared)
            {
                operation = await _globalOperationLedger.MarkStartedAsync(operation.Id, cancellationToken)
                    .ConfigureAwait(false);
                _ = await _globalOperationLedger.MarkUnknownAsync(
                    operation.Id,
                    "legacy-remote-uncertain",
                    cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public string ActiveEnvironmentId => Volatile.Read(ref _activeEnvironmentId);

    public string ExecutionEnvironmentId => _executionEnvironment.Value ?? ActiveEnvironmentId;

    public bool IsRemoteActive => ActiveSnapshot.Definition.Kind != WorkspaceExecutionBackendKind.LocalSandbox;

    public bool IsRemoteReady => IsRemoteActive && ActiveSnapshot.State == RemoteLifecycleState.Ready;

    public RemoteEnvironmentSnapshot ActiveSnapshot => GetSnapshot(ExecutionEnvironmentId);

    public IReadOnlyList<RemoteEnvironmentSnapshot> Snapshots => _snapshots.Values
        .OrderBy(snapshot => snapshot.Definition.Kind == WorkspaceExecutionBackendKind.LocalSandbox ? 0 : 1)
        .ThenBy(snapshot => snapshot.Definition.DisplayName, StringComparer.OrdinalIgnoreCase)
        .ToArray();

    public RemoteEnvironmentSnapshot GetSnapshot(string environmentId) =>
        _snapshots.TryGetValue(environmentId, out var snapshot)
            ? snapshot
            : throw new KeyNotFoundException($"Remote environment '{environmentId}' does not exist.");

    public ExecutionBackendCapabilities GetCapabilities(string environmentId)
    {
        ThrowIfDisposed();
        return _runtimes.TryGetValue(environmentId, out var runtime)
            ? runtime.Backend.Capabilities
            : new ExecutionBackendCapabilities(false, false, false, false, false, false);
    }

    public IDisposable PushExecutionEnvironment(string environmentId)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentId);
        if (!_snapshots.ContainsKey(environmentId))
        {
            throw new KeyNotFoundException($"Remote environment '{environmentId}' does not exist.");
        }

        var previous = _executionEnvironment.Value;
        _executionEnvironment.Value = environmentId;
        return new ExecutionEnvironmentScope(_executionEnvironment, previous);
    }

    public ValueTask<SshTargetPreview> ResolveSshTargetAsync(
        RemoteEnvironmentDefinition definition,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (definition.Kind != WorkspaceExecutionBackendKind.Ssh)
        {
            throw new ArgumentException("Only SSH environments have an OpenSSH target preview.", nameof(definition));
        }
        return SshExecutionBackend.ResolveTargetPreviewAsync(
            _executionBroker,
            _storage.Directory,
            definition,
            cancellationToken);
    }

    public async ValueTask SaveAsync(
        RemoteEnvironmentDefinition definition,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        definition = definition.NormalizeAndValidate();
        if (definition.Kind == WorkspaceExecutionBackendKind.LocalSandbox || definition.Id == LocalEnvironmentId)
        {
            throw new InvalidOperationException("The built-in local sandbox cannot be replaced.");
        }
        if (_runtimes.ContainsKey(definition.Id))
        {
            throw new InvalidOperationException("Disconnect the environment before changing its configuration.");
        }
        _definitions[definition.Id] = definition;
        var current = _snapshots.GetValueOrDefault(definition.Id);
        var next = new RemoteEnvironmentSnapshot(
            definition,
            RemoteLifecycleState.Disconnected,
            "Configuration saved · connect to verify",
            DateTimeOffset.UtcNow,
            current?.HelperVersion,
            current?.BackgroundTasks ?? [],
            string.Equals(ActiveEnvironmentId, definition.Id, StringComparison.Ordinal),
            IsOfflineCache: false);
        _snapshots[definition.Id] = next;
        await SaveDefinitionsCoreAsync(cancellationToken).ConfigureAwait(false);
        await SaveCacheCoreAsync(cancellationToken).ConfigureAwait(false);
        RaiseChanged(next);
    }

    public async ValueTask DeleteAsync(string environmentId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentId);
        if (environmentId == LocalEnvironmentId)
        {
            throw new InvalidOperationException("The local sandbox cannot be deleted.");
        }
        if (_runtimes.ContainsKey(environmentId))
        {
            throw new InvalidOperationException("Disconnect the environment before deleting it.");
        }
        if (string.Equals(ActiveEnvironmentId, environmentId, StringComparison.Ordinal))
        {
            SetActive(LocalEnvironmentId);
        }
        _definitions.TryRemove(environmentId, out _);
        _snapshots.TryRemove(environmentId, out _);
        await SaveDefinitionsCoreAsync(cancellationToken).ConfigureAwait(false);
        await SaveCacheCoreAsync(cancellationToken).ConfigureAwait(false);
    }

    public void SetActive(string environmentId)
    {
        ThrowIfDisposed();
        if (!_snapshots.ContainsKey(environmentId))
        {
            throw new KeyNotFoundException($"Remote environment '{environmentId}' does not exist.");
        }
        var previous = Interlocked.Exchange(ref _activeEnvironmentId, environmentId);
        if (_snapshots.TryGetValue(previous, out var previousSnapshot))
        {
            var inactive = previousSnapshot with { IsActive = false };
            _snapshots[previous] = inactive;
            RaiseChanged(inactive);
        }
        if (_snapshots.TryGetValue(environmentId, out var selected))
        {
            var active = selected with { IsActive = true };
            _snapshots[environmentId] = active;
            RaiseChanged(active);
        }
    }

    public ValueTask ConnectAsync(string environmentId, CancellationToken cancellationToken = default) =>
        ConnectCoreAsync(environmentId, reconnect: false, cancellationToken);

    private async ValueTask ConnectCoreAsync(
        string environmentId,
        bool reconnect,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (!_definitions.TryGetValue(environmentId, out var definition))
        {
            throw new KeyNotFoundException($"Remote environment '{environmentId}' does not exist.");
        }
        if (!definition.Enabled)
        {
            throw new InvalidOperationException("This remote environment is disabled.");
        }
        if (definition.Kind == WorkspaceExecutionBackendKind.LocalSandbox)
        {
            SetActive(LocalEnvironmentId);
            return;
        }

        var runtime = _runtimes.GetOrAdd(
            environmentId,
            _ => new BackendRuntime(CreateBackend(definition)));
        await runtime.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (GetSnapshot(environmentId).State == RemoteLifecycleState.Ready)
            {
                SetActive(environmentId);
                return;
            }
            Transition(
                environmentId,
                RemoteLifecycleState.Connecting,
                reconnect ? "Reconnecting through the approved backend…" : "Connecting through the approved backend…");
            try
            {
                var helperVersion = await runtime.Backend.ConnectAsync(definition, cancellationToken)
                    .ConfigureAwait(false);
                Transition(environmentId, RemoteLifecycleState.Bootstrapping, "Recovering remote background tasks…", helperVersion);
                var tasks = await runtime.Backend.RecoverBackgroundTasksAsync(cancellationToken)
                    .ConfigureAwait(false);
                Transition(
                    environmentId,
                    RemoteLifecycleState.Ready,
                    tasks.Count == 0
                        ? "Remote helper ready"
                        : $"Remote helper ready · recovered {tasks.Count} background task(s)",
                    helperVersion,
                    tasks);
                SetActive(environmentId);
                StartHeartbeat(environmentId, runtime);
                await SaveCacheCoreAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (RemoteHelperVersionException exception)
            {
                Transition(environmentId, RemoteLifecycleState.Bootstrapping, exception.Message);
                await RemoveRuntimeAsync(environmentId, runtime).ConfigureAwait(false);
                throw;
            }
            catch (RemoteHelperRuntimeRequiredException exception)
            {
                Transition(environmentId, RemoteLifecycleState.NeedsRuntime, exception.Message);
                await RemoveRuntimeAsync(environmentId, runtime).ConfigureAwait(false);
                throw;
            }
            catch (RemoteBackendUnavailableException exception)
            {
                Transition(environmentId, RemoteLifecycleState.Bootstrapping, exception.Message);
                await RemoveRuntimeAsync(environmentId, runtime).ConfigureAwait(false);
                throw;
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or NetworkPolicyException)
            {
                Transition(environmentId, RemoteLifecycleState.Reauth, exception.Message);
                await RemoveRuntimeAsync(environmentId, runtime).ConfigureAwait(false);
                throw;
            }
            catch (OperationCanceledException)
            {
                Transition(environmentId, RemoteLifecycleState.Disconnected, "Connection cancelled");
                await RemoveRuntimeAsync(environmentId, runtime).ConfigureAwait(false);
                throw;
            }
            catch (Exception exception)
            {
                Transition(environmentId, RemoteLifecycleState.Degraded, $"Connection failed: {exception.GetType().Name}");
                await RemoveRuntimeAsync(environmentId, runtime).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            runtime.Gate.Release();
        }
    }

    public async ValueTask DisconnectAsync(
        string environmentId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (environmentId == LocalEnvironmentId)
        {
            return;
        }
        if (_reconnects.TryRemove(environmentId, out var reconnect))
        {
            reconnect.Cancel();
            reconnect.Dispose();
        }
        if (!_runtimes.TryGetValue(environmentId, out var runtime))
        {
            Transition(environmentId, RemoteLifecycleState.Disconnected, "Not connected");
            return;
        }
        Transition(environmentId, RemoteLifecycleState.Stopping, "Stopping remote helper…");
        await runtime.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RemoveRuntimeAsync(environmentId, runtime).ConfigureAwait(false);
            Transition(environmentId, RemoteLifecycleState.Disconnected, "Disconnected");
            if (string.Equals(ActiveEnvironmentId, environmentId, StringComparison.Ordinal))
            {
                SetActive(LocalEnvironmentId);
            }
            await SaveCacheCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            runtime.Gate.Release();
        }
    }

    public async ValueTask<BackendExecutionResult> ExecuteAsync(
        BackendCommandRequest request,
        CancellationToken cancellationToken = default)
    {
        request = request.NormalizeAndValidate();
        return await ExecuteCommandOperationAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<BackendExecutionResult> ExecuteGitAsync(
        BackendCommandRequest request,
        CancellationToken cancellationToken = default)
    {
        request = (request with { Operation = BackendOperationKind.Git, Executable = "git" }).NormalizeAndValidate();
        return await ExecuteCommandOperationAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<BackendFileResult> ReadFileAsync(
        BackendFileRequest request,
        CancellationToken cancellationToken = default)
    {
        var (environmentId, runtime) = RequireReadyRuntime();
        try
        {
            return await runtime.Backend.ReadFileAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            MarkDegradedAndReconnect(environmentId, "Remote file connection was interrupted.");
            throw;
        }
    }

    public async ValueTask<IReadOnlyList<BackendFileEntry>> ListFilesAsync(
        BackendFileRequest request,
        CancellationToken cancellationToken = default)
    {
        var (environmentId, runtime) = RequireReadyRuntime();
        try
        {
            return await runtime.Backend.ListFilesAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            MarkDegradedAndReconnect(environmentId, "Remote file connection was interrupted.");
            throw;
        }
    }

    public ValueTask<BackendExecutionResult> WriteFileAsync(
        BackendFileRequest request,
        CancellationToken cancellationToken = default) =>
        ExecuteFileMutationAsync(request, delete: false, cancellationToken);

    public ValueTask<BackendExecutionResult> DeleteFileAsync(
        BackendFileRequest request,
        CancellationToken cancellationToken = default) =>
        ExecuteFileMutationAsync(request, delete: true, cancellationToken);

    public async ValueTask<BackendExecutionResult> InvokeMcpAsync(
        BackendCommandRequest request,
        CancellationToken cancellationToken = default)
    {
        request = (request with { Operation = BackendOperationKind.Mcp }).NormalizeAndValidate();
        return await ExecuteCommandOperationAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<BackendPortPreview> OpenPortPreviewAsync(
        int remotePort,
        TimeSpan lifetime,
        CancellationToken cancellationToken = default)
    {
        var (environmentId, runtime) = RequireReadyRuntime();
        try
        {
            var preview = await runtime.Backend.OpenPortPreviewAsync(remotePort, lifetime, cancellationToken)
                .ConfigureAwait(false);
            var snapshot = GetSnapshot(environmentId);
            var task = new BackendBackgroundTask(
                preview.Id,
                $"Port preview 127.0.0.1 → remote:{remotePort}",
                "running",
                null,
                DateTimeOffset.UtcNow,
                null);
            Transition(
                environmentId,
                RemoteLifecycleState.Ready,
                $"Remote helper ready · preview {preview.LocalUri.Host}:{preview.LocalUri.Port}",
                tasks: snapshot.BackgroundTasks
                    .Where(existing => !string.Equals(existing.Id, preview.Id, StringComparison.Ordinal))
                    .Append(task)
                    .ToArray());
            _ = ExpirePreviewTaskAsync(environmentId, preview);
            return preview;
        }
        catch
        {
            MarkDegradedAndReconnect(environmentId, "Remote port preview connection was interrupted.");
            throw;
        }
    }

    private async Task ExpirePreviewTaskAsync(string environmentId, BackendPortPreview preview)
    {
        var delay = preview.ExpiresUtc - DateTimeOffset.UtcNow;
        if (delay > TimeSpan.Zero)
        {
            try { await Task.Delay(delay, _lifetime.Token).ConfigureAwait(false); } catch { return; }
        }
        if (!_snapshots.TryGetValue(environmentId, out var snapshot))
        {
            return;
        }
        Transition(
            environmentId,
            snapshot.State,
            snapshot.Detail,
            tasks: snapshot.BackgroundTasks
                .Select(task => string.Equals(task.Id, preview.Id, StringComparison.Ordinal)
                    ? task with { Status = "expired", CompletedUtc = preview.ExpiresUtc, ExitCode = 0 }
                    : task)
                .ToArray());
    }

    private async ValueTask<BackendExecutionResult> ExecuteCommandOperationAsync(
        BackendCommandRequest request,
        CancellationToken cancellationToken)
    {
        var (environmentId, runtime) = RequireReadyRuntime();
        var definition = GetSnapshot(environmentId).Definition;
        if (definition.Kind != WorkspaceExecutionBackendKind.LocalSandbox)
        {
            request = request with
            {
                WorkingDirectory = RemotePathPolicy.ResolveUnderRoot(
                    definition.WorkspaceRoot,
                    request.WorkingDirectory,
                    allowEmpty: true),
            };
        }
        Func<BackendCommandRequest, CancellationToken, ValueTask<BackendExecutionResult>> execute = request.Operation switch
        {
            BackendOperationKind.Git => runtime.Backend.ExecuteGitAsync,
            BackendOperationKind.Mcp => runtime.Backend.InvokeMcpAsync,
            _ => runtime.Backend.ExecuteAsync,
        };
        if (request.SideEffect == BackendSideEffectKind.None)
        {
            try
            {
                return await execute(request, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                MarkDegradedAndReconnect(environmentId, $"Remote {request.Operation} connection was interrupted.");
                throw;
            }
        }

        var key = request.IdempotencyKey!;
        var environmentFingerprint = runtime.Backend.ConnectionBindingFingerprint;
        var fingerprint = RemoteOperationFingerprint.ForCommand(request);
        OperationRecord? globalOperation = null;
        if (_globalOperationLedger is not null)
        {
            globalOperation = await _globalOperationLedger.PrepareAsync(new OperationPrepareRequest
            {
                Kind = "remote-" + request.Operation,
                IdempotencyKey = $"remote:{environmentFingerprint}:{request.Operation}:{key}",
                TurnId = request.RequestId,
                LegacyReceiptId = key,
                RetryPolicy = OperationRetryPolicy.ReconcileThenRetry,
                SafetyRequirements = OperationSafetyRequirement.NetworkPolicy
                                     | OperationSafetyRequirement.Sandbox
                                     | OperationSafetyRequirement.Permission
                                     | OperationSafetyRequirement.IdempotentTarget
                                     | OperationSafetyRequirement.RemoteReconciliation,
            }, cancellationToken).ConfigureAwait(false);
        }
        RemoteOperationBeginResult begin;
        try
        {
            begin = await _operationLedger.BeginAsync(
                    environmentId,
                    environmentFingerprint,
                    key,
                    request.Operation,
                    fingerprint,
                    request.RequestId,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (RemoteOperationRecoveryRequiredException exception)
        {
            Transition(environmentId, RemoteLifecycleState.Reauth, exception.Message);
            throw;
        }
        if (begin.Disposition == RemoteOperationDisposition.Completed)
        {
            await FinalizeReusedGlobalAsync(globalOperation, "legacy-remote-completed")
                .ConfigureAwait(false);
            return begin.CompletedResult!;
        }
        if (begin.Disposition == RemoteOperationDisposition.Uncertain)
        {
            await MarkGlobalUnknownBestEffortAsync(globalOperation, "legacy-remote-uncertain")
                .ConfigureAwait(false);
            throw new InvalidOperationException(
                "This side effect has an unresolved prior attempt. Inspect the target before choosing a new idempotency key.");
        }
        if (begin.Disposition == RemoteOperationDisposition.Conflict)
        {
            await FailGlobalBestEffortAsync(globalOperation, "remote-idempotency-conflict", true)
                .ConfigureAwait(false);
            throw new InvalidOperationException(
                "This idempotency key is already bound to a different operation or parameter set.");
        }
        if (globalOperation is not null && globalOperation.State != OperationState.Prepared)
        {
            try
            {
                await _operationLedger.MarkUncertainAsync(
                    environmentId,
                    environmentFingerprint,
                    key,
                    fingerprint,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
            throw new InvalidOperationException(
                "The global operation is already terminal or unresolved; remote replay is blocked.");
        }
        try
        {
            if (_globalOperationLedger is not null && globalOperation is not null)
            {
                globalOperation = await _globalOperationLedger.MarkStartedAsync(
                    globalOperation.Id,
                    cancellationToken).ConfigureAwait(false);
            }
            RecoveryFaultInjector.Hit(RecoveryFaultInjector.RemoteBeforeIo);
            var result = await execute(request, cancellationToken).ConfigureAwait(false);
            RecoveryFaultInjector.Hit(RecoveryFaultInjector.RemoteAfterIo);
            if (_globalOperationLedger is not null && globalOperation is not null)
            {
                globalOperation = await _globalOperationLedger.MarkSideEffectCommittedAsync(
                    globalOperation.Id,
                    result.Succeeded ? "remote-succeeded" : "remote-failed",
                    result.BackgroundTaskId ?? result.ExitCode.ToString(),
                    CancellationToken.None).ConfigureAwait(false);
            }
            await _operationLedger.CompleteAsync(
                environmentId,
                environmentFingerprint,
                key,
                fingerprint,
                result,
                cancellationToken).ConfigureAwait(false);
            if (_globalOperationLedger is not null && globalOperation is not null)
            {
                _ = await _globalOperationLedger.CompleteAsync(
                    globalOperation.Id,
                    "remote-finalized",
                    CancellationToken.None).ConfigureAwait(false);
            }
            return result;
        }
        catch (Exception exception)
        {
            await MarkGlobalUnknownBestEffortAsync(
                globalOperation,
                "remote-" + exception.GetType().Name).ConfigureAwait(false);
            var recoveryRequired = exception is RemoteHelperReconciliationException;
            var recoveryMessage = recoveryRequired ? exception.Message : null;
            try
            {
                await _operationLedger.MarkUncertainAsync(
                    environmentId,
                    environmentFingerprint,
                    key,
                    fingerprint,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (RemoteOperationRecoveryRequiredException ledgerException)
            {
                recoveryRequired = true;
                recoveryMessage = ledgerException.Message;
            }
            if (recoveryRequired)
            {
                Transition(environmentId, RemoteLifecycleState.Reauth, recoveryMessage!);
            }
            else
            {
                MarkDegradedAndReconnect(environmentId, "Remote side-effect outcome is unknown; automatic replay was blocked.");
            }
            throw;
        }
    }

    private async ValueTask<BackendExecutionResult> ExecuteFileMutationAsync(
        BackendFileRequest request,
        bool delete,
        CancellationToken cancellationToken)
    {
        request = request.NormalizeAndValidate(mutation: true);
        var (environmentId, runtime) = RequireReadyRuntime();
        var definition = GetSnapshot(environmentId).Definition;
        if (definition.Kind != WorkspaceExecutionBackendKind.LocalSandbox)
        {
            request = request with
            {
                Path = RemotePathPolicy.ResolveUnderRoot(
                    definition.WorkspaceRoot,
                    request.Path,
                    allowEmpty: false),
            };
        }
        var operation = delete ? BackendOperationKind.FileDelete : BackendOperationKind.FileWrite;
        var environmentFingerprint = runtime.Backend.ConnectionBindingFingerprint;
        var fingerprint = RemoteOperationFingerprint.ForFile(request, operation);
        OperationRecord? globalOperation = null;
        if (_globalOperationLedger is not null)
        {
            globalOperation = await _globalOperationLedger.PrepareAsync(new OperationPrepareRequest
            {
                Kind = delete ? "remote-file-delete" : "remote-file-write",
                IdempotencyKey = $"remote:{environmentFingerprint}:{operation}:{request.IdempotencyKey!}",
                TurnId = request.RequestId,
                LegacyReceiptId = request.IdempotencyKey,
                RetryPolicy = OperationRetryPolicy.ReconcileThenRetry,
                SafetyRequirements = OperationSafetyRequirement.NetworkPolicy
                                     | OperationSafetyRequirement.Sandbox
                                     | OperationSafetyRequirement.Permission
                                     | OperationSafetyRequirement.IdempotentTarget
                                     | OperationSafetyRequirement.RemoteReconciliation,
            }, cancellationToken).ConfigureAwait(false);
        }
        RemoteOperationBeginResult begin;
        try
        {
            begin = await _operationLedger.BeginAsync(
                    environmentId,
                    environmentFingerprint,
                    request.IdempotencyKey!,
                    operation,
                    fingerprint,
                    request.RequestId,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (RemoteOperationRecoveryRequiredException exception)
        {
            Transition(environmentId, RemoteLifecycleState.Reauth, exception.Message);
            throw;
        }
        if (begin.Disposition == RemoteOperationDisposition.Completed)
        {
            await FinalizeReusedGlobalAsync(globalOperation, "legacy-remote-completed")
                .ConfigureAwait(false);
            return begin.CompletedResult!;
        }
        if (begin.Disposition == RemoteOperationDisposition.Uncertain)
        {
            await MarkGlobalUnknownBestEffortAsync(globalOperation, "legacy-remote-uncertain")
                .ConfigureAwait(false);
            throw new InvalidOperationException(
                "This file mutation has an unresolved prior attempt. Inspect the target before choosing a new idempotency key.");
        }
        if (begin.Disposition == RemoteOperationDisposition.Conflict)
        {
            await FailGlobalBestEffortAsync(globalOperation, "remote-idempotency-conflict", true)
                .ConfigureAwait(false);
            throw new InvalidOperationException(
                "This idempotency key is already bound to a different file mutation.");
        }
        if (globalOperation is not null && globalOperation.State != OperationState.Prepared)
        {
            try
            {
                await _operationLedger.MarkUncertainAsync(
                    environmentId,
                    environmentFingerprint,
                    request.IdempotencyKey!,
                    fingerprint,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
            throw new InvalidOperationException(
                "The global operation is already terminal or unresolved; file replay is blocked.");
        }
        try
        {
            if (_globalOperationLedger is not null && globalOperation is not null)
            {
                globalOperation = await _globalOperationLedger.MarkStartedAsync(
                    globalOperation.Id,
                    cancellationToken).ConfigureAwait(false);
            }
            RecoveryFaultInjector.Hit(RecoveryFaultInjector.RemoteBeforeIo);
            var result = delete
                ? await runtime.Backend.DeleteFileAsync(request, cancellationToken).ConfigureAwait(false)
                : await runtime.Backend.WriteFileAsync(request, cancellationToken).ConfigureAwait(false);
            RecoveryFaultInjector.Hit(RecoveryFaultInjector.RemoteAfterIo);
            if (_globalOperationLedger is not null && globalOperation is not null)
            {
                globalOperation = await _globalOperationLedger.MarkSideEffectCommittedAsync(
                    globalOperation.Id,
                    result.Succeeded ? "remote-file-succeeded" : "remote-file-failed",
                    result.ExitCode.ToString(),
                    CancellationToken.None).ConfigureAwait(false);
            }
            await _operationLedger.CompleteAsync(
                environmentId,
                environmentFingerprint,
                request.IdempotencyKey!,
                fingerprint,
                result,
                cancellationToken).ConfigureAwait(false);
            if (_globalOperationLedger is not null && globalOperation is not null)
            {
                _ = await _globalOperationLedger.CompleteAsync(
                    globalOperation.Id,
                    "remote-file-finalized",
                    CancellationToken.None).ConfigureAwait(false);
            }
            return result;
        }
        catch (Exception exception)
        {
            await MarkGlobalUnknownBestEffortAsync(
                globalOperation,
                "remote-file-" + exception.GetType().Name).ConfigureAwait(false);
            var recoveryRequired = exception is RemoteHelperReconciliationException;
            var recoveryMessage = recoveryRequired ? exception.Message : null;
            try
            {
                await _operationLedger.MarkUncertainAsync(
                    environmentId,
                    environmentFingerprint,
                    request.IdempotencyKey!,
                    fingerprint,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (RemoteOperationRecoveryRequiredException ledgerException)
            {
                recoveryRequired = true;
                recoveryMessage = ledgerException.Message;
            }
            if (recoveryRequired)
            {
                Transition(environmentId, RemoteLifecycleState.Reauth, recoveryMessage!);
            }
            else
            {
                MarkDegradedAndReconnect(environmentId, "Remote file outcome is unknown; automatic replay was blocked.");
            }
            throw;
        }
    }

    private async Task FinalizeReusedGlobalAsync(OperationRecord? operation, string code)
    {
        if (_globalOperationLedger is null || operation is null || operation.State == OperationState.Completed)
        {
            return;
        }
        if (operation.State == OperationState.Prepared)
        {
            operation = await _globalOperationLedger.MarkStartedAsync(operation.Id, CancellationToken.None)
                .ConfigureAwait(false);
        }
        if (operation.State is OperationState.Started or OperationState.Unknown or OperationState.Failed)
        {
            operation = await _globalOperationLedger.MarkSideEffectCommittedAsync(
                operation.Id,
                code,
                cancellationToken: CancellationToken.None).ConfigureAwait(false);
        }
        if (operation.State == OperationState.SideEffectCommitted)
        {
            _ = await _globalOperationLedger.CompleteAsync(operation.Id, code, CancellationToken.None)
                .ConfigureAwait(false);
        }
    }

    private async Task MarkGlobalUnknownBestEffortAsync(OperationRecord? operation, string code)
    {
        if (_globalOperationLedger is null || operation is null)
        {
            return;
        }
        try
        {
            _ = await _globalOperationLedger.MarkUnknownAsync(operation.Id, code, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch { }
    }

    private async Task FailGlobalBestEffortAsync(
        OperationRecord? operation,
        string code,
        bool definitelyNotStarted)
    {
        if (_globalOperationLedger is null || operation is null)
        {
            return;
        }
        try
        {
            _ = await _globalOperationLedger.FailAsync(
                operation.Id,
                code,
                definitelyNotStarted,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch { }
    }

    private (string EnvironmentId, BackendRuntime Runtime) RequireReadyRuntime()
    {
        ThrowIfDisposed();
        var environmentId = ExecutionEnvironmentId;
        var snapshot = GetSnapshot(environmentId);
        if (snapshot.State != RemoteLifecycleState.Ready
            || !_runtimes.TryGetValue(environmentId, out var runtime))
        {
            throw new RemoteBackendUnavailableException(
                snapshot.IsOfflineCache
                    ? $"{snapshot.Definition.DisplayName} is offline. Cached status is visible, but execution fails closed."
                    : $"{snapshot.Definition.DisplayName} is not ready ({snapshot.State}).");
        }
        return (environmentId, runtime);
    }

    private IExecutionBackend CreateBackend(RemoteEnvironmentDefinition definition) => definition.Kind switch
    {
        WorkspaceExecutionBackendKind.Wsl2 => new Wsl2ExecutionBackend(
            _executionBroker,
            _storage.Directory,
            _authorize),
        WorkspaceExecutionBackendKind.Docker => new DockerExecutionBackend(
            _executionBroker,
            _storage.Directory,
            _authorize),
        WorkspaceExecutionBackendKind.Ssh => new SshExecutionBackend(
            _executionBroker,
            _storage.Directory,
            Path.Combine(_storage.Directory, "ssh"),
            _authorize,
            _networkPolicy),
        WorkspaceExecutionBackendKind.LocalSandbox => new LocalSandboxExecutionBackend(
            _executionBroker,
            definition.WorkspaceRoot),
        _ => throw new ArgumentOutOfRangeException(nameof(definition.Kind)),
    };

    private void StartHeartbeat(string environmentId, BackendRuntime runtime)
    {
        runtime.HeartbeatCancellation?.Cancel();
        runtime.HeartbeatCancellation?.Dispose();
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        runtime.HeartbeatCancellation = cancellation;
        runtime.Heartbeat = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(HeartbeatPeriod);
            try
            {
                while (await timer.WaitForNextTickAsync(cancellation.Token).ConfigureAwait(false))
                {
                    var response = await runtime.Backend.ExecuteAsync(
                            new BackendCommandRequest
                            {
                                Operation = BackendOperationKind.Heartbeat,
                                Executable = "__heartbeat__",
                                Arguments = [],
                                Timeout = TimeSpan.FromSeconds(10),
                                MaximumOutputBytes = 4 * 1024,
                            },
                            cancellation.Token)
                        .ConfigureAwait(false);
                    if (!response.Succeeded)
                    {
                        throw new IOException("The remote helper heartbeat failed.");
                    }
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
            catch
            {
                MarkDegradedAndReconnect(environmentId, "Heartbeat lost · reconnect scheduled");
            }
        }, cancellation.Token);
    }

    private void MarkDegradedAndReconnect(string environmentId, string detail)
    {
        if (environmentId == LocalEnvironmentId || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }
        Transition(environmentId, RemoteLifecycleState.Degraded, detail);
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        if (!_reconnects.TryAdd(environmentId, cancellation))
        {
            cancellation.Dispose();
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                for (var attempt = 1; attempt <= 3; attempt++)
                {
                    await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), cancellation.Token)
                        .ConfigureAwait(false);
                    if (_runtimes.TryGetValue(environmentId, out var existing))
                    {
                        await RemoveRuntimeAsync(environmentId, existing).ConfigureAwait(false);
                    }
                    try
                    {
                        await ConnectCoreAsync(environmentId, reconnect: true, cancellation.Token)
                            .ConfigureAwait(false);
                        return;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        Transition(environmentId, RemoteLifecycleState.Reauth, "Reconnect requires a fresh one-shot approval.");
                        return;
                    }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                    {
                        return;
                    }
                    catch when (attempt < 3)
                    {
                    }
                }
                Transition(environmentId, RemoteLifecycleState.Degraded, "Reconnect attempts exhausted · reconnect manually");
            }
            finally
            {
                if (_reconnects.TryRemove(environmentId, out var removed))
                {
                    removed.Dispose();
                }
            }
        }, cancellation.Token);
    }

    private void Transition(
        string environmentId,
        RemoteLifecycleState state,
        string detail,
        string? helperVersion = null,
        IReadOnlyList<BackendBackgroundTask>? tasks = null)
    {
        if (!_snapshots.TryGetValue(environmentId, out var current))
        {
            return;
        }
        var next = current with
        {
            State = state,
            Detail = detail,
            ChangedUtc = DateTimeOffset.UtcNow,
            HelperVersion = helperVersion ?? current.HelperVersion,
            BackgroundTasks = tasks ?? current.BackgroundTasks,
            IsOfflineCache = false,
        };
        _snapshots[environmentId] = next;
        RaiseChanged(next);
    }

    private void RaiseChanged(RemoteEnvironmentSnapshot snapshot) =>
        Changed?.Invoke(this, new RemoteEnvironmentsChangedEventArgs(snapshot.Definition.Id, snapshot));

    private async ValueTask RemoveRuntimeAsync(string environmentId, BackendRuntime runtime)
    {
        _runtimes.TryRemove(new KeyValuePair<string, BackendRuntime>(environmentId, runtime));
        runtime.HeartbeatCancellation?.Cancel();
        runtime.HeartbeatCancellation?.Dispose();
        runtime.HeartbeatCancellation = null;
        try
        {
            await runtime.Backend.DisconnectAsync().ConfigureAwait(false);
        }
        catch
        {
        }
        await runtime.Backend.DisposeAsync().ConfigureAwait(false);
    }

    private async ValueTask SaveDefinitionsCoreAsync(CancellationToken cancellationToken)
    {
        await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _storage.SaveDefinitionsAsync(_definitions.Values.ToArray(), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private async ValueTask SaveCacheCoreAsync(CancellationToken cancellationToken)
    {
        var cache = _snapshots.Values
            .Where(snapshot => snapshot.Definition.Kind != WorkspaceExecutionBackendKind.LocalSandbox)
            .Select(snapshot => new CachedRemoteEnvironment(
                snapshot.Definition.Id,
                snapshot.State,
                snapshot.Detail,
                snapshot.ChangedUtc,
                snapshot.HelperVersion,
                snapshot.BackgroundTasks))
            .ToArray();
        await _storage.SaveCacheAsync(cache, cancellationToken).ConfigureAwait(false);
    }

    private static BackendExecutionResult AlreadyCompleted(string requestId, string workingDirectory) => new(
        requestId,
        0,
        "Operation already completed; persisted output is intentionally unavailable.",
        string.Empty,
        TimedOut: false,
        Truncated: false,
        workingDirectory,
        ReplayedFromLedger: true);

    private static string ResolveLocalWorkspaceRoot(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured) && Directory.Exists(configured))
        {
            return Path.GetFullPath(configured);
        }
        var current = Directory.GetCurrentDirectory();
        if (Directory.Exists(current))
        {
            return Path.GetFullPath(current);
        }
        return Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _lifetime.Cancel();
        foreach (var reconnect in _reconnects.Values)
        {
            reconnect.Cancel();
        }
        foreach (var (environmentId, runtime) in _runtimes.ToArray())
        {
            await RemoveRuntimeAsync(environmentId, runtime).ConfigureAwait(false);
        }
        _reconnects.Clear();
        _saveGate.Dispose();
        _lifetime.Dispose();
    }

    private sealed class ExecutionEnvironmentScope(
        AsyncLocal<string?> target,
        string? previous) : IDisposable
    {
        private AsyncLocal<string?>? _target = target;

        public void Dispose()
        {
            var current = Interlocked.Exchange(ref _target, null);
            if (current is not null)
            {
                current.Value = previous;
            }
        }
    }

    private sealed class BackendRuntime
    {
        public BackendRuntime(IExecutionBackend backend)
        {
            Backend = backend;
        }

        public IExecutionBackend Backend { get; }

        public SemaphoreSlim Gate { get; } = new(1, 1);

        public CancellationTokenSource? HeartbeatCancellation { get; set; }

        public Task? Heartbeat { get; set; }
    }
}
