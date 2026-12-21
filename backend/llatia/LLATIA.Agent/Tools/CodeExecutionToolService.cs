
using System.Collections;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LLATIA.Agent.Approvals;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Sandbox;

namespace LLATIA.Agent.Tools;

public sealed partial class CodeExecutionToolService : IAsyncDisposable
{
    public const string ToolName = "execute_code";
    public const int DefaultTimeoutSeconds = 300;
    public const int MaximumTimeoutSeconds = 300;
    public const int MaximumCodeCharacters = 100_000;
    public const int MaximumStdoutCharacters = 50_000;
    public const int MaximumStderrCharacters = 10_000;
    public const int MaximumSpilledStdoutCharacters = 1_000_000;

    private const int MaximumSpillFiles = 128;
    private static readonly TimeSpan SpillRetention = TimeSpan.FromHours(72);

    private static readonly string[] SafeEnvironmentPrefixes =
    [
        "PATH", "HOME", "USER", "LANG", "LC_", "TERM", "TMPDIR", "TMP", "TEMP",
        "SHELL", "LOGNAME", "XDG_", "VIRTUAL_ENV", "CONDA",
    ];

    private static readonly string[] SecretEnvironmentFragments =
    [
        "KEY", "TOKEN", "SECRET", "PASSWORD", "CREDENTIAL", "PASSWD", "AUTH", "DSN",
        "WEBHOOK", "CREDS", "BEARER", "APIKEY",
    ];

    private static readonly HashSet<string> WindowsEssentialEnvironment = new(
    [
        "SYSTEMROOT", "SYSTEMDRIVE", "WINDIR", "COMSPEC", "PATHEXT", "OS",
        "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS", "PUBLIC", "ALLUSERSPROFILE",
        "PROGRAMDATA", "PROGRAMFILES", "PROGRAMFILES(X86)", "PROGRAMW6432", "APPDATA",
        "LOCALAPPDATA", "USERPROFILE", "USERDOMAIN", "USERNAME", "HOMEDRIVE", "HOMEPATH",
        "COMPUTERNAME",
    ],
    StringComparer.OrdinalIgnoreCase);

    private readonly IApprovalPipeline _approvals;
    private readonly string? _configuredPython;
    private readonly IReadOnlySet<string> _environmentPassthrough;
    private readonly IExecutionBroker _executionBroker;
    private readonly string? _spillDirectory;
    private readonly SessionCodeKernelManager? _kernelManager;

    public CodeExecutionToolService(
        IApprovalPipeline approvals,
        string? configuredPython = null,
        IEnumerable<string>? environmentPassthrough = null,
        IExecutionBroker? executionBroker = null,
        string? spillDirectory = null,
        bool sessionKernelsEnabled = false,
        TimeSpan? kernelIdleTimeout = null,
        int maximumSessionKernels = 4)
    {
        _approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
        _configuredPython = string.IsNullOrWhiteSpace(configuredPython)
            ? null
            : configuredPython.Trim();
        _environmentPassthrough = (environmentPassthrough ?? Array.Empty<string>())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _executionBroker = executionBroker ?? new DefaultExecutionBroker();
        _spillDirectory = string.IsNullOrWhiteSpace(spillDirectory)
            ? null
            : Path.GetFullPath(spillDirectory);
        if (sessionKernelsEnabled)
        {
            _kernelManager = new SessionCodeKernelManager(
                this,
                kernelIdleTimeout ?? TimeSpan.FromMinutes(30),
                maximumSessionKernels);
        }
    }

    public void Register(ToolRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.Register(new ToolEntry(
            ToolName,
            "code_execution",
            Schema(),
            ExecuteAsync,
            Check: _ => ResolvePython() is not null,
            IsAsync: true,
            Description:
                "Run bounded Session-scoped Python for calculations and data transformation in the current workspace. " +
                "When stdout is too large for the Tool result, a bounded full-output copy is saved for read_file.",
            Emoji: "🐍",
            MaxResultSizeCharacters: 75_000,
            Preflight: PreflightAsync,
            Parallelism: ToolParallelismKind.Sequential));
    }

    public ValueTask ClearSessionAsync(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return _kernelManager is null
            ? ValueTask.CompletedTask
            : _kernelManager.ClearSessionAsync(sessionId);
    }

    public async ValueTask DisposeAsync()
    {
        if (_kernelManager is not null)
        {
            await _kernelManager.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async ValueTask<ToolResult?> PreflightAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var validation = Validate(call);
        if (validation.Error is not null)
        {
            return validation.Error;
        }

        var scope = CanonicalPath(context.WorkingDirectory);
        var preview = validation.Code!.Length <= 2_000
            ? validation.Code
            : validation.Code[..2_000] + "\n… [code preview truncated]";
        var lifetime = _kernelManager is null
            ? "fresh process"
            : validation.Reset
                ? "reset Session kernel before this cell"
                : "Session kernel state persists after this cell";
        var decision = await _approvals.RequestAsync(
            new ApprovalRequest(
                context.SessionId,
                $"execute_code:python:{scope}",
                "Run generated Python code in the current workspace",
                $"Python · {context.WorkingDirectory} · timeout {validation.TimeoutSeconds}s · {lifetime}\n\n{preview}",
                IsCron: context.IsCron,
                AllowPermanent: true,
                ToolName: call.Name,
                ToolCallId: call.Id),
            cancellationToken).ConfigureAwait(false);
        return decision.Approved
            ? null
            : Error("approval_denied", decision.Message ?? "Python execution was not approved.");
    }

    private async ValueTask<ToolResult> ExecuteAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var validation = Validate(call);
        if (validation.Error is not null)
        {
            return validation.Error;
        }

        var python = ResolvePython();
        if (python is null)
        {
            return Error(
                "python_unavailable",
                "Python 3 was not found. Configure code_execution.python or install Python 3.");
        }

        if (_kernelManager is not null)
        {
            return await _kernelManager.ExecuteAsync(
                    python,
                    validation.Code!,
                    validation.TimeoutSeconds,
                    validation.Reset,
                    context,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        SandboxLease? lease = null;
        string? executionDirectory = null;
        try
        {
            lease = _executionBroker.AcquireLease(
                context.SandboxRoot,
                context.ExecutionProfileId);
            executionDirectory = Path.Combine(
                lease.PrivateRoot,
                $"code-{Guid.NewGuid():N}");
            Directory.CreateDirectory(executionDirectory);
            var scriptPath = Path.Combine(executionDirectory, "main.py");
            await File.WriteAllTextAsync(
                scriptPath,
                validation.Code!,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                cancellationToken).ConfigureAwait(false);

            await using var brokered = await _executionBroker.StartProcessAsync(
                CreateStartInfo(
                    python,
                    scriptPath,
                    Directory.Exists(context.WorkingDirectory)
                        ? context.WorkingDirectory
                        : executionDirectory),
                lease,
                new ExecutionProcessOptions
                {
                    Timeout = TimeSpan.FromSeconds(validation.TimeoutSeconds),
                    MaxOutputBytes = ((long)(_spillDirectory is null
                            ? MaximumStdoutCharacters
                            : MaximumSpilledStdoutCharacters)
                        + MaximumStderrCharacters) * 4L,
                },
                cancellationToken).ConfigureAwait(false);
            var process = brokered.Process;

            brokered.StandardInput.Close();
            using var captureStop = new CancellationTokenSource();
            var stdoutTask = CaptureAsync(
                brokered.StandardOutput,
                MaximumStdoutCharacters,
                _spillDirectory is null ? 0 : MaximumSpilledStdoutCharacters,
                captureStop.Token,
                brokered);
            var stderrTask = CaptureAsync(
                brokered.StandardError,
                MaximumStderrCharacters,
                0,
                captureStop.Token,
                brokered);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(validation.TimeoutSeconds));
            var timedOut = false;
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                timedOut = true;
                brokered.Kill();
                await WaitAfterKillAsync(process).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                brokered.Kill();
                await WaitAfterKillAsync(process).ConfigureAwait(false);
                captureStop.Cancel();
                await ObserveCaptureAsync(stdoutTask, stderrTask).ConfigureAwait(false);
                throw;
            }

            captureStop.CancelAfter(TimeSpan.FromSeconds(2));
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            var receipt = await brokered.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
            timedOut |= receipt.Reason == ExecutionTerminationReason.TimedOut;
            var exitCode = receipt.ExitCode ?? -1;
            var sandboxTerminated = receipt.Reason is not (
                ExecutionTerminationReason.Completed or ExecutionTerminationReason.Failed);
            var stdoutSpillPath = stdout.Truncated
                ? await TrySpillStdoutAsync(stdout).ConfigureAwait(false)
                : null;
            var payload = new JsonObject
            {
                ["success"] = !timedOut && !sandboxTerminated && exitCode == 0,
                ["exit_code"] = exitCode,
                ["timed_out"] = timedOut,
                ["stdout"] = stdout.Text,
                ["stderr"] = stderr.Text,
                ["stdout_truncated"] = stdout.Truncated,
                ["stdout_characters_total"] = stdout.TotalCharacters,
                ["stderr_truncated"] = stderr.Truncated,
                ["stderr_characters_total"] = stderr.TotalCharacters,
                ["execution_receipt_id"] = receipt.ReceiptId,
                ["execution_profile"] = receipt.ProfileId,
                ["termination_reason"] = receipt.Reason.ToString(),
            };
            if (stdout.Truncated)
            {
                if (stdoutSpillPath is not null)
                {
                    payload["stdout_spill_path"] = stdoutSpillPath;
                    payload["stdout_spill_capped"] = stdout.SpillWasCapped;
                    payload["warning"] = stdout.SpillWasCapped
                        ? $"stdout exceeded the {MaximumSpilledStdoutCharacters:N0}-character spill cap. " +
                          $"The captured prefix is saved at {stdoutSpillPath}; use read_file with offset/limit instead of re-running."
                        : $"stdout was truncated in this result. Full output is saved at {stdoutSpillPath}; " +
                          "use read_file with offset/limit instead of re-running.";
                }
                else
                {
                    payload["warning"] =
                        "stdout was truncated and could not be saved. Re-run only with narrower output if the omitted data is required.";
                }
            }
            if (timedOut)
            {
                payload["error"] = $"Python execution exceeded {validation.TimeoutSeconds} seconds.";
            }
            else if (sandboxTerminated)
            {
                payload["error"] = $"Python execution was stopped by the sandbox ({receipt.Reason}).";
            }

            return new ToolResult(
                payload.ToJsonString(),
                IsError: timedOut || sandboxTerminated || exitCode != 0,
                EventPayload: new JsonObject
                {
                    ["exit_code"] = exitCode,
                    ["timed_out"] = timedOut,
                    ["stdout_truncated"] = stdout.Truncated,
                    ["stdout_spilled"] = stdoutSpillPath is not null,
                    ["stderr_truncated"] = stderr.Truncated,
                    ["execution_receipt_id"] = receipt.ReceiptId,
                    ["execution_profile"] = receipt.ProfileId,
                    ["termination_reason"] = receipt.Reason.ToString(),
                });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or InvalidOperationException
                or System.ComponentModel.Win32Exception)
        {
            return Error("python_execution_failed", SafeMessage(exception));
        }
        finally
        {
            if (lease is not null)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private ValidationResult Validate(ToolCall call)
    {
        if (call.Arguments.Any(pair => pair.Key is not ("code" or "timeout" or "reset")))
        {
            return ValidationResult.Fail(Error(
                "invalid_arguments",
                "execute_code contains an unsupported argument."));
        }

        var code = String(call.Arguments, "code");
        if (string.IsNullOrWhiteSpace(code) || code.Length > MaximumCodeCharacters)
        {
            return ValidationResult.Fail(Error(
                "invalid_arguments",
                $"code must contain 1 to {MaximumCodeCharacters} characters."));
        }

        var parsedTimeout = Integer(call.Arguments, "timeout");
        if (call.Arguments.ContainsKey("timeout") && parsedTimeout is null)
        {
            return ValidationResult.Fail(Error(
                "invalid_arguments",
                "timeout must be an integer number of seconds."));
        }

        var timeout = parsedTimeout ?? DefaultTimeoutSeconds;
        if (timeout is < 1 or > MaximumTimeoutSeconds)
        {
            return ValidationResult.Fail(Error(
                "invalid_arguments",
                $"timeout must be between 1 and {MaximumTimeoutSeconds} seconds."));
        }

        var reset = Boolean(call.Arguments, "reset");
        if (call.Arguments.ContainsKey("reset") && reset is null)
        {
            return ValidationResult.Fail(Error(
                "invalid_arguments",
                "reset must be true or false."));
        }

        return new ValidationResult(code, timeout, reset ?? false, null);
    }

    private ProcessStartInfo CreateStartInfo(
        PythonCommand python,
        string scriptPath,
        string workingDirectory)
    {
        var start = new ProcessStartInfo(python.FileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = workingDirectory,
        };
        foreach (var argument in python.PrefixArguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.ArgumentList.Add("-I");
        start.ArgumentList.Add("-X");
        start.ArgumentList.Add("utf8");
        start.ArgumentList.Add("-u");
        start.ArgumentList.Add(scriptPath);
        start.Environment.Clear();
        foreach (DictionaryEntry pair in Environment.GetEnvironmentVariables())
        {
            if (pair.Key is not string name || pair.Value is not string value || !CanPass(name))
            {
                continue;
            }

            start.Environment[name] = value;
        }

        start.Environment["PYTHONIOENCODING"] = "utf-8";
        start.Environment["PYTHONUTF8"] = "1";
        return start;
    }

    private bool CanPass(string name)
    {
        if (_environmentPassthrough.Contains(name))
        {
            return true;
        }

        var upper = name.ToUpperInvariant();
        if (SecretEnvironmentFragments.Any(upper.Contains))
        {
            return false;
        }

        return SafeEnvironmentPrefixes.Any(prefix =>
                   name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
               || OperatingSystem.IsWindows() && WindowsEssentialEnvironment.Contains(name);
    }

    private PythonCommand? ResolvePython()
    {
        if (_configuredPython is { Length: > 0 })
        {
            return ResolveExplicit(_configuredPython);
        }

        var candidates = OperatingSystem.IsWindows()
            ? new[]
            {
                new PythonCommand("python.exe", []),
                new PythonCommand("python3.exe", []),
                new PythonCommand("py.exe", ["-3"]),
            }
            : new[]
            {
                new PythonCommand("python3", []),
                new PythonCommand("python", []),
            };
        return candidates.FirstOrDefault(candidate => CommandExists(candidate.FileName));
    }

    private static PythonCommand? ResolveExplicit(string configured)
    {
        var expanded = Environment.ExpandEnvironmentVariables(configured);
        if (Path.IsPathRooted(expanded))
        {
            return File.Exists(expanded) ? new PythonCommand(expanded, []) : null;
        }

        return CommandExists(expanded) ? new PythonCommand(expanded, []) : null;
    }

    private static bool CommandExists(string command)
    {
        if (Path.IsPathRooted(command))
        {
            return File.Exists(command);
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                if (File.Exists(Path.Combine(directory.Trim().Trim('"'), command)))
                {
                    return true;
                }
            }
            catch (Exception exception) when (
                exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }

        return false;
    }

    private static async Task<CapturedText> CaptureAsync(
        StreamReader reader,
        int maximumCharacters,
        int maximumSpillCharacters,
        CancellationToken cancellationToken,
        BrokeredProcess brokered)
    {
        var headLimit = maximumCharacters * 2 / 5;
        var tailLimit = maximumCharacters - headLimit;
        var head = new StringBuilder(headLimit);
        var tail = new StringBuilder(tailLimit);
        var spill = maximumSpillCharacters > 0
            ? new StringBuilder(Math.Min(maximumSpillCharacters, 64 * 1024))
            : null;
        var total = 0L;
        var buffer = new char[4_096];
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                brokered.AccountOutput(Encoding.UTF8.GetByteCount(buffer.AsSpan(0, read)));
                total += read;
                if (spill is not null && spill.Length < maximumSpillCharacters)
                {
                    spill.Append(buffer, 0, Math.Min(maximumSpillCharacters - spill.Length, read));
                }

                var offset = 0;
                if (head.Length < headLimit)
                {
                    var toHead = Math.Min(headLimit - head.Length, read);
                    head.Append(buffer, 0, toHead);
                    offset = toHead;
                }

                if (offset < read)
                {
                    tail.Append(buffer, offset, read - offset);
                    if (tail.Length > tailLimit)
                    {
                        tail.Remove(0, tail.Length - tailLimit);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }

        if (total <= maximumCharacters)
        {
            return new CapturedText(head.Append(tail).ToString(), false, total, null, false);
        }

        var omitted = total - maximumCharacters;
        return new CapturedText(
            head + $"\n\n… [OUTPUT TRUNCATED — {omitted:N0} characters omitted] …\n\n" + tail,
            true,
            total,
            spill?.ToString(),
            spill is not null && total > spill.Length);
    }

    private async Task<string?> TrySpillStdoutAsync(CapturedText stdout)
    {
        if (_spillDirectory is null || string.IsNullOrEmpty(stdout.SpillText))
        {
            return null;
        }

        try
        {
            PruneSpillsBestEffort(_spillDirectory);
            var content = stdout.SpillWasCapped
                ? stdout.SpillText
                  + $"\n\n[… spill capped at {MaximumSpilledStdoutCharacters:N0} characters "
                  + $"out of {stdout.TotalCharacters:N0} total …]"
                : stdout.SpillText;
            var digest = Convert.ToHexString(
                    SHA256.HashData(Encoding.UTF8.GetBytes(content)))
                .ToLowerInvariant()[..16];
            var path = Path.Combine(_spillDirectory, $"stdout-{digest}.txt");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await SymlinkSafeSpillWriter.WriteTextAsync(
                    _spillDirectory,
                    path,
                    content,
                    timeout.Token)
                .ConfigureAwait(false);
            return path;
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or OperationCanceledException
                or ArgumentException
                or NotSupportedException
                or PathTooLongException)
        {
            return null;
        }
    }

    private static void PruneSpillsBestEffort(string directory)
    {
        try
        {
            var directoryInfo = new DirectoryInfo(directory);
            if (!directoryInfo.Exists)
            {
                return;
            }

            directoryInfo.Refresh();
            if (directoryInfo.Attributes.HasFlag(FileAttributes.ReparsePoint)
                || directoryInfo.LinkTarget is not null)
            {
                return;
            }

            var cutoff = DateTime.UtcNow - SpillRetention;
            var retained = new List<FileInfo>();
            foreach (var file in directoryInfo.EnumerateFiles("stdout-*.txt", SearchOption.TopDirectoryOnly))
            {
                if (file.Attributes.HasFlag(FileAttributes.ReparsePoint)
                    || file.LinkTarget is not null
                    || file.LastWriteTimeUtc < cutoff)
                {
                    file.Delete();
                    continue;
                }

                retained.Add(file);
            }

            foreach (var file in retained
                         .OrderByDescending(file => file.LastWriteTimeUtc)
                         .Skip(MaximumSpillFiles - 1))
            {
                file.Delete();
            }
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or ArgumentException
                or NotSupportedException
                or PathTooLongException)
        {
        }
    }

    private static async Task ObserveCaptureAsync(params Task<CapturedText>[] captures)
    {
        try
        {
            await Task.WhenAll(captures).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static async Task WaitAfterKillAsync(Process process)
    {
        try
        {
            await process.WaitForExitAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static string CanonicalPath(string path)
    {
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            return OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full;
        }
        catch
        {
            return "workspace";
        }
    }

    private static string SafeMessage(Exception exception) => exception switch
    {
        UnauthorizedAccessException => "Python execution could not access its temporary workspace.",
        System.ComponentModel.Win32Exception => "Python could not be started.",
        _ => Clip(exception.Message.Replace('\r', ' ').Replace('\n', ' '), 500),
    };

    private JsonObject Schema()
    {
        var properties = new JsonObject
        {
            ["code"] = new JsonObject
            {
                ["type"] = "string",
                ["minLength"] = 1,
                ["maxLength"] = MaximumCodeCharacters,
            },
            ["timeout"] = new JsonObject
            {
                ["type"] = "integer",
                ["minimum"] = 1,
                ["maximum"] = MaximumTimeoutSeconds,
                ["default"] = DefaultTimeoutSeconds,
            },
        };
        if (_kernelManager is not null)
        {
            properties["reset"] = new JsonObject
            {
                ["type"] = "boolean",
                ["default"] = false,
                ["description"] = "Discard this Session's Python state before running the cell.",
            };
        }

        return new JsonObject
        {
            ["name"] = ToolName,
            ["description"] =
            "Execute bounded Python 3 code for calculations, parsing, and data " +
            "transformation. The script runs in the Session workspace with credentials removed. " +
            (_kernelManager is null
                ? string.Empty
                : "For local execution, variables, imports, and loaded data persist across calls in this Session. ") +
            "If stdout is truncated, read stdout_spill_path in pages instead of re-running. " +
            "Use normal LLATIA tools—not imports—for file, terminal, web, or MCP actions.",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["required"] = new JsonArray("code"),
                ["additionalProperties"] = false,
            },
        };
    }

    private static string? String(JsonObject values, string name) =>
        values[name] is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;

    private static int? Integer(JsonObject values, string name)
    {
        if (values[name] is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<int>(out var integer))
        {
            return integer;
        }

        return value.TryGetValue<string>(out var text) && int.TryParse(text, out integer)
            ? integer
            : null;
    }

    private static bool? Boolean(JsonObject values, string name)
    {
        if (values[name] is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<bool>(out var flag))
        {
            return flag;
        }

        return value.TryGetValue<string>(out var text) && bool.TryParse(text, out flag)
            ? flag
            : null;
    }

    private static string Clip(string value, int maximum) =>
        value.Length <= maximum ? value : value[..maximum] + "…";

    private static ToolResult Error(string code, string message) => new(
        new JsonObject
        {
            ["success"] = false,
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message,
            },
        }.ToJsonString(),
        IsError: true);

    private sealed record PythonCommand(string FileName, IReadOnlyList<string> PrefixArguments);

    private sealed record CapturedText(
        string Text,
        bool Truncated,
        long TotalCharacters,
        string? SpillText,
        bool SpillWasCapped);

    private sealed record ValidationResult(
        string? Code,
        int TimeoutSeconds,
        bool Reset,
        ToolResult? Error)
    {
        public static ValidationResult Fail(ToolResult error) => new(null, 0, false, error);
    }
}
