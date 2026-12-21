
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.Approvals;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Events;
using LLATIA.Agent.SafetyTwin;
using LLATIA.Agent.Sandbox;

namespace LLATIA.Agent.Tools;

public sealed class TerminalToolService : IAsyncDisposable
{
    private static readonly TimeSpan CapabilityGrantCleanupInterval = TimeSpan.FromSeconds(15);

    private readonly IApprovalPipeline _approvals;
    private readonly FileSafetyPolicy? _fileSafety;
    private readonly TerminalProcessManager _processes;
    private readonly Func<string, string, CancellationToken, ValueTask>? _persistWorkingDirectory;
    private readonly ConcurrentDictionary<CapabilityGrantKey, ExecutionCapabilityGrant>
        _capabilityGrants = new();
    private readonly CancellationTokenSource _grantCleanupCancellation = new();
    private readonly Task _grantCleanupTask;
    private readonly bool _ownsManager;
    private readonly bool _workspaceOnly;
    private readonly bool _supportsFullHost;
    private int _disposed;

    public TerminalToolService(
        IApprovalPipeline approvals,
        IAgentEventBus events,
        TerminalProcessManager? processes = null,
        TerminalProcessOptions? options = null,
        Func<string, string, CancellationToken, ValueTask>? persistWorkingDirectory = null,
        IExecutionBroker? executionBroker = null,
        FileSafetyPolicy? fileSafetyPolicy = null,
        bool workspaceOnly = false,
        bool supportsFullHost = false)
    {
        _approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
        ArgumentNullException.ThrowIfNull(events);
        _processes = processes ?? new TerminalProcessManager(
            events,
            options: options,
            executionBroker: executionBroker);
        _persistWorkingDirectory = persistWorkingDirectory;
        _fileSafety = fileSafetyPolicy;
        _ownsManager = processes is null;
        _workspaceOnly = workspaceOnly;
        _supportsFullHost = supportsFullHost;
        _grantCleanupTask = RunCapabilityGrantCleanupAsync(_grantCleanupCancellation.Token);
    }

    internal TerminalProcessManager Processes => _processes;

    public void Register(ToolRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.Register(new ToolEntry(
            "terminal",
            "terminal",
            _workspaceOnly && !_supportsFullHost ? WorkspaceTerminalSchema() : TerminalSchema(),
            HandleTerminalAsync,
            IsAsync: true,
            MaxResultSizeCharacters: _processes.ConfiguredForegroundOutputCharacters,
            Preflight: PreflightTerminalAsync,
            PreflightRelease: ReleaseTerminalPreflightAsync));
        if (_workspaceOnly && !_supportsFullHost) return;
        registry.Register(new ToolEntry(
            "process",
            "terminal",
            ProcessSchema(_supportsFullHost || _approvals.IsUnrestrictedFullAccess),
            HandleProcessAsync,
            IsAsync: true,
            MaxResultSizeCharacters: _processes.ConfiguredForegroundOutputCharacters));
        registry.Register(new ToolEntry(
            "close_terminal",
            "terminal",
            CloseTerminalSchema(),
            HandleCloseTerminalAsync,
            Check: static context => context.HasCredential("HERMES_DESKTOP"),
            IsAsync: true));
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _grantCleanupCancellation.Cancel();
        try
        {
            await _grantCleanupTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
        finally
        {
            _grantCleanupCancellation.Dispose();
        }

        foreach (var pair in _capabilityGrants)
        {
            if (_capabilityGrants.TryRemove(
                    new KeyValuePair<CapabilityGrantKey, ExecutionCapabilityGrant>(
                        pair.Key,
                        pair.Value)))
            {
                pair.Value.Revoke();
            }
        }

        if (_ownsManager)
        {
            await _processes.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async ValueTask<ToolResult> HandleTerminalAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var command = GetString(call.Arguments, "command");
        if (string.IsNullOrWhiteSpace(command))
        {
            if (call.Arguments["code"] is not null)
            {
                return Error(
                    "terminal received 'code', but it requires a shell command in 'command'. Use execute_code(code=...) for standalone Python, or retry as terminal(command=...).");
            }
            return Error("terminal: missing required field 'command'.");
        }

        if (GetBool(call.Arguments, "pty"))
        {
            return Error(
                "terminal: pty=true requires a ConPTY adapter, which is not available in the P2 Windows-first runtime.");
        }

        if (!TryResolveShell(call.Arguments, out var shell, out var shellError))
        {
            return Error(shellError!);
        }

        var background = GetBool(call.Arguments, "background");
        var notifyOnComplete = GetBool(call.Arguments, "notify")
                               || GetBool(call.Arguments, "notify_on_complete");
        if (!background && notifyOnComplete)
        {
            return Error(
                "terminal: notify only applies to background commands. Remove notify, or retry with background=true.");
        }
        if (call.Arguments["watch_patterns"] is not null)
        {
            return Error(
                "terminal: watch_patterns is not supported by this runtime. Use background=true with notify=true for completion, then poll the process output.");
        }
        var timeout = GetInt(
            call.Arguments,
            "timeout",
            _processes.ConfiguredDefaultTimeoutSeconds);
        if (timeout < 1)
        {
            return Error("terminal: timeout must be at least 1 second.");
        }

        if (!background && timeout > TerminalProcessManager.MaxForegroundTimeoutSeconds)
        {
            return Error(
                $"terminal: foreground timeout cannot exceed {TerminalProcessManager.MaxForegroundTimeoutSeconds} seconds; use background=true for long-lived commands.");
        }

        var requestedWorkdir = GetString(call.Arguments, "workdir");
        string workingDirectory;
        try
        {
            workingDirectory = ResolveWorkingDirectory(
                requestedWorkdir,
                context.WorkingDirectory);
        }
        catch (Exception exception) when (
            exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return Error($"terminal: invalid workdir: {SafeMessage(exception)}");
        }

        CleanupExpiredCapabilityGrants();
        ExecutionCapabilityGrant? capabilityGrant = null;
        try
        {
            if (!TryCreateCapabilityRequest(
                    call,
                    context,
                    workingDirectory,
                    background,
                    timeout,
                    out var capabilityRequest,
                    out var capabilityError))
            {
                return Error(capabilityError!);
            }
            if (_workspaceOnly && !IsFullHost(context) && (background || capabilityRequest is not null || timeout > 120))
                return Error("terminal: companion commands must be foreground, workspace-scoped, and limited to 120 seconds.");
            ExecutionLeaseRequest? leaseRequest = null;
            if (capabilityRequest is not null)
            {
                if (!_capabilityGrants.TryRemove(
                        CapabilityGrantKey.For(call, context),
                        out capabilityGrant))
                {
                    return Error(
                        "terminal: the required one-time execution capability was not approved or has expired.");
                }
                if (capabilityGrant.ExpiresAt <= DateTimeOffset.UtcNow)
                {
                    capabilityGrant.Revoke();
                    capabilityGrant = null;
                    return Error(
                        "terminal: the required one-time execution capability was not approved or has expired.");
                }
                leaseRequest = new ExecutionLeaseRequest(
                    capabilityRequest.SessionId,
                    capabilityRequest.ToolCallId,
                    capabilityRequest.ToolName,
                    capabilityRequest.WorkspaceRoot,
                    capabilityRequest.WorkingDirectory,
                    capabilityRequest.BaseProfileId,
                    capabilityRequest.Capabilities,
                    capabilityGrant,
                    capabilityRequest.MaximumLeaseLifetime);
            }

            if (background)
            {
                var process = await _processes.StartBackgroundAsync(
                    context.SessionId,
                    command,
                    workingDirectory,
                    notifyOnComplete,
                    cancellationToken,
                    context.ExecutionProfileId,
                    context.SandboxRoot,
                    leaseRequest,
                    shell);
                return Json(new JsonObject
                {
                    ["status"] = "running",
                    ["session_id"] = process.SessionId,
                    ["pid"] = process.ProcessId,
                    ["cwd"] = process.WorkingDirectory,
                    ["shell"] = TerminalBackendProbe.GetShellId(process.Shell),
                    ["note"] = "Use process(action='poll'|'log'|'wait'|'kill') with this session_id.",
                });
            }

            var result = await _processes.RunForegroundAsync(
                context.SessionId,
                command,
                context.WorkingDirectory,
                string.IsNullOrWhiteSpace(requestedWorkdir) ? null : workingDirectory,
                timeout,
                cancellationToken,
                defaultWorkingDirectoryIsAuthoritative: _persistWorkingDirectory is not null && !IsFullHost(context),
                executionProfileId: context.ExecutionProfileId,
                sandboxWorkspaceRoot: context.SandboxRoot,
                leaseRequest: leaseRequest,
                shell: shell);
            if (!result.TimedOut
                && _processes.PersistsForegroundState
                && _persistWorkingDirectory is not null
                && leaseRequest is null)
            {
                await _persistWorkingDirectory(
                    context.SessionId,
                    result.WorkingDirectory,
                    cancellationToken).ConfigureAwait(false);
            }

            var payload = new JsonObject
            {
                ["output"] = result.Output,
                ["exit_code"] = result.ExitCode,
                ["status"] = result.TimedOut ? "timeout" : "exited",
                ["timed_out"] = result.TimedOut,
                ["truncated"] = result.Truncated,
                ["total_characters"] = result.TotalCharacters,
                ["cwd"] = result.WorkingDirectory,
                ["shell"] = TerminalBackendProbe.GetShellId(shell),
                ["termination_reason"] = result.TerminationReason.ToString(),
            };
            if (result.TimedOut)
            {
                payload["error"] = $"Command timed out after {timeout} seconds";
            }
            if (DescribeExitCode(
                    result.ExitCode,
                    result.TimedOut,
                    result.TerminationReason) is { } exitMeaning)
            {
                payload["exit_code_meaning"] = exitMeaning;
            }
            if (BuildFailureHint(command, result.ExitCode, result.Output) is { } hint)
            {
                payload["hint"] = hint;
                if (result.ExitCode == 0)
                {
                    payload["possible_masked_failure"] = true;
                }
            }
            if (result.Truncated)
            {
                payload["truncation_note"] =
                    $"Output exceeded the capture window ({result.TotalCharacters:N0} characters; head and tail shown). Narrow the command, or redirect the complete output to a workspace file and inspect it with search_files/read_file instead of re-running the same broad command.";
            }

            var abnormalTermination = result.TerminationReason is not (
                ExecutionTerminationReason.Completed or ExecutionTerminationReason.Failed);
            return Json(payload, isError: result.TimedOut || abnormalTermination
                || (_workspaceOnly && (result.ExitCode != 0 || payload["possible_masked_failure"] is not null)));
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or IOException
                or InvalidOperationException
                or UnauthorizedAccessException)
        {
            return Error($"terminal: {SafeMessage(exception)}");
        }
        finally
        {
            capabilityGrant?.Revoke();
        }
    }

    private async ValueTask<ToolResult?> PreflightTerminalAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Error("terminal: the execution service is shutting down.");
        }

        var command = GetString(call.Arguments, "command");
        if (string.IsNullOrWhiteSpace(command)
            || GetBool(call.Arguments, "pty"))
        {
            return null;
        }

        if (!TryResolveShell(call.Arguments, out var shell, out var shellError))
        {
            return Error(shellError!);
        }

        var background = GetBool(call.Arguments, "background");
        var timeout = GetInt(
            call.Arguments,
            "timeout",
            _processes.ConfiguredDefaultTimeoutSeconds);
        if (timeout < 1
            || (!background && timeout > TerminalProcessManager.MaxForegroundTimeoutSeconds))
        {
            return null;
        }

        string workingDirectory;
        try
        {
            workingDirectory = ResolveWorkingDirectory(
                GetString(call.Arguments, "workdir"),
                context.WorkingDirectory);
        }
        catch (Exception exception) when (
            exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }

        CleanupExpiredCapabilityGrants();
        if (!TryCreateCapabilityRequest(
                call,
                context,
                workingDirectory,
                background,
                timeout,
                out var capabilityRequest,
                out var capabilityError))
        {
            return Error(capabilityError!);
        }
        if (_workspaceOnly && !IsFullHost(context) && (background || capabilityRequest is not null || timeout > 120))
            return Error("terminal: companion commands must be foreground, workspace-scoped, and limited to 120 seconds.");
        var grantKey = CapabilityGrantKey.For(call, context);
        if (_capabilityGrants.TryRemove(grantKey, out var priorGrant))
        {
            priorGrant.Revoke();
        }

        var approval = await _approvals.EvaluateCommandAsync(
            command,
            new CommandApprovalContext(
                context.SessionId,
                EnvironmentType: "local",
                HasHostAccess: _processes.ExecutionBroker.HasCapability(
                    context.SandboxRoot,
                    context.ExecutionProfileId,
                    ExecutionCapability.HostRead | ExecutionCapability.HostWrite),
                IsCron: context.IsCron,
                ToolCallId: call.Id,
                CapabilityRequest: capabilityRequest,
                RequireExplicitApproval: _workspaceOnly && !IsFullHost(context),
                WorkingDirectory: _workspaceOnly ? workingDirectory : null,
                WorkspaceRoot: _workspaceOnly ? context.SandboxRoot : null),
            cancellationToken);
        if (Volatile.Read(ref _disposed) != 0)
        {
            approval.CapabilityGrant?.Revoke();
            return Error("terminal: the execution service is shutting down.");
        }
        if (!approval.Approved)
        {
            return Error(approval.Message ?? approval.DenyReason ?? "Command was not approved.");
        }
        var protectedResult = await RequireTerminalSafetyApprovalAsync(
            command,
            workingDirectory,
            shell,
            approval,
            call,
            context,
            cancellationToken).ConfigureAwait(false);
        if (protectedResult is not null)
        {
            approval.CapabilityGrant?.Revoke();
            return protectedResult;
        }
        if (capabilityRequest is not null)
        {
            if (approval.CapabilityGrant is null)
            {
                return Error("Command approval did not issue the required one-time execution grant.");
            }
            _capabilityGrants.AddOrUpdate(
                grantKey,
                approval.CapabilityGrant,
                (_, prior) =>
                {
                    prior.Revoke();
                    return approval.CapabilityGrant;
                });
            if (Volatile.Read(ref _disposed) != 0)
            {
                _capabilityGrants.TryRemove(
                    new KeyValuePair<CapabilityGrantKey, ExecutionCapabilityGrant>(
                        grantKey,
                        approval.CapabilityGrant));
                approval.CapabilityGrant.Revoke();
                return Error("terminal: the execution service is shutting down.");
            }
        }
        return null;
    }

    private async ValueTask<ToolResult?> RequireTerminalSafetyApprovalAsync(
        string command,
        string workingDirectory,
        TerminalShell shell,
        ApprovalDecision commandApproval,
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (_fileSafety is null || !_fileSafety.ProtectedInstructionFilesEnabled)
        {
            return null;
        }

        if (commandApproval is
            {
                Approved: true,
                Outcome: ApprovalOutcome.Once,
                RequestId: not null and not "",
            })
        {
            return null;
        }

        var targets = TerminalProtectedInstructionPolicy.FindProtectedWrites(
            command,
            workingDirectory,
            _fileSafety);
        if (targets.Count == 0)
        {
            if (TerminalReadOnlyCommandPolicy.IsStrictlyReadOnly(command, shell)) return null;
            var protectedReference = TerminalProtectedInstructionPolicy.MentionsProtectedInstruction(command, workingDirectory, _fileSafety);
            if (!protectedReference && commandApproval.Approved
                && (commandApproval.ApprovalKey?.StartsWith("terminal:workspace:", StringComparison.Ordinal) == true
                    || (commandApproval.RequestId is not null && commandApproval.Outcome is ApprovalOutcome.Session or ApprovalOutcome.Always)))
                return null;
            return await RequireUnverifiedTerminalApprovalAsync(command, call, context, protectedReference,
                cancellationToken).ConfigureAwait(false);
        }

        var canonicalTargets = targets
            .Select(target => target.ResolvedPath)
            .Distinct(OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        ApprovalDecision decision;
        try
        {
            decision = await _approvals.RequestAsync(
                new ApprovalRequest(
                    context.SessionId,
                    "protected instruction terminal write:" + string.Join(
                        '|',
                        canonicalTargets.Select(path => OperatingSystem.IsWindows()
                            ? path.Replace('\\', '/').ToLowerInvariant()
                            : path.Replace('\\', '/'))),
                    "Run a terminal command that can modify protected Agent instruction file(s). These files can steer future Agent behavior and require approval for this operation every time.",
                    string.Join(Environment.NewLine, canonicalTargets),
                    IsCron: context.IsCron,
                    AllowPermanent: false,
                    ToolName: call.Name,
                    ToolCallId: call.Id,
                    ForceOnce: true,
                    OneOperationOnly: true,
                    RequiresHumanConfirmation: true),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return Error(
                "terminal: protected instruction write was blocked because the approval service was unavailable.");
        }

        return decision.Approved
            ? null
            : Error(decision.Message
                    ?? decision.DenyReason
                    ?? "Terminal write to a protected instruction file was denied.");
    }

    private async ValueTask<ToolResult?> RequireUnverifiedTerminalApprovalAsync(
        string command,
        ToolCall call,
        ToolExecutionContext context,
        bool protectedReference,
        CancellationToken cancellationToken)
    {
        ApprovalDecision decision;
        try
        {
            decision = await _approvals.RequestAsync(
                new ApprovalRequest(
                    context.SessionId,
                    protectedReference ? "terminal command with unverified effects" : "terminal command with unverified effects:" + context.SandboxRoot,
                    protectedReference
                        ? "An opaque command references protected instruction files and requires explicit approval for this operation."
                        : "Run commands with effects in the authorized execution workspace. This consent can apply to the current session.",
                    command,
                    IsCron: context.IsCron,
                    AllowPermanent: false,
                    ToolName: call.Name,
                    ToolCallId: call.Id,
                    ForceOnce: protectedReference,
                    OneOperationOnly: protectedReference,
                    RequiresHumanConfirmation: protectedReference),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return Error(
                "terminal: command was blocked because mandatory effect approval was unavailable.");
        }

        return decision.Approved
            ? null
            : Error(decision.Message
                    ?? decision.DenyReason
                    ?? "Terminal command was denied because its effects could not be proven read-only.");
    }

    private void CleanupExpiredCapabilityGrants()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var pair in _capabilityGrants)
        {
            if (pair.Value.ExpiresAt > now
                || !_capabilityGrants.TryRemove(
                    new KeyValuePair<CapabilityGrantKey, ExecutionCapabilityGrant>(
                        pair.Key,
                        pair.Value)))
            {
                continue;
            }

            pair.Value.Revoke();
        }
    }

    private ValueTask ReleaseTerminalPreflightAsync(
        ToolCall call,
        ToolExecutionContext context)
    {
        if (_capabilityGrants.TryRemove(
                CapabilityGrantKey.For(call, context),
                out var grant))
        {
            grant.Revoke();
        }

        return ValueTask.CompletedTask;
    }

    private async Task RunCapabilityGrantCleanupAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(CapabilityGrantCleanupInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                CleanupExpiredCapabilityGrants();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async ValueTask<ToolResult> HandleProcessAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var action = GetString(call.Arguments, "action").ToLowerInvariant();
        if (action == "list")
        {
            var processes = new JsonArray();
            foreach (var process in _processes.List(context.SessionId))
            {
                processes.Add(ProcessJson(process));
            }

            return Json(new JsonObject { ["processes"] = processes });
        }

        if (action is not ("poll" or "log" or "wait" or "kill" or "close" or "write" or "submit"))
        {
            return Error(
                "process: unknown action. Use list, poll, log, wait, kill, or close.");
        }

        var processId = GetString(call.Arguments, "session_id");
        if (string.IsNullOrWhiteSpace(processId))
        {
            return Error($"process: session_id is required for {action}.");
        }

        switch (action)
        {
            case "write":
            case "submit":
            {
                if (!IsFullHost(context))
                    return Error("process: write and submit are unsupported in scoped mode because background-process stdin bypasses terminal safety preflight. Select Full Access or start a new terminal command.");
                var approval = await _approvals.RequestAsync(new ApprovalRequest(context.SessionId,
                    "process.stdin:" + processId, "Send input to an owned background process", processId,
                    IsCron: context.IsCron, ToolName: call.Name, ToolCallId: call.Id), cancellationToken);
                if (!approval.Approved) return Error(approval.Message ?? "Process input was denied.");
                SafetyTwinRuntime.AuthorizeProcess("background stdin", unrestricted: true);
                var written = await _processes.WriteAsync(context.SessionId, processId,
                    GetString(call.Arguments, "data"), action == "submit", cancellationToken);
                if (written is null) return NotFound(processId);
                SafetyTwinRuntime.CommitProcess("background stdin");
                return Json(OperationJson(written));
            }
            case "poll":
            {
                var process = _processes.Poll(context.SessionId, processId);
                return process is null
                    ? NotFound(processId)
                    : Json(ProcessJson(process));
            }

            case "log":
            {
                var log = _processes.ReadLog(
                    context.SessionId,
                    processId,
                    Math.Max(0, GetInt(call.Arguments, "offset", 0)),
                    Math.Clamp(GetInt(call.Arguments, "limit", 200), 1, 2_000));
                return log is null
                    ? NotFound(processId)
                    : Json(new JsonObject
                    {
                        ["session_id"] = log.Process.SessionId,
                        ["status"] = log.Process.Status,
                        ["output"] = log.Output,
                        ["total_lines"] = log.TotalLines,
                        ["showing"] = $"{log.Showing} lines",
                    });
            }

            case "wait":
            {
                var wait = await _processes.WaitAsync(
                    context.SessionId,
                    processId,
                    GetInt(
                        call.Arguments,
                        "timeout",
                        _processes.ConfiguredDefaultTimeoutSeconds),
                    cancellationToken);
                return wait is null
                    ? NotFound(processId)
                    : Json(new JsonObject
                    {
                        ["session_id"] = wait.Process.SessionId,
                        ["status"] = wait.TimedOut ? "timeout" : wait.Process.Status,
                        ["exit_code"] = wait.Process.ExitCode,
                        ["completion_reason"] = wait.Process.CompletionReason,
                        ["output"] = wait.Output,
                    });
            }

            case "kill":
            {
                var killed = await _processes.KillAsync(
                    context.SessionId,
                    processId,
                    cancellationToken);
                return killed is null
                    ? NotFound(processId)
                    : Json(OperationJson(killed));
            }

            case "close":
            {
                var closed = _processes.CloseInput(context.SessionId, processId);
                return closed is null
                    ? NotFound(processId)
                    : Json(OperationJson(closed));
            }
        }

        return Error("process: unreachable action.");
    }

    private async ValueTask<ToolResult> HandleCloseTerminalAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var processId = GetString(call.Arguments, "process_id");
        if (string.IsNullOrWhiteSpace(processId))
        {
            return Error("close_terminal: process_id is required.");
        }

        await _processes.CloseTerminalViewAsync(
            context.SessionId,
            processId,
            cancellationToken);
        return Json(new JsonObject
        {
            ["status"] = "ok",
            ["closed"] = processId,
            ["note"] = "Closed the read-only terminal view; the process was not killed.",
        });
    }

    private static JsonObject ProcessJson(ProcessSnapshot process) =>
        new()
        {
            ["session_id"] = process.SessionId,
            ["command"] = process.Command.Length <= 200
                ? process.Command
                : process.Command[..200],
            ["cwd"] = process.WorkingDirectory,
            ["shell"] = TerminalBackendProbe.GetShellId(process.Shell),
            ["pid"] = process.ProcessId,
            ["started_at"] = process.StartedAt.ToString("O"),
            ["status"] = process.Status,
            ["exit_code"] = process.ExitCode,
            ["completion_reason"] = process.CompletionReason,
            ["output_preview"] = process.OutputPreview,
            ["notify_on_complete"] = process.NotifyOnComplete,
        };

    private static JsonObject OperationJson(ProcessOperationResult operation) =>
        new()
        {
            ["status"] = operation.Status,
            ["session_id"] = operation.Process.SessionId,
            ["exit_code"] = operation.Process.ExitCode,
            ["completion_reason"] = operation.Process.CompletionReason,
            ["output"] = operation.Output,
            ["bytes_written"] = operation.CharactersWritten,
        };

    private static string ResolveWorkingDirectory(string requested, string fallback)
    {
        var value = string.IsNullOrWhiteSpace(requested) ? fallback : requested;
        var full = Path.IsPathRooted(value)
            ? Path.GetFullPath(value)
            : Path.GetFullPath(value, fallback);
        if (!Directory.Exists(full))
        {
            throw new DirectoryNotFoundException($"Directory does not exist: {full}");
        }

        return full;
    }

    private static ToolResult Json(JsonObject payload, bool isError = false) =>
        new(payload.ToJsonString(new JsonSerializerOptions { WriteIndented = false }), isError);

    private static ToolResult Error(string message) =>
        Json(
            new JsonObject
            {
                ["error"] = LLATIA.Trust.SecretRedactor.Redact(message),
            },
            isError: true);

    private static ToolResult NotFound(string processId) =>
        Error($"No process with ID {processId} exists in this session.");

    private static string GetString(JsonObject arguments, string name) =>
        arguments[name] is JsonValue value && value.TryGetValue<string>(out var result)
            ? result ?? string.Empty
            : arguments[name]?.ToJsonString().Trim('"') ?? string.Empty;

    private static bool TryResolveShell(
        JsonObject arguments,
        out TerminalShell shell,
        out string? error)
    {
        var requested = GetString(arguments, "shell");
        if (!TerminalBackendProbe.TryParseShell(requested, out shell))
        {
            error = "terminal: shell must be 'powershell' or 'bash'.";
            return false;
        }

        var capability = TerminalBackendProbe.ProbeLocalShell(shell);
        if (!capability.IsReady)
        {
            error = $"terminal: {capability.Detail}";
            return false;
        }

        error = null;
        return true;
    }

    private static bool GetBool(JsonObject arguments, string name) =>
        arguments[name] is JsonValue value && value.TryGetValue<bool>(out var result) && result;

    private static int GetInt(JsonObject arguments, string name, int fallback)
    {
        if (arguments[name] is JsonValue value)
        {
            if (value.TryGetValue<int>(out var number))
            {
                return number;
            }

            if (value.TryGetValue<long>(out var longNumber)
                && longNumber is >= int.MinValue and <= int.MaxValue)
            {
                return (int)longNumber;
            }
        }

        return fallback;
    }

    private static string SafeMessage(Exception exception) =>
        LLATIA.Trust.SecretRedactor.Redact(
            string.IsNullOrWhiteSpace(exception.Message)
            ? exception.GetType().Name
            : exception.Message.Replace('\r', ' ').Replace('\n', ' '));

    private bool IsFullHost(ToolExecutionContext context) => _approvals.IsUnrestrictedFullAccess && !context.IsCron
        && context.ExecutionProfileId == ExecutionProfile.WorkspaceWriteProfileId;

    private bool TryCreateCapabilityRequest(
        ToolCall call,
        ToolExecutionContext context,
        string workingDirectory,
        bool background,
        int timeoutSeconds,
        out ExecutionCapabilityRequest? request,
        out string? error)
    {
        request = null;
        error = null;
        var capabilities = ExecutionCapability.None;
        if (call.Arguments["capabilities"] is { } node)
        {
            if (node is not JsonArray array)
            {
                error = "terminal: capabilities must be an array.";
                return false;
            }
            foreach (var item in array)
            {
                if (item is not JsonValue value
                    || !value.TryGetValue<string>(out var name)
                    || string.IsNullOrWhiteSpace(name))
                {
                    error = "terminal: every capability must be a non-empty string.";
                    return false;
                }
                capabilities |= name.Trim().ToLowerInvariant() switch
                {
                    "network" => ExecutionCapability.Network,
                    "host_read" => ExecutionCapability.HostRead,
                    "host_write" => ExecutionCapability.HostWrite,
                    _ => ExecutionCapability.None,
                };
                if (name.Trim().ToLowerInvariant() is not (
                        "network" or "host_read" or "host_write"))
                {
                    error = $"terminal: unsupported capability '{name}'.";
                    return false;
                }
            }
        }

        var fullHost = IsFullHost(context);
        if (fullHost)
            capabilities |= ExecutionCapability.Network | ExecutionCapability.HostRead | ExecutionCapability.HostWrite;

        var workspaceRoot = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(context.SandboxRoot));
        var targetWorkingDirectory = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(workingDirectory));
        var outsideWorkspace = !IsWithin(targetWorkingDirectory, workspaceRoot);
        if (outsideWorkspace)
        {
            capabilities |= ExecutionCapability.HostRead;
        }
        else if (!fullHost && (capabilities & (ExecutionCapability.HostRead | ExecutionCapability.HostWrite)) != 0)
        {
            error = "terminal: host_read/host_write requires a workdir outside the workspace.";
            return false;
        }
        if (capabilities.HasFlag(ExecutionCapability.HostWrite))
        {
            capabilities |= ExecutionCapability.HostRead;
        }
        if (capabilities == ExecutionCapability.None)
        {
            return true;
        }

        var lifetime = background
            ? TimeSpan.FromHours(24)
            : TimeSpan.FromSeconds(timeoutSeconds);
        request = new ExecutionCapabilityRequest(
            context.SessionId,
            call.Id,
            "terminal",
            workspaceRoot,
            targetWorkingDirectory,
            capabilities,
            context.ExecutionProfileId,
            lifetime);
        return true;
    }

    private static bool IsWithin(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathFullyQualified(relative)
               && !string.Equals(relative, "..", StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    private readonly record struct CapabilityGrantKey(
        string SessionId,
        string ToolCallId,
        string? TurnId,
        int Iteration)
    {
        public static CapabilityGrantKey For(ToolCall call, ToolExecutionContext context)
            => new(context.SessionId, call.Id, context.TurnId, context.Iteration);
    }

    private static string? DescribeExitCode(
        int exitCode,
        bool timedOut,
        ExecutionTerminationReason terminationReason)
    {
        if (timedOut)
        {
            return null;
        }

        var terminationMeaning = terminationReason switch
        {
            ExecutionTerminationReason.MemoryLimitExceeded =>
                "The execution sandbox stopped the process after its memory limit was exceeded.",
            ExecutionTerminationReason.CpuLimitExceeded =>
                "The execution sandbox stopped the process after its CPU-time limit was exceeded.",
            ExecutionTerminationReason.OutputLimitExceeded =>
                "The execution sandbox stopped the process after its output limit was exceeded.",
            ExecutionTerminationReason.ProcessLimitExceeded =>
                "The execution sandbox stopped the command after its process-count limit was exceeded.",
            ExecutionTerminationReason.LeaseExpired =>
                "The process outlived its approved execution lease and was stopped.",
            ExecutionTerminationReason.Cancelled =>
                "The process was cancelled before completion.",
            ExecutionTerminationReason.BrokerDisposed =>
                "The execution broker shut down before the process completed.",
            ExecutionTerminationReason.Killed =>
                "The process tree was explicitly terminated.",
            ExecutionTerminationReason.StartFailed =>
                "The execution broker could not start the process.",
            _ => null,
        };
        if (terminationMeaning is not null)
        {
            return terminationMeaning;
        }
        if (exitCode == 0)
        {
            return null;
        }

        var windowsStatus = unchecked((uint)exitCode);
        var windowsMeaning = windowsStatus switch
        {
            0xC0000005 => "The process crashed with a Windows access violation.",
            0xC0000017 => "The process could not allocate enough memory.",
            0xC000007B => "Windows rejected the executable image (often an architecture or DLL mismatch).",
            0xC0000135 => "A required Windows DLL was not found.",
            0xC0000409 => "The process terminated through Windows fail-fast/stack-buffer protection.",
            _ => null,
        };
        if (windowsMeaning is not null)
        {
            return windowsMeaning;
        }

        return exitCode switch
        {
            126 => "The shell found the command but could not execute it (permission or format problem).",
            127 => "The shell could not find the command.",
            137 => "Exit 137 usually means SIGKILL, commonly an out-of-memory kill or explicit kill -9.",
            139 => "Exit 139 usually means SIGSEGV; the native process crashed.",
            143 => "Exit 143 usually means SIGTERM; a timeout or shutdown requested termination.",
            _ when exitCode is < 0 and >= -64 =>
                $"The process was terminated by signal {-exitCode}.",
            _ => null,
        };
    }

    private static string? BuildFailureHint(string command, int exitCode, string output)
    {
        var probe = output.Length <= 4_096 ? output : output[..4_096];
        if (exitCode == 0)
        {
            return LooksLikeMaskedStatus(command) && ContainsStrongFailure(probe)
                ? "The command returned 0, but its pipe/fallback can mask an earlier build or test failure and the output contains a strong failure marker. Treat this run as inconclusive and rerun the underlying command without tail/head/cat or an '|| echo/true' fallback."
                : null;
        }

        if (probe.Contains("Unknown JSON field", StringComparison.OrdinalIgnoreCase))
        {
            return "The requested CLI JSON field is unsupported. List the command's available fields and retry with an exact supported name.";
        }
        if (probe.Contains("CONFLICT (", StringComparison.OrdinalIgnoreCase)
            || probe.Contains("Automatic merge failed", StringComparison.OrdinalIgnoreCase))
        {
            return "A merge conflict requires inspecting and resolving the conflicted files; repeating the same merge command will not make progress.";
        }
        if (probe.Contains("ModuleNotFoundError", StringComparison.OrdinalIgnoreCase)
            || probe.Contains("No module named", StringComparison.OrdinalIgnoreCase))
        {
            return "The active Python environment is missing a module. Verify the intended interpreter/virtual environment before installing into it.";
        }
        if (probe.Contains("CommandNotFoundException", StringComparison.OrdinalIgnoreCase)
            || probe.Contains("command not found", StringComparison.OrdinalIgnoreCase)
            || probe.Contains("is not recognized as an internal or external command", StringComparison.OrdinalIgnoreCase))
        {
            return "The command is unavailable in this shell. Check its installation/PATH and whether this call should use PowerShell or Git Bash.";
        }
        if (probe.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
            || probe.Contains("Access is denied", StringComparison.OrdinalIgnoreCase)
            || probe.Contains("UnauthorizedAccess", StringComparison.OrdinalIgnoreCase))
        {
            return "The operation was denied. Verify the target path and request only the specific approval/capability needed; do not retry unchanged.";
        }
        return null;
    }

    private static bool LooksLikeMaskedStatus(string command)
    {
        var normalized = command.ToLowerInvariant();
        return normalized.Contains("|| true", StringComparison.Ordinal)
               || normalized.Contains("|| echo", StringComparison.Ordinal)
               || normalized.Contains("| tail", StringComparison.Ordinal)
               || normalized.Contains("| head", StringComparison.Ordinal)
               || normalized.Contains("| cat", StringComparison.Ordinal)
               || normalized.Contains("| select-object", StringComparison.Ordinal);
    }

    private static bool ContainsStrongFailure(string output) =>
        output.Contains("build failed", StringComparison.OrdinalIgnoreCase)
        || output.Contains("compilation failed", StringComparison.OrdinalIgnoreCase)
        || output.Contains("test failed", StringComparison.OrdinalIgnoreCase)
        || output.Contains("tests failed", StringComparison.OrdinalIgnoreCase)
        || output.Contains("npm error", StringComparison.OrdinalIgnoreCase)
        || output.Contains("fatal error", StringComparison.OrdinalIgnoreCase)
        || output.Contains("error MSB", StringComparison.OrdinalIgnoreCase)
        || output.Contains("could not compile", StringComparison.OrdinalIgnoreCase);

    private static JsonObject TerminalSchema() =>
        new()
        {
            ["name"] = "terminal",
            ["description"] =
                "Execute a shell command with persistent per-session cwd/environment. PowerShell is the Windows default; choose bash for Git Bash/POSIX scripts. Use background=true with notify=true for bounded long tasks. Output is bounded automatically, so do not pipe builds/tests through tail/head. Local preview servers require the one-call network capability; the browser may then open their loopback URL.",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["command"] = StringProperty("Command to execute."),
                    ["shell"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("powershell", "bash"),
                        ["default"] = "powershell",
                        ["description"] = "Shell to use. On Windows, choose bash for Git Bash POSIX commands; PowerShell remains the default.",
                    },
                    ["background"] = BooleanProperty("Run as a tracked background process.", false),
                    ["timeout"] = new JsonObject
                    {
                        ["type"] = "integer",
                        ["minimum"] = 1,
                        ["description"] = "Foreground timeout in seconds (default 180, maximum 600).",
                    },
                    ["workdir"] = StringProperty("Working directory, absolute or relative to the conversation workspace."),
                    ["notify"] = BooleanProperty("With background=true, notify once when the process exits.", false),
                    ["capabilities"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["enum"] = new JsonArray("network", "host_read", "host_write"),
                        },
                        ["uniqueItems"] = true,
                        ["description"] =
                            "Optional one-call capabilities in scoped modes. Full Access grants local host and network capabilities automatically. Request network in scoped mode when starting a localhost development server.",
                    },
                },
                ["required"] = new JsonArray("command"),
            },
        };

    private static JsonObject WorkspaceTerminalSchema()
    {
        var schema = TerminalSchema();
        schema["description"] = "Run one foreground shell command inside the approved workspace after the player confirms it.";
        var properties = schema["parameters"]!["properties"]!.AsObject();
        properties.Remove("background");
        properties.Remove("notify");
        properties.Remove("capabilities");
        properties["timeout"]!["maximum"] = 120;
        properties["timeout"]!["description"] = "Foreground timeout in seconds (maximum 120).";
        return schema;
    }

    private static JsonObject ProcessSchema(bool supportsFullHost)
    {
        var schema = new JsonObject
        {
            ["name"] = "process",
            ["description"] =
                "Manage background processes started with terminal(background=true).",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["action"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray(
                            "list", "poll", "log", "wait", "kill", "close"),
                    },
                    ["session_id"] = StringProperty("Background process session id."),
                    ["timeout"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1 },
                    ["offset"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
                    ["limit"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1 },
                },
                ["required"] = new JsonArray("action"),
            },
        };
        if (supportsFullHost)
        {
            var properties = schema["parameters"]!["properties"]!.AsObject();
            var actions = properties["action"]!["enum"]!.AsArray();
            actions.Add("write");
            actions.Add("submit");
            properties["data"] = StringProperty("Text to send with write or submit, available in Full Access.");
        }
        return schema;
    }

    private static JsonObject CloseTerminalSchema() =>
        new()
        {
            ["name"] = "close_terminal",
            ["description"] =
                "Close a background process's read-only desktop terminal view without killing the process.",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["process_id"] = StringProperty("Background process session id."),
                },
                ["required"] = new JsonArray("process_id"),
            },
        };

    private static JsonObject StringProperty(string description) =>
        new() { ["type"] = "string", ["description"] = description };

    private static JsonObject BooleanProperty(string description, bool defaultValue) =>
        new()
        {
            ["type"] = "boolean",
            ["description"] = description,
            ["default"] = defaultValue,
        };
}
