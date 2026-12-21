using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

if (args.Length > 0 && string.Equals(args[0], "--tcp-proxy", StringComparison.Ordinal))
{
    return await TcpProxyMode.RunAsync(args).ConfigureAwait(false);
}
return await HelperApplication.RunAsync().ConfigureAwait(false);

internal static class TcpProxyMode
{
    public static async Task<int> RunAsync(string[] arguments)
    {
        if (arguments.Length != 3
            || !string.Equals(arguments[1], "--port", StringComparison.Ordinal)
            || !int.TryParse(arguments[2], out var port)
            || port is < 1 or > 65535)
        {
            return 64;
        }
        using var client = new TcpClient(AddressFamily.InterNetwork);
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
            await using var network = client.GetStream();
            await using var input = Console.OpenStandardInput();
            await using var output = Console.OpenStandardOutput();
            using var stop = new CancellationTokenSource();
            var upstream = PumpAsync(input, network, stop.Token);
            var downstream = PumpAsync(network, output, stop.Token);
            await Task.WhenAny(upstream, downstream).ConfigureAwait(false);
            stop.Cancel();
            try { await Task.WhenAll(upstream, downstream).ConfigureAwait(false); } catch (OperationCanceledException) { }
            return 0;
        }
        catch (SocketException)
        {
            return 69;
        }
    }

    private static async Task PumpAsync(Stream source, Stream destination, CancellationToken cancellationToken)
    {
        await source.CopyToAsync(destination, 64 * 1024, cancellationToken).ConfigureAwait(false);
        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}

internal static class HelperApplication
{
    private const int ProtocolVersion = 1;
    private const string HelperVersion = "1.0.0";
    internal static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly SemaphoreSlim OutputGate = new(1, 1);

    public static async Task<int> RunAsync()
    {
        Console.InputEncoding = Utf8NoBom;
        Console.OutputEncoding = Utf8NoBom;

        string? firstLine;
        try
        {
            firstLine = await Console.In.ReadLineAsync().ConfigureAwait(false);
        }
        catch
        {
            return 2;
        }
        if (string.IsNullOrWhiteSpace(firstLine))
        {
            return 2;
        }

        HelperRequest? hello;
        try
        {
            hello = JsonSerializer.Deserialize<HelperRequest>(firstLine, JsonOptions);
        }
        catch (JsonException)
        {
            return 2;
        }
        if (hello is null || !string.Equals(hello.Type, "hello", StringComparison.Ordinal))
        {
            return 2;
        }

        HelperSession session;
        try
        {
            session = HelperSession.Create(hello);
        }
        catch (Exception exception) when (exception is
            ArgumentException or FormatException or IOException or PlatformNotSupportedException)
        {
            await WriteAsync(new HelperResponse
            {
                Type = "hello",
                RequestId = hello.RequestId,
                ErrorCode = SafeCode(exception),
                ProtocolVersion = ProtocolVersion,
                HelperVersion = HelperVersion,
            }).ConfigureAwait(false);
            return 3;
        }

        await WriteAsync(session.CreateHandshakeResponse(hello)).ConfigureAwait(false);
        var running = new ConcurrentDictionary<long, Task>();
        Exception? requestFailure = null;
        long nextWorkId = 0;
        using var concurrency = new SemaphoreSlim(8, 8);
        while (true)
        {
            var line = await Console.In.ReadLineAsync().ConfigureAwait(false);
            if (line is null)
            {
                break;
            }
            HelperRequest? request;
            try
            {
                request = JsonSerializer.Deserialize<HelperRequest>(line, JsonOptions);
            }
            catch (JsonException)
            {
                continue;
            }
            if (request is null)
            {
                continue;
            }
            if (string.Equals(request.Type, "disconnect", StringComparison.Ordinal))
            {
                break;
            }

            await concurrency.WaitAsync().ConfigureAwait(false);
            var currentRequest = request;
            var workId = Interlocked.Increment(ref nextWorkId);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var work = Task.Run(async () =>
            {
                await start.Task.ConfigureAwait(false);
                try
                {
                    await WriteAsync(await session.HandleAsync(currentRequest).ConfigureAwait(false)).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    Interlocked.CompareExchange(ref requestFailure, exception, null);
                }
                finally
                {
                    concurrency.Release();
                    running.TryRemove(workId, out _);
                }
            });
            if (!running.TryAdd(workId, work))
            {
                concurrency.Release();
                throw new InvalidOperationException("Could not track an active helper request.");
            }
            start.SetResult();
        }
        await Task.WhenAll(running.Values.ToArray()).ConfigureAwait(false);
        await session.DisposeAsync().ConfigureAwait(false);
        if (requestFailure is not null)
        {
            throw new IOException("A helper request could not write its response.", requestFailure);
        }
        return 0;
    }

    private static async Task WriteAsync(HelperResponse response)
    {
        var json = JsonSerializer.Serialize(response, JsonOptions);
        await OutputGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Console.Out.WriteLineAsync(json).ConfigureAwait(false);
            await Console.Out.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            OutputGate.Release();
        }
    }

    private static string SafeCode(Exception exception) => exception switch
    {
        HelperLedgerRecoveryRequiredException => "ledger_reconciliation_required",
        PlatformNotSupportedException => "runtime_isolation_unavailable",
        UnauthorizedAccessException => "boundary_denied",
        DirectoryNotFoundException => "workspace_not_found",
        _ => "invalid_handshake",
    };
}

internal sealed class HelperSession : IAsyncDisposable
{
    private const int ProtocolVersion = 1;
    private const string HelperVersion = "1.0.0";
    private const long MaximumRequestBytes = 128L * 1024 * 1024;
    private static readonly Regex EnvironmentName = new(
        "^[A-Za-z_][A-Za-z0-9_]{0,127}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly HashSet<string> InheritedEnvironmentNames = new(
        ["PATH", "HOME", "USER", "LOGNAME", "LANG", "TERM", "TMPDIR", "TMP", "TEMP", "SHELL"],
        StringComparer.Ordinal);
    private static readonly string[] DangerousEnvironmentNames =
        ["LD_PRELOAD", "LD_AUDIT", "DYLD_INSERT_LIBRARIES", "DOTNET_STARTUP_HOOKS", "COR_ENABLE_PROFILING"];

    private readonly HelperPathBoundary _paths;
    private readonly HashSet<string> _capabilities;
    private readonly HelperStateStore _state;
    private readonly ConcurrentDictionary<string, BackgroundRuntime> _background = new(StringComparer.Ordinal);
    private readonly object _backgroundCapacityGate = new();
    private int _activeBackgroundCount;
    private int _disposed;

    private HelperSession(HelperPathBoundary paths, HashSet<string> capabilities, HelperStateStore state)
    {
        _paths = paths;
        _capabilities = capabilities;
        _state = state;
    }

    public static HelperSession Create(HelperRequest hello)
    {
        if (hello.ProtocolVersion != ProtocolVersion)
        {
            throw new ArgumentException("Unsupported protocol.");
        }
        if (string.IsNullOrWhiteSpace(hello.RequestId)
            || string.IsNullOrWhiteSpace(hello.ClientNonce)
            || string.IsNullOrWhiteSpace(hello.BindingToken)
            || string.IsNullOrWhiteSpace(hello.WorkspaceRoot)
            || string.IsNullOrWhiteSpace(hello.CapabilitySet))
        {
            throw new ArgumentException("Incomplete handshake.");
        }
        var token = Convert.FromBase64String(hello.BindingToken);
        if (token.Length != 32)
        {
            throw new ArgumentException("Invalid binding token.");
        }
        var capabilities = hello.CapabilitySet.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.Ordinal);
        var supported = new HashSet<string>(
            ["commands", "files", "git", "mcp", "port-preview", "background-recovery"],
            StringComparer.Ordinal);
        if (capabilities.Count == 0 || capabilities.Any(capability => !supported.Contains(capability)))
        {
            throw new ArgumentException("Unsupported capability set.");
        }
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException(
                "The portable remote helper currently requires Linux openat2 workspace isolation.");
        }
        var paths = new HelperPathBoundary(hello.WorkspaceRoot);
        var state = new HelperStateStore(paths.BindingRoot);
        return new HelperSession(paths, capabilities, state);
    }

    public HelperResponse CreateHandshakeResponse(HelperRequest hello)
    {
        var token = Convert.FromBase64String(hello.BindingToken!);
        var material = $"{hello.ClientNonce}|{HelperVersion}|{ProtocolVersion}|{_paths.BindingRoot}|{hello.CapabilitySet}";
        return new HelperResponse
        {
            Type = "hello",
            RequestId = hello.RequestId,
            ProtocolVersion = ProtocolVersion,
            HelperVersion = HelperVersion,
            WorkspaceRoot = _paths.BindingRoot,
            CapabilitySet = hello.CapabilitySet,
            BindingProof = Convert.ToBase64String(HMACSHA256.HashData(token, Encoding.UTF8.GetBytes(material))),
        };
    }

    public async Task<HelperResponse> HandleAsync(HelperRequest request)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Error(request, "session_closed");
        }
        if (string.IsNullOrWhiteSpace(request.RequestId))
        {
            return Error(request, "request_id_required");
        }
        try
        {
            return request.Operation switch
            {
                BackendOperationKind.Heartbeat => Success(request, workingDirectory: _paths.BindingRoot),
                BackendOperationKind.Command => await ExecuteCommandAsync(request, "commands").ConfigureAwait(false),
                BackendOperationKind.Git => await ExecuteCommandAsync(request with { Executable = "git" }, "git").ConfigureAwait(false),
                BackendOperationKind.Mcp => await ExecuteCommandAsync(request, "mcp").ConfigureAwait(false),
                BackendOperationKind.FileRead => await ReadFileAsync(request).ConfigureAwait(false),
                BackendOperationKind.FileList => await ListFilesAsync(request).ConfigureAwait(false),
                BackendOperationKind.FileWrite => await WriteFileAsync(request).ConfigureAwait(false),
                BackendOperationKind.FileDelete => await DeleteFileAsync(request).ConfigureAwait(false),
                BackendOperationKind.BackgroundList => await ListBackgroundAsync(request).ConfigureAwait(false),
                BackendOperationKind.PortPreview => Error(request, "client_managed_forward_required"),
                _ => Error(request, "operation_not_supported"),
            };
        }
        catch (OperationCanceledException)
        {
            return Error(request, "operation_cancelled");
        }
        catch (Exception exception) when (exception is
            ArgumentException or UnauthorizedAccessException or IOException or InvalidOperationException)
        {
            return Error(request, exception switch
            {
                HelperLedgerRecoveryRequiredException => "ledger_reconciliation_required",
                UnauthorizedAccessException => "workspace_boundary_denied",
                FileNotFoundException => "file_not_found",
                DirectoryNotFoundException => "directory_not_found",
                _ => "operation_failed",
            }, SafeDiagnostic(exception.Message));
        }
    }

    private async Task<HelperResponse> ExecuteCommandAsync(HelperRequest request, string requiredCapability)
    {
        RequireCapability(requiredCapability);
        if (string.IsNullOrWhiteSpace(request.Executable)
            || request.Executable.IndexOfAny(['\0', '\r', '\n']) >= 0)
        {
            throw new ArgumentException("Executable is invalid.");
        }
        if (request.Arguments.Any(argument => argument is null || argument.IndexOfAny(['\0', '\r', '\n']) >= 0))
        {
            throw new ArgumentException("Argument contains an invalid character.");
        }
        ValidateLimits(request);
        using var workingDirectory = _paths.OpenDirectory(request.WorkingDirectory);

        var info = new ProcessStartInfo(request.Executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory.ProcPath,
            StandardInputEncoding = HelperApplication.Utf8NoBom,
            StandardOutputEncoding = HelperApplication.Utf8NoBom,
            StandardErrorEncoding = HelperApplication.Utf8NoBom,
        };
        foreach (var argument in request.Arguments)
        {
            info.ArgumentList.Add(argument);
        }
        PopulateEnvironment(info, request.Environment);

        var backgroundSlot = false;
        if (request.RunInBackground)
        {
            await _state.EnsureBackgroundCapacityAsync().ConfigureAwait(false);
            lock (_backgroundCapacityGate)
            {
                if (_activeBackgroundCount >= 32)
                {
                    throw new InvalidOperationException(
                        "The remote helper already has 32 active background processes.");
                }
                _activeBackgroundCount++;
                backgroundSlot = true;
            }
        }

        var ledger = await BeginSideEffectAsync(request).ConfigureAwait(false);
        if (ledger is not null)
        {
            if (backgroundSlot) ReleaseBackgroundSlot();
            return ledger;
        }

        Process process;
        try
        {
            process = Process.Start(info) ?? throw new IOException("The process could not be started.");
        }
        catch
        {
            if (backgroundSlot) ReleaseBackgroundSlot();
            throw;
        }
        try
        {
            if (!string.IsNullOrEmpty(request.StandardInput))
            {
                await process.StandardInput.WriteAsync(request.StandardInput).ConfigureAwait(false);
            }
            process.StandardInput.Close();
        }
        catch
        {
            TryKill(process);
            process.Dispose();
            if (backgroundSlot) ReleaseBackgroundSlot();
            throw;
        }

        if (request.RunInBackground)
        {
            var taskId = $"bg_{Guid.NewGuid():N}";
            var task = new BackgroundTaskInfo(taskId, request.Executable, "running", null, DateTimeOffset.UtcNow, null);
            var runtime = new BackgroundRuntime(process, task);
            if (!_background.TryAdd(taskId, runtime))
            {
                process.Kill(entireProcessTree: true);
                process.Dispose();
                ReleaseBackgroundSlot();
                throw new IOException("Could not register the background task.");
            }
            try
            {
                await _state.UpsertTaskAsync(task).ConfigureAwait(false);
            }
            catch
            {
                _background.TryRemove(taskId, out _);
                TryKill(process);
                process.Dispose();
                ReleaseBackgroundSlot();
                throw;
            }
            _ = ObserveBackgroundAsync(runtime, request);
            return Success(request, workingDirectory.BindingPath, backgroundTaskId: taskId);
        }

        var timeout = TimeSpan.FromMilliseconds(request.TimeoutMilliseconds is > 0 and <= 86_400_000
            ? request.TimeoutMilliseconds
            : 600_000);
        var capture = new SharedCaptureLimit(request.MaximumBytes);
        using var deadline = new CancellationTokenSource(timeout);
        var stdout = CaptureAsync(process.StandardOutput, capture, deadline.Token);
        var stderr = CaptureAsync(process.StandardError, capture, deadline.Token);
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = true;
            TryKill(process);
            await process.WaitForExitAsync().ConfigureAwait(false);
        }
        if (capture.Exceeded)
        {
            TryKill(process);
        }
        var output = await stdout.ConfigureAwait(false);
        var error = await stderr.ConfigureAwait(false);
        var exitCode = process.ExitCode;
        process.Dispose();
        var response = new HelperResponse
        {
            RequestId = request.RequestId,
            ExitCode = exitCode,
            StandardOutput = output,
            StandardError = error,
            TimedOut = timedOut,
            Truncated = capture.Truncated,
            WorkingDirectory = workingDirectory.BindingPath,
        };
        await CompleteSideEffectAsync(request, response).ConfigureAwait(false);
        return response;
    }

    private async Task ObserveBackgroundAsync(BackgroundRuntime runtime, HelperRequest request)
    {
        try
        {
            var capture = new SharedCaptureLimit(request.MaximumBytes);
            var stdout = CaptureAsync(runtime.Process.StandardOutput, capture, CancellationToken.None);
            var stderr = CaptureAsync(runtime.Process.StandardError, capture, CancellationToken.None);
            await runtime.Process.WaitForExitAsync().ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            runtime.Info = runtime.Info with
            {
                Status = "completed",
                ExitCode = runtime.Process.ExitCode,
                CompletedUtc = DateTimeOffset.UtcNow,
            };
            await _state.UpsertTaskAsync(runtime.Info).ConfigureAwait(false);
            await CompleteSideEffectAsync(
                    request,
                    new HelperResponse
                    {
                        RequestId = request.RequestId,
                        ExitCode = runtime.Info.ExitCode ?? -1,
                        WorkingDirectory = request.WorkingDirectory,
                    })
                .ConfigureAwait(false);
        }
        catch
        {
            runtime.Info = runtime.Info with { Status = "unknown", CompletedUtc = DateTimeOffset.UtcNow };
            await _state.UpsertTaskAsync(runtime.Info).ConfigureAwait(false);
        }
        finally
        {
            runtime.Process.Dispose();
            _background.TryRemove(runtime.Info.Id, out _);
            ReleaseBackgroundSlot();
        }
    }

    private void ReleaseBackgroundSlot()
    {
        lock (_backgroundCapacityGate)
        {
            if (_activeBackgroundCount > 0)
            {
                _activeBackgroundCount--;
            }
        }
    }

    private async Task<HelperResponse> ReadFileAsync(HelperRequest request)
    {
        RequireCapability("files");
        ValidateLimits(request);
        var opened = _paths.OpenReadFile(request.Path);
        await using var stream = new FileStream(
            opened.Handle,
            FileAccess.Read,
            bufferSize: 64 * 1024,
            isAsync: true);
        var maximum = checked((int)Math.Min(request.MaximumBytes, int.MaxValue - 1L));
        var buffer = new byte[maximum + 1];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total)).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            total += read;
        }
        var truncated = total > maximum;
        return new HelperResponse
        {
            RequestId = request.RequestId,
            Path = opened.BindingPath,
            ContentBase64 = Convert.ToBase64String(buffer, 0, Math.Min(total, maximum)),
            Truncated = truncated,
            ContentType = "application/octet-stream",
        };
    }

    private Task<HelperResponse> ListFilesAsync(HelperRequest request)
    {
        RequireCapability("files");
        ValidateLimits(request);
        if (request.Recursive)
        {
            throw new UnauthorizedAccessException(
                "Recursive listing is disabled until fd-by-fd traversal is available.");
        }
        var entries = _paths.List(request.Path, request.MaximumBytes, out var truncated);
        return Task.FromResult(new HelperResponse
        {
            RequestId = request.RequestId,
            Files = entries,
            Truncated = truncated,
        });
    }

    private async Task<HelperResponse> WriteFileAsync(HelperRequest request)
    {
        RequireCapability("files");
        ValidateLimits(request);
        byte[] content;
        try
        {
            content = Convert.FromBase64String(request.ContentBase64 ?? string.Empty);
        }
        catch (FormatException)
        {
            throw new ArgumentException("File payload is not valid base64.");
        }
        if (content.LongLength > request.MaximumBytes)
        {
            throw new ArgumentException("File payload exceeds the negotiated limit.");
        }
        using var target = _paths.OpenWriteTarget(request.Path);
        var replay = await BeginSideEffectAsync(request, required: true).ConfigureAwait(false);
        if (replay is not null)
        {
            return replay;
        }
        await target.WriteAndCommitAsync(content).ConfigureAwait(false);
        var response = Success(request, _paths.BindingRoot);
        await CompleteSideEffectAsync(request, response).ConfigureAwait(false);
        return response;
    }

    private async Task<HelperResponse> DeleteFileAsync(HelperRequest request)
    {
        RequireCapability("files");
        if (request.Recursive)
        {
            throw new UnauthorizedAccessException(
                "Recursive deletion is disabled until fd-by-fd traversal is available.");
        }
        using var target = _paths.OpenDeleteTarget(request.Path);
        var replay = await BeginSideEffectAsync(request, required: true).ConfigureAwait(false);
        if (replay is not null)
        {
            return replay;
        }
        target.Delete();
        var response = Success(request, _paths.BindingRoot);
        await CompleteSideEffectAsync(request, response).ConfigureAwait(false);
        return response;
    }

    private async Task<HelperResponse> ListBackgroundAsync(HelperRequest request)
    {
        RequireCapability("background-recovery");
        var tasks = (await _state.GetTasksAsync().ConfigureAwait(false))
            .Concat(_background.Values.Select(runtime => runtime.Info))
            .GroupBy(task => task.Id, StringComparer.Ordinal)
            .Select(group => group.Last())
            .OrderByDescending(task => task.StartedUtc)
            .Take(500)
            .ToArray();
        return new HelperResponse { RequestId = request.RequestId, Tasks = tasks };
    }

    private async Task<HelperResponse?> BeginSideEffectAsync(HelperRequest request, bool required = false)
    {
        if (request.SideEffect == BackendSideEffectKind.None && !required)
        {
            return null;
        }
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            throw new ArgumentException("Side-effecting requests require an idempotency key.");
        }
        var fingerprint = ComputeRequestFingerprint(request);
        var begin = await _state.BeginOperationAsync(
                request.IdempotencyKey,
                request.Operation,
                fingerprint)
            .ConfigureAwait(false);
        return begin.Disposition switch
        {
            LedgerDisposition.Completed => begin.Entry!.ToResponse(request.RequestId),
            LedgerDisposition.Uncertain => Error(request, "idempotency_outcome_uncertain"),
            LedgerDisposition.Conflict => Error(request, "idempotency_fingerprint_conflict"),
            _ => null,
        };
    }

    private Task CompleteSideEffectAsync(HelperRequest request, HelperResponse response) =>
        string.IsNullOrWhiteSpace(request.IdempotencyKey)
            ? Task.CompletedTask
            : _state.CompleteOperationAsync(
                request.IdempotencyKey,
                ComputeRequestFingerprint(request),
                response);

    private static string ComputeRequestFingerprint(HelperRequest request)
    {
        var canonical = JsonSerializer.Serialize(new
        {
            operation = (int)request.Operation,
            executable = request.Executable ?? string.Empty,
            arguments = request.Arguments,
            workingDirectory = request.WorkingDirectory ?? string.Empty,
            environment = (request.Environment ?? new Dictionary<string, string>())
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new[] { pair.Key, pair.Value })
                .ToArray(),
            standardInputSha256 = HashText(request.StandardInput),
            request.TimeoutMilliseconds,
            request.MaximumBytes,
            request.RunInBackground,
            path = request.Path ?? string.Empty,
            contentSha256 = HashText(request.ContentBase64),
            request.Recursive,
            sideEffect = (int)request.SideEffect,
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    private static string HashText(string? value) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(value ?? string.Empty))).ToLowerInvariant();

    private static async Task<string> CaptureAsync(
        StreamReader reader,
        SharedCaptureLimit limit,
        CancellationToken cancellationToken)
    {
        var builder = new StringBuilder();
        var buffer = new char[4096];
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }
                var accepted = limit.Accept(buffer.AsSpan(0, read));
                if (accepted > 0)
                {
                    builder.Append(buffer, 0, accepted);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        return builder.ToString();
    }

    private static void PopulateEnvironment(
        ProcessStartInfo info,
        IReadOnlyDictionary<string, string>? requested)
    {
        var inherited = Environment.GetEnvironmentVariables();
        info.Environment.Clear();
        foreach (System.Collections.DictionaryEntry pair in inherited)
        {
            var name = pair.Key?.ToString() ?? string.Empty;
            if (InheritedEnvironmentNames.Contains(name)
                || name.StartsWith("LC_", StringComparison.Ordinal))
            {
                info.Environment[name] = pair.Value?.ToString() ?? string.Empty;
            }
        }
        foreach (var pair in requested ?? new Dictionary<string, string>())
        {
            if (!EnvironmentName.IsMatch(pair.Key)
                || DangerousEnvironmentNames.Contains(pair.Key, StringComparer.OrdinalIgnoreCase)
                || pair.Value.IndexOf('\0') >= 0)
            {
                throw new ArgumentException("Requested environment contains an unsafe variable.");
            }
            info.Environment[pair.Key] = pair.Value;
        }
        info.Environment.TryAdd("PYTHONUTF8", "1");
        info.Environment.TryAdd("PYTHONIOENCODING", "utf-8");
    }

    private void RequireCapability(string capability)
    {
        if (!_capabilities.Contains(capability))
        {
            throw new UnauthorizedAccessException($"Capability '{capability}' was not negotiated.");
        }
    }

    private static void ValidateLimits(HelperRequest request)
    {
        if (request.MaximumBytes is < 1 or > MaximumRequestBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(request.MaximumBytes));
        }
    }

    private static HelperResponse Success(
        HelperRequest request,
        string workingDirectory,
        string? backgroundTaskId = null) => new()
    {
        RequestId = request.RequestId,
        ExitCode = 0,
        WorkingDirectory = workingDirectory,
        BackgroundTaskId = backgroundTaskId,
    };

    private static HelperResponse Error(HelperRequest request, string code, string? diagnostic = null) => new()
    {
        RequestId = request.RequestId,
        ErrorCode = code,
        StandardError = diagnostic,
        ExitCode = -1,
    };

    private static string SafeDiagnostic(string value)
    {
        value = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return value.Length <= 240 ? value : value[..240];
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

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        foreach (var runtime in _background.Values)
        {
            if (!runtime.Process.HasExited)
            {
                TryKill(runtime.Process);
            }
        }
        await _state.FlushAsync().ConfigureAwait(false);
        _paths.Dispose();
    }

    private sealed class BackgroundRuntime(Process process, BackgroundTaskInfo info)
    {
        public Process Process { get; } = process;
        public BackgroundTaskInfo Info { get; set; } = info;
    }
}

internal sealed class HelperPathBoundary : IDisposable
{
    private readonly LinuxOpenAtBoundary _native;

    public HelperPathBoundary(string root)
    {
        BindingRoot = NormalizeBindingRoot(root);
        _native = new LinuxOpenAtBoundary(BindingRoot);
    }

    public string BindingRoot { get; }

    public AnchoredDirectory OpenDirectory(string? requested)
    {
        var resolved = Resolve(requested, allowRoot: true);
        return new AnchoredDirectory(
            _native.OpenDirectory(resolved.RelativePath),
            resolved.BindingPath);
    }

    public AnchoredFile OpenReadFile(string? requested)
    {
        var resolved = Resolve(requested, allowRoot: false);
        return new AnchoredFile(
            _native.OpenReadFile(resolved.RelativePath),
            resolved.BindingPath);
    }

    public AnchoredWriteTarget OpenWriteTarget(string? requested)
    {
        var resolved = Resolve(requested, allowRoot: false);
        var (parent, leaf) = _native.OpenParent(resolved.RelativePath, createParents: false);
        return new AnchoredWriteTarget(parent, leaf, _native);
    }

    public AnchoredDeleteTarget OpenDeleteTarget(string? requested)
    {
        var resolved = Resolve(requested, allowRoot: false);
        var (parent, leaf) = _native.OpenParent(resolved.RelativePath, createParents: false);
        var (target, isDirectory) = _native.OpenExistingForDelete(parent, leaf);
        return new AnchoredDeleteTarget(parent, target, leaf, isDirectory, _native);
    }

    public IReadOnlyList<BackgroundFileEntry> List(
        string? requested,
        long maximumBytes,
        out bool truncated)
    {
        using var directory = OpenDirectory(requested);
        var entries = new List<BackgroundFileEntry>();
        long approximateBytes = 0;
        truncated = false;
        foreach (var item in Directory.EnumerateFileSystemEntries(directory.ProcPath))
        {
            var name = Path.GetFileName(item);
            if (!IsSafeSegment(name))
            {
                continue;
            }
            var metadata = _native.TryGetChildMetadata(directory.Handle, name);
            if (metadata is null)
            {
                continue;
            }
            var bindingPath = directory.BindingPath.TrimEnd('/') + "/" + name;
            approximateBytes += Encoding.UTF8.GetByteCount(bindingPath) + 96;
            if (approximateBytes > maximumBytes || entries.Count >= 20_000)
            {
                truncated = true;
                break;
            }
            entries.Add(new BackgroundFileEntry(
                name,
                bindingPath,
                metadata.Value.IsDirectory,
                metadata.Value.Length,
                null));
        }
        return entries;
    }

    private ResolvedPath Resolve(string? requested, bool allowRoot)
    {
        var value = (requested ?? string.Empty).Trim().Replace('\\', '/');
        if (value.Any(character => character == '\0' || char.IsControl(character)))
        {
            throw new ArgumentException("Remote path contains a control character.");
        }
        if (value.Length == 0)
        {
            value = BindingRoot;
        }
        var absolute = value.StartsWith('/');
        var segments = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(segment => !IsSafeSegment(segment)))
        {
            throw new UnauthorizedAccessException("Remote path contains an unsafe segment.");
        }
        var normalized = (absolute ? "/" : string.Empty) + string.Join('/', segments);
        var binding = absolute
            ? (normalized.Length == 0 ? "/" : normalized)
            : BindingRoot.TrimEnd('/') + "/" + normalized;
        if (!string.Equals(binding, BindingRoot, StringComparison.Ordinal)
            && (BindingRoot != "/"
                ? !binding.StartsWith(BindingRoot + "/", StringComparison.Ordinal)
                : !binding.StartsWith("/", StringComparison.Ordinal)))
        {
            throw new UnauthorizedAccessException("Remote path escapes the configured workspace root.");
        }
        var relative = string.Equals(binding, BindingRoot, StringComparison.Ordinal)
            ? string.Empty
            : BindingRoot == "/" ? binding[1..] : binding[(BindingRoot.Length + 1)..];
        if (!allowRoot && relative.Length == 0)
        {
            throw new UnauthorizedAccessException("Workspace root is not a valid file target.");
        }
        return new ResolvedPath(binding, relative);
    }

    private static bool IsSafeSegment(string segment) =>
        segment.Length is > 0 and <= 255
        && segment is not ("." or "..")
        && !segment.Any(character => character == '\0' || character == '/' || char.IsControl(character));

    private static string NormalizeBindingRoot(string root)
    {
        root = (root ?? string.Empty).Trim().Replace('\\', '/');
        if (!root.StartsWith('/') || root.Any(character => character == '\0' || char.IsControl(character)))
        {
            throw new ArgumentException("Workspace root must be an absolute POSIX path.");
        }
        var segments = root.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(segment => !IsSafeSegment(segment)))
        {
            throw new UnauthorizedAccessException("Workspace root contains an unsafe segment.");
        }
        return segments.Length == 0 ? "/" : "/" + string.Join('/', segments);
    }

    public void Dispose() => _native.Dispose();

    private sealed record ResolvedPath(string BindingPath, string RelativePath);
}

internal sealed class AnchoredDirectory(SafeFileHandle handle, string bindingPath) : IDisposable
{
    public SafeFileHandle Handle { get; } = handle;
    public string BindingPath { get; } = bindingPath;
    public string ProcPath => $"/proc/self/fd/{Handle.DangerousGetHandle()}";
    public void Dispose() => Handle.Dispose();
}

internal sealed record AnchoredFile(SafeFileHandle Handle, string BindingPath);

internal sealed class AnchoredWriteTarget(
    SafeFileHandle parent,
    string leaf,
    LinuxOpenAtBoundary native) : IDisposable
{
    public async Task WriteAndCommitAsync(byte[] content)
    {
        var temporary = $".llatia-{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(
                             native.CreateExclusiveFile(parent, temporary),
                             FileAccess.Write,
                             bufferSize: 64 * 1024,
                             isAsync: true))
            {
                await stream.WriteAsync(content).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            native.Rename(parent, temporary, leaf);
        }
        finally
        {
            native.TryUnlink(parent, temporary, directory: false);
        }
    }

    public void Dispose() => parent.Dispose();
}

internal sealed class AnchoredDeleteTarget(
    SafeFileHandle parent,
    SafeFileHandle target,
    string leaf,
    bool directory,
    LinuxOpenAtBoundary native) : IDisposable
{
    public void Delete() => native.Unlink(parent, leaf, directory);

    public void Dispose()
    {
        target.Dispose();
        parent.Dispose();
    }
}

internal sealed class LinuxOpenAtBoundary : IDisposable
{
    private const long SysOpenAt2 = 437;
    private const int OReadOnly = 0;
    private const int OWriteOnly = 1;
    private const int OCreate = 0x40;
    private const int OExclusive = 0x80;
    private const int OTruncate = 0x200;
    private const int ONonBlock = 0x800;
    private const int ODirectory = 0x10000;
    private const int ONoFollow = 0x20000;
    private const int OCloseOnExec = 0x80000;
    private const int OPath = 0x200000;
    private const ulong ResolveNoMagicLinks = 0x02;
    private const ulong ResolveNoSymlinks = 0x04;
    private const ulong ResolveBeneath = 0x08;
    private const int AtRemoveDir = 0x200;
    private const int ENoEnt = 2;
    private const int EAccess = 13;
    private const int ENotDir = 20;
    private const int EInvalid = 22;
    private const int ELoop = 40;
    private const int ENoSys = 38;
    private readonly SafeFileHandle _root;

    public LinuxOpenAtBoundary(string root)
    {
        if (!OperatingSystem.IsLinux() || !Directory.Exists("/proc/self/fd"))
        {
            throw new PlatformNotSupportedException(
                "Linux openat2 and /proc/self/fd are required for remote workspace isolation.");
        }
        var fd = NativeOpen(root, OReadOnly | ODirectory | ONoFollow | OCloseOnExec, 0);
        if (fd < 0)
        {
            ThrowErrno(Marshal.GetLastPInvokeError(), "workspace root");
        }
        _root = new SafeFileHandle(fd, ownsHandle: true);
        using var probe = OpenAt2(_root, ".", OPath | ODirectory | OCloseOnExec, 0);
    }

    public SafeFileHandle OpenDirectory(string relative) =>
        relative.Length == 0
            ? Duplicate(_root)
            : OpenAt2(_root, relative, OReadOnly | ODirectory | OCloseOnExec, 0);

    public SafeFileHandle OpenReadFile(string relative) =>
        OpenAt2(_root, relative, OReadOnly | ONoFollow | OCloseOnExec, 0);

    public (SafeFileHandle Parent, string Leaf) OpenParent(string relative, bool createParents)
    {
        var segments = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            throw new UnauthorizedAccessException("Workspace root cannot be mutated.");
        }
        var current = Duplicate(_root);
        try
        {
            foreach (var segment in segments[..^1])
            {
                SafeFileHandle next;
                try
                {
                    next = OpenAt2(current, segment, OReadOnly | ODirectory | OCloseOnExec, 0);
                }
                catch (DirectoryNotFoundException) when (createParents)
                {
                    if (NativeMkdirAt(current, segment, Convert.ToUInt32("700", 8)) != 0
                        && Marshal.GetLastPInvokeError() != 17)
                    {
                        ThrowErrno(Marshal.GetLastPInvokeError(), "workspace parent");
                    }
                    next = OpenAt2(current, segment, OReadOnly | ODirectory | OCloseOnExec, 0);
                }
                current.Dispose();
                current = next;
            }
            return (current, segments[^1]);
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    public SafeFileHandle CreateExclusiveFile(SafeFileHandle parent, string name) =>
        OpenAt2(
            parent,
            name,
            OWriteOnly | OCreate | OExclusive | OTruncate | ONoFollow | OCloseOnExec,
            Convert.ToUInt32("600", 8));

    public (SafeFileHandle Target, bool IsDirectory) OpenExistingForDelete(
        SafeFileHandle parent,
        string name)
    {
        try
        {
            return (OpenAt2(parent, name, OPath | ODirectory | ONoFollow | OCloseOnExec, 0), true);
        }
        catch (DirectoryNotFoundException)
        {
            return (OpenAt2(parent, name, OPath | ONoFollow | OCloseOnExec, 0), false);
        }
        catch (IOException)
        {
            return (OpenAt2(parent, name, OPath | ONoFollow | OCloseOnExec, 0), false);
        }
    }

    public (bool IsDirectory, long Length)? TryGetChildMetadata(SafeFileHandle parent, string name)
    {
        try
        {
            using var directory = OpenAt2(parent, name, OPath | ODirectory | ONoFollow | OCloseOnExec, 0);
            return (true, 0);
        }
        catch
        {
            try
            {
                using var file = OpenAt2(
                    parent,
                    name,
                    OReadOnly | ONonBlock | ONoFollow | OCloseOnExec,
                    0);
                try
                {
                    return (false, RandomAccess.GetLength(file));
                }
                catch
                {
                    return (false, 0);
                }
            }
            catch
            {
                return null;
            }
        }
    }

    public void Rename(SafeFileHandle parent, string source, string destination)
    {
        if (NativeRenameAt(parent, source, parent, destination) != 0)
        {
            ThrowErrno(Marshal.GetLastPInvokeError(), "workspace rename");
        }
    }

    public void Unlink(SafeFileHandle parent, string name, bool directory)
    {
        if (NativeUnlinkAt(parent, name, directory ? AtRemoveDir : 0) != 0)
        {
            ThrowErrno(Marshal.GetLastPInvokeError(), "workspace delete");
        }
    }

    public void TryUnlink(SafeFileHandle parent, string name, bool directory)
    {
        try { Unlink(parent, name, directory); } catch { }
    }

    private static SafeFileHandle OpenAt2(
        SafeFileHandle directory,
        string path,
        int flags,
        uint mode)
    {
        var how = new OpenHow
        {
            Flags = unchecked((ulong)flags),
            Mode = mode,
            Resolve = ResolveBeneath | ResolveNoSymlinks | ResolveNoMagicLinks,
        };
        var result = NativeSyscallOpenAt2(
            SysOpenAt2,
            directory.DangerousGetHandle().ToInt32(),
            path,
            ref how,
            (nuint)Marshal.SizeOf<OpenHow>());
        if (result < 0)
        {
            ThrowErrno(Marshal.GetLastPInvokeError(), path);
        }
        return new SafeFileHandle((IntPtr)result, ownsHandle: true);
    }

    private static SafeFileHandle Duplicate(SafeFileHandle handle)
    {
        var fd = NativeDup(handle);
        if (fd < 0)
        {
            ThrowErrno(Marshal.GetLastPInvokeError(), "workspace descriptor");
        }
        return new SafeFileHandle(fd, ownsHandle: true);
    }

    private static void ThrowErrno(int errno, string target)
    {
        throw errno switch
        {
            ENoSys or EInvalid => new PlatformNotSupportedException(
                "The target kernel does not provide the required openat2 isolation semantics."),
            ELoop or EAccess => new UnauthorizedAccessException(
                $"Symlink or unauthorized traversal was denied for {target}."),
            ENoEnt or ENotDir => new DirectoryNotFoundException($"Remote path was not found: {target}."),
            _ => new IOException($"Linux fd-relative operation failed for {target} (errno {errno})."),
        };
    }

    public void Dispose() => _root.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenHow
    {
        public ulong Flags;
        public ulong Mode;
        public ulong Resolve;
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int NativeOpen(string path, int flags, uint mode);

    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern long NativeSyscallOpenAt2(
        long number,
        int directory,
        string path,
        ref OpenHow how,
        nuint size);

    [DllImport("libc", EntryPoint = "dup", SetLastError = true)]
    private static extern int NativeDup(SafeFileHandle handle);

    [DllImport("libc", EntryPoint = "mkdirat", SetLastError = true)]
    private static extern int NativeMkdirAt(SafeFileHandle directory, string path, uint mode);

    [DllImport("libc", EntryPoint = "unlinkat", SetLastError = true)]
    private static extern int NativeUnlinkAt(SafeFileHandle directory, string path, int flags);

    [DllImport("libc", EntryPoint = "renameat", SetLastError = true)]
    private static extern int NativeRenameAt(
        SafeFileHandle oldDirectory,
        string oldPath,
        SafeFileHandle newDirectory,
        string newPath);
}

internal sealed class HelperStateStore
{
    private const int CurrentSchemaVersion = 1;
    private const int MaximumOperations = 2_000;
    private const int MaximumTasks = 500;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private StateDocument _document;

    public HelperStateStore(string workspaceRoot)
    {
        var stateRoot = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(stateRoot))
        {
            stateRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state");
        }
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(workspaceRoot))).ToLowerInvariant();
        var directory = Path.Combine(stateRoot, "llatia", "remote-helper");
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, id + ".json");
        _document = Load(_path);
        foreach (var key in _document.Operations
                     .Where(pair => pair.Value.Status == "started")
                     .Select(pair => pair.Key)
                     .ToArray())
        {
            _document.Operations[key] = _document.Operations[key] with { Status = "uncertain" };
        }
        foreach (var key in _document.Tasks
                     .Where(pair => pair.Value.Status == "running")
                     .Select(pair => pair.Key)
                     .ToArray())
        {
            _document.Tasks[key] = _document.Tasks[key] with { Status = "unknown", CompletedUtc = DateTimeOffset.UtcNow };
        }
    }

    public async Task<IReadOnlyList<BackgroundTaskInfo>> GetTasksAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return _document.Tasks.Values.ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task EnsureBackgroundCapacityAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            PruneTerminalTasks(MaximumTasks - 1);
            if (_document.Tasks.Count >= MaximumTasks)
            {
                throw new HelperLedgerRecoveryRequiredException(
                    "The background task ledger is full of running or unknown outcomes. " +
                    "Reconcile them before starting another background process.");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LedgerBeginResult> BeginOperationAsync(
        string key,
        BackendOperationKind operation,
        string fingerprint)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_document.Operations.TryGetValue(key, out var existing))
            {
                if (existing.Operation != operation
                    || !string.Equals(existing.Fingerprint, fingerprint, StringComparison.Ordinal))
                {
                    return new LedgerBeginResult(LedgerDisposition.Conflict, existing);
                }
                return new LedgerBeginResult(
                    existing.Status == "completed" ? LedgerDisposition.Completed : LedgerDisposition.Uncertain,
                    existing);
            }
            foreach (var completed in _document.Operations
                         .Where(pair => pair.Value.Status == "completed")
                         .OrderBy(pair => pair.Value.ChangedUtc)
                         .Take(Math.Max(0, _document.Operations.Count - MaximumOperations + 1))
                         .Select(pair => pair.Key)
                         .ToArray())
            {
                _document.Operations.Remove(completed);
            }
            if (_document.Operations.Count >= MaximumOperations)
            {
                throw new HelperLedgerRecoveryRequiredException(
                    "The remote-helper ledger reached its unresolved-operation safety capacity. " +
                    "Reconcile outcomes before starting another side effect.");
            }
            var started = new OperationLedgerEntry(
                operation,
                fingerprint,
                "started",
                DateTimeOffset.UtcNow,
                null,
                false,
                false,
                null,
                null,
                null);
            _document.Operations[key] = started;
            await SaveCoreAsync().ConfigureAwait(false);
            return new LedgerBeginResult(LedgerDisposition.Started, started);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task CompleteOperationAsync(
        string key,
        string fingerprint,
        HelperResponse response)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_document.Operations.TryGetValue(key, out var existing))
            {
                if (!string.Equals(existing.Fingerprint, fingerprint, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Idempotency fingerprint changed before completion.");
                }
                var summaryTruncated = (response.StandardOutput?.Length ?? 0) > 4096
                                       || (response.StandardError?.Length ?? 0) > 4096;
                _document.Operations[key] = existing with
                {
                    Status = "completed",
                    ChangedUtc = DateTimeOffset.UtcNow,
                    ExitCode = response.ExitCode,
                    TimedOut = response.TimedOut,
                    Truncated = response.Truncated || summaryTruncated,
                    StandardOutputSummary = Clip(response.StandardOutput, 4096),
                    StandardErrorSummary = Clip(response.StandardError, 4096),
                    WorkingDirectory = response.WorkingDirectory,
                };
                await SaveCoreAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpsertTaskAsync(BackgroundTaskInfo task)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_document.Tasks.ContainsKey(task.Id))
            {
                PruneTerminalTasks(MaximumTasks - 1);
                if (_document.Tasks.Count >= MaximumTasks)
                {
                    throw new HelperLedgerRecoveryRequiredException(
                        "The background task ledger has no safe capacity for another task.");
                }
            }
            _document.Tasks[task.Id] = task;
            await SaveCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task FlushAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await SaveCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task SaveCoreAsync()
    {
        var temporary = _path + ".tmp";
        await File.WriteAllTextAsync(
                temporary,
                JsonSerializer.Serialize(_document, JsonOptions),
                HelperApplication.Utf8NoBom)
            .ConfigureAwait(false);
        File.Move(temporary, _path, overwrite: true);
    }

    private static StateDocument Load(string path)
    {
        if (!File.Exists(path))
        {
            return new StateDocument { SchemaVersion = CurrentSchemaVersion };
        }
        try
        {
            var document = JsonSerializer.Deserialize<StateDocument>(
                    File.ReadAllText(path, HelperApplication.Utf8NoBom),
                    JsonOptions)
                ?? throw new JsonException("Empty helper state document.");
            if (document.SchemaVersion != CurrentSchemaVersion
                || document.Operations is null
                || document.Tasks is null)
            {
                throw new JsonException("Unknown or incomplete helper state schema.");
            }
            return document;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new HelperLedgerRecoveryRequiredException(
                "The remote-helper operation ledger is damaged or has an unsupported schema. " +
                "It was preserved unchanged; reconcile remote side effects and repair the ledger before reconnecting.",
                exception);
        }
    }

    private static string? Clip(string? value, int maximum) => string.IsNullOrEmpty(value)
        ? value
        : value.Length <= maximum ? value : value[..maximum];

    private void PruneTerminalTasks(int maximumTasks)
    {
        foreach (var taskId in _document.Tasks.Values
                     .Where(task => task.Status == "completed")
                     .OrderBy(task => task.CompletedUtc ?? task.StartedUtc)
                     .Take(Math.Max(0, _document.Tasks.Count - maximumTasks))
                     .Select(task => task.Id)
                     .ToArray())
        {
            _document.Tasks.Remove(taskId);
        }
    }
}

internal sealed class SharedCaptureLimit(long maximumBytes)
{
    private long _acceptedBytes;
    private int _truncated;

    public bool Exceeded => Volatile.Read(ref _acceptedBytes) > maximumBytes;
    public bool Truncated => Volatile.Read(ref _truncated) != 0;

    public int Accept(ReadOnlySpan<char> value)
    {
        var bytes = Encoding.UTF8.GetByteCount(value);
        var before = Interlocked.Add(ref _acceptedBytes, bytes) - bytes;
        if (before >= maximumBytes)
        {
            Volatile.Write(ref _truncated, 1);
            return 0;
        }
        if (before + bytes <= maximumBytes)
        {
            return value.Length;
        }
        Volatile.Write(ref _truncated, 1);
        var remaining = maximumBytes - before;
        var accepted = 0;
        long used = 0;
        while (accepted < value.Length)
        {
            var width = char.IsHighSurrogate(value[accepted]) && accepted + 1 < value.Length ? 2 : 1;
            var size = Encoding.UTF8.GetByteCount(value.Slice(accepted, width));
            if (used + size > remaining)
            {
                break;
            }
            used += size;
            accepted += width;
        }
        return accepted;
    }
}

internal enum BackendOperationKind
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

internal enum BackendSideEffectKind
{
    None = 0,
    WorkspaceMutation = 1,
    ExternalSideEffect = 2,
}

internal enum LedgerDisposition
{
    Started,
    Completed,
    Uncertain,
    Conflict,
}

internal sealed record HelperRequest
{
    public string Type { get; init; } = "request";
    public string RequestId { get; init; } = string.Empty;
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

internal sealed record HelperResponse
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
    public IReadOnlyList<BackgroundFileEntry>? Files { get; init; }
    public IReadOnlyList<BackgroundTaskInfo>? Tasks { get; init; }
    public int ProtocolVersion { get; init; }
    public string? HelperVersion { get; init; }
    public string? BindingProof { get; init; }
    public string? WorkspaceRoot { get; init; }
    public string? CapabilitySet { get; init; }
}

internal sealed record BackgroundFileEntry(
    string Name,
    string Path,
    bool IsDirectory,
    long Length,
    DateTimeOffset? ModifiedUtc);

internal sealed record BackgroundTaskInfo(
    string Id,
    string DisplayName,
    string Status,
    int? ExitCode,
    DateTimeOffset StartedUtc,
    DateTimeOffset? CompletedUtc);

internal sealed record OperationLedgerEntry(
    BackendOperationKind Operation,
    string Fingerprint,
    string Status,
    DateTimeOffset ChangedUtc,
    int? ExitCode,
    bool TimedOut,
    bool Truncated,
    string? StandardOutputSummary,
    string? StandardErrorSummary,
    string? WorkingDirectory)
{
    public HelperResponse ToResponse(string requestId) => new()
    {
        RequestId = requestId,
        ExitCode = ExitCode ?? -1,
        TimedOut = TimedOut,
        Truncated = Truncated,
        StandardOutput = "[replayed helper-ledger summary]" +
                         (string.IsNullOrEmpty(StandardOutputSummary)
                             ? string.Empty
                             : Environment.NewLine + StandardOutputSummary),
        StandardError = string.IsNullOrEmpty(StandardErrorSummary)
            ? null
            : "[replayed helper-ledger summary]" + Environment.NewLine + StandardErrorSummary,
        WorkingDirectory = WorkingDirectory,
    };
}

internal sealed record LedgerBeginResult(
    LedgerDisposition Disposition,
    OperationLedgerEntry? Entry);

internal sealed record StateDocument
{
    public int SchemaVersion { get; init; }
    public Dictionary<string, OperationLedgerEntry> Operations { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, BackgroundTaskInfo> Tasks { get; init; } = new(StringComparer.Ordinal);
}

internal sealed class HelperLedgerRecoveryRequiredException : IOException
{
    public HelperLedgerRecoveryRequiredException(string message)
        : base(message)
    {
    }

    public HelperLedgerRecoveryRequiredException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
