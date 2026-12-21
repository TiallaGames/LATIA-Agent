using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LLATIA.Agent.Network;
using LLATIA.Agent.Sandbox;

namespace LLATIA.Agent.Execution.Backends;

public delegate ValueTask<ExecutionCapabilityGrant?> RemoteCapabilityAuthorizer(
    ExecutionCapabilityRequest request,
    string displayTarget,
    CancellationToken cancellationToken);

public class RemoteBackendUnavailableException : InvalidOperationException
{
    public RemoteBackendUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

public sealed class RemoteHelperVersionException : InvalidOperationException
{
    public RemoteHelperVersionException(string message) : base(message)
    {
    }
}

public sealed class RemoteHelperReconciliationException : UnauthorizedAccessException
{
    public RemoteHelperReconciliationException(string message) : base(message)
    {
    }
}

public abstract class RemoteHelperExecutionBackend : IExecutionBackend
{
    private const int MaximumPendingRequests = 32;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IExecutionBroker _executionBroker;
    private readonly string _localWorkspaceRoot;
    private readonly RemoteCapabilityAuthorizer _authorize;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly SemaphoreSlim _requestSlots = new(MaximumPendingRequests, MaximumPendingRequests);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<RemoteHelperResponse>> _pending =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IManagedPortForward> _portForwards = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetime = new();
    private SandboxLease? _lease;
    private BrokeredProcess? _process;
    private Task? _reader;
    private Task? _stderrReader;
    private RemoteEnvironmentDefinition? _definition;
    private string? _remoteHelperPath;
    private int _disposed;

    protected RemoteHelperExecutionBackend(
        IExecutionBroker executionBroker,
        string localWorkspaceRoot,
        RemoteCapabilityAuthorizer authorize)
    {
        _executionBroker = executionBroker ?? throw new ArgumentNullException(nameof(executionBroker));
        _localWorkspaceRoot = Path.GetFullPath(localWorkspaceRoot ?? throw new ArgumentNullException(nameof(localWorkspaceRoot)));
        _authorize = authorize ?? throw new ArgumentNullException(nameof(authorize));
        if (!Directory.Exists(_localWorkspaceRoot))
        {
            throw new DirectoryNotFoundException("The local remote-execution state root does not exist.");
        }
    }

    public abstract WorkspaceExecutionBackendKind Kind { get; }

    public virtual string ConnectionBindingFingerprint
    {
        get
        {
            var definition = Definition;
            var material = string.Join(
                '\0',
                ((int)definition.Kind).ToString(System.Globalization.CultureInfo.InvariantCulture),
                definition.Endpoint,
                definition.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                definition.User,
                definition.Distribution,
                definition.Container,
                definition.WorkspaceRoot,
                definition.KnownHostEntry,
                definition.SshConfigFile,
                definition.ExpectedHelperVersion);
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
        }
    }

    public virtual ExecutionBackendCapabilities Capabilities { get; } = new(
        Commands: true,
        Files: true,
        Git: true,
        Mcp: false,
        PortPreview: true,
        BackgroundRecovery: true);

    protected RemoteEnvironmentDefinition Definition => _definition
        ?? throw new InvalidOperationException("The remote backend is not connected.");

    protected IExecutionBroker ExecutionBroker => _executionBroker;

    protected SandboxLease CurrentLease => _lease
        ?? throw new RemoteBackendUnavailableException("The remote environment is not connected.");

    protected string RemoteHelperPath => _remoteHelperPath
        ?? throw new InvalidOperationException("The remote helper has not been bootstrapped.");

    protected abstract ExecutionCapability ElevatedCapabilities { get; }

    protected virtual ValueTask PrepareTransportAsync(
        RemoteEnvironmentDefinition definition,
        SandboxLease lease,
        CancellationToken cancellationToken) => ValueTask.CompletedTask;

    protected virtual ValueTask AuthorizeTransportAsync(
        RemoteEnvironmentDefinition definition,
        CancellationToken cancellationToken) => ValueTask.CompletedTask;

    protected abstract ValueTask<string> BootstrapTransportAsync(
        RemoteEnvironmentDefinition definition,
        SandboxLease lease,
        RemoteHelperBundle bundle,
        CancellationToken cancellationToken);

    protected abstract ValueTask<ProcessStartInfo> CreateStartInfoAsync(
        RemoteEnvironmentDefinition definition,
        SandboxLease lease,
        CancellationToken cancellationToken);

    public async ValueTask<string> ConnectAsync(
        RemoteEnvironmentDefinition definition,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(definition);
        if (_process is not null)
        {
            throw new InvalidOperationException("The remote backend is already connected.");
        }

        definition = definition.NormalizeAndValidate();
        if (definition.Kind != Kind)
        {
            throw new ArgumentException($"Environment kind {definition.Kind} cannot use the {Kind} backend.", nameof(definition));
        }

        var toolCallId = $"remote_connect_{Guid.NewGuid():N}";
        var capabilityRequest = new ExecutionCapabilityRequest(
            SessionId: $"desktop-remote-{definition.Id}",
            ToolCallId: toolCallId,
            ToolName: "remote.connect",
            WorkspaceRoot: _localWorkspaceRoot,
            WorkingDirectory: _localWorkspaceRoot,
            Capabilities: ElevatedCapabilities,
            BaseProfileId: ExecutionProfile.WorkspaceWriteProfileId,
            MaximumLeaseLifetime: TimeSpan.FromHours(24));
        var grant = await _authorize(
                capabilityRequest,
                DescribeApprovalTarget(definition),
                cancellationToken)
            .ConfigureAwait(false);
        if (grant is null)
        {
            throw new UnauthorizedAccessException("Remote connection approval was denied or expired.");
        }

        SandboxLease? lease = null;
        BrokeredProcess? process = null;
        try
        {
            lease = _executionBroker.AcquireLease(new ExecutionLeaseRequest(
                capabilityRequest.SessionId,
                capabilityRequest.ToolCallId,
                capabilityRequest.ToolName,
                capabilityRequest.WorkspaceRoot,
                capabilityRequest.WorkingDirectory,
                capabilityRequest.BaseProfileId,
                capabilityRequest.Capabilities,
                grant,
                TimeSpan.FromHours(24)));
            await PrepareTransportAsync(definition, lease, cancellationToken).ConfigureAwait(false);
            await AuthorizeTransportAsync(definition, cancellationToken).ConfigureAwait(false);
            var bundle = RemoteHelperBundle.LoadAndStage(_localWorkspaceRoot);
            _remoteHelperPath = await BootstrapTransportAsync(
                    definition,
                    lease,
                    bundle,
                    cancellationToken)
                .ConfigureAwait(false);
            var startInfo = await CreateStartInfoAsync(definition, lease, cancellationToken)
                .ConfigureAwait(false);
            process = await _executionBroker.StartProcessAsync(
                    startInfo,
                    lease,
                    new ExecutionProcessOptions
                    {
                        RequiredCapabilities = ExecutionCapability.ExecuteProcess | ElevatedCapabilities,
                        Timeout = TimeSpan.FromHours(24),
                        MaxOutputBytes = 128L * 1024 * 1024,
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            _definition = definition;
            _lease = lease;
            _process = process;
            _stderrReader = DrainStandardErrorAsync(process, _lifetime.Token);
            var helperVersion = await NegotiateAsync(process, definition, cancellationToken)
                .ConfigureAwait(false);
            _reader = ReadResponsesAsync(process, _lifetime.Token);
            _ = ObserveProcessExitAsync(process);
            return helperVersion;
        }
        catch
        {
            _definition = null;
            _remoteHelperPath = null;
            _process = null;
            _lease = null;
            if (process is not null)
            {
                await process.DisposeAsync().ConfigureAwait(false);
            }
            if (lease is not null)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
            throw;
        }
    }

    public async ValueTask DisconnectAsync(CancellationToken cancellationToken = default)
    {
        foreach (var forward in _portForwards.Values)
        {
            await forward.DisposeAsync().ConfigureAwait(false);
        }
        _portForwards.Clear();
        var process = Interlocked.Exchange(ref _process, null);
        var lease = Interlocked.Exchange(ref _lease, null);
        _definition = null;
        _remoteHelperPath = null;
        FailPending(new IOException("The remote helper connection was closed."));
        if (process is not null)
        {
            try
            {
                await WriteMessageAsync(
                    process,
                    new RemoteHelperRequest
                    {
                        Type = "disconnect",
                        RequestId = $"disconnect_{Guid.NewGuid():N}",
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            catch
            {
            }
            await process.DisposeAsync().ConfigureAwait(false);
        }
        if (lease is not null)
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask<BackendExecutionResult> ExecuteAsync(
        BackendCommandRequest request,
        CancellationToken cancellationToken = default)
    {
        request = NormalizeRemoteCommand(request);
        return ToExecutionResult(await SendAsync(ToMessage(request), request.Timeout, cancellationToken)
            .ConfigureAwait(false));
    }

    public async ValueTask<BackendFileResult> ReadFileAsync(
        BackendFileRequest request,
        CancellationToken cancellationToken = default)
    {
        request = NormalizeRemoteFile(request, mutation: false);
        var response = await SendAsync(
                new RemoteHelperRequest
                {
                    Type = "request",
                    RequestId = request.RequestId,
                    Operation = BackendOperationKind.FileRead,
                    Path = request.Path,
                    MaximumBytes = request.MaximumBytes,
                },
                TimeSpan.FromMinutes(2),
                cancellationToken)
            .ConfigureAwait(false);
        return new BackendFileResult(
            response.RequestId,
            response.Path ?? request.Path,
            string.IsNullOrEmpty(response.ContentBase64)
                ? []
                : Convert.FromBase64String(response.ContentBase64),
            response.Truncated,
            response.ContentType);
    }

    public async ValueTask<IReadOnlyList<BackendFileEntry>> ListFilesAsync(
        BackendFileRequest request,
        CancellationToken cancellationToken = default)
    {
        request = NormalizeRemoteFile(request, mutation: false);
        var response = await SendAsync(
                new RemoteHelperRequest
                {
                    Type = "request",
                    RequestId = request.RequestId,
                    Operation = BackendOperationKind.FileList,
                    Path = request.Path,
                    Recursive = request.Recursive,
                    MaximumBytes = request.MaximumBytes,
                },
                TimeSpan.FromMinutes(2),
                cancellationToken)
            .ConfigureAwait(false);
        return response.Files ?? [];
    }

    public async ValueTask<BackendExecutionResult> WriteFileAsync(
        BackendFileRequest request,
        CancellationToken cancellationToken = default)
    {
        request = NormalizeRemoteFile(request, mutation: true);
        var response = await SendAsync(
                new RemoteHelperRequest
                {
                    Type = "request",
                    RequestId = request.RequestId,
                    Operation = BackendOperationKind.FileWrite,
                    Path = request.Path,
                    ContentBase64 = Convert.ToBase64String(request.Content ?? []),
                    IdempotencyKey = request.IdempotencyKey,
                    SideEffect = BackendSideEffectKind.WorkspaceMutation,
                },
                TimeSpan.FromMinutes(2),
                cancellationToken)
            .ConfigureAwait(false);
        return ToExecutionResult(response);
    }

    public async ValueTask<BackendExecutionResult> DeleteFileAsync(
        BackendFileRequest request,
        CancellationToken cancellationToken = default)
    {
        request = NormalizeRemoteFile(request, mutation: true);
        var response = await SendAsync(
                new RemoteHelperRequest
                {
                    Type = "request",
                    RequestId = request.RequestId,
                    Operation = BackendOperationKind.FileDelete,
                    Path = request.Path,
                    Recursive = request.Recursive,
                    IdempotencyKey = request.IdempotencyKey,
                    SideEffect = BackendSideEffectKind.WorkspaceMutation,
                },
                TimeSpan.FromMinutes(2),
                cancellationToken)
            .ConfigureAwait(false);
        return ToExecutionResult(response);
    }

    public ValueTask<BackendExecutionResult> ExecuteGitAsync(
        BackendCommandRequest request,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(request with { Operation = BackendOperationKind.Git, Executable = "git" }, cancellationToken);

    public ValueTask<BackendExecutionResult> InvokeMcpAsync(
        BackendCommandRequest request,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(request with { Operation = BackendOperationKind.Mcp }, cancellationToken);

    public virtual ValueTask<BackendPortPreview> OpenPortPreviewAsync(
        int remotePort,
        TimeSpan lifetime,
        CancellationToken cancellationToken = default)
    {
        ValidatePortPreview(remotePort, lifetime);
        throw new NotSupportedException(
            "This backend does not implement a client-managed loopback forward.");
    }

    protected BackendPortPreview RegisterPortForward(IManagedPortForward forward)
    {
        if (!_portForwards.TryAdd(forward.Id, forward))
        {
            throw new IOException("Could not register the local port forward.");
        }
        _ = RemoveExpiredForwardAsync(forward);
        return new BackendPortPreview(
            forward.Id,
            forward.RemotePort,
            new Uri($"http://127.0.0.1:{forward.LocalPort}/", UriKind.Absolute),
            forward.ExpiresUtc);
    }

    protected static void ValidatePortPreview(int remotePort, TimeSpan lifetime)
    {
        if (remotePort is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(remotePort));
        }
        if (lifetime <= TimeSpan.Zero || lifetime > TimeSpan.FromHours(8))
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime));
        }
    }

    protected ValueTask<BrokeredProcess> StartForwardProcessAsync(
        ProcessStartInfo info,
        CancellationToken cancellationToken) =>
        _executionBroker.StartProcessAsync(
            info,
            CurrentLease,
            new ExecutionProcessOptions
            {
                RequiredCapabilities = ExecutionCapability.ExecuteProcess | ElevatedCapabilities,
                Timeout = TimeSpan.FromHours(8),
                MaxOutputBytes = 8L * 1024 * 1024,
            },
            cancellationToken);

    private async Task RemoveExpiredForwardAsync(IManagedPortForward forward)
    {
        var delay = forward.ExpiresUtc - DateTimeOffset.UtcNow;
        if (delay > TimeSpan.Zero)
        {
            try { await Task.Delay(delay, _lifetime.Token).ConfigureAwait(false); } catch { }
        }
        if (_portForwards.TryRemove(new KeyValuePair<string, IManagedPortForward>(forward.Id, forward)))
        {
            await forward.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask<IReadOnlyList<BackendBackgroundTask>> RecoverBackgroundTasksAsync(
        CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(
                new RemoteHelperRequest
                {
                    Type = "request",
                    RequestId = $"tasks_{Guid.NewGuid():N}",
                    Operation = BackendOperationKind.BackgroundList,
                },
                TimeSpan.FromSeconds(30),
                cancellationToken)
            .ConfigureAwait(false);
        return response.Tasks ?? [];
    }

    protected virtual string DescribeApprovalTarget(RemoteEnvironmentDefinition definition) =>
        definition.Kind switch
        {
            WorkspaceExecutionBackendKind.Ssh => $"SSH {definition.Endpoint}:{definition.Port}",
            WorkspaceExecutionBackendKind.Wsl2 => $"WSL2 {definition.Distribution}",
            WorkspaceExecutionBackendKind.Docker => $"Docker {definition.Container}",
            _ => definition.DisplayName,
        };

    private static RemoteHelperRequest ToMessage(BackendCommandRequest request) => new()
    {
        Type = "request",
        RequestId = request.RequestId,
        Operation = request.Operation,
        Executable = request.Executable,
        Arguments = request.Arguments,
        WorkingDirectory = request.WorkingDirectory,
        Environment = request.Environment,
        StandardInput = request.StandardInput,
        TimeoutMilliseconds = checked((int)Math.Min(int.MaxValue, request.Timeout.TotalMilliseconds)),
        MaximumBytes = request.MaximumOutputBytes,
        SideEffect = request.SideEffect,
        IdempotencyKey = request.IdempotencyKey,
        RunInBackground = request.RunInBackground,
    };

    private BackendCommandRequest NormalizeRemoteCommand(BackendCommandRequest request)
    {
        request = request.NormalizeAndValidate();
        return request with
        {
            WorkingDirectory = RemotePathPolicy.ResolveUnderRoot(
                Definition.WorkspaceRoot,
                request.WorkingDirectory,
                allowEmpty: true),
        };
    }

    private BackendFileRequest NormalizeRemoteFile(BackendFileRequest request, bool mutation)
    {
        request = request.NormalizeAndValidate(mutation);
        return request with
        {
            Path = RemotePathPolicy.ResolveUnderRoot(
                Definition.WorkspaceRoot,
                request.Path,
                allowEmpty: false),
        };
    }

    private async Task<string> NegotiateAsync(
        BrokeredProcess process,
        RemoteEnvironmentDefinition definition,
        CancellationToken cancellationToken)
    {
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        var token = RandomNumberGenerator.GetBytes(32);
        var capabilitySet = SerializeCapabilities(Capabilities);
        var hello = new RemoteHelperRequest
        {
            Type = "hello",
            RequestId = $"hello_{Guid.NewGuid():N}",
            ProtocolVersion = RemoteHelperProtocol.CurrentProtocolVersion,
            ClientVersion = RemoteHelperProtocol.CurrentHelperVersion,
            ClientNonce = nonce,
            BindingToken = Convert.ToBase64String(token),
            WorkspaceRoot = definition.WorkspaceRoot,
            CapabilitySet = capabilitySet,
        };
        await WriteMessageAsync(process, hello, cancellationToken).ConfigureAwait(false);

        string? line;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                line = await process.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new RemoteBackendUnavailableException(
                    $"{RemoteHelperProtocol.ExecutableName} did not answer the protocol handshake. Install or update the helper on the target.");
            }
        }

        if (string.IsNullOrWhiteSpace(line))
        {
            throw new RemoteBackendUnavailableException(
                $"{RemoteHelperProtocol.ExecutableName} ended before the protocol handshake. Install or update the helper on the target.");
        }
        _ = process.AccountOutput(line);
        RemoteHelperResponse response;
        try
        {
            response = JsonSerializer.Deserialize<RemoteHelperResponse>(line, JsonOptions)
                ?? throw new JsonException("Empty helper response.");
        }
        catch (JsonException exception)
        {
            throw new RemoteBackendUnavailableException(
                "The target did not return a valid LLATIA helper handshake.",
                exception);
        }
        if (string.Equals(response.ErrorCode, "ledger_reconciliation_required", StringComparison.Ordinal))
        {
            throw new RemoteHelperReconciliationException(
                "The remote operation ledger requires manual reconciliation before side effects can resume.");
        }
        if (string.Equals(response.ErrorCode, "runtime_isolation_unavailable", StringComparison.Ordinal))
        {
            throw new RemoteHelperRuntimeRequiredException(
                "The target needs a Linux kernel with openat2 and /proc/self/fd; install a supported runtime/kernel, then reconnect.");
        }
        if (!string.Equals(response.Type, "hello", StringComparison.Ordinal)
            || !string.Equals(response.RequestId, hello.RequestId, StringComparison.Ordinal))
        {
            throw new RemoteBackendUnavailableException("The helper handshake was not bound to this connection.");
        }
        if (response.ProtocolVersion != RemoteHelperProtocol.CurrentProtocolVersion)
        {
            throw new RemoteHelperVersionException(
                $"Remote helper protocol {response.ProtocolVersion} is incompatible with Desktop protocol {RemoteHelperProtocol.CurrentProtocolVersion}.");
        }
        var helperVersion = response.HelperVersion ?? string.Empty;
        if (!string.Equals(helperVersion, definition.ExpectedHelperVersion, StringComparison.Ordinal))
        {
            throw new RemoteHelperVersionException(
                $"Remote helper {helperVersion} does not match the required {definition.ExpectedHelperVersion}.");
        }
        if (!string.Equals(response.WorkspaceRoot, definition.WorkspaceRoot, StringComparison.Ordinal)
            || !string.Equals(response.CapabilitySet, capabilitySet, StringComparison.Ordinal))
        {
            throw new RemoteBackendUnavailableException(
                "The helper handshake did not bind the configured workspace root and capability set.");
        }
        var expectedProof = HMACSHA256.HashData(
            token,
            Encoding.UTF8.GetBytes(
                $"{nonce}|{helperVersion}|{response.ProtocolVersion}|{definition.WorkspaceRoot}|{capabilitySet}"));
        byte[] actualProof;
        try
        {
            actualProof = Convert.FromBase64String(response.BindingProof ?? string.Empty);
        }
        catch (FormatException)
        {
            throw new RemoteBackendUnavailableException("The helper returned an invalid channel-binding proof.");
        }
        if (!CryptographicOperations.FixedTimeEquals(expectedProof, actualProof))
        {
            throw new RemoteBackendUnavailableException("The helper channel-binding proof did not match this connection.");
        }
        return helperVersion;
    }

    private static string SerializeCapabilities(ExecutionBackendCapabilities capabilities) =>
        string.Join(',', new[]
        {
            capabilities.Commands ? "commands" : null,
            capabilities.Files ? "files" : null,
            capabilities.Git ? "git" : null,
            capabilities.Mcp ? "mcp" : null,
            capabilities.PortPreview ? "port-preview" : null,
            capabilities.BackgroundRecovery ? "background-recovery" : null,
        }.Where(value => value is not null));

    private async ValueTask<RemoteHelperResponse> SendAsync(
        RemoteHelperRequest request,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var requestLifetime = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _lifetime.Token);
        try
        {
            await _requestSlots.WaitAsync(requestLifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new RemoteBackendUnavailableException("The remote helper connection was disposed.");
        }
        try
        {
            var process = _process ?? throw new RemoteBackendUnavailableException("The remote environment is not connected.");
            if (process.HasExited)
            {
                throw new RemoteBackendUnavailableException("The remote helper connection has ended.");
            }
            var completion = new TaskCompletionSource<RemoteHelperResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_pending.TryAdd(request.RequestId, completion))
            {
                throw new InvalidOperationException("A duplicate remote request id was rejected.");
            }
            try
            {
                await WriteMessageAsync(process, request, requestLifetime.Token).ConfigureAwait(false);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
                deadline.CancelAfter(timeout);
                RemoteHelperResponse response;
                try
                {
                    response = await completion.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_lifetime.IsCancellationRequested)
                {
                    throw new TimeoutException($"Remote {request.Operation} request timed out.");
                }
                if (string.Equals(response.ErrorCode, "ledger_reconciliation_required", StringComparison.Ordinal))
                {
                    throw new RemoteHelperReconciliationException(
                        "The remote operation ledger requires manual reconciliation before side effects can resume.");
                }
                if (string.Equals(response.ErrorCode, "runtime_isolation_unavailable", StringComparison.Ordinal))
                {
                    throw new RemoteHelperRuntimeRequiredException(
                        "The target runtime cannot enforce the configured remote workspace boundary.");
                }
                if (!string.IsNullOrWhiteSpace(response.ErrorCode))
                {
                    throw new RemoteBackendUnavailableException(
                        $"Remote helper rejected {request.Operation}: {response.ErrorCode}.");
                }
                return response;
            }
            finally
            {
                _pending.TryRemove(request.RequestId, out _);
            }
        }
        finally
        {
            _requestSlots.Release();
        }
    }

    private async Task ReadResponsesAsync(BrokeredProcess process, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested && !process.HasExited)
            {
                var line = await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }
                _ = process.AccountOutput(line);
                RemoteHelperResponse? response;
                try
                {
                    response = JsonSerializer.Deserialize<RemoteHelperResponse>(line, JsonOptions);
                }
                catch (JsonException)
                {
                    continue;
                }
                if (response is not null
                    && _pending.TryRemove(response.RequestId, out var completion))
                {
                    completion.TrySetResult(response);
                }
            }
            FailPending(new IOException("The remote helper stream ended."));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            FailPending(new OperationCanceledException("The remote helper connection was stopped."));
        }
        catch (Exception exception)
        {
            FailPending(exception);
        }
    }

    private async Task ObserveProcessExitAsync(BrokeredProcess process)
    {
        try
        {
            var receipt = await process.CompleteAsync().ConfigureAwait(false);
            FailPending(new IOException($"Remote transport ended ({receipt.Reason}, exit {receipt.ExitCode?.ToString() ?? "unknown"})."));
        }
        catch (Exception exception)
        {
            FailPending(exception);
        }
    }

    private static async Task DrainStandardErrorAsync(
        BrokeredProcess process,
        CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var read = await process.StandardError.ReadAsync(buffer.AsMemory(), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }
                _ = process.AccountOutput(Encoding.UTF8.GetByteCount(buffer.AsSpan(0, read)));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (IOException)
        {
        }
    }

    protected async ValueTask<BootstrapProcessResult> RunBootstrapProcessAsync(
        ProcessStartInfo startInfo,
        SandboxLease lease,
        TimeSpan timeout,
        byte[]? standardInput,
        CancellationToken cancellationToken)
    {
        await using var process = await _executionBroker.StartProcessAsync(
                startInfo,
                lease,
                new ExecutionProcessOptions
                {
                    RequiredCapabilities = ExecutionCapability.ExecuteProcess | ElevatedCapabilities,
                    Timeout = timeout,
                    MaxOutputBytes = 8L * 1024 * 1024,
                },
                cancellationToken)
            .ConfigureAwait(false);
        if (standardInput is { Length: > 0 })
        {
            await process.StandardInput.BaseStream.WriteAsync(standardInput, cancellationToken)
                .ConfigureAwait(false);
            await process.StandardInput.BaseStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        process.StandardInput.Close();
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        var receipt = await process.CompleteAsync(cancellationToken).ConfigureAwait(false);
        var output = await outputTask.ConfigureAwait(false);
        var error = await errorTask.ConfigureAwait(false);
        _ = process.AccountOutput(output);
        _ = process.AccountOutput(error);
        return new BootstrapProcessResult(receipt.ExitCode ?? -1, output, error);
    }

    protected static string ResolveRemoteHelperDirectory(string homeOutput)
    {
        var home = homeOutput.Trim();
        if (!Regex.IsMatch(home, "^/[A-Za-z0-9._/-]+$", RegexOptions.CultureInvariant)
            || home.Contains("//", StringComparison.Ordinal))
        {
            throw new RemoteHelperRuntimeRequiredException(
                "The target HOME path cannot be represented safely by the parameter-only bootstrap protocol.");
        }
        home = RemotePathPolicy.NormalizeWorkspaceRoot(home);
        return home == "/"
            ? "/" + RemoteHelperBundle.RemoteDirectoryName
            : home + "/" + RemoteHelperBundle.RemoteDirectoryName;
    }

    protected static void EnsureBootstrapSucceeded(
        BootstrapProcessResult result,
        string action,
        bool runtimeCheck = false)
    {
        if (result.Succeeded)
        {
            return;
        }
        var diagnostic = string.IsNullOrWhiteSpace(result.StandardError)
            ? "no diagnostic"
            : result.StandardError.Trim().Replace('\r', ' ').Replace('\n', ' ');
        if (diagnostic.Length > 240)
        {
            diagnostic = diagnostic[..240];
        }
        if (runtimeCheck)
        {
            throw new RemoteHelperRuntimeRequiredException(
                $"The target needs .NET {Environment.Version.Major}. Install the runtime, then reconnect ({diagnostic}).");
        }
        throw new RemoteBackendUnavailableException($"Remote helper bootstrap could not {action} ({diagnostic}).");
    }

    protected static void VerifyRemoteHash(BootstrapProcessResult result, RemoteHelperBundle bundle)
    {
        EnsureBootstrapSucceeded(result, "verify SHA-256");
        var remoteHash = result.StandardOutput
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()?.Trim().ToLowerInvariant() ?? string.Empty;
        if (remoteHash.Length != 64
            || !CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(remoteHash),
                Convert.FromHexString(bundle.Sha256)))
        {
            throw new RemoteBackendUnavailableException(
                "The uploaded remote helper failed SHA-256 verification and will not be executed.");
        }
    }

    private async ValueTask WriteMessageAsync(
        BrokeredProcess process,
        RemoteHelperRequest message,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(message, JsonOptions);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await process.StandardInput.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private void FailPending(Exception exception)
    {
        foreach (var pair in _pending.ToArray())
        {
            if (_pending.TryRemove(pair.Key, out var completion))
            {
                completion.TrySetException(exception);
            }
        }
    }

    private static BackendExecutionResult ToExecutionResult(RemoteHelperResponse response) => new(
        response.RequestId,
        response.ExitCode,
        response.StandardOutput ?? string.Empty,
        response.StandardError ?? string.Empty,
        response.TimedOut,
        response.Truncated,
        response.WorkingDirectory ?? string.Empty,
        response.BackgroundTaskId);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _lifetime.Cancel();
        try
        {
            await DisconnectAsync().ConfigureAwait(false);
        }
        finally
        {
            if (_reader is not null)
            {
                try
                {
                    await _reader.ConfigureAwait(false);
                }
                catch
                {
                }
            }
            for (var index = 0; index < MaximumPendingRequests; index++)
            {
                await _requestSlots.WaitAsync().ConfigureAwait(false);
            }
            _writeGate.Dispose();
            _requestSlots.Dispose();
            _lifetime.Dispose();
        }
    }

    private sealed record RemoteHelperRequest
    {
        public string Type { get; init; } = "request";
        public required string RequestId { get; init; }
        public BackendOperationKind Operation { get; init; }
        public string? Executable { get; init; }
        public IReadOnlyList<string> Arguments { get; init; } = [];
        public string? WorkingDirectory { get; init; }
        public IReadOnlyDictionary<string, string>? Environment { get; init; }
        public string? StandardInput { get; init; }
        public int TimeoutMilliseconds { get; init; }
        public long MaximumBytes { get; init; }
        public BackendSideEffectKind SideEffect { get; init; }
        public string? IdempotencyKey { get; init; }
        public bool RunInBackground { get; init; }
        public string? Path { get; init; }
        public string? ContentBase64 { get; init; }
        public bool Recursive { get; init; }
        public int RemotePort { get; init; }
        public int LifetimeSeconds { get; init; }
        public int ProtocolVersion { get; init; }
        public string? ClientVersion { get; init; }
        public string? ClientNonce { get; init; }
        public string? BindingToken { get; init; }
        public string? WorkspaceRoot { get; init; }
        public string? CapabilitySet { get; init; }
    }

    private sealed record RemoteHelperResponse
    {
        public string Type { get; init; } = "response";
        public string RequestId { get; init; } = string.Empty;
        public string? ErrorCode { get; init; }
        public int ExitCode { get; init; }
        public string? StandardOutput { get; init; }
        public string? StandardError { get; init; }
        public bool TimedOut { get; init; }
        public bool Truncated { get; init; }
        public string? WorkingDirectory { get; init; }
        public string? BackgroundTaskId { get; init; }
        public string? Path { get; init; }
        public string? ContentBase64 { get; init; }
        public string? ContentType { get; init; }
        public IReadOnlyList<BackendFileEntry>? Files { get; init; }
        public IReadOnlyList<BackendBackgroundTask>? Tasks { get; init; }
        public int ProtocolVersion { get; init; }
        public string? HelperVersion { get; init; }
        public string? BindingProof { get; init; }
        public string? WorkspaceRoot { get; init; }
        public string? CapabilitySet { get; init; }
        public string? LocalUri { get; init; }
        public DateTimeOffset? ExpiresUtc { get; init; }
    }
}

public sealed record BootstrapProcessResult(int ExitCode, string StandardOutput, string StandardError)
{
    public bool Succeeded => ExitCode == 0;
}

public sealed class Wsl2ExecutionBackend : RemoteHelperExecutionBackend
{
    public Wsl2ExecutionBackend(
        IExecutionBroker executionBroker,
        string localWorkspaceRoot,
        RemoteCapabilityAuthorizer authorize)
        : base(executionBroker, localWorkspaceRoot, authorize)
    {
    }

    public override WorkspaceExecutionBackendKind Kind => WorkspaceExecutionBackendKind.Wsl2;

    protected override ExecutionCapability ElevatedCapabilities => ExecutionCapability.Wsl2;

    protected override async ValueTask<string> BootstrapTransportAsync(
        RemoteEnvironmentDefinition definition,
        SandboxLease lease,
        RemoteHelperBundle bundle,
        CancellationToken cancellationToken)
    {
        var homeResult = await RunBootstrapProcessAsync(
            CreateWslStartInfo(definition, lease, "printenv", "HOME"),
            lease,
            TimeSpan.FromSeconds(20),
            null,
            cancellationToken).ConfigureAwait(false);
        EnsureBootstrapSucceeded(homeResult, "discover HOME");
        var directory = ResolveRemoteHelperDirectory(homeResult.StandardOutput);

        var runtime = await RunBootstrapProcessAsync(
            CreateWslStartInfo(definition, lease, "dotnet", "--info"),
            lease,
            TimeSpan.FromSeconds(30),
            null,
            cancellationToken).ConfigureAwait(false);
        EnsureBootstrapSucceeded(runtime, "check .NET runtime", runtimeCheck: true);
        EnsureBootstrapSucceeded(await RunBootstrapProcessAsync(
            CreateWslStartInfo(definition, lease, "mkdir", "-p", "--", directory),
            lease,
            TimeSpan.FromSeconds(20),
            null,
            cancellationToken).ConfigureAwait(false), "create private install directory");
        EnsureBootstrapSucceeded(await RunBootstrapProcessAsync(
            CreateWslStartInfo(definition, lease, "chmod", "700", directory),
            lease,
            TimeSpan.FromSeconds(20),
            null,
            cancellationToken).ConfigureAwait(false), "secure private install directory");

        foreach (var (source, name) in bundle.Files)
        {
            var converted = await RunBootstrapProcessAsync(
                CreateWslStartInfo(definition, lease, "wslpath", "-a", "-u", source),
                lease,
                TimeSpan.FromSeconds(20),
                null,
                cancellationToken).ConfigureAwait(false);
            EnsureBootstrapSucceeded(converted, "resolve staged bundle path");
            var sourcePath = converted.StandardOutput.Trim();
            if (!Regex.IsMatch(sourcePath, "^/[A-Za-z0-9._/ -]+$", RegexOptions.CultureInvariant))
            {
                throw new RemoteBackendUnavailableException("WSL returned an unsafe staged bundle path.");
            }
            var destination = directory + "/" + name;
            EnsureBootstrapSucceeded(await RunBootstrapProcessAsync(
                CreateWslStartInfo(definition, lease, "cp", "--", sourcePath, destination),
                lease,
                TimeSpan.FromSeconds(30),
                null,
                cancellationToken).ConfigureAwait(false), "copy portable helper bundle");
            EnsureBootstrapSucceeded(await RunBootstrapProcessAsync(
                CreateWslStartInfo(definition, lease, "chmod", "600", destination),
                lease,
                TimeSpan.FromSeconds(20),
                null,
                cancellationToken).ConfigureAwait(false), "secure helper bundle");
        }
        var remoteDll = directory + "/" + RemoteHelperBundle.RemoteDllName;
        var hash = await RunBootstrapProcessAsync(
            CreateWslStartInfo(definition, lease, "sha256sum", "--", remoteDll),
            lease,
            TimeSpan.FromSeconds(20),
            null,
            cancellationToken).ConfigureAwait(false);
        VerifyRemoteHash(hash, bundle);
        return remoteDll;
    }

    protected override ValueTask<ProcessStartInfo> CreateStartInfoAsync(
        RemoteEnvironmentDefinition definition,
        SandboxLease lease,
        CancellationToken cancellationToken)
    {
        var info = CreateWslStartInfo(definition, lease);
        AddHelperArguments(info, RemoteHelperPath);
        return ValueTask.FromResult(info);
    }

    public override ValueTask<BackendPortPreview> OpenPortPreviewAsync(
        int remotePort,
        TimeSpan lifetime,
        CancellationToken cancellationToken = default)
    {
        ValidatePortPreview(remotePort, lifetime);
        var forward = ProcessBridgePortForward.Start(
            remotePort,
            lifetime,
            token => StartForwardProcessAsync(
                CreateWslStartInfo(
                    Definition,
                    CurrentLease,
                    "dotnet",
                    RemoteHelperPath,
                    "--tcp-proxy",
                    "--port",
                    remotePort.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                token));
        return ValueTask.FromResult(RegisterPortForward(forward));
    }

    private static ProcessStartInfo CreateWslStartInfo(
        RemoteEnvironmentDefinition definition,
        SandboxLease lease,
        params string[] command)
    {
        var info = CreateRedirectedStartInfo(ResolveSystemExecutable("wsl.exe"), lease.WorkspaceRoot);
        info.ArgumentList.Add("--distribution");
        info.ArgumentList.Add(definition.Distribution);
        info.ArgumentList.Add("--exec");
        foreach (var argument in command)
        {
            info.ArgumentList.Add(argument);
        }
        return info;
    }

    internal static ProcessStartInfo CreateRedirectedStartInfo(string executable, string workingDirectory) => new(executable)
    {
        WorkingDirectory = workingDirectory,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        StandardInputEncoding = Encoding.UTF8,
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8,
    };

    internal static void AddHelperArguments(ProcessStartInfo info, string remoteHelperPath)
    {
        info.ArgumentList.Add("dotnet");
        info.ArgumentList.Add(remoteHelperPath);
        info.ArgumentList.Add("--stdio");
        info.ArgumentList.Add("--protocol");
        info.ArgumentList.Add(RemoteHelperProtocol.CurrentProtocolVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    internal static string ResolveSystemExecutable(string name)
    {
        if (OperatingSystem.IsWindows())
        {
            var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
            var candidate = Path.Combine(system, name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        return name;
    }
}

public sealed class DockerExecutionBackend : RemoteHelperExecutionBackend
{
    public DockerExecutionBackend(
        IExecutionBroker executionBroker,
        string localWorkspaceRoot,
        RemoteCapabilityAuthorizer authorize)
        : base(executionBroker, localWorkspaceRoot, authorize)
    {
    }

    public override WorkspaceExecutionBackendKind Kind => WorkspaceExecutionBackendKind.Docker;

    protected override ExecutionCapability ElevatedCapabilities => ExecutionCapability.Docker;

    protected override async ValueTask<string> BootstrapTransportAsync(
        RemoteEnvironmentDefinition definition,
        SandboxLease lease,
        RemoteHelperBundle bundle,
        CancellationToken cancellationToken)
    {
        if (!Regex.IsMatch(
                definition.Container,
                "^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}$",
                RegexOptions.CultureInvariant))
        {
            throw new ArgumentException("Docker container names and ids may contain only letters, digits, '.', '_' and '-'.");
        }
        var home = await RunBootstrapProcessAsync(
            CreateDockerStartInfo(definition, lease, interactive: false, "printenv", "HOME"),
            lease,
            TimeSpan.FromSeconds(20),
            null,
            cancellationToken).ConfigureAwait(false);
        EnsureBootstrapSucceeded(home, "discover container HOME");
        var directory = ResolveRemoteHelperDirectory(home.StandardOutput);
        var runtime = await RunBootstrapProcessAsync(
            CreateDockerStartInfo(definition, lease, interactive: false, "dotnet", "--info"),
            lease,
            TimeSpan.FromSeconds(30),
            null,
            cancellationToken).ConfigureAwait(false);
        EnsureBootstrapSucceeded(runtime, "check container .NET runtime", runtimeCheck: true);
        EnsureBootstrapSucceeded(await RunBootstrapProcessAsync(
            CreateDockerStartInfo(definition, lease, interactive: false, "mkdir", "-p", "--", directory),
            lease,
            TimeSpan.FromSeconds(20),
            null,
            cancellationToken).ConfigureAwait(false), "create private install directory");
        EnsureBootstrapSucceeded(await RunBootstrapProcessAsync(
            CreateDockerStartInfo(definition, lease, interactive: false, "chmod", "700", directory),
            lease,
            TimeSpan.FromSeconds(20),
            null,
            cancellationToken).ConfigureAwait(false), "secure private install directory");

        foreach (var (source, name) in bundle.Files)
        {
            var copy = Wsl2ExecutionBackend.CreateRedirectedStartInfo("docker", lease.WorkspaceRoot);
            copy.ArgumentList.Add("cp");
            copy.ArgumentList.Add("--");
            copy.ArgumentList.Add(source);
            copy.ArgumentList.Add($"{definition.Container}:{directory}/{name}");
            EnsureBootstrapSucceeded(await RunBootstrapProcessAsync(
                copy,
                lease,
                TimeSpan.FromSeconds(45),
                null,
                cancellationToken).ConfigureAwait(false), "copy portable helper bundle");
            EnsureBootstrapSucceeded(await RunBootstrapProcessAsync(
                CreateDockerStartInfo(
                    definition,
                    lease,
                    interactive: false,
                    "chmod",
                    "600",
                    directory + "/" + name),
                lease,
                TimeSpan.FromSeconds(20),
                null,
                cancellationToken).ConfigureAwait(false), "secure helper bundle");
        }
        var remoteDll = directory + "/" + RemoteHelperBundle.RemoteDllName;
        var hash = await RunBootstrapProcessAsync(
            CreateDockerStartInfo(definition, lease, interactive: false, "sha256sum", "--", remoteDll),
            lease,
            TimeSpan.FromSeconds(20),
            null,
            cancellationToken).ConfigureAwait(false);
        VerifyRemoteHash(hash, bundle);
        return remoteDll;
    }

    protected override ValueTask<ProcessStartInfo> CreateStartInfoAsync(
        RemoteEnvironmentDefinition definition,
        SandboxLease lease,
        CancellationToken cancellationToken)
    {
        var info = CreateDockerStartInfo(definition, lease, interactive: true);
        Wsl2ExecutionBackend.AddHelperArguments(info, RemoteHelperPath);
        return ValueTask.FromResult(info);
    }

    public override ValueTask<BackendPortPreview> OpenPortPreviewAsync(
        int remotePort,
        TimeSpan lifetime,
        CancellationToken cancellationToken = default)
    {
        ValidatePortPreview(remotePort, lifetime);
        var forward = ProcessBridgePortForward.Start(
            remotePort,
            lifetime,
            token => StartForwardProcessAsync(
                CreateDockerStartInfo(
                    Definition,
                    CurrentLease,
                    interactive: true,
                    "dotnet",
                    RemoteHelperPath,
                    "--tcp-proxy",
                    "--port",
                    remotePort.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                token));
        return ValueTask.FromResult(RegisterPortForward(forward));
    }

    private static ProcessStartInfo CreateDockerStartInfo(
        RemoteEnvironmentDefinition definition,
        SandboxLease lease,
        bool interactive,
        params string[] command)
    {
        var info = Wsl2ExecutionBackend.CreateRedirectedStartInfo("docker", lease.WorkspaceRoot);
        info.ArgumentList.Add("exec");
        if (interactive)
        {
            info.ArgumentList.Add("-i");
        }
        info.ArgumentList.Add(definition.Container);
        foreach (var argument in command)
        {
            info.ArgumentList.Add(argument);
        }
        return info;
    }
}

public sealed class SshExecutionBackend : RemoteHelperExecutionBackend
{
    private readonly Func<INetworkPolicyBroker?> _networkPolicy;
    private readonly string _stateDirectory;
    private SshResolvedConfiguration? _resolved;
    private IPAddress? _approvedAddress;
    private string? _knownHostsPath;
    private string? _controlPath;
    private string? _connectionBindingFingerprint;

    public SshExecutionBackend(
        IExecutionBroker executionBroker,
        string localWorkspaceRoot,
        string stateDirectory,
        RemoteCapabilityAuthorizer authorize,
        Func<INetworkPolicyBroker?> networkPolicy)
        : base(executionBroker, localWorkspaceRoot, authorize)
    {
        _networkPolicy = networkPolicy ?? throw new ArgumentNullException(nameof(networkPolicy));
        _stateDirectory = Path.GetFullPath(stateDirectory ?? throw new ArgumentNullException(nameof(stateDirectory)));
        Directory.CreateDirectory(_stateDirectory);
    }

    public override WorkspaceExecutionBackendKind Kind => WorkspaceExecutionBackendKind.Ssh;

    public override string ConnectionBindingFingerprint => _connectionBindingFingerprint
        ?? throw new RemoteBackendUnavailableException("The SSH target identity is not bound yet.");

    public static async ValueTask<SshTargetPreview> ResolveTargetPreviewAsync(
        IExecutionBroker executionBroker,
        string localWorkspaceRoot,
        RemoteEnvironmentDefinition definition,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(executionBroker);
        definition = definition.NormalizeAndValidate();
        var root = Path.GetFullPath(localWorkspaceRoot);
        await using var lease = executionBroker.AcquireLease(
            root,
            DefaultExecutionBroker.ReadOnlyProfileId,
            TimeSpan.FromSeconds(25));
        var resolved = await SshConfigurationDiscovery.ResolveAsync(
                ResolveSshExecutable(),
                definition,
                lease,
                executionBroker,
                cancellationToken)
            .ConfigureAwait(false);
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"{definition.Endpoint}\0{resolved.HostName}\0{resolved.User}\0{resolved.Port}\0{resolved.ConfigFile}")))
            .ToLowerInvariant();
        return new SshTargetPreview(
            definition.Endpoint,
            resolved.HostName,
            resolved.User,
            resolved.Port,
            resolved.ConfigFile,
            fingerprint);
    }

    protected override ExecutionCapability ElevatedCapabilities => ExecutionCapability.Network;

    protected override async ValueTask PrepareTransportAsync(
        RemoteEnvironmentDefinition definition,
        SandboxLease lease,
        CancellationToken cancellationToken)
    {
        _approvedAddress = null;
        _resolved = await SshConfigurationDiscovery.ResolveAsync(
                ResolveSshExecutable(),
                definition,
                lease,
                ExecutionBroker,
                cancellationToken)
            .ConfigureAwait(false);
    }

    protected override async ValueTask AuthorizeTransportAsync(
        RemoteEnvironmentDefinition definition,
        CancellationToken cancellationToken)
    {
        var resolved = _resolved
            ?? throw new InvalidOperationException("OpenSSH configuration has not been resolved.");
        var policy = _networkPolicy()
            ?? throw new NetworkPolicyException(new NetworkDecision(
                NetworkDecisionKind.Deny,
                "remote-policy-unavailable",
                "The Agent network policy is not ready.",
                string.Empty,
                [],
                null,
                null));
        var decision = await policy.AuthorizeAsync(
                new NetworkRequestContext
                {
                    Uri = new UriBuilder("ssh", resolved.HostName, resolved.Port).Uri,
                    Method = "CONNECT",
                    Purpose = NetworkPurpose.RemoteExecution,
                    ExecutionProfileId = "desktop-remote",
                    ToolName = "remote.connect",
                    SessionId = $"desktop-remote-{definition.Id}",
                    DataClassification = NetworkDataClassification.Credential,
                    RequestedMaximumUploadBytes = 128L * 1024 * 1024,
                    RequestedMaximumDownloadBytes = 128L * 1024 * 1024,
                },
                cancellationToken)
            .ConfigureAwait(false);
        if (!decision.Allowed)
        {
            throw new NetworkPolicyException(decision);
        }
        _approvedAddress = decision.ResolvedAddresses
            .OrderBy(address => address.AddressFamily)
            .ThenBy(address => Convert.ToHexString(address.GetAddressBytes()), StringComparer.Ordinal)
            .FirstOrDefault()
            ?? throw new NetworkPolicyException(decision with
            {
                Kind = NetworkDecisionKind.Deny,
                Reason = "approved_destination_has_no_address",
            });
    }

    protected override async ValueTask<ProcessStartInfo> CreateStartInfoAsync(
        RemoteEnvironmentDefinition definition,
        SandboxLease lease,
        CancellationToken cancellationToken)
    {
        await EnsureSshStateAsync(definition, cancellationToken).ConfigureAwait(false);
        var info = CreateSshStartInfo(definition, lease);
        Wsl2ExecutionBackend.AddHelperArguments(info, RemoteHelperPath);
        return info;
    }

    public override async ValueTask<BackendPortPreview> OpenPortPreviewAsync(
        int remotePort,
        TimeSpan lifetime,
        CancellationToken cancellationToken = default)
    {
        ValidatePortPreview(remotePort, lifetime);
        var forward = await SshProcessPortForward.StartAsync(
                remotePort,
                lifetime,
                (localPort, token) => StartForwardProcessAsync(
                    CreateSshForwardStartInfo(Definition, CurrentLease, localPort, remotePort),
                    token),
                cancellationToken)
            .ConfigureAwait(false);
        return RegisterPortForward(forward);
    }

    protected override async ValueTask<string> BootstrapTransportAsync(
        RemoteEnvironmentDefinition definition,
        SandboxLease lease,
        RemoteHelperBundle bundle,
        CancellationToken cancellationToken)
    {
        ValidateSshTokens(definition);
        await EnsureSshStateAsync(definition, cancellationToken).ConfigureAwait(false);
        var home = await RunBootstrapProcessAsync(
            CreateSshStartInfo(definition, lease, "printenv", "HOME"),
            lease,
            TimeSpan.FromSeconds(30),
            null,
            cancellationToken).ConfigureAwait(false);
        EnsureBootstrapSucceeded(home, "discover SSH HOME");
        var directory = ResolveRemoteHelperDirectory(home.StandardOutput);
        var runtime = await RunBootstrapProcessAsync(
            CreateSshStartInfo(definition, lease, "dotnet", "--info"),
            lease,
            TimeSpan.FromSeconds(45),
            null,
            cancellationToken).ConfigureAwait(false);
        EnsureBootstrapSucceeded(runtime, "check SSH .NET runtime", runtimeCheck: true);
        EnsureBootstrapSucceeded(await RunBootstrapProcessAsync(
            CreateSshStartInfo(definition, lease, "mkdir", "-p", "--", directory),
            lease,
            TimeSpan.FromSeconds(30),
            null,
            cancellationToken).ConfigureAwait(false), "create private install directory");
        EnsureBootstrapSucceeded(await RunBootstrapProcessAsync(
            CreateSshStartInfo(definition, lease, "chmod", "700", directory),
            lease,
            TimeSpan.FromSeconds(30),
            null,
            cancellationToken).ConfigureAwait(false), "secure private install directory");

        foreach (var (source, name) in bundle.Files)
        {
            EnsureBootstrapSucceeded(await RunBootstrapProcessAsync(
                CreateScpStartInfo(definition, lease, source, directory + "/" + name),
                lease,
                TimeSpan.FromMinutes(2),
                null,
                cancellationToken).ConfigureAwait(false), "upload portable helper bundle");
            EnsureBootstrapSucceeded(await RunBootstrapProcessAsync(
                CreateSshStartInfo(definition, lease, "chmod", "600", directory + "/" + name),
                lease,
                TimeSpan.FromSeconds(30),
                null,
                cancellationToken).ConfigureAwait(false), "secure helper bundle");
        }
        var remoteDll = directory + "/" + RemoteHelperBundle.RemoteDllName;
        var hash = await RunBootstrapProcessAsync(
            CreateSshStartInfo(definition, lease, "sha256sum", "--", remoteDll),
            lease,
            TimeSpan.FromSeconds(30),
            null,
            cancellationToken).ConfigureAwait(false);
        VerifyRemoteHash(hash, bundle);
        return remoteDll;
    }

    private async ValueTask EnsureSshStateAsync(
        RemoteEnvironmentDefinition definition,
        CancellationToken cancellationToken)
    {
        _knownHostsPath ??= await WriteKnownHostsAsync(definition, cancellationToken)
            .ConfigureAwait(false);
        if (_controlPath is null)
        {
            var controlDirectory = Path.Combine(_stateDirectory, "control");
            Directory.CreateDirectory(controlDirectory);
            var resolved = _resolved
                ?? throw new InvalidOperationException("OpenSSH configuration has not been resolved.");
            var approvedAddress = _approvedAddress
                ?? throw new UnauthorizedAccessException("The resolved SSH destination was not approved.");
            var binding = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(
                '\0',
                resolved.HostName,
                approvedAddress.ToString(),
                resolved.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                resolved.User,
                definition.KnownHostEntry,
                resolved.ConfigFile)))).ToLowerInvariant();
            _connectionBindingFingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(
                '\0',
                ((int)definition.Kind).ToString(System.Globalization.CultureInfo.InvariantCulture),
                definition.Endpoint,
                resolved.HostName,
                approvedAddress.ToString(),
                resolved.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                resolved.User,
                definition.WorkspaceRoot,
                definition.KnownHostEntry,
                resolved.ConfigFile,
                definition.ExpectedHelperVersion)))).ToLowerInvariant();
            _controlPath = Path.Combine(
                controlDirectory,
                $"{definition.Id[..Math.Min(12, definition.Id.Length)]}-{binding[..20]}.sock");
        }
    }

    private ProcessStartInfo CreateSshStartInfo(
        RemoteEnvironmentDefinition definition,
        SandboxLease lease,
        params string[] command)
    {
        var info = Wsl2ExecutionBackend.CreateRedirectedStartInfo(
            ResolveSshExecutable(),
            lease.WorkspaceRoot);
        AddSshCommonOptions(info, definition, disableForwarding: true);
        var resolved = _resolved!;
        info.ArgumentList.Add("-p");
        info.ArgumentList.Add(resolved.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(resolved.User))
        {
            info.ArgumentList.Add("-l");
            info.ArgumentList.Add(resolved.User);
        }
        info.ArgumentList.Add(definition.Endpoint);
        info.ArgumentList.Add("--");
        foreach (var argument in command)
        {
            info.ArgumentList.Add(argument);
        }
        return info;
    }

    private ProcessStartInfo CreateScpStartInfo(
        RemoteEnvironmentDefinition definition,
        SandboxLease lease,
        string source,
        string remotePath)
    {
        var scp = OperatingSystem.IsWindows()
            ? Wsl2ExecutionBackend.ResolveSystemExecutable("OpenSSH\\scp.exe")
            : "scp";
        if (!File.Exists(scp) && OperatingSystem.IsWindows())
        {
            scp = "scp";
        }
        var info = Wsl2ExecutionBackend.CreateRedirectedStartInfo(scp, lease.WorkspaceRoot);
        AddSshCommonOptions(info, definition, disableForwarding: true);
        var resolved = _resolved!;
        info.ArgumentList.Add("-P");
        info.ArgumentList.Add(resolved.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        info.ArgumentList.Add("--");
        info.ArgumentList.Add(source);
        var destination = string.IsNullOrWhiteSpace(resolved.User)
            ? definition.Endpoint
            : $"{resolved.User}@{definition.Endpoint}";
        info.ArgumentList.Add($"{destination}:{remotePath}");
        return info;
    }

    private ProcessStartInfo CreateSshForwardStartInfo(
        RemoteEnvironmentDefinition definition,
        SandboxLease lease,
        int localPort,
        int remotePort)
    {
        var info = Wsl2ExecutionBackend.CreateRedirectedStartInfo(
            ResolveSshExecutable(),
            lease.WorkspaceRoot);
        AddSshCommonOptions(info, definition, disableForwarding: false);
        var resolved = _resolved!;
        AddOption(info, "ExitOnForwardFailure=yes");
        info.ArgumentList.Add("-p");
        info.ArgumentList.Add(resolved.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(resolved.User))
        {
            info.ArgumentList.Add("-l");
            info.ArgumentList.Add(resolved.User);
        }
        info.ArgumentList.Add("-N");
        info.ArgumentList.Add("-L");
        info.ArgumentList.Add($"127.0.0.1:{localPort}:127.0.0.1:{remotePort}");
        info.ArgumentList.Add(definition.Endpoint);
        return info;
    }

    private void AddSshCommonOptions(
        ProcessStartInfo info,
        RemoteEnvironmentDefinition definition,
        bool disableForwarding)
    {
        var resolved = _resolved
            ?? throw new InvalidOperationException("OpenSSH configuration has not been resolved.");
        var approvedAddress = _approvedAddress
            ?? throw new UnauthorizedAccessException("The resolved SSH destination was not approved.");
        if (OperatingSystem.IsWindows())
        {
            info.Environment.Remove("SSH_AUTH_SOCK");
        }
        AddOption(info, "BatchMode=yes");
        AddOption(info, "PreferredAuthentications=publickey");
        AddOption(info, "PasswordAuthentication=no");
        AddOption(info, "KbdInteractiveAuthentication=no");
        AddOption(info, "ChallengeResponseAuthentication=no");
        AddOption(info, "GSSAPIAuthentication=no");
        AddOption(info, "HostbasedAuthentication=no");
        AddOption(info, "ForwardAgent=no");
        AddOption(info, "AddKeysToAgent=no");
        AddOption(info, "IdentityFile=none");
        AddOption(info, "CertificateFile=none");
        AddOption(info, "PKCS11Provider=none");
        AddOption(info, "SecurityKeyProvider=none");
        AddOption(info, "StrictHostKeyChecking=yes");
        AddOption(info, $"UserKnownHostsFile={_knownHostsPath}");
        AddOption(info, $"GlobalKnownHostsFile={(OperatingSystem.IsWindows() ? "NUL" : "/dev/null")}");
        AddOption(info, "CheckHostIP=yes");
        AddOption(info, "UpdateHostKeys=no");
        AddOption(info, $"HostName={approvedAddress}");
        AddOption(info, $"HostKeyAlias={resolved.HostName}");
        AddOption(info, "ProxyCommand=none");
        AddOption(info, "ProxyJump=none");
        AddOption(info, "PermitLocalCommand=no");
        AddOption(info, "LocalCommand=none");
        AddOption(info, "RemoteCommand=none");
        AddOption(info, "ControlMaster=auto");
        AddOption(info, "ControlPersist=60");
        AddOption(info, $"ControlPath={_controlPath}");
        AddOption(info, "ServerAliveInterval=15");
        AddOption(info, "ServerAliveCountMax=3");
        AddOption(info, "TCPKeepAlive=yes");
        if (disableForwarding)
        {
            AddOption(info, "ClearAllForwardings=yes");
        }
        info.ArgumentList.Add("-F");
        info.ArgumentList.Add(OperatingSystem.IsWindows() ? "NUL" : "/dev/null");
        if (!string.IsNullOrWhiteSpace(definition.IdentityFile))
        {
            throw new UnauthorizedAccessException(
                "Desktop remote environments currently support system ssh-agent identities only; key paths are not accepted.");
        }
    }

    private static void ValidateSshTokens(RemoteEnvironmentDefinition definition)
    {
        if (!Regex.IsMatch(
                definition.Endpoint,
                "^[A-Za-z0-9][A-Za-z0-9._-]{0,252}$",
                RegexOptions.CultureInvariant))
        {
            throw new ArgumentException(
                "SSH targets must be a hostname or system-config alias containing only letters, digits, '.', '_' and '-'.");
        }
        if (!string.IsNullOrWhiteSpace(definition.User)
            && !Regex.IsMatch(definition.User, "^[A-Za-z0-9._-]{1,64}$", RegexOptions.CultureInvariant))
        {
            throw new ArgumentException("SSH user contains an unsupported character.");
        }
    }

    private async Task<string> WriteKnownHostsAsync(
        RemoteEnvironmentDefinition definition,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(definition.KnownHostEntry))
        {
            throw new UnauthorizedAccessException(
                "Strict SSH host-key checking requires an out-of-band verified known_hosts entry.");
        }
        var knownHostsDirectory = Path.Combine(_stateDirectory, "known-hosts");
        Directory.CreateDirectory(knownHostsDirectory);
        var path = Path.Combine(knownHostsDirectory, $"{definition.Id}.known_hosts");
        var temporary = path + ".tmp";
        await File.WriteAllTextAsync(
                temporary,
                definition.KnownHostEntry.Trim() + Environment.NewLine,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                cancellationToken)
            .ConfigureAwait(false);
        File.Move(temporary, path, overwrite: true);
        return path;
    }

    private static void AddOption(ProcessStartInfo info, string value)
    {
        info.ArgumentList.Add("-o");
        info.ArgumentList.Add(value);
    }

    private static string ResolveSshExecutable()
    {
        if (OperatingSystem.IsWindows())
        {
            var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
            var candidate = Path.Combine(system, "OpenSSH", "ssh.exe");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        return "ssh";
    }

    private sealed record SshResolvedConfiguration(
        string HostName,
        string User,
        int Port,
        string ConfigFile);

    private static class SshConfigurationDiscovery
    {
        public static async ValueTask<SshResolvedConfiguration> ResolveAsync(
            string sshExecutable,
            RemoteEnvironmentDefinition definition,
            SandboxLease lease,
            IExecutionBroker executionBroker,
            CancellationToken cancellationToken)
        {
            var config = ResolveConfigFile(definition.SshConfigFile);
            var info = Wsl2ExecutionBackend.CreateRedirectedStartInfo(sshExecutable, lease.WorkspaceRoot);
            info.ArgumentList.Add("-G");
            info.ArgumentList.Add("-F");
            info.ArgumentList.Add(string.IsNullOrWhiteSpace(config)
                ? (OperatingSystem.IsWindows() ? "NUL" : "/dev/null")
                : config);
            if (definition.Port != 22)
            {
                info.ArgumentList.Add("-p");
                info.ArgumentList.Add(definition.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            if (!string.IsNullOrWhiteSpace(definition.User))
            {
                info.ArgumentList.Add("-l");
                info.ArgumentList.Add(definition.User);
            }
            info.ArgumentList.Add(definition.Endpoint);

            BrokeredProcess? process = null;
            try
            {
                process = await executionBroker.StartProcessAsync(
                        info,
                        lease,
                        new ExecutionProcessOptions
                        {
                            RequiredCapabilities = ExecutionCapability.ExecuteProcess,
                            Timeout = TimeSpan.FromSeconds(15),
                            MaxOutputBytes = 2L * 1024 * 1024,
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                throw new RemoteBackendUnavailableException("The system OpenSSH client is unavailable.", exception);
            }
            process.StandardInput.Close();
            var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
            var receipt = await process.CompleteAsync(cancellationToken).ConfigureAwait(false);
            var output = await outputTask.ConfigureAwait(false);
            var error = await errorTask.ConfigureAwait(false);
            _ = process.AccountOutput(output);
            _ = process.AccountOutput(error);
            await process.DisposeAsync().ConfigureAwait(false);
            if (receipt.ExitCode != 0)
            {
                throw new RemoteBackendUnavailableException(
                    $"OpenSSH configuration discovery failed ({Clip(error, 240)})." );
            }
            var values = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries))
                .Where(parts => parts.Length == 2)
                .GroupBy(parts => parts[0], StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First()[1], StringComparer.OrdinalIgnoreCase);
            RejectUnsafeRouting(values, "proxycommand", "none");
            RejectUnsafeRouting(values, "proxyjump", "none");
            RejectUnsafeRouting(values, "localcommand", "none");
            RejectUnsafeRouting(values, "remotecommand", "none");
            RejectUnsafeRouting(values, "permitlocalcommand", "no");
            var host = values.GetValueOrDefault("hostname")?.Trim();
            var user = values.GetValueOrDefault("user")?.Trim();
            var portText = values.GetValueOrDefault("port")?.Trim();
            var port = int.TryParse(portText, out var parsedPort) && parsedPort is > 0 and <= 65535
                ? parsedPort
                : definition.Port;
            if (string.IsNullOrWhiteSpace(host))
            {
                throw new RemoteBackendUnavailableException("OpenSSH did not resolve the configured host alias.");
            }
            return new SshResolvedConfiguration(host, user ?? definition.User, port, config);
        }

        private static string ResolveConfigFile(string configured)
        {
            var systemConfig = ResolveSystemConfigFile();
            if (!string.IsNullOrWhiteSpace(configured))
            {
                var full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(configured));
                if (!File.Exists(full))
                {
                    throw new FileNotFoundException("The selected OpenSSH config file does not exist.", full);
                }
                if (string.IsNullOrWhiteSpace(systemConfig)
                    || !string.Equals(full, Path.GetFullPath(systemConfig), OperatingSystem.IsWindows()
                        ? StringComparison.OrdinalIgnoreCase
                        : StringComparison.Ordinal))
                {
                    throw new UnauthorizedAccessException(
                        "Only the system OpenSSH configuration can be discovered; user config may contain executable Match or proxy directives.");
                }
                return full;
            }
            return systemConfig;
        }

        private static string ResolveSystemConfigFile()
        {
            if (OperatingSystem.IsWindows())
            {
                var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                var systemConfig = Path.Combine(programData, "ssh", "ssh_config");
                return File.Exists(systemConfig) ? systemConfig : string.Empty;
            }
            return File.Exists("/etc/ssh/ssh_config") ? "/etc/ssh/ssh_config" : string.Empty;
        }

        private static void RejectUnsafeRouting(
            IReadOnlyDictionary<string, string> values,
            string key,
            string safeValue)
        {
            if (values.TryGetValue(key, out var value)
                && !string.Equals(value.Trim(), safeValue, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnauthorizedAccessException(
                    $"OpenSSH option '{key}' is not supported because it can bypass the approved destination or launch another command.");
            }
        }

        private static string Clip(string value, int maximum) =>
            string.IsNullOrWhiteSpace(value)
                ? "no diagnostic"
                : value.Trim().Length <= maximum
                    ? value.Trim()
                    : value.Trim()[..maximum];
    }
}
