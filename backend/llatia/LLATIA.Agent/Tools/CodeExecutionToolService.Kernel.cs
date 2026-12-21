using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Sandbox;

namespace LLATIA.Agent.Tools;

public sealed partial class CodeExecutionToolService
{
    private const int MaximumKernelResponseBytes = 8 * 1024 * 1024;
    private const int MaximumKernelRawStderrCharacters = 100_000;

    private const string KernelRunnerSource = """
        import collections
        import contextlib
        import io
        import json
        import os
        import sys
        import traceback

        _RESPONSE_DIR = os.environ["LLATIA_CODE_KERNEL_RESPONSE_DIR"]
        _BASE_CWD = os.getcwd()
        _OPEN = open
        _REPLACE = os.replace
        _JOIN = os.path.join
        _DUMPS = json.dumps
        _FORMAT_EXC = traceback.format_exc
        _DEQUE = collections.deque
        _REDIRECT_STDOUT = contextlib.redirect_stdout
        _REDIRECT_STDERR = contextlib.redirect_stderr
        _REAL_STDOUT = sys.stdout
        _REAL_STDERR = sys.stderr
        _STDOUT_LIMIT = 1000000
        _STDERR_LIMIT = 100000
        GLOBALS = {"__name__": "__main__", "__builtins__": __builtins__}

        class _BoundedText(io.TextIOBase):
            encoding = "utf-8"

            def __init__(self, limit, real_stream):
                self.limit = limit
                self.real_stream = real_stream
                self.head_limit = int(limit * 0.4)
                self.tail_limit = limit - self.head_limit
                self.head = []
                self.tail = _DEQUE()
                self.head_size = 0
                self.tail_size = 0
                self.total = 0

            def writable(self):
                return True

            def isatty(self):
                return False

            def fileno(self):
                return self.real_stream.fileno()

            def flush(self):
                return None

            def write(self, value):
                if not isinstance(value, str):
                    value = str(value)
                length = len(value)
                self.total += length
                offset = 0
                if self.head_size < self.head_limit:
                    take = min(self.head_limit - self.head_size, length)
                    self.head.append(value[:take])
                    self.head_size += take
                    offset = take
                if offset < length:
                    chunk = value[offset:]
                    self.tail.append(chunk)
                    self.tail_size += len(chunk)
                    while self.tail_size > self.tail_limit and self.tail:
                        excess = self.tail_size - self.tail_limit
                        first = self.tail[0]
                        if len(first) <= excess:
                            self.tail.popleft()
                            self.tail_size -= len(first)
                        else:
                            self.tail[0] = first[excess:]
                            self.tail_size -= excess
                return length

            def snapshot(self):
                head = "".join(self.head)
                tail = "".join(self.tail)
                if self.total <= self.limit:
                    return head + tail, False
                omitted = self.total - self.limit
                return (
                    head
                    + "\n\n… [OUTPUT TRUNCATED — "
                    + format(omitted, ",")
                    + " characters omitted] …\n\n"
                    + tail,
                    True,
                )

        def _clip(value, limit):
            if len(value) <= limit:
                return value
            return value[:limit] + "\n… [traceback truncated]"

        def _write_response(cell_id, payload):
            body = _DUMPS(payload, ensure_ascii=False, separators=(",", ":"))
            temporary = _JOIN(_RESPONSE_DIR, "." + cell_id + ".tmp")
            target = _JOIN(_RESPONSE_DIR, cell_id + ".json")
            with _OPEN(temporary, "x", encoding="utf-8", newline="") as stream:
                stream.write(body)
                stream.flush()
                os.fsync(stream.fileno())
            _REPLACE(temporary, target)

        def main():
            execution_count = 0
            for line in sys.stdin:
                line = line.strip()
                if not line:
                    continue
                try:
                    request = json.loads(line)
                    cell_id = str(request.get("id", ""))
                    code = request.get("code", "")
                    if len(cell_id) != 32 or not cell_id.isalnum() or not isinstance(code, str):
                        continue
                except BaseException:
                    continue

                execution_count += 1
                output = _BoundedText(_STDOUT_LIMIT, _REAL_STDOUT)
                errors = _BoundedText(_STDERR_LIMIT, _REAL_STDERR)
                status = "ok"
                trace = ""
                exit_code = 0
                try:
                    os.chdir(_BASE_CWD)
                    with _REDIRECT_STDOUT(output), _REDIRECT_STDERR(errors):
                        exec(compile(code, "<cell-" + str(execution_count) + ">", "exec"), GLOBALS)
                except SystemExit as exception:
                    status = "exit"
                    exit_code = exception.code if isinstance(exception.code, int) else (0 if exception.code is None else 1)
                    trace = "SystemExit: " + repr(exception.code)
                except BaseException:
                    status = "error"
                    exit_code = 1
                    trace = _clip(_FORMAT_EXC(), 100000)

                stdout_text, stdout_truncated = output.snapshot()
                stderr_text, stderr_truncated = errors.snapshot()
                _write_response(
                    cell_id,
                    {
                        "id": cell_id,
                        "status": status,
                        "exit_code": exit_code,
                        "stdout": stdout_text,
                        "stdout_total": output.total,
                        "stdout_truncated": stdout_truncated,
                        "stderr": stderr_text,
                        "stderr_total": errors.total,
                        "stderr_truncated": stderr_truncated,
                        "traceback": trace,
                        "execution_count": execution_count,
                    },
                )
                if status == "exit":
                    break

        if __name__ == "__main__":
            main()
        """;

    private async ValueTask<ToolResult> BuildKernelToolResultAsync(KernelCellResult cell)
    {
        var stdoutSpillPath = cell.Stdout.Truncated
            ? await TrySpillStdoutAsync(cell.Stdout).ConfigureAwait(false)
            : null;
        var success = cell.Status is "ok" || cell.Status == "exit" && cell.ExitCode == 0;
        var payload = new JsonObject
        {
            ["success"] = success,
            ["exit_code"] = cell.ExitCode,
            ["timed_out"] = cell.Status == "timeout",
            ["stdout"] = cell.Stdout.Text,
            ["stderr"] = cell.Stderr.Text,
            ["stdout_truncated"] = cell.Stdout.Truncated,
            ["stdout_characters_total"] = cell.Stdout.TotalCharacters,
            ["stderr_truncated"] = cell.Stderr.Truncated,
            ["stderr_characters_total"] = cell.Stderr.TotalCharacters,
            ["execution_receipt_id"] = cell.Receipt.ReceiptId,
            ["execution_profile"] = cell.Receipt.ProfileId,
            ["termination_reason"] = cell.Receipt.Reason.ToString(),
            ["kernel"] = new JsonObject
            {
                ["mode"] = "session",
                ["id"] = cell.KernelId,
                ["reused"] = cell.Reused,
                ["execution_count"] = cell.ExecutionCount,
                ["state_reset"] = cell.StateReset,
                ["state_lost"] = cell.StateLost,
                ["ended"] = cell.KernelEnded,
            },
        };
        if (stdoutSpillPath is not null)
        {
            payload["stdout_spill_path"] = stdoutSpillPath;
            payload["stdout_spill_capped"] = cell.Stdout.SpillWasCapped;
            payload["warning"] = cell.Stdout.SpillWasCapped
                ? $"stdout exceeded the {MaximumSpilledStdoutCharacters:N0}-character spill cap. " +
                  $"The retained output is saved at {stdoutSpillPath}; use read_file with offset/limit instead of re-running."
                : $"stdout was truncated in this result. Full output is saved at {stdoutSpillPath}; " +
                  "use read_file with offset/limit instead of re-running.";
        }
        else if (cell.Stdout.Truncated)
        {
            payload["warning"] =
                "stdout was truncated and could not be saved. Re-run only with narrower output if the omitted data is required.";
        }

        if (!string.IsNullOrWhiteSpace(cell.Error))
        {
            payload["error"] = cell.Error;
        }

        return new ToolResult(
            payload.ToJsonString(),
            IsError: !success,
            EventPayload: new JsonObject
            {
                ["exit_code"] = cell.ExitCode,
                ["timed_out"] = cell.Status == "timeout",
                ["stdout_truncated"] = cell.Stdout.Truncated,
                ["stdout_spilled"] = stdoutSpillPath is not null,
                ["stderr_truncated"] = cell.Stderr.Truncated,
                ["execution_receipt_id"] = cell.Receipt.ReceiptId,
                ["execution_profile"] = cell.Receipt.ProfileId,
                ["termination_reason"] = cell.Receipt.Reason.ToString(),
                ["kernel_reused"] = cell.Reused,
                ["kernel_state_lost"] = cell.StateLost,
            });
    }

    private static CapturedText CreateKernelCapture(
        string observed,
        long totalCharacters,
        bool sourceTruncated,
        int inlineLimit,
        int spillLimit)
    {
        totalCharacters = Math.Max(totalCharacters, observed.Length);
        var inline = LimitObservedText(observed, inlineLimit, totalCharacters);
        var truncated = sourceTruncated
                        || totalCharacters > inlineLimit
                        || observed.Length > inlineLimit;
        string? spillText = null;
        var spillWasCapped = false;
        if (spillLimit > 0 && truncated)
        {
            spillText = LimitObservedText(observed, spillLimit, totalCharacters);
            spillWasCapped = sourceTruncated
                             || totalCharacters > observed.Length
                             || observed.Length > spillLimit;
        }

        return new CapturedText(
            inline,
            truncated,
            totalCharacters,
            spillText,
            spillWasCapped);
    }

    private static string LimitObservedText(string value, int limit, long totalCharacters)
    {
        if (value.Length <= limit)
        {
            return value;
        }

        var headLimit = limit * 2 / 5;
        var tailLimit = limit - headLimit;
        var omitted = Math.Max(0, totalCharacters - limit);
        return value[..headLimit]
               + $"\n\n… [OUTPUT TRUNCATED — {omitted:N0} characters omitted] …\n\n"
               + value[^tailLimit..];
    }

    private sealed class SessionCodeKernelManager : IAsyncDisposable
    {
        private readonly CodeExecutionToolService _owner;
        private readonly TimeSpan _idleTimeout;
        private readonly int _maximumKernels;
        private readonly object _gate = new();
        private readonly Dictionary<KernelKey, SessionKernel> _kernels = [];
        private readonly CancellationTokenSource _lifetime = new();
        private readonly Task _reaper;
        private bool _disposed;

        public SessionCodeKernelManager(
            CodeExecutionToolService owner,
            TimeSpan idleTimeout,
            int maximumKernels)
        {
            _owner = owner;
            _idleTimeout = idleTimeout < TimeSpan.FromMinutes(1)
                ? TimeSpan.FromMinutes(1)
                : idleTimeout > TimeSpan.FromHours(24)
                    ? TimeSpan.FromHours(24)
                    : idleTimeout;
            _maximumKernels = Math.Clamp(maximumKernels, 1, 16);
            _reaper = Task.Run(ReapLoopAsync);
        }

        public async ValueTask<ToolResult> ExecuteAsync(
            PythonCommand python,
            string code,
            int timeoutSeconds,
            bool reset,
            ToolExecutionContext context,
            CancellationToken cancellationToken)
        {
            var key = new KernelKey(
                context.SessionId,
                CanonicalPath(context.WorkingDirectory),
                CanonicalPath(context.SandboxRoot),
                context.ExecutionProfileId,
                python.FileName + "\0" + string.Join("\0", python.PrefixArguments));
            var acquired = Acquire(key, reset);
            await DisposeKernelsAsync(acquired.Retired).ConfigureAwait(false);
            if (acquired.Kernel is null)
            {
                return Error(
                    "kernel_capacity",
                    $"All {_maximumKernels} Session Python kernels are active. Retry after another cell finishes.");
            }

            var kernel = acquired.Kernel;
            var enteredCell = false;
            try
            {
                await kernel.CellGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                enteredCell = true;
                if (!IsCurrent(key, kernel))
                {
                    return Error(
                        "kernel_replaced",
                        "This Session's Python kernel was reset while the cell was waiting. Retry the cell once.");
                }

                var reused = kernel.Brokered is { HasExited: false };
                if (!reused)
                {
                    await SpawnAsync(kernel, python, context).ConfigureAwait(false);
                }

                var cell = await ExecuteCellAsync(
                        kernel,
                        code,
                        timeoutSeconds,
                        reused,
                        acquired.StateReset,
                        cancellationToken)
                    .ConfigureAwait(false);
                return await _owner.BuildKernelToolResultAsync(cell).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await RetireAsync(kernel).ConfigureAwait(false);
                throw;
            }
            catch (Exception exception) when (
                exception is IOException
                    or UnauthorizedAccessException
                    or InvalidOperationException
                    or JsonException
                    or System.ComponentModel.Win32Exception)
            {
                await RetireAsync(kernel).ConfigureAwait(false);
                return Error("python_kernel_failed", SafeMessage(exception));
            }
            finally
            {
                if (enteredCell)
                {
                    kernel.CellGate.Release();
                }
                ReleaseReference(kernel);
            }
        }

        public async ValueTask ClearSessionAsync(string sessionId)
        {
            List<SessionKernel> retired;
            lock (_gate)
            {
                retired = _kernels
                    .Where(pair => string.Equals(pair.Key.SessionId, sessionId, StringComparison.Ordinal))
                    .Select(pair => pair.Value)
                    .Distinct()
                    .ToList();
                foreach (var key in _kernels.Keys
                             .Where(key => string.Equals(key.SessionId, sessionId, StringComparison.Ordinal))
                             .ToArray())
                {
                    _kernels.Remove(key);
                }
            }

            await DisposeKernelsAsync(retired).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            List<SessionKernel> kernels;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                kernels = _kernels.Values.Distinct().ToList();
                _kernels.Clear();
            }

            _lifetime.Cancel();
            try
            {
                await _reaper.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            await DisposeKernelsAsync(kernels).ConfigureAwait(false);
            _lifetime.Dispose();
        }

        private AcquireResult Acquire(KernelKey key, bool reset)
        {
            var retired = new List<SessionKernel>();
            SessionKernel? kernel = null;
            var stateReset = reset;
            lock (_gate)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(SessionCodeKernelManager));
                }

                var now = DateTimeOffset.UtcNow;
                foreach (var pair in _kernels.ToArray())
                {
                    var incompatibleSessionKernel =
                        string.Equals(pair.Key.SessionId, key.SessionId, StringComparison.Ordinal)
                        && !pair.Key.Equals(key);
                    var resetCurrent = reset && pair.Key.Equals(key);
                    var dead = pair.Value.Brokered is { HasExited: true };
                    var idle = pair.Value.ReferenceCount == 0
                               && now - pair.Value.LastUsed >= _idleTimeout;
                    if (!incompatibleSessionKernel && !resetCurrent && !dead && !idle)
                    {
                        continue;
                    }

                    _kernels.Remove(pair.Key);
                    retired.Add(pair.Value);
                    stateReset |= incompatibleSessionKernel || resetCurrent || dead;
                }

                if (_kernels.TryGetValue(key, out kernel))
                {
                    kernel.ReferenceCount++;
                    kernel.LastUsed = now;
                    return new AcquireResult(kernel, retired, stateReset);
                }

                if (_kernels.Count >= _maximumKernels)
                {
                    var victim = _kernels
                        .Where(pair => pair.Value.ReferenceCount == 0)
                        .OrderBy(pair => pair.Value.LastUsed)
                        .FirstOrDefault();
                    if (victim.Value is not null)
                    {
                        _kernels.Remove(victim.Key);
                        retired.Add(victim.Value);
                    }
                }

                if (_kernels.Count < _maximumKernels)
                {
                    kernel = new SessionKernel(key)
                    {
                        ReferenceCount = 1,
                        LastUsed = now,
                    };
                    _kernels.Add(key, kernel);
                }
            }

            return new AcquireResult(kernel, retired, stateReset);
        }

        private async Task SpawnAsync(
            SessionKernel kernel,
            PythonCommand python,
            ToolExecutionContext context)
        {
            var lease = _owner._executionBroker.AcquireLease(
                context.SandboxRoot,
                context.ExecutionProfileId,
                TimeSpan.FromHours(24));
            try
            {
                var executionDirectory = Path.Combine(
                    lease.PrivateRoot,
                    $"code-kernel-{Guid.NewGuid():N}");
                var responseDirectory = Path.Combine(executionDirectory, "responses");
                Directory.CreateDirectory(responseDirectory);
                var runnerPath = Path.Combine(executionDirectory, "kernel.py");
                await File.WriteAllTextAsync(
                        runnerPath,
                        KernelRunnerSource,
                        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                        CancellationToken.None)
                    .ConfigureAwait(false);

                var startInfo = _owner.CreateStartInfo(
                    python,
                    runnerPath,
                    Directory.Exists(context.WorkingDirectory)
                        ? context.WorkingDirectory
                        : executionDirectory);
                startInfo.Environment["LLATIA_CODE_KERNEL_RESPONSE_DIR"] = responseDirectory;
                var brokered = await _owner._executionBroker.StartProcessAsync(
                        startInfo,
                        lease,
                        new ExecutionProcessOptions
                        {
                            MaxOutputBytes =
                                ((long)MaximumSpilledStdoutCharacters + MaximumStderrCharacters) * 4L,
                        },
                        CancellationToken.None)
                    .ConfigureAwait(false);

                kernel.Attach(
                    lease,
                    brokered,
                    responseDirectory,
                    python.FileName,
                    ReadRawOutputAsync(
                        brokered.StandardOutput,
                        kernel.Stdout,
                        brokered,
                        kernel.Lifetime.Token),
                    ReadRawOutputAsync(
                        brokered.StandardError,
                        kernel.Stderr,
                        brokered,
                        kernel.Lifetime.Token));
                lease = null!;
            }
            finally
            {
                if (lease is not null)
                {
                    await lease.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        private async Task<KernelCellResult> ExecuteCellAsync(
            SessionKernel kernel,
            string code,
            int timeoutSeconds,
            bool reused,
            bool stateReset,
            CancellationToken cancellationToken)
        {
            var brokered = kernel.Brokered
                           ?? throw new InvalidOperationException("The Session kernel did not start.");
            var lease = kernel.Lease
                        ?? throw new InvalidOperationException("The Session kernel has no sandbox lease.");
            if (!brokered.TryResetOutputAccountingForNextOperation())
            {
                await RetireAsync(kernel).ConfigureAwait(false);
                throw new InvalidOperationException("The Session kernel stopped before the cell began.");
            }

            kernel.Stdout.Begin();
            kernel.Stderr.Begin();
            var startedAt = DateTimeOffset.UtcNow;
            var cellId = Guid.NewGuid().ToString("N");
            var responsePath = Path.Combine(kernel.ResponseDirectory, cellId + ".json");
            var request = JsonSerializer.Serialize(new { id = cellId, code });
            try
            {
                await brokered.StandardInput.WriteLineAsync(request.AsMemory(), cancellationToken)
                    .ConfigureAwait(false);
                await brokered.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                _ = kernel.Stdout.EndAndSnapshot();
                _ = kernel.Stderr.EndAndSnapshot();
                throw;
            }

            KernelResponse? response = null;
            var timedOut = false;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            try
            {
                while (response is null)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    if (TryOpenKernelResponse(lease, responsePath, out var guard))
                    {
                        await using (guard.ConfigureAwait(false))
                        {
                            response = await ReadKernelResponseAsync(
                                    guard,
                                    cellId,
                                    deadline.Token)
                                .ConfigureAwait(false);
                        }
                        break;
                    }

                    if (brokered.HasExited)
                    {
                        break;
                    }

                    await Task.Delay(25, deadline.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                timedOut = true;
            }
            finally
            {
                try
                {
                    File.Delete(responsePath);
                }
                catch
                {
                }
            }

            var rawStdout = kernel.Stdout.EndAndSnapshot();
            var rawStderr = kernel.Stderr.EndAndSnapshot();
            if (cancellationToken.IsCancellationRequested)
            {
                await RetireAsync(kernel).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }

            var completedAt = DateTimeOffset.UtcNow;
            if (timedOut)
            {
                var stdout = CreateKernelCapture(
                    rawStdout.Text,
                    rawStdout.TotalCharacters,
                    rawStdout.Truncated,
                    MaximumStdoutCharacters,
                    MaximumSpilledStdoutCharacters);
                var stderr = CreateKernelCapture(
                    rawStderr.Text,
                    rawStderr.TotalCharacters,
                    rawStderr.Truncated,
                    MaximumStderrCharacters,
                    0);
                var receipt = RecordCellReceipt(
                    kernel,
                    startedAt,
                    completedAt,
                    -1,
                    ExecutionTerminationReason.TimedOut,
                    stdout,
                    stderr,
                    $"Cell timed out after {timeoutSeconds}s; kernel state was discarded.");
                await RetireAsync(kernel).ConfigureAwait(false);
                return new KernelCellResult(
                    "timeout",
                    -1,
                    stdout,
                    stderr,
                    $"Python cell exceeded {timeoutSeconds} seconds. The Session kernel was killed and its state was lost.",
                    kernel.ExecutionCount,
                    kernel.Id,
                    reused,
                    stateReset,
                    StateLost: true,
                    KernelEnded: true,
                    receipt);
            }

            if (response is null)
            {
                var stdout = CreateKernelCapture(
                    rawStdout.Text,
                    rawStdout.TotalCharacters,
                    rawStdout.Truncated,
                    MaximumStdoutCharacters,
                    MaximumSpilledStdoutCharacters);
                var stderr = CreateKernelCapture(
                    rawStderr.Text,
                    rawStderr.TotalCharacters,
                    rawStderr.Truncated,
                    MaximumStderrCharacters,
                    0);
                var receipt = RecordCellReceipt(
                    kernel,
                    startedAt,
                    completedAt,
                    -1,
                    ExecutionTerminationReason.Failed,
                    stdout,
                    stderr,
                    "The kernel process ended before publishing a cell response.");
                await RetireAsync(kernel).ConfigureAwait(false);
                return new KernelCellResult(
                    "kernel_died",
                    -1,
                    stdout,
                    stderr,
                    "The Session kernel stopped while running the cell. Its state was lost; the next call starts fresh.",
                    kernel.ExecutionCount,
                    kernel.Id,
                    reused,
                    stateReset,
                    StateLost: true,
                    KernelEnded: true,
                    receipt);
            }

            kernel.ExecutionCount = Math.Max(kernel.ExecutionCount + 1, response.ExecutionCount);
            var combinedStdout = JoinOutput(response.Stdout, rawStdout.Text);
            var combinedStderr = JoinOutput(response.Stderr, rawStderr.Text);
            if (!string.IsNullOrWhiteSpace(response.Traceback))
            {
                combinedStderr = JoinOutput(combinedStderr, response.Traceback);
            }

            var stdoutCapture = CreateKernelCapture(
                combinedStdout,
                response.StdoutTotal + rawStdout.TotalCharacters,
                response.StdoutTruncated || rawStdout.Truncated,
                MaximumStdoutCharacters,
                MaximumSpilledStdoutCharacters);
            var stderrCapture = CreateKernelCapture(
                combinedStderr,
                response.StderrTotal + rawStderr.TotalCharacters + response.Traceback.Length,
                response.StderrTruncated || rawStderr.Truncated,
                MaximumStderrCharacters,
                0);
            var reason = response.Status is "ok" || response.Status == "exit" && response.ExitCode == 0
                ? ExecutionTerminationReason.Completed
                : ExecutionTerminationReason.Failed;
            var receiptResult = RecordCellReceipt(
                kernel,
                startedAt,
                completedAt,
                response.ExitCode,
                reason,
                stdoutCapture,
                stderrCapture,
                response.Status == "error" ? "The Python cell raised an exception." : null);
            var ended = response.Status == "exit" || brokered.HasExited;
            if (ended)
            {
                await RetireAsync(kernel).ConfigureAwait(false);
            }

            return new KernelCellResult(
                response.Status,
                response.ExitCode,
                stdoutCapture,
                stderrCapture,
                response.Status switch
                {
                    "error" => string.IsNullOrWhiteSpace(response.Traceback)
                        ? "The Python cell raised an exception."
                        : response.Traceback,
                    "exit" when response.ExitCode != 0 =>
                        $"The Python cell ended the Session kernel with exit code {response.ExitCode}.",
                    _ => null,
                },
                kernel.ExecutionCount,
                kernel.Id,
                reused,
                stateReset,
                StateLost: false,
                KernelEnded: ended,
                receiptResult);
        }

        private ExecutionReceipt RecordCellReceipt(
            SessionKernel kernel,
            DateTimeOffset startedAt,
            DateTimeOffset completedAt,
            int exitCode,
            ExecutionTerminationReason reason,
            CapturedText stdout,
            CapturedText stderr,
            string? detail)
        {
            var lease = kernel.Lease
                        ?? throw new InvalidOperationException("The Session kernel has no lease.");
            var brokered = kernel.Brokered
                           ?? throw new InvalidOperationException("The Session kernel has no process.");
            return _owner._executionBroker.RecordReceipt(new ExecutionReceipt
            {
                LeaseId = lease.Id,
                ProfileId = lease.Profile.Id,
                Operation = "execute_code_cell",
                Backend = brokered.Backend,
                RequiredCapabilities = ExecutionCapability.ExecuteProcess,
                WorkingDirectory = kernel.Key.WorkingDirectory,
                Executable = kernel.Executable,
                StartedAt = startedAt,
                CompletedAt = completedAt,
                ExitCode = exitCode,
                Reason = reason,
                OutputBytes = Encoding.UTF8.GetByteCount(stdout.Text)
                              + Encoding.UTF8.GetByteCount(stderr.Text),
                OutputLimitBytes = brokered.OutputLimitBytes,
                MemoryLimitBytes = lease.Profile.Quota.MaxMemoryBytes,
                CpuLimit = lease.Profile.Quota.MaxCpuTime,
                ProcessLimit = lease.Profile.Quota.MaxProcessCount,
                NetworkAllowed = lease.Profile.Capabilities.HasFlag(ExecutionCapability.Network),
                GrantId = lease.GrantId,
                ApprovalRequestId = lease.ApprovalRequestId,
                Detail = detail,
            });
        }

        private static bool TryOpenKernelResponse(
            SandboxLease lease,
            string path,
            out SafePathOperationGuard guard)
        {
            guard = null!;
            try
            {
                var opened = SafePathOperationGuard.TryOpenExistingFile(
                    lease,
                    path,
                    FileAccess.Read);
                if (opened is null)
                {
                    return false;
                }

                guard = opened;
                return true;
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        private static async Task<KernelResponse> ReadKernelResponseAsync(
            SafePathOperationGuard guard,
            string expectedId,
            CancellationToken cancellationToken)
        {
            if (guard.Length is <= 0 or > MaximumKernelResponseBytes)
            {
                throw new InvalidOperationException("The Session kernel returned an invalid response size.");
            }

            using var reader = new StreamReader(
                guard.Stream,
                Encoding.UTF8,
                detectEncodingFromByteOrderMarks: false,
                16 * 1024,
                leaveOpen: true);
            var text = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            var payload = JsonNode.Parse(text) as JsonObject
                          ?? throw new JsonException("The Session kernel response is not a JSON object.");
            var id = JsonString(payload, "id");
            if (!string.Equals(id, expectedId, StringComparison.Ordinal))
            {
                throw new JsonException("The Session kernel response belongs to another cell.");
            }

            var status = JsonString(payload, "status");
            if (status is not ("ok" or "error" or "exit"))
            {
                throw new JsonException("The Session kernel returned an unknown status.");
            }

            return new KernelResponse(
                status,
                JsonInt(payload, "exit_code"),
                JsonString(payload, "stdout"),
                JsonLong(payload, "stdout_total"),
                JsonBool(payload, "stdout_truncated"),
                JsonString(payload, "stderr"),
                JsonLong(payload, "stderr_total"),
                JsonBool(payload, "stderr_truncated"),
                JsonString(payload, "traceback"),
                JsonInt(payload, "execution_count"));
        }

        private static async Task ReadRawOutputAsync(
            StreamReader reader,
            KernelOutputCollector collector,
            BrokeredProcess brokered,
            CancellationToken cancellationToken)
        {
            var buffer = new char[4_096];
            try
            {
                while (true)
                {
                    var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken)
                        .ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    brokered.AccountOutput(Encoding.UTF8.GetByteCount(buffer.AsSpan(0, read)));
                    collector.Append(buffer.AsSpan(0, read));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception exception) when (
                exception is IOException or ObjectDisposedException or InvalidOperationException)
            {
            }
        }

        private async Task ReapLoopAsync()
        {
            var interval = TimeSpan.FromSeconds(Math.Clamp(_idleTimeout.TotalSeconds / 4, 15, 60));
            using var timer = new PeriodicTimer(interval);
            while (await timer.WaitForNextTickAsync(_lifetime.Token).ConfigureAwait(false))
            {
                List<SessionKernel> retired = [];
                lock (_gate)
                {
                    var now = DateTimeOffset.UtcNow;
                    foreach (var pair in _kernels.ToArray())
                    {
                        if (pair.Value.ReferenceCount != 0
                            || pair.Value.Brokered is not { } brokered
                            || !brokered.HasExited && now - pair.Value.LastUsed < _idleTimeout)
                        {
                            continue;
                        }

                        _kernels.Remove(pair.Key);
                        retired.Add(pair.Value);
                    }
                }

                await DisposeKernelsAsync(retired).ConfigureAwait(false);
            }
        }

        private bool IsCurrent(KernelKey key, SessionKernel kernel)
        {
            lock (_gate)
            {
                return !_disposed
                       && _kernels.TryGetValue(key, out var current)
                       && ReferenceEquals(current, kernel);
            }
        }

        private void ReleaseReference(SessionKernel kernel)
        {
            lock (_gate)
            {
                kernel.ReferenceCount = Math.Max(0, kernel.ReferenceCount - 1);
                kernel.LastUsed = DateTimeOffset.UtcNow;
            }
        }

        private async Task RetireAsync(SessionKernel kernel)
        {
            lock (_gate)
            {
                foreach (var key in _kernels
                             .Where(pair => ReferenceEquals(pair.Value, kernel))
                             .Select(pair => pair.Key)
                             .ToArray())
                {
                    _kernels.Remove(key);
                }
            }

            await kernel.DisposeAsync().ConfigureAwait(false);
        }

        private static async Task DisposeKernelsAsync(IEnumerable<SessionKernel> kernels)
        {
            foreach (var kernel in kernels.Distinct())
            {
                await kernel.DisposeAsync().ConfigureAwait(false);
            }
        }

        private static string JoinOutput(string first, string second)
        {
            if (string.IsNullOrEmpty(first))
            {
                return second;
            }
            if (string.IsNullOrEmpty(second))
            {
                return first;
            }
            return first + (first.EndsWith('\n') ? string.Empty : "\n") + second;
        }

        private static string JsonString(JsonObject payload, string name) =>
            payload[name] is JsonValue value && value.TryGetValue<string>(out var text)
                ? text
                : string.Empty;

        private static int JsonInt(JsonObject payload, string name) =>
            payload[name] is JsonValue value && value.TryGetValue<int>(out var number)
                ? number
                : 0;

        private static long JsonLong(JsonObject payload, string name) =>
            payload[name] is JsonValue value && value.TryGetValue<long>(out var number)
                ? Math.Max(0, number)
                : 0;

        private static bool JsonBool(JsonObject payload, string name) =>
            payload[name] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

        private sealed record AcquireResult(
            SessionKernel? Kernel,
            IReadOnlyList<SessionKernel> Retired,
            bool StateReset);

        private sealed record KernelKey(
            string SessionId,
            string WorkingDirectory,
            string SandboxRoot,
            string ProfileId,
            string PythonIdentity);

        private sealed class SessionKernel : IAsyncDisposable
        {
            private int _disposed;

            public SessionKernel(KernelKey key)
            {
                Key = key;
            }

            public KernelKey Key { get; }
            public string Id { get; } = $"pyk_{Guid.NewGuid():N}";
            public SemaphoreSlim CellGate { get; } = new(1, 1);
            public CancellationTokenSource Lifetime { get; } = new();
            public KernelOutputCollector Stdout { get; } =
                new(MaximumSpilledStdoutCharacters);
            public KernelOutputCollector Stderr { get; } =
                new(MaximumKernelRawStderrCharacters);
            public SandboxLease? Lease { get; private set; }
            public BrokeredProcess? Brokered { get; private set; }
            public string ResponseDirectory { get; private set; } = string.Empty;
            public string Executable { get; private set; } = string.Empty;
            public Task? StdoutReader { get; private set; }
            public Task? StderrReader { get; private set; }
            public DateTimeOffset LastUsed { get; set; } = DateTimeOffset.UtcNow;
            public int ReferenceCount { get; set; }
            public int ExecutionCount { get; set; }

            public void Attach(
                SandboxLease lease,
                BrokeredProcess brokered,
                string responseDirectory,
                string executable,
                Task stdoutReader,
                Task stderrReader)
            {
                Lease = lease;
                Brokered = brokered;
                ResponseDirectory = responseDirectory;
                Executable = executable;
                StdoutReader = stdoutReader;
                StderrReader = stderrReader;
            }

            public async ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                Lifetime.Cancel();
                if (Brokered is not null)
                {
                    Brokered.Kill();
                    try
                    {
                        await Brokered.DisposeAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }

                foreach (var reader in new[] { StdoutReader, StderrReader })
                {
                    if (reader is null)
                    {
                        continue;
                    }
                    try
                    {
                        await reader.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }

                if (Lease is not null)
                {
                    try
                    {
                        await Lease.DisposeAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }
                Lifetime.Dispose();
            }
        }

        private sealed class KernelOutputCollector(int maximumCharacters)
        {
            private readonly object _gate = new();
            private readonly int _headLimit = maximumCharacters * 2 / 5;
            private readonly int _tailLimit = maximumCharacters - maximumCharacters * 2 / 5;
            private readonly StringBuilder _head = new(Math.Min(maximumCharacters * 2 / 5, 64 * 1024));
            private readonly StringBuilder _tail = new(Math.Min(
                maximumCharacters - maximumCharacters * 2 / 5,
                64 * 1024));
            private bool _active;
            private long _total;

            public void Begin()
            {
                lock (_gate)
                {
                    _head.Clear();
                    _tail.Clear();
                    _total = 0;
                    _active = true;
                }
            }

            public void Append(ReadOnlySpan<char> value)
            {
                lock (_gate)
                {
                    if (!_active)
                    {
                        return;
                    }

                    _total += value.Length;
                    var offset = 0;
                    if (_head.Length < _headLimit)
                    {
                        var take = Math.Min(_headLimit - _head.Length, value.Length);
                        _head.Append(value[..take]);
                        offset = take;
                    }
                    if (offset < value.Length)
                    {
                        _tail.Append(value[offset..]);
                        if (_tail.Length > _tailLimit)
                        {
                            _tail.Remove(0, _tail.Length - _tailLimit);
                        }
                    }
                }
            }

            public RawCapture EndAndSnapshot()
            {
                lock (_gate)
                {
                    _active = false;
                    var retained = _head.ToString() + _tail;
                    return new RawCapture(retained, _total, _total > retained.Length);
                }
            }
        }

        private sealed record RawCapture(string Text, long TotalCharacters, bool Truncated);

        private sealed record KernelResponse(
            string Status,
            int ExitCode,
            string Stdout,
            long StdoutTotal,
            bool StdoutTruncated,
            string Stderr,
            long StderrTotal,
            bool StderrTruncated,
            string Traceback,
            int ExecutionCount);
    }

    private sealed record KernelCellResult(
        string Status,
        int ExitCode,
        CapturedText Stdout,
        CapturedText Stderr,
        string? Error,
        int ExecutionCount,
        string KernelId,
        bool Reused,
        bool StateReset,
        bool StateLost,
        bool KernelEnded,
        ExecutionReceipt Receipt);
}
