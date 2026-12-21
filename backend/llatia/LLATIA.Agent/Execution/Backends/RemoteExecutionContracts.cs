using System.Collections.ObjectModel;
using System.Text.RegularExpressions;

namespace LLATIA.Agent.Execution.Backends;

public enum WorkspaceExecutionBackendKind
{
    LocalSandbox = 0,
    Wsl2 = 1,
    Docker = 2,
    Ssh = 3,
}

public enum RemoteLifecycleState
{
    Disconnected = 0,
    Connecting = 1,
    Bootstrapping = 2,
    NeedsRuntime = 3,
    Ready = 4,
    Degraded = 5,
    Reauth = 6,
    Stopping = 7,
}

public enum BackendOperationKind
{
    Command = 0,
    FileRead = 1,
    FileWrite = 2,
    FileList = 3,
    FileDelete = 4,
    Git = 5,
    Mcp = 6,
    PortPreview = 7,
    BackgroundList = 8,
    BackgroundCancel = 9,
    Heartbeat = 10,
}

public enum BackendSideEffectKind
{
    None = 0,
    WorkspaceMutation = 1,
    ExternalSideEffect = 2,
}

public sealed record ExecutionBackendCapabilities(
    bool Commands,
    bool Files,
    bool Git,
    bool Mcp,
    bool PortPreview,
    bool BackgroundRecovery);

public sealed record RemoteEnvironmentDefinition
{
    private static readonly Regex IdPattern = new(
        "^[a-z0-9][a-z0-9_-]{0,63}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public required string Id { get; init; }

    public required string DisplayName { get; init; }

    public WorkspaceExecutionBackendKind Kind { get; init; }

    public string Endpoint { get; init; } = string.Empty;

    public int Port { get; init; } = 22;

    public string User { get; init; } = string.Empty;

    public string Distribution { get; init; } = string.Empty;

    public string Container { get; init; } = string.Empty;

    public string WorkspaceRoot { get; init; } = string.Empty;

    public string IdentityFile { get; init; } = string.Empty;

    public string KnownHostEntry { get; init; } = string.Empty;

    public string SshConfigFile { get; init; } = string.Empty;

    public string ExpectedHelperVersion { get; init; } = RemoteHelperProtocol.CurrentHelperVersion;

    public bool Enabled { get; init; } = true;

    public RemoteEnvironmentDefinition NormalizeAndValidate()
    {
        var id = (Id ?? string.Empty).Trim().ToLowerInvariant();
        if (!IdPattern.IsMatch(id))
        {
            throw new ArgumentException(
                "Environment ids must match [a-z0-9][a-z0-9_-]{0,63}.",
                nameof(Id));
        }

        var displayName = (DisplayName ?? string.Empty).Trim();
        if (displayName.Length is < 1 or > 80)
        {
            throw new ArgumentException("Display name must contain 1-80 characters.", nameof(DisplayName));
        }
        if (!Enum.IsDefined(Kind))
        {
            throw new ArgumentOutOfRangeException(nameof(Kind));
        }
        if (Port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(Port));
        }

        var endpoint = (Endpoint ?? string.Empty).Trim();
        var distribution = (Distribution ?? string.Empty).Trim();
        var container = (Container ?? string.Empty).Trim();
        if (Kind == WorkspaceExecutionBackendKind.Ssh && endpoint.Length == 0)
        {
            throw new ArgumentException("An SSH host or config alias is required.", nameof(Endpoint));
        }
        if (Kind == WorkspaceExecutionBackendKind.Ssh
            && (KnownHostEntry ?? string.Empty).IndexOfAny(['\r', '\n']) >= 0)
        {
            throw new ArgumentException("The SSH host key must be one complete known_hosts line.", nameof(KnownHostEntry));
        }
        if (!string.IsNullOrWhiteSpace(IdentityFile))
        {
            throw new ArgumentException(
                "Desktop remote environments support system ssh-agent identities only; key paths are not accepted.",
                nameof(IdentityFile));
        }
        if (Kind == WorkspaceExecutionBackendKind.Wsl2 && distribution.Length == 0)
        {
            throw new ArgumentException("A WSL2 distribution name is required.", nameof(Distribution));
        }
        if (Kind == WorkspaceExecutionBackendKind.Docker && container.Length == 0)
        {
            throw new ArgumentException("A Docker container name or id is required.", nameof(Container));
        }

        var helperVersion = (ExpectedHelperVersion ?? string.Empty).Trim();
        if (helperVersion.Length == 0)
        {
            throw new ArgumentException("An expected helper version is required.", nameof(ExpectedHelperVersion));
        }

        var workspaceRoot = Kind == WorkspaceExecutionBackendKind.LocalSandbox
            ? (WorkspaceRoot ?? string.Empty).Trim()
            : RemotePathPolicy.NormalizeWorkspaceRoot(WorkspaceRoot);

        return this with
        {
            Id = id,
            DisplayName = displayName,
            Endpoint = endpoint,
            User = (User ?? string.Empty).Trim(),
            Distribution = distribution,
            Container = container,
            WorkspaceRoot = workspaceRoot,
            IdentityFile = string.Empty,
            KnownHostEntry = (KnownHostEntry ?? string.Empty).Trim(),
            SshConfigFile = (SshConfigFile ?? string.Empty).Trim(),
            ExpectedHelperVersion = helperVersion,
        };
    }

}

public static class RemotePathPolicy
{
    public static string NormalizeWorkspaceRoot(string? workspaceRoot)
    {
        var value = NormalizeCharacters(workspaceRoot, "Remote workspace root");
        if (!value.StartsWith("/", StringComparison.Ordinal))
        {
            throw new ArgumentException("Remote workspace root must be an absolute POSIX path.", nameof(workspaceRoot));
        }
        return NormalizeSegments(value, requireAbsolute: true, allowRoot: true);
    }

    public static string ResolveUnderRoot(string workspaceRoot, string? requestedPath, bool allowEmpty = true)
    {
        var root = NormalizeWorkspaceRoot(workspaceRoot);
        var value = NormalizeCharacters(requestedPath, "Remote path");
        if (value.Length == 0)
        {
            if (!allowEmpty)
            {
                throw new ArgumentException("Remote path cannot be empty.", nameof(requestedPath));
            }
            return root;
        }

        var absolute = value.StartsWith("/", StringComparison.Ordinal)
            ? NormalizeSegments(value, requireAbsolute: true, allowRoot: true)
            : NormalizeSegments(value, requireAbsolute: false, allowRoot: false);
        var resolved = absolute.StartsWith("/", StringComparison.Ordinal)
            ? absolute
            : root == "/" ? "/" + absolute : root + "/" + absolute;
        if (root != "/"
            && !string.Equals(resolved, root, StringComparison.Ordinal)
            && !resolved.StartsWith(root + "/", StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("Remote path is outside the configured workspace root.");
        }
        return resolved;
    }

    private static string NormalizeCharacters(string? path, string description)
    {
        var value = (path ?? string.Empty).Trim().Replace('\\', '/');
        if (value.Any(character => character == '\0' || char.IsControl(character)))
        {
            throw new ArgumentException($"{description} contains a control character.", nameof(path));
        }
        return value;
    }

    private static string NormalizeSegments(string value, bool requireAbsolute, bool allowRoot)
    {
        if (requireAbsolute != value.StartsWith("/", StringComparison.Ordinal))
        {
            throw new ArgumentException(requireAbsolute
                ? "Remote path must be absolute."
                : "Remote relative path cannot be absolute.");
        }
        var segments = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(segment => segment is "." or ".."))
        {
            throw new UnauthorizedAccessException("Remote paths cannot contain '.' or '..' segments.");
        }
        if (segments.Any(segment => segment.Length > 255))
        {
            throw new ArgumentException("A remote path segment exceeds 255 characters.");
        }
        if (segments.Length == 0)
        {
            if (!allowRoot)
            {
                throw new ArgumentException("Remote path cannot be empty.");
            }
            return "/";
        }
        return (requireAbsolute ? "/" : string.Empty) + string.Join('/', segments);
    }
}

public sealed record BackendCommandRequest
{
    public string RequestId { get; init; } = $"remote_{Guid.NewGuid():N}";

    public BackendOperationKind Operation { get; init; } = BackendOperationKind.Command;

    public required string Executable { get; init; }

    public IReadOnlyList<string> Arguments { get; init; } = [];

    public string WorkingDirectory { get; init; } = string.Empty;

    public IReadOnlyDictionary<string, string> Environment { get; init; } =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>());

    public string? StandardInput { get; init; }

    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);

    public long MaximumOutputBytes { get; init; } = 4L * 1024 * 1024;

    public BackendSideEffectKind SideEffect { get; init; }

    public string? IdempotencyKey { get; init; }

    public bool RunInBackground { get; init; }

    public BackendCommandRequest NormalizeAndValidate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(RequestId);
        ArgumentException.ThrowIfNullOrWhiteSpace(Executable);
        if (Executable.IndexOfAny(['\r', '\n', '\0']) >= 0)
        {
            throw new ArgumentException("Executable contains an invalid character.", nameof(Executable));
        }
        if (Arguments.Any(argument => argument is null || argument.IndexOfAny(['\r', '\n', '\0']) >= 0))
        {
            throw new ArgumentException("Arguments cannot contain NUL or line breaks.", nameof(Arguments));
        }
        if (Timeout <= TimeSpan.Zero || Timeout > TimeSpan.FromHours(24))
        {
            throw new ArgumentOutOfRangeException(nameof(Timeout));
        }
        if (MaximumOutputBytes is < 1024 or > 128L * 1024 * 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(MaximumOutputBytes));
        }
        if (SideEffect != BackendSideEffectKind.None
            && string.IsNullOrWhiteSpace(IdempotencyKey))
        {
            throw new ArgumentException(
                "Side-effecting remote operations require an idempotency key.",
                nameof(IdempotencyKey));
        }
        if (!Enum.IsDefined(Operation) || !Enum.IsDefined(SideEffect))
        {
            throw new ArgumentOutOfRangeException(nameof(Operation));
        }

        return this with
        {
            RequestId = RequestId.Trim(),
            Executable = Executable.Trim(),
            Arguments = Arguments.ToArray(),
            WorkingDirectory = (WorkingDirectory ?? string.Empty).Trim().Replace('\\', '/'),
            Environment = new ReadOnlyDictionary<string, string>(
                Environment
                    .Where(pair => !string.IsNullOrWhiteSpace(pair.Key) && pair.Value is not null)
                    .ToDictionary(pair => pair.Key.Trim(), pair => pair.Value, StringComparer.Ordinal)),
            IdempotencyKey = string.IsNullOrWhiteSpace(IdempotencyKey)
                ? null
                : IdempotencyKey.Trim(),
        };
    }
}

public sealed record BackendFileRequest
{
    public string RequestId { get; init; } = $"file_{Guid.NewGuid():N}";

    public required string Path { get; init; }

    public byte[]? Content { get; init; }

    public bool Recursive { get; init; }

    public long MaximumBytes { get; init; } = 4L * 1024 * 1024;

    public string? IdempotencyKey { get; init; }

    public BackendFileRequest NormalizeAndValidate(bool mutation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(RequestId);
        ArgumentException.ThrowIfNullOrWhiteSpace(Path);
        if (Path.IndexOf('\0') >= 0)
        {
            throw new ArgumentException("File paths cannot contain NUL.", nameof(Path));
        }
        if (MaximumBytes is < 1 or > 128L * 1024 * 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(MaximumBytes));
        }
        if (mutation && string.IsNullOrWhiteSpace(IdempotencyKey))
        {
            throw new ArgumentException(
                "Side-effecting file operations require an idempotency key.",
                nameof(IdempotencyKey));
        }
        return this with
        {
            RequestId = RequestId.Trim(),
            Path = Path.Trim().Replace('\\', '/'),
            IdempotencyKey = string.IsNullOrWhiteSpace(IdempotencyKey)
                ? null
                : IdempotencyKey.Trim(),
        };
    }
}

public sealed record BackendExecutionResult(
    string RequestId,
    int ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut,
    bool Truncated,
    string WorkingDirectory,
    string? BackgroundTaskId = null,
    bool ReplayedFromLedger = false)
{
    public bool Succeeded => !TimedOut && ExitCode == 0;
}

public sealed record BackendFileResult(
    string RequestId,
    string Path,
    byte[] Content,
    bool Truncated,
    string? ContentType = null,
    bool ReplayedFromLedger = false);

public sealed record BackendFileEntry(
    string Name,
    string Path,
    bool IsDirectory,
    long Length,
    DateTimeOffset? ModifiedUtc);

public sealed record BackendBackgroundTask(
    string Id,
    string DisplayName,
    string Status,
    int? ExitCode,
    DateTimeOffset StartedUtc,
    DateTimeOffset? CompletedUtc);

public sealed record BackendPortPreview(
    string Id,
    int RemotePort,
    Uri LocalUri,
    DateTimeOffset ExpiresUtc);

public sealed record SshTargetPreview(
    string Alias,
    string HostName,
    string User,
    int Port,
    string SystemConfigFile,
    string ConfigurationFingerprint)
{
    public string DisplayText => string.Equals(Alias, HostName, StringComparison.OrdinalIgnoreCase)
        ? $"{HostName}:{Port}"
        : $"{Alias} → {HostName}:{Port}";
}

public sealed record RemoteEnvironmentSnapshot(
    RemoteEnvironmentDefinition Definition,
    RemoteLifecycleState State,
    string Detail,
    DateTimeOffset ChangedUtc,
    string? HelperVersion,
    IReadOnlyList<BackendBackgroundTask> BackgroundTasks,
    bool IsActive,
    bool IsOfflineCache)
{
    public bool IsReady => State == RemoteLifecycleState.Ready;
}

public interface IExecutionBackend : IAsyncDisposable
{
    WorkspaceExecutionBackendKind Kind { get; }

    ExecutionBackendCapabilities Capabilities { get; }

    string ConnectionBindingFingerprint { get; }

    ValueTask<string> ConnectAsync(
        RemoteEnvironmentDefinition definition,
        CancellationToken cancellationToken = default);

    ValueTask DisconnectAsync(CancellationToken cancellationToken = default);

    ValueTask<BackendExecutionResult> ExecuteAsync(
        BackendCommandRequest request,
        CancellationToken cancellationToken = default);

    ValueTask<BackendFileResult> ReadFileAsync(
        BackendFileRequest request,
        CancellationToken cancellationToken = default);

    ValueTask<IReadOnlyList<BackendFileEntry>> ListFilesAsync(
        BackendFileRequest request,
        CancellationToken cancellationToken = default);

    ValueTask<BackendExecutionResult> WriteFileAsync(
        BackendFileRequest request,
        CancellationToken cancellationToken = default);

    ValueTask<BackendExecutionResult> DeleteFileAsync(
        BackendFileRequest request,
        CancellationToken cancellationToken = default);

    ValueTask<BackendExecutionResult> ExecuteGitAsync(
        BackendCommandRequest request,
        CancellationToken cancellationToken = default);

    ValueTask<BackendExecutionResult> InvokeMcpAsync(
        BackendCommandRequest request,
        CancellationToken cancellationToken = default);

    ValueTask<BackendPortPreview> OpenPortPreviewAsync(
        int remotePort,
        TimeSpan lifetime,
        CancellationToken cancellationToken = default);

    ValueTask<IReadOnlyList<BackendBackgroundTask>> RecoverBackgroundTasksAsync(
        CancellationToken cancellationToken = default);
}

public static class RemoteHelperProtocol
{
    public const int CurrentProtocolVersion = 1;

    public const string CurrentHelperVersion = "1.0.0";

    public const string ExecutableName = "llatia-remote-helper";
}
