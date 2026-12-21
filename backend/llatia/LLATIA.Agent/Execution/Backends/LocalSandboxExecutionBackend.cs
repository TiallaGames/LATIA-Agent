using System.Diagnostics;
using System.Net;
using System.Text;
using LLATIA.Agent.Sandbox;

namespace LLATIA.Agent.Execution.Backends;

public sealed class LocalSandboxExecutionBackend : IExecutionBackend
{
    private readonly IExecutionBroker _executionBroker;
    private readonly string _fallbackWorkspaceRoot;
    private string? _workspaceRoot;
    private int _disposed;

    public LocalSandboxExecutionBackend(IExecutionBroker executionBroker, string fallbackWorkspaceRoot)
    {
        _executionBroker = executionBroker ?? throw new ArgumentNullException(nameof(executionBroker));
        _fallbackWorkspaceRoot = Path.GetFullPath(fallbackWorkspaceRoot ?? throw new ArgumentNullException(nameof(fallbackWorkspaceRoot)));
    }

    public WorkspaceExecutionBackendKind Kind => WorkspaceExecutionBackendKind.LocalSandbox;

    public string ConnectionBindingFingerprint => Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(_workspaceRoot ?? _fallbackWorkspaceRoot))).ToLowerInvariant();

    public ExecutionBackendCapabilities Capabilities { get; } = new(
        Commands: true,
        Files: true,
        Git: true,
        Mcp: true,
        PortPreview: true,
        BackgroundRecovery: false);

    public ValueTask<string> ConnectAsync(
        RemoteEnvironmentDefinition definition,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        definition = definition.NormalizeAndValidate();
        if (definition.Kind != Kind)
        {
            throw new ArgumentException("The local backend requires a LocalSandbox environment.", nameof(definition));
        }
        var root = string.IsNullOrWhiteSpace(definition.WorkspaceRoot)
            ? _fallbackWorkspaceRoot
            : Path.GetFullPath(definition.WorkspaceRoot);
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException("The local workspace does not exist.");
        }
        _workspaceRoot = root;
        return ValueTask.FromResult("execution-broker");
    }

    public ValueTask DisconnectAsync(CancellationToken cancellationToken = default)
    {
        _workspaceRoot = null;
        return ValueTask.CompletedTask;
    }

    public async ValueTask<BackendExecutionResult> ExecuteAsync(
        BackendCommandRequest request,
        CancellationToken cancellationToken = default)
    {
        request = request.NormalizeAndValidate();
        if (request.RunInBackground)
        {
            throw new NotSupportedException("Local background execution remains owned by TerminalProcessManager.");
        }
        var root = RequireWorkspaceRoot();
        var cwd = string.IsNullOrWhiteSpace(request.WorkingDirectory)
            ? root
            : _executionBroker.NormalizeAndAuthorizePath(
                root,
                request.SideEffect == BackendSideEffectKind.None
                    ? DefaultExecutionBroker.ReadOnlyProfileId
                    : ExecutionProfile.WorkspaceWriteProfileId,
                request.WorkingDirectory,
                ExecutionPathAccess.Read);
        var profile = request.SideEffect == BackendSideEffectKind.None
            ? DefaultExecutionBroker.ReadOnlyProfileId
            : ExecutionProfile.WorkspaceWriteProfileId;
        await using var lease = _executionBroker.AcquireLease(
            root,
            profile,
            request.Timeout + TimeSpan.FromSeconds(5));
        var info = new ProcessStartInfo(request.Executable)
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in request.Arguments)
        {
            info.ArgumentList.Add(argument);
        }
        foreach (var (key, value) in request.Environment)
        {
            info.Environment[key] = value;
        }

        await using var process = await _executionBroker.StartProcessAsync(
                info,
                lease,
                new ExecutionProcessOptions
                {
                    Timeout = request.Timeout,
                    MaxOutputBytes = request.MaximumOutputBytes,
                },
                cancellationToken)
            .ConfigureAwait(false);
        if (request.StandardInput is { } input)
        {
            await process.StandardInput.WriteAsync(input.AsMemory(), cancellationToken).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        process.StandardInput.Close();
        var outputTask = ReadBoundedAsync(process.StandardOutput, request.MaximumOutputBytes, process, cancellationToken);
        var errorTask = ReadBoundedAsync(process.StandardError, Math.Min(request.MaximumOutputBytes, 256L * 1024), process, cancellationToken);
        var receipt = await process.CompleteAsync(cancellationToken).ConfigureAwait(false);
        var output = await outputTask.ConfigureAwait(false);
        var error = await errorTask.ConfigureAwait(false);
        return new BackendExecutionResult(
            request.RequestId,
            receipt.ExitCode ?? -1,
            output.Text,
            error.Text,
            receipt.Reason is ExecutionTerminationReason.TimedOut or ExecutionTerminationReason.LeaseExpired,
            output.Truncated || error.Truncated,
            cwd);
    }

    public async ValueTask<BackendFileResult> ReadFileAsync(
        BackendFileRequest request,
        CancellationToken cancellationToken = default)
    {
        request = request.NormalizeAndValidate(mutation: false);
        var root = RequireWorkspaceRoot();
        var path = _executionBroker.NormalizeAndAuthorizePath(
            root,
            DefaultExecutionBroker.ReadOnlyProfileId,
            request.Path,
            ExecutionPathAccess.Read);
        await using var lease = _executionBroker.AcquireLease(root, DefaultExecutionBroker.ReadOnlyProfileId);
        await using var guard = SafePathOperationGuard.OpenExistingFile(lease, path);
        var length = (int)Math.Min(guard.Length, request.MaximumBytes);
        var content = new byte[length];
        var read = await guard.Stream.ReadAtLeastAsync(content, length, throwOnEndOfStream: false, cancellationToken)
            .ConfigureAwait(false);
        if (read != content.Length)
        {
            Array.Resize(ref content, read);
        }
        return new BackendFileResult(request.RequestId, path, content, guard.Length > read);
    }

    public async ValueTask<IReadOnlyList<BackendFileEntry>> ListFilesAsync(
        BackendFileRequest request,
        CancellationToken cancellationToken = default)
    {
        request = request.NormalizeAndValidate(mutation: false);
        var root = RequireWorkspaceRoot();
        var path = _executionBroker.NormalizeAndAuthorizePath(
            root,
            DefaultExecutionBroker.ReadOnlyProfileId,
            request.Path,
            ExecutionPathAccess.Read);
        await using var lease = _executionBroker.AcquireLease(root, DefaultExecutionBroker.ReadOnlyProfileId);
        await using var guard = SafePathOperationGuard.OpenDirectory(lease, path);
        var entries = new List<BackendFileEntry>();
        foreach (var item in Directory.EnumerateFileSystemEntries(path).Take(500))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attributes = File.GetAttributes(item);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }
            var isDirectory = (attributes & FileAttributes.Directory) != 0;
            var info = isDirectory ? null : new FileInfo(item);
            entries.Add(new BackendFileEntry(
                Path.GetFileName(item),
                item,
                isDirectory,
                info?.Length ?? 0,
                isDirectory ? Directory.GetLastWriteTimeUtc(item) : info!.LastWriteTimeUtc));
        }
        return entries;
    }

    public async ValueTask<BackendExecutionResult> WriteFileAsync(
        BackendFileRequest request,
        CancellationToken cancellationToken = default)
    {
        request = request.NormalizeAndValidate(mutation: true);
        var root = RequireWorkspaceRoot();
        var path = _executionBroker.NormalizeAndAuthorizePath(
            root,
            ExecutionProfile.WorkspaceWriteProfileId,
            request.Path,
            ExecutionPathAccess.Write);
        await using var lease = _executionBroker.AcquireLease(root, ExecutionProfile.WorkspaceWriteProfileId);
        await using var guard = SafePathOperationGuard.OpenFileForUpdate(lease, path);
        guard.Stream.SetLength(0);
        await guard.Stream.WriteAsync((request.Content ?? []).AsMemory(), cancellationToken).ConfigureAwait(false);
        await guard.Stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        return FileMutationResult(request, path);
    }

    public async ValueTask<BackendExecutionResult> DeleteFileAsync(
        BackendFileRequest request,
        CancellationToken cancellationToken = default)
    {
        request = request.NormalizeAndValidate(mutation: true);
        if (request.Recursive)
        {
            throw new NotSupportedException("Recursive deletion is not available through the local backend contract.");
        }
        var root = RequireWorkspaceRoot();
        var path = _executionBroker.NormalizeAndAuthorizePath(
            root,
            ExecutionProfile.WorkspaceWriteProfileId,
            request.Path,
            ExecutionPathAccess.Delete);
        await using var lease = _executionBroker.AcquireLease(root, ExecutionProfile.WorkspaceWriteProfileId);
        await using var guard = SafePathOperationGuard.OpenExistingFile(lease, path, FileAccess.ReadWrite);
        guard.DeleteFile();
        return FileMutationResult(request, path);
    }

    public ValueTask<BackendExecutionResult> ExecuteGitAsync(
        BackendCommandRequest request,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(request with { Operation = BackendOperationKind.Git, Executable = "git" }, cancellationToken);

    public ValueTask<BackendExecutionResult> InvokeMcpAsync(
        BackendCommandRequest request,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(request with { Operation = BackendOperationKind.Mcp }, cancellationToken);

    public ValueTask<BackendPortPreview> OpenPortPreviewAsync(
        int remotePort,
        TimeSpan lifetime,
        CancellationToken cancellationToken = default)
    {
        if (remotePort is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(remotePort));
        }
        if (lifetime <= TimeSpan.Zero || lifetime > TimeSpan.FromHours(8))
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime));
        }
        return ValueTask.FromResult(new BackendPortPreview(
            $"local_{Guid.NewGuid():N}",
            remotePort,
            new UriBuilder("http", IPAddress.Loopback.ToString(), remotePort).Uri,
            DateTimeOffset.UtcNow + lifetime));
    }

    public ValueTask<IReadOnlyList<BackendBackgroundTask>> RecoverBackgroundTasksAsync(
        CancellationToken cancellationToken = default) => ValueTask.FromResult<IReadOnlyList<BackendBackgroundTask>>([]);

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        _workspaceRoot = null;
        return ValueTask.CompletedTask;
    }

    private string RequireWorkspaceRoot() => _workspaceRoot
        ?? throw new InvalidOperationException("The local backend is not connected.");

    private static BackendExecutionResult FileMutationResult(BackendFileRequest request, string path) => new(
        request.RequestId,
        0,
        string.Empty,
        string.Empty,
        TimedOut: false,
        Truncated: false,
        Path.GetDirectoryName(path) ?? string.Empty);

    private static async Task<(string Text, bool Truncated)> ReadBoundedAsync(
        StreamReader reader,
        long maximumBytes,
        BrokeredProcess process,
        CancellationToken cancellationToken)
    {
        var maximumCharacters = checked((int)Math.Min(int.MaxValue, maximumBytes / 2));
        var builder = new StringBuilder(Math.Min(maximumCharacters, 64 * 1024));
        var buffer = new char[16 * 1024];
        var truncated = false;
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            _ = process.AccountOutput(checked((long)read * 4));
            var available = maximumCharacters - builder.Length;
            if (available > 0)
            {
                builder.Append(buffer, 0, Math.Min(read, available));
            }
            truncated |= read > available;
        }
        return (builder.ToString(), truncated);
    }
}
