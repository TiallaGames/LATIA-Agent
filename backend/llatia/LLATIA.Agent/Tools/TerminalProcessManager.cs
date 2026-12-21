
using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LLATIA.Agent.Events;
using LLATIA.Agent.Providers;
using LLATIA.Agent.Sandbox;

namespace LLATIA.Agent.Tools;

public sealed record TerminalProcessOptions
{
    public int DefaultTimeoutSeconds { get; init; } = TerminalProcessManager.DefaultTimeoutSeconds;

    public int ForegroundOutputCharacters { get; init; } = TerminalProcessManager.ForegroundOutputCharacters;

    public int BackgroundOutputCharacters { get; init; } = TerminalProcessManager.BackgroundOutputCharacters;

    public bool PersistentShell { get; init; } = true;

    public IReadOnlyList<string> EnvironmentPassthrough { get; init; } = Array.Empty<string>();
}

public sealed partial class TerminalProcessManager : IAsyncDisposable
{
    public const int DefaultTimeoutSeconds = 180;
    public const int MaxForegroundTimeoutSeconds = 600;
    public const int ForegroundOutputCharacters = 100_000;
    public const int BackgroundOutputCharacters = 200_000;

    internal static IReadOnlyList<string> PowerShellProfileIsolationArguments { get; } =
        Array.AsReadOnly(["-NoLogo", "-NoProfile", "-NonInteractive"]);

    internal static IReadOnlyList<string> BashProfileIsolationArguments { get; } =
        Array.AsReadOnly(["--noprofile", "--norc"]);
    public const int MaxTrackedProcesses = 64;
    public const int MaxCompletedProcesses = 64;
    public const int CompletedOutputCharacters = 32_000;
    public const long MaxCompletedOutputBytes = 4L * 1024 * 1024;
    public static readonly TimeSpan FinishedProcessTtl = TimeSpan.FromMinutes(30);

    private readonly IAgentEventBus _events;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<PersistentSessionKey, PersistentSession> _sessions =
        new();
    private readonly ConcurrentDictionary<string, TrackedProcess> _processes =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, BrokeredProcess> _foreground =
        new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _backgroundProcessSlots = new(
        MaxTrackedProcesses,
        MaxTrackedProcesses);
    private readonly object _pruneGate = new();
    private readonly IReadOnlyDictionary<string, string> _baselineEnvironment;
    private readonly TerminalProcessOptions _options;
    private readonly IExecutionBroker _executionBroker;
    private readonly bool _ownsExecutionBroker;
    private int _disposed;

    public TerminalProcessManager(
        IAgentEventBus events,
        TimeProvider? timeProvider = null,
        TerminalProcessOptions? options = null,
        IExecutionBroker? executionBroker = null)
    {
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _options = options ?? new TerminalProcessOptions();
        if (_options.DefaultTimeoutSeconds is < 1 or > MaxForegroundTimeoutSeconds)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Terminal timeout must be between 1 and 600 seconds.");
        }
        if (_options.ForegroundOutputCharacters < 1_000 || _options.BackgroundOutputCharacters < 1_000)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Terminal output budgets must be at least 1,000 characters.");
        }
        _baselineEnvironment = CaptureHostEnvironment(_options.EnvironmentPassthrough);
        _executionBroker = executionBroker ?? new DefaultExecutionBroker();
        _ownsExecutionBroker = executionBroker is null;
    }

    public int ConfiguredDefaultTimeoutSeconds => _options.DefaultTimeoutSeconds;

    public int ConfiguredForegroundOutputCharacters => _options.ForegroundOutputCharacters;

    public bool PersistsForegroundState => _options.PersistentShell;

    internal IExecutionBroker ExecutionBroker => _executionBroker;

    internal bool HasActiveForegroundProcess(string sessionId) =>
        _foreground.TryGetValue(sessionId, out var process) && !process.HasExited;

    public async ValueTask<ForegroundProcessResult> RunForegroundAsync(
        string sessionId,
        string command,
        string defaultWorkingDirectory,
        string? requestedWorkingDirectory,
        int timeoutSeconds,
        CancellationToken cancellationToken = default,
        Action<string>? outputReceived = null,
        bool defaultWorkingDirectoryIsAuthoritative = false,
        string? executionProfileId = null,
        string? sandboxWorkspaceRoot = null,
        ExecutionLeaseRequest? leaseRequest = null,
        TerminalShell? shell = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultWorkingDirectory);
        if (timeoutSeconds is < 1 or > MaxForegroundTimeoutSeconds)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timeoutSeconds),
                $"Foreground timeout must be between 1 and {MaxForegroundTimeoutSeconds} seconds.");
        }

        var selectedShell = shell ?? TerminalBackendProbe.DefaultLocalShell;
        var fullAccess = leaseRequest?.Grant.IsUnrestricted == true;
        var state = _options.PersistentShell
            ? _sessions.GetOrAdd(
                new PersistentSessionKey(sessionId, selectedShell, fullAccess),
                static _ => new PersistentSession())
            : new PersistentSession();
        var persistShellState = leaseRequest is null || fullAccess;
        await state.Gate.WaitAsync(cancellationToken);
        try
        {
            var cwd = ResolveWorkingDirectory(
                requestedWorkingDirectory
                    ?? (defaultWorkingDirectoryIsAuthoritative
                        ? defaultWorkingDirectory
                        : state.WorkingDirectory ?? defaultWorkingDirectory),
                defaultWorkingDirectory);
            var processId = $"term_{Guid.NewGuid():N}"[..17];
            var marker = $"__LLATIA_TERMINAL_STATE_{Guid.NewGuid():N}__";
            var launch = CreateForegroundStartInfo(
                command,
                cwd,
                state.EnvironmentDelta,
                marker,
                selectedShell);
            ApplyBaselineEnvironment(launch.StartInfo, selectedShell);
            await using var lease = leaseRequest is null
                ? _executionBroker.AcquireLease(
                    sandboxWorkspaceRoot ?? defaultWorkingDirectory,
                    executionProfileId)
                : _executionBroker.AcquireLease(leaseRequest);
            await using var brokered = await _executionBroker.StartProcessAsync(
                launch.StartInfo,
                lease,
                new ExecutionProcessOptions
                {
                    Timeout = TimeSpan.FromSeconds(timeoutSeconds),
                    MaxOutputBytes = Math.Max(1_024, _options.ForegroundOutputCharacters * 4L),
                    RequiredCapabilities = ExecutionCapability.ExecuteProcess
                                           | (leaseRequest?.ElevatedCapabilities
                                              ?? ExecutionCapability.None),
                },
                cancellationToken).ConfigureAwait(false);
            var process = brokered.Process;
            var capture = new HeadTailCapture(_options.ForegroundOutputCharacters);
            TerminalStateSnapshot? snapshot = null;

            _foreground[sessionId] = brokered;
            var stdout = ReadForegroundOutputAsync(
                brokered.StandardOutput,
                marker,
                capture,
                value => snapshot = value,
                outputReceived,
                brokered);
            var stderr = ReadCapturedOutputAsync(
                brokered.StandardError,
                capture,
                CancellationToken.None,
                outputReceived,
                brokered);

            if (launch.StandardInputScript is not null)
            {
                await brokered.StandardInput.WriteAsync(launch.StandardInputScript);
                await brokered.StandardInput.FlushAsync(cancellationToken);
                brokered.StandardInput.Close();
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                timeout.Token);
            var timedOut = false;
            try
            {
                await process.WaitForExitAsync(linked.Token);
            }
            catch (OperationCanceledException) when (
                timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                timedOut = true;
                brokered.Kill();
                await WaitAfterKillAsync(process);
            }
            catch (OperationCanceledException)
            {
                brokered.Kill();
                await WaitAfterKillAsync(process);
                throw;
            }
            finally
            {
                _foreground.TryRemove(sessionId, out _);
            }

            await Task.WhenAll(stdout, stderr);
            var receipt = await brokered.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
            timedOut |= receipt.Reason == ExecutionTerminationReason.TimedOut;
            var canPersistSnapshot = persistShellState
                                     && !timedOut
                                     && snapshot is not null
                                     && (lease.IsFullAccess && Directory.Exists(snapshot.WorkingDirectory) || IsPersistentWorkingDirectoryAllowed(
                                         snapshot.WorkingDirectory,
                                         sandboxWorkspaceRoot ?? defaultWorkingDirectory,
                                         executionProfileId));
            if (canPersistSnapshot)
            {
                state.WorkingDirectory = snapshot!.WorkingDirectory;
                state.EnvironmentDelta = BuildEnvironmentDelta(
                    snapshot!.Environment,
                    snapshot.BaselineEnvironment);
            }

            var output = StripAnsi(capture.Render());
            return new ForegroundProcessResult(
                processId,
                timedOut ? 124 : snapshot?.ExitCode ?? receipt.ExitCode ?? -1,
                output.TrimEnd(),
                timedOut,
                capture.WasTruncated,
                capture.TotalCharacters,
                canPersistSnapshot ? snapshot!.WorkingDirectory : cwd)
            {
                TerminationReason = receipt.Reason,
            };
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public async ValueTask<ProcessSnapshot> StartBackgroundAsync(
        string ownerSessionId,
        string command,
        string workingDirectory,
        bool notifyOnComplete,
        CancellationToken cancellationToken = default,
        string? executionProfileId = null,
        string? sandboxWorkspaceRoot = null,
        ExecutionLeaseRequest? leaseRequest = null,
        TerminalShell? shell = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerSessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        cancellationToken.ThrowIfCancellationRequested();
        PruneProcesses();
        if (!await _backgroundProcessSlots.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                $"At most {MaxTrackedProcesses} background processes may run at once.");
        }

        var slotTransferred = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var selectedShell = shell ?? TerminalBackendProbe.DefaultLocalShell;
            var cwd = ResolveWorkingDirectory(workingDirectory, workingDirectory);
            var id = $"proc_{Guid.NewGuid():N}"[..17];
            var startInfo = CreateBackgroundStartInfo(command, cwd, selectedShell);
            ApplyBaselineEnvironment(startInfo, selectedShell);
            var lease = leaseRequest is null
                ? _executionBroker.AcquireLease(
                    sandboxWorkspaceRoot ?? workingDirectory,
                    executionProfileId)
                : _executionBroker.AcquireLease(leaseRequest);
            BrokeredProcess brokered;
            try
            {
                brokered = await _executionBroker.StartProcessAsync(
                    startInfo,
                    lease,
                    new ExecutionProcessOptions
                    {
                        MaxOutputBytes = Math.Max(1_024, _options.BackgroundOutputCharacters * 4L),
                        RequiredCapabilities = ExecutionCapability.ExecuteProcess
                                               | (leaseRequest?.ElevatedCapabilities
                                                  ?? ExecutionCapability.None),
                    },
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                await lease.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            var tracked = new TrackedProcess(
                id,
                ownerSessionId,
                command,
                cwd,
                brokered,
                _timeProvider.GetUtcNow(),
                notifyOnComplete,
                _options.BackgroundOutputCharacters,
                selectedShell);
            if (!_processes.TryAdd(id, tracked))
            {
                try
                {
                    brokered.Kill();
                }
                catch
                {
                }
                await DisposeBrokeredProcessAndLeaseAsync(brokered).ConfigureAwait(false);
                throw new InvalidOperationException("Could not register the background process.");
            }

            tracked.ReaderTask = ReadBackgroundAsync(tracked);
            tracked.WatcherTask = WatchBackgroundAsync(tracked);
            slotTransferred = true;
            return tracked.Snapshot();
        }
        finally
        {
            if (!slotTransferred)
            {
                _backgroundProcessSlots.Release();
            }
        }
    }

    public IReadOnlyList<ProcessSnapshot> List(string ownerSessionId)
    {
        PruneProcesses();
        return _processes.Values
            .Where(process => string.Equals(
                process.OwnerSessionId,
                ownerSessionId,
                StringComparison.Ordinal))
            .OrderBy(process => process.StartedAt)
            .Select(process => process.Snapshot())
            .ToArray();
    }

    public ProcessSnapshot? Poll(string ownerSessionId, string processId) =>
        GetOwned(ownerSessionId, processId)?.Snapshot();

    public ProcessLogSnapshot? ReadLog(
        string ownerSessionId,
        string processId,
        int offset = 0,
        int limit = 200)
    {
        var process = GetOwned(ownerSessionId, processId);
        if (process is null)
        {
            return null;
        }

        var output = StripAnsi(process.Output.Snapshot());
        var lines = output.Split('\n');
        limit = Math.Clamp(limit, 1, 2_000);
        string[] selected;
        if (offset == 0)
        {
            selected = lines.Skip(Math.Max(0, lines.Length - limit)).ToArray();
        }
        else
        {
            selected = lines.Skip(Math.Max(0, offset)).Take(limit).ToArray();
        }

        return new ProcessLogSnapshot(
            process.Snapshot(),
            string.Join('\n', selected).TrimEnd(),
            lines.Length,
            selected.Length);
    }

    public async ValueTask<ProcessWaitResult?> WaitAsync(
        string ownerSessionId,
        string processId,
        int timeoutSeconds,
        CancellationToken cancellationToken = default)
    {
        var process = GetOwned(ownerSessionId, processId);
        if (process is null)
        {
            return null;
        }

        using var timeout = new CancellationTokenSource(
            TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, _options.DefaultTimeoutSeconds)));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            timeout.Token,
            cancellationToken);
        try
        {
            await process.Completion.Task.WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (
            timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return new ProcessWaitResult(
                process.Snapshot(),
                StripAnsi(process.Output.Tail(1_000)),
                TimedOut: true);
        }

        return new ProcessWaitResult(
            process.Snapshot(),
            StripAnsi(process.Output.Tail(2_000)),
            TimedOut: false);
    }

    public async ValueTask<ProcessOperationResult?> KillAsync(
        string ownerSessionId,
        string processId,
        CancellationToken cancellationToken = default)
    {
        var process = GetOwned(ownerSessionId, processId);
        if (process is null)
        {
            return null;
        }

        if (process.Exited || !process.TryGetBrokered(out var brokered))
        {
            return new ProcessOperationResult(
                "already_exited",
                process.Snapshot(),
                StripAnsi(process.Output.Tail(2_000)));
        }

        brokered.Kill();
        try
        {
            await brokered.Process.WaitForExitAsync(cancellationToken);
        }
        catch (InvalidOperationException)
        {
        }

        process.MarkExited(-15, "killed", _timeProvider.GetUtcNow());
        return new ProcessOperationResult(
            "killed",
            process.Snapshot(),
            StripAnsi(process.Output.Tail(2_000)));
    }

    public async ValueTask<ProcessOperationResult?> WriteAsync(
        string ownerSessionId,
        string processId,
        string data,
        bool appendNewLine,
        CancellationToken cancellationToken = default)
    {
        var process = GetOwned(ownerSessionId, processId);
        if (process is null)
        {
            return null;
        }

        if (process.Exited || !process.TryGetBrokered(out var brokered))
        {
            return new ProcessOperationResult("already_exited", process.Snapshot(), "");
        }

        var value = appendNewLine ? data + Environment.NewLine : data;
        await brokered.StandardInput.WriteAsync(value.AsMemory(), cancellationToken);
        await brokered.StandardInput.FlushAsync(cancellationToken);
        return new ProcessOperationResult("ok", process.Snapshot(), "", value.Length);
    }

    public ProcessOperationResult? CloseInput(string ownerSessionId, string processId)
    {
        var process = GetOwned(ownerSessionId, processId);
        if (process is null)
        {
            return null;
        }

        if (process.Exited || !process.TryGetBrokered(out var brokered))
        {
            return new ProcessOperationResult("already_exited", process.Snapshot(), "");
        }

        brokered.StandardInput.Close();
        return new ProcessOperationResult("ok", process.Snapshot(), "");
    }

    public ValueTask CloseTerminalViewAsync(
        string ownerSessionId,
        string processId,
        CancellationToken cancellationToken = default)
    {
        var process = GetOwned(ownerSessionId, processId);
        var sessionId = process?.OwnerSessionId ?? ownerSessionId;
        return _events.PublishAsync(
            new AgentEvent(
                AgentEventType.TerminalClose,
                sessionId,
                JsonSerializer.SerializeToElement(new { process_id = processId })),
            cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var process in _foreground.Values)
        {
            try
            {
                process.Kill();
            }
            catch
            {
            }
        }

        foreach (var process in _processes.Values.Where(process => !process.Exited))
        {
            try
            {
                if (process.TryGetBrokered(out var brokered))
                {
                    brokered.Kill();
                }
            }
            catch
            {
            }
        }

        var watchers = _processes.Values
            .SelectMany(process => new[] { process.ReaderTask, process.WatcherTask })
            .Where(task => task is not null)
            .Cast<Task>()
            .ToArray();
        if (watchers.Length > 0)
        {
            try
            {
                await Task.WhenAll(watchers).WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
            }
        }

        foreach (var process in _foreground.Values)
        {
            try
            {
                await process.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }

        foreach (var process in _processes.Values)
        {
            try
            {
                await process.ReleaseResourcesAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }

        foreach (var session in _sessions.Values)
        {
            try
            {
                session.Gate.Dispose();
            }
            catch
            {
            }
        }
        if (_ownsExecutionBroker)
        {
            try
            {
                await _executionBroker.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }

        _foreground.Clear();
        _processes.Clear();
        _sessions.Clear();
    }

    private async Task ReadForegroundOutputAsync(
        StreamReader reader,
        string marker,
        HeadTailCapture capture,
        Action<TerminalStateSnapshot> receiveSnapshot,
        Action<string>? outputReceived,
        BrokeredProcess brokered)
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            var chunk = line + Environment.NewLine;
            brokered.AccountOutput(chunk, Encoding.UTF8);
            if (TryParseStateMarker(line, marker, out var snapshot))
            {
                receiveSnapshot(snapshot);
                continue;
            }

            capture.Append(chunk);
            outputReceived?.Invoke(chunk);
        }
    }

    private static async Task ReadCapturedOutputAsync(
        StreamReader reader,
        HeadTailCapture capture,
        CancellationToken cancellationToken,
        Action<string>? outputReceived,
        BrokeredProcess brokered)
    {
        var buffer = new char[4096];
        while (true)
        {
            var count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (count == 0)
            {
                return;
            }

            var chunk = new string(buffer, 0, count);
            brokered.AccountOutput(chunk, Encoding.UTF8);
            capture.Append(chunk);
            outputReceived?.Invoke(chunk);
        }
    }

    private async Task ReadBackgroundAsync(TrackedProcess process)
    {
        if (!process.TryGetBrokered(out var brokered))
        {
            return;
        }

        var stdout = ReadBackgroundStreamAsync(process, brokered, brokered.StandardOutput);
        var stderr = ReadBackgroundStreamAsync(process, brokered, brokered.StandardError);
        await Task.WhenAll(stdout, stderr);
    }

    private async Task ReadBackgroundStreamAsync(
        TrackedProcess process,
        BrokeredProcess brokered,
        StreamReader reader)
    {
        var buffer = new char[4096];
        while (true)
        {
            var count = await reader.ReadAsync(buffer.AsMemory());
            if (count == 0)
            {
                return;
            }

            var chunk = new string(buffer, 0, count);
            brokered.AccountOutput(chunk, Encoding.UTF8);
            process.Output.Append(chunk);
            await PublishOutputAsync(process.Id, chunk, process.OwnerSessionId);
        }
    }

    private async Task WatchBackgroundAsync(TrackedProcess process)
    {
        try
        {
            if (!process.TryGetBrokered(out var brokered))
            {
                process.MarkExited(-1, "released", _timeProvider.GetUtcNow());
                return;
            }

            await brokered.Process.WaitForExitAsync();
            if (process.ReaderTask is not null)
            {
                await process.ReaderTask;
            }

            var receipt = await brokered.CompleteAsync(CancellationToken.None)
                .ConfigureAwait(false);
            var reason = receipt.Reason switch
            {
                ExecutionTerminationReason.Completed or ExecutionTerminationReason.Failed => "exited",
                ExecutionTerminationReason.OutputLimitExceeded => "output_limit_exceeded",
                ExecutionTerminationReason.CpuLimitExceeded => "cpu_limit_exceeded",
                ExecutionTerminationReason.MemoryLimitExceeded => "memory_limit_exceeded",
                ExecutionTerminationReason.LeaseExpired => "lease_expired",
                ExecutionTerminationReason.TimedOut => "timed_out",
                ExecutionTerminationReason.Cancelled => "cancelled",
                _ => receipt.Reason.ToString().ToLowerInvariant(),
            };
            process.MarkExited(receipt.ExitCode ?? -1, reason, _timeProvider.GetUtcNow());
        }
        catch (Exception) when (Volatile.Read(ref _disposed) != 0)
        {
            process.MarkExited(-15, "disposed", _timeProvider.GetUtcNow());
        }
        catch
        {
            process.MarkExited(-1, "watch_failed", _timeProvider.GetUtcNow());
        }
        finally
        {
            try
            {
                await process.ReleaseResourcesAsync().ConfigureAwait(false);
            }
            catch
            {
            }
            finally
            {
                process.SignalCompletion();
                try
                {
                    _backgroundProcessSlots.Release();
                }
                catch (ObjectDisposedException)
                {
                }
                PruneProcesses();
            }
        }
    }

    private async ValueTask PublishOutputAsync(
        string processId,
        string chunk,
        string? sessionId = null)
    {
        if (string.IsNullOrEmpty(chunk))
        {
            return;
        }

        try
        {
            await _events.PublishAsync(new AgentEvent(
                AgentEventType.AgentTerminalOutput,
                sessionId,
                JsonSerializer.SerializeToElement(new { process_id = processId, chunk })));
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private TrackedProcess? GetOwned(string ownerSessionId, string processId)
    {
        if (!_processes.TryGetValue(processId, out var process)
            || !string.Equals(
                process.OwnerSessionId,
                ownerSessionId,
                StringComparison.Ordinal))
        {
            return null;
        }

        return process;
    }

    private void PruneProcesses()
    {
        var removed = new List<TrackedProcess>();
        lock (_pruneGate)
        {
            var cutoff = _timeProvider.GetUtcNow() - FinishedProcessTtl;
            foreach (var pair in _processes)
            {
                if (pair.Value.Exited
                    && pair.Value.FinishedAt is { } finishedAt
                    && finishedAt < cutoff
                    && _processes.TryRemove(pair.Key, out var expired))
                {
                    removed.Add(expired);
                }
            }

            var completed = _processes
                .Where(pair => pair.Value.Exited)
                .OrderByDescending(pair => pair.Value.FinishedAt ?? pair.Value.StartedAt)
                .ToArray();
            var retainedCount = 0;
            long retainedBytes = 0;
            foreach (var pair in completed)
            {
                var recordBytes = pair.Value.RetainedBytes;
                if (retainedCount >= MaxCompletedProcesses
                    || retainedBytes + recordBytes > MaxCompletedOutputBytes)
                {
                    if (_processes.TryRemove(pair.Key, out var overflow))
                    {
                        removed.Add(overflow);
                    }
                    continue;
                }

                retainedCount++;
                retainedBytes += recordBytes;
            }
        }

        foreach (var process in removed)
        {
            _ = DisposeTrackedProcessAsync(process);
        }
    }

    private static async Task DisposeTrackedProcessAsync(TrackedProcess process)
    {
        try
        {
            await process.ReleaseResourcesAsync().ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static async ValueTask DisposeBrokeredProcessAndLeaseAsync(
        BrokeredProcess brokered)
    {
        try
        {
            await brokered.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
        }

        try
        {
            await brokered.Lease.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private ForegroundLaunch CreateForegroundStartInfo(
        string command,
        string cwd,
        IReadOnlyDictionary<string, string?> environmentDelta,
        string marker,
        TerminalShell shell) => shell switch
    {
        TerminalShell.PowerShell => CreatePowerShellForegroundStartInfo(
            command,
            cwd,
            environmentDelta,
            marker),
        TerminalShell.Bash => CreateBashForegroundStartInfo(
            command,
            cwd,
            environmentDelta,
            marker),
        _ => throw new ArgumentOutOfRangeException(nameof(shell), shell, null),
    };

    private static ForegroundLaunch CreatePowerShellForegroundStartInfo(
        string command,
        string cwd,
        IReadOnlyDictionary<string, string?> environmentDelta,
        string marker)
    {
        var script = new StringBuilder();
        AppendPowerShellUtf8Preamble(script);
        script.AppendLine("$ErrorActionPreference = 'Continue'");
        script.AppendLine("$ProgressPreference = 'SilentlyContinue'");
        script.Append("Set-Location -LiteralPath ").AppendLine(PowerShellLiteral(cwd));
        foreach (var pair in environmentDelta.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            script.Append("[Environment]::SetEnvironmentVariable(")
                .Append(PowerShellLiteral(pair.Key)).Append(", ")
                .Append(pair.Value is null ? "$null" : PowerShellLiteral(pair.Value))
                .AppendLine(", 'Process')");
        }

        script.AppendLine("$global:LASTEXITCODE = 0");
        script.AppendLine("$__llatiaSucceeded = $true");
        script.Append("$__llatiaCommand64 = ")
            .AppendLine(PowerShellLiteral(Convert.ToBase64String(Encoding.Unicode.GetBytes(command))));
        script.AppendLine("$__llatiaCommand = [Text.Encoding]::Unicode.GetString([Convert]::FromBase64String($__llatiaCommand64))");
        script.AppendLine("try {");
        script.AppendLine("  $__llatiaScript = [ScriptBlock]::Create($__llatiaCommand)");
        script.AppendLine("  & $__llatiaScript *>&1 | ForEach-Object { [Console]::Out.WriteLine([string]$_) }");
        script.AppendLine("  $__llatiaSucceeded = $?");
        script.AppendLine("} catch {");
        script.AppendLine("  [Console]::Error.WriteLine($_.Exception.Message)");
        script.AppendLine("  $__llatiaSucceeded = $false");
        script.AppendLine("}");
        script.AppendLine("$__llatiaCode = if ($LASTEXITCODE -is [int] -and $LASTEXITCODE -ne 0) { $LASTEXITCODE } elseif ($__llatiaSucceeded) { 0 } else { 1 }");
        script.AppendLine("$__llatiaCwd64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes((Get-Location).ProviderPath))");
        script.AppendLine("$__llatiaEnvironment = [System.Environment]::GetEnvironmentVariables()");
        script.AppendLine("$__llatiaPairs = @{}");
        script.AppendLine("foreach ($__llatiaKey in $__llatiaEnvironment.Keys) { $__llatiaPairs[[string]$__llatiaKey] = [string]$__llatiaEnvironment[$__llatiaKey] }");
        script.AppendLine("$__llatiaJson = ConvertTo-Json -Compress -InputObject $__llatiaPairs");
        script.AppendLine("$__llatiaEnv64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($__llatiaJson))");
        script.Append("[Console]::Out.WriteLine(")
            .Append(PowerShellLiteral(marker + "|"))
            .AppendLine(" + $__llatiaCode + '|' + $__llatiaCwd64 + '|' + $__llatiaEnv64)");

        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script.ToString()));
        var info = CreatePowerShellStartInfo(cwd, encoded, redirectInput: false);
        return new ForegroundLaunch(info, StandardInputScript: null);
    }

    private static ForegroundLaunch CreateBashForegroundStartInfo(
        string command,
        string cwd,
        IReadOnlyDictionary<string, string?> environmentDelta,
        string marker)
    {
        var script = new StringBuilder();
        script.AppendLine("set +e");
        script.Append("cd -- ").AppendLine(BashLiteral(cwd));
        AppendBashEnvironmentDelta(script, environmentDelta);
        script.AppendLine("__llatia_before_env64=$(env -0 | base64 | tr -d '\\r\\n')");
        script.AppendLine(command);
        script.AppendLine("__llatia_code=$?");
        script.AppendLine("__llatia_cwd=$(pwd -W 2>/dev/null || pwd)");
        script.AppendLine("__llatia_cwd64=$(printf '%s' \"$__llatia_cwd\" | base64 | tr -d '\\r\\n')");
        script.AppendLine("__llatia_after_env64=$(env -0 | base64 | tr -d '\\r\\n')");
        script.Append("printf '%s|%s|%s|%s|%s\\n' ")
            .Append(BashLiteral(marker))
            .AppendLine(" \"$__llatia_code\" \"$__llatia_cwd64\" \"$__llatia_before_env64\" \"$__llatia_after_env64\"");
        script.AppendLine("exit \"$__llatia_code\"");

        return new ForegroundLaunch(
            CreateBashStartInfo(cwd, script.ToString(), redirectInput: false),
            StandardInputScript: null);
    }

    private static ProcessStartInfo CreateBackgroundStartInfo(
        string command,
        string cwd,
        TerminalShell shell)
    {
        if (shell == TerminalShell.Bash)
        {
            return CreateBashStartInfo(cwd, command, redirectInput: true);
        }
        if (shell != TerminalShell.PowerShell)
        {
            throw new ArgumentOutOfRangeException(nameof(shell), shell, null);
        }

        var script = new StringBuilder();
        AppendPowerShellUtf8Preamble(script);
        script.AppendLine("$ProgressPreference = 'SilentlyContinue'");
        script.AppendLine("$global:LASTEXITCODE = 0");
        script.AppendLine("$__llatiaSucceeded = $true");
        script.Append("$__llatiaCommand64 = ")
            .AppendLine(PowerShellLiteral(Convert.ToBase64String(Encoding.Unicode.GetBytes(command))));
        script.AppendLine("$__llatiaCommand = [Text.Encoding]::Unicode.GetString([Convert]::FromBase64String($__llatiaCommand64))");
        script.AppendLine("try {");
        script.AppendLine("  $__llatiaScript = [ScriptBlock]::Create($__llatiaCommand)");
        script.AppendLine("  & $__llatiaScript *>&1 | ForEach-Object { [Console]::Out.WriteLine([string]$_) }");
        script.AppendLine("  $__llatiaSucceeded = $?");
        script.AppendLine("} catch {");
        script.AppendLine("  [Console]::Error.WriteLine($_.Exception.Message)");
        script.AppendLine("  $__llatiaSucceeded = $false");
        script.AppendLine("}");
        script.AppendLine("$__llatiaCode = if ($LASTEXITCODE -is [int] -and $LASTEXITCODE -ne 0) { $LASTEXITCODE } elseif ($__llatiaSucceeded) { 0 } else { 1 }");
        script.AppendLine("exit $__llatiaCode");
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script.ToString()));
        return CreatePowerShellStartInfo(cwd, encoded, redirectInput: true);
    }

    private static void AppendBashEnvironmentDelta(
        StringBuilder script,
        IReadOnlyDictionary<string, string?> environmentDelta)
    {
        foreach (var pair in environmentDelta.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!IsValidEnvironmentVariableName(pair.Key))
            {
                continue;
            }

            if (pair.Value is null)
            {
                script.Append("unset ").AppendLine(pair.Key);
            }
            else
            {
                script.Append("export ")
                    .Append(pair.Key)
                    .Append('=')
                    .AppendLine(BashLiteral(pair.Value));
            }
        }
    }

    private static void AppendPowerShellUtf8Preamble(StringBuilder script)
    {
        script.AppendLine("$__llatiaUtf8 = [Text.UTF8Encoding]::new($false)");
        script.AppendLine("[Console]::InputEncoding = $__llatiaUtf8");
        script.AppendLine("[Console]::OutputEncoding = $__llatiaUtf8");
        script.AppendLine("$OutputEncoding = $__llatiaUtf8");
    }

    private static ProcessStartInfo CreatePowerShellStartInfo(
        string cwd,
        string? encodedCommand,
        bool redirectInput)
    {
        var executable = TerminalBackendProbe.ResolveShellExecutable(TerminalShell.PowerShell)
            ?? throw new InvalidOperationException(
                TerminalBackendProbe.ProbeLocalShell(TerminalShell.PowerShell).Detail);
        var info = BaseStartInfo(
            executable,
            cwd,
            redirectInput);
        foreach (var argument in PowerShellProfileIsolationArguments)
        {
            info.ArgumentList.Add(argument);
        }
        info.ArgumentList.Add("-OutputFormat");
        info.ArgumentList.Add("Text");
        if (encodedCommand is null)
        {
            info.ArgumentList.Add("-Command");
            info.ArgumentList.Add("-");
        }
        else
        {
            info.ArgumentList.Add("-EncodedCommand");
            info.ArgumentList.Add(encodedCommand);
        }

        return info;
    }

    private static ProcessStartInfo CreateBashStartInfo(
        string cwd,
        string command,
        bool redirectInput)
    {
        var executable = TerminalBackendProbe.ResolveShellExecutable(TerminalShell.Bash)
            ?? throw new InvalidOperationException(
                TerminalBackendProbe.ProbeLocalShell(TerminalShell.Bash).Detail);
        var info = BaseStartInfo(
            executable,
            cwd,
            redirectInput);
        foreach (var argument in BashProfileIsolationArguments)
        {
            info.ArgumentList.Add(argument);
        }
        info.ArgumentList.Add("-lc");
        info.ArgumentList.Add(command);
        return info;
    }

    private static ProcessStartInfo BaseStartInfo(
        string fileName,
        string cwd,
        bool redirectInput) =>
        new()
        {
            FileName = fileName,
            WorkingDirectory = cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = redirectInput,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

    private static string BashLiteral(string value) =>
        "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";

    private static string ResolveWorkingDirectory(string value, string fallback)
    {
        var candidate = Path.IsPathRooted(value)
            ? value
            : Path.GetFullPath(value, fallback);
        var fullPath = Path.GetFullPath(candidate);
        if (!Directory.Exists(fullPath))
        {
            throw new DirectoryNotFoundException($"Working directory does not exist: {fullPath}");
        }

        return fullPath;
    }

    private static bool TryParseStateMarker(
        string line,
        string marker,
        out TerminalStateSnapshot snapshot)
    {
        snapshot = default!;
        if (!line.StartsWith(marker + "|", StringComparison.Ordinal))
        {
            return false;
        }

        var parts = line.Split('|', 5);
        if (parts.Length is not (4 or 5)
            || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var exitCode))
        {
            return false;
        }

        try
        {
            var cwd = Encoding.UTF8.GetString(Convert.FromBase64String(parts[2]));
            if (parts.Length == 4)
            {
                var environmentJson = Encoding.UTF8.GetString(Convert.FromBase64String(parts[3]));
                var powerShellEnvironment = JsonSerializer.Deserialize<Dictionary<string, string>>(environmentJson)
                    ?? new Dictionary<string, string>();
                snapshot = new TerminalStateSnapshot(
                    exitCode,
                    cwd,
                    powerShellEnvironment,
                    BaselineEnvironment: null);
                return true;
            }

            var baselineEnvironment = ParseNullDelimitedEnvironment(parts[3]);
            var environment = ParseNullDelimitedEnvironment(parts[4]);
            snapshot = new TerminalStateSnapshot(exitCode, cwd, environment, baselineEnvironment);
            return true;
        }
        catch (Exception exception) when (
            exception is FormatException
                or JsonException
                or DecoderFallbackException
                or ArgumentException)
        {
            return false;
        }
    }

    private static IReadOnlyDictionary<string, string> ParseNullDelimitedEnvironment(string encoded)
    {
        var payload = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
        var result = new Dictionary<string, string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var entry in payload.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = entry.IndexOf('=');
            if (separator <= 0 || !IsValidEnvironmentVariableName(entry[..separator]))
            {
                continue;
            }

            result[entry[..separator]] = entry[(separator + 1)..];
        }

        return result;
    }

    private IReadOnlyDictionary<string, string?> BuildEnvironmentDelta(
        IReadOnlyDictionary<string, string> current,
        IReadOnlyDictionary<string, string>? baseline = null)
    {
        var comparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var effectiveBaseline = baseline ?? _baselineEnvironment;
        var isShellBaseline = baseline is not null;
        var delta = new Dictionary<string, string?>(comparer);
        foreach (var pair in current)
        {
            if (isShellBaseline && IsBashManagedEnvironmentVariable(pair.Key))
            {
                continue;
            }

            if (!effectiveBaseline.TryGetValue(pair.Key, out var baselineValue)
                || !string.Equals(pair.Value, baselineValue, StringComparison.Ordinal))
            {
                delta[pair.Key] = pair.Value;
            }
        }

        foreach (var pair in effectiveBaseline)
        {
            if (!current.ContainsKey(pair.Key)
                && (!isShellBaseline || !IsBashManagedEnvironmentVariable(pair.Key)))
            {
                delta[pair.Key] = null;
            }
        }

        return delta;
    }

    private static bool IsBashManagedEnvironmentVariable(string name) =>
        name.Equals("PWD", StringComparison.OrdinalIgnoreCase)
        || name.Equals("OLDPWD", StringComparison.OrdinalIgnoreCase);

    private bool IsPersistentWorkingDirectoryAllowed(
        string candidate,
        string workspaceRoot,
        string? executionProfileId)
    {
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
            var authorized = _executionBroker.NormalizeAndAuthorizePath(
                root,
                executionProfileId,
                candidate,
                ExecutionPathAccess.Read);
            var relative = Path.GetRelativePath(root, authorized);
            return !Path.IsPathFullyQualified(relative)
                   && !string.Equals(relative, "..", StringComparison.Ordinal)
                   && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                   && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or IOException
                or InvalidOperationException
                or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static IReadOnlyDictionary<string, string> CaptureHostEnvironment(
        IEnumerable<string> passthrough)
    {
        var comparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var allowed = new HashSet<string>(
            passthrough
                .Where(IsValidEnvironmentVariableName)
                .Select(value => value.Trim()),
            comparer);
        var result = new Dictionary<string, string>(comparer);
        foreach (DictionaryEntry pair in Environment.GetEnvironmentVariables())
        {
            if (pair.Key is string key
                && pair.Value is string value
                && ShouldInheritEnvironmentVariable(key, allowed))
            {
                result[key] = value;
            }
        }

        AddKnownWindowsGitPaths(result);
        AddKnownWindowsNodePaths(result);
        return result;
    }

    private static void AddKnownWindowsGitPaths(IDictionary<string, string> environment)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        environment.TryGetValue("PATH", out var existingPath);
        var separators = new[] { Path.PathSeparator };
        var paths = (existingPath ?? string.Empty)
            .Split(separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(path => path.Trim().Trim('"'))
            .Where(path => path.Length > 0)
            .ToList();
        if (paths.Any(ContainsGitExecutable))
        {
            return;
        }

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new[]
        {
            Path.Combine(programFiles, "Git", "cmd"),
            Path.Combine(programFiles, "Git", "bin"),
            Path.Combine(programFilesX86, "Git", "cmd"),
            Path.Combine(programFilesX86, "Git", "bin"),
            Path.Combine(localAppData, "Programs", "Git", "cmd"),
            Path.Combine(localAppData, "Programs", "Git", "bin"),
            Path.Combine(userProfile, "scoop", "apps", "git", "current", "cmd"),
        };
        var known = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            if (known.Contains(candidate) || !ContainsGitExecutable(candidate))
            {
                continue;
            }

            paths.Add(candidate);
            known.Add(candidate);
        }

        if (paths.Count > 0)
        {
            environment["PATH"] = string.Join(Path.PathSeparator, paths);
        }
    }

    private static bool ContainsGitExecutable(string directory)
    {
        try
        {
            return File.Exists(Path.Combine(directory, "git.exe"));
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or IOException
                or UnauthorizedAccessException
                or NotSupportedException)
        {
            return false;
        }
    }

    private static void AddKnownWindowsNodePaths(IDictionary<string, string> environment)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        environment.TryGetValue("PATH", out var existingPath);
        var separators = new[] { Path.PathSeparator };
        var paths = (existingPath ?? string.Empty)
            .Split(separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(path => path.Trim().Trim('"'))
            .Where(path => path.Length > 0)
            .ToList();
        if (paths.Any(ContainsNodeExecutable))
        {
            return;
        }

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new[]
        {
            Path.Combine(programFiles, "nodejs"),
            Path.Combine(programFilesX86, "nodejs"),
            Path.Combine(localAppData, "Programs", "nodejs"),
            Path.Combine(userProfile, "scoop", "apps", "nodejs", "current"),
            Path.Combine(userProfile, "scoop", "apps", "nodejs-lts", "current"),
        };
        var known = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            if (known.Contains(candidate) || !ContainsNodeExecutable(candidate))
            {
                continue;
            }

            paths.Add(candidate);
            known.Add(candidate);
        }

        if (paths.Count > 0)
        {
            environment["PATH"] = string.Join(Path.PathSeparator, paths);
        }
    }

    private static bool ContainsNodeExecutable(string directory)
    {
        try
        {
            return File.Exists(Path.Combine(directory, "node.exe"));
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or IOException
                or UnauthorizedAccessException
                or NotSupportedException)
        {
            return false;
        }
    }

    internal static bool ShouldInheritEnvironmentVariable(
        string name,
        IReadOnlySet<string> passthrough)
    {
        if (IsManagedProviderCredential(name))
        {
            return false;
        }

        return !LooksSecretEnvironmentVariable(name) || passthrough.Contains(name);
    }

    private static bool IsManagedProviderCredential(string name)
    {
        if (ProviderCatalog.Definitions
            .SelectMany(provider => provider.ApiKeyEnvironmentVariables)
            .Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        var normalized = name.Trim().ToUpperInvariant();
        return (normalized.StartsWith("AUXILIARY_", StringComparison.Ordinal)
                || normalized.StartsWith("GATEWAY_RELAY_", StringComparison.Ordinal))
               && LooksSecretEnvironmentVariable(normalized);
    }

    private static bool LooksSecretEnvironmentVariable(string name)
    {
        var normalized = name.Trim().ToUpperInvariant();
        return normalized.EndsWith("_API_KEY", StringComparison.Ordinal)
               || normalized.EndsWith("_TOKEN", StringComparison.Ordinal)
               || normalized.EndsWith("_SECRET", StringComparison.Ordinal)
               || normalized.EndsWith("_PASSWORD", StringComparison.Ordinal)
               || normalized.EndsWith("_CREDENTIAL", StringComparison.Ordinal)
               || normalized is "API_KEY" or "TOKEN" or "SECRET" or "PASSWORD" or "CREDENTIAL";
    }

    private static bool IsValidEnvironmentVariableName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var value = name.Trim();
        return (char.IsAsciiLetter(value[0]) || value[0] == '_')
               && value.All(character => char.IsAsciiLetterOrDigit(character) || character == '_');
    }

    private void ApplyBaselineEnvironment(ProcessStartInfo info, TerminalShell shell)
    {
        info.Environment.Clear();
        foreach (var pair in _baselineEnvironment)
        {
            info.Environment[pair.Key] = pair.Value;
        }

        SetDefaultEnvironmentValue(info.Environment, "GIT_PAGER", "cat");
        SetDefaultEnvironmentValue(info.Environment, "PAGER", "cat");

        if (shell == TerminalShell.Bash)
        {
            RemoveBashStartupHooks(info.Environment);
            AddGitBashRuntimePaths(info.Environment);
            info.Environment["LANG"] = "C.UTF-8";
            info.Environment["LC_ALL"] = "C.UTF-8";
        }
    }

    private static void SetDefaultEnvironmentValue(
        IDictionary<string, string?> environment,
        string name,
        string value)
    {
        if (!environment.TryGetValue(name, out var existing)
            || string.IsNullOrWhiteSpace(existing))
        {
            environment[name] = value;
        }
    }

    internal static void RemoveBashStartupHooks(IDictionary<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        foreach (var key in environment.Keys
                     .Where(key => key.Equals("BASH_ENV", StringComparison.OrdinalIgnoreCase)
                                   || key.Equals("ENV", StringComparison.OrdinalIgnoreCase))
                     .ToArray())
        {
            environment.Remove(key);
        }
    }

    private static void AddGitBashRuntimePaths(IDictionary<string, string?> environment)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var executable = TerminalBackendProbe.ResolveShellExecutable(TerminalShell.Bash);
        var root = FindGitBashRoot(executable);
        if (root is null)
        {
            return;
        }

        environment.TryGetValue("PATH", out var currentPath);
        var existing = (currentPath ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(path => path.Trim().Trim('"'))
            .Where(path => path.Length > 0)
            .ToArray();
        var runtimePaths = new[]
        {
            Path.Combine(root, "usr", "bin"),
            Path.Combine(root, "bin"),
            Path.Combine(root, "cmd"),
            Path.Combine(root, "mingw64", "bin"),
        }
        .Where(Directory.Exists);
        var combined = runtimePaths
            .Concat(existing)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (combined.Length > 0)
        {
            environment["PATH"] = string.Join(Path.PathSeparator, combined);
        }
    }

    private static string? FindGitBashRoot(string? executable)
    {
        if (string.IsNullOrWhiteSpace(executable))
        {
            return null;
        }

        try
        {
            var directory = new DirectoryInfo(Path.GetDirectoryName(executable)!);
            while (directory is not null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "bin", "bash.exe"))
                    && File.Exists(Path.Combine(directory.FullName, "usr", "bin", "base64.exe")))
                {
                    return directory.FullName;
                }

                directory = directory.Parent;
            }
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or IOException
                or NotSupportedException
                or UnauthorizedAccessException)
        {
        }

        return null;
    }

    private static string PowerShellLiteral(string value) =>
        "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static async Task WaitAfterKillAsync(Process process)
    {
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or TimeoutException)
        {
        }
    }

    private static string StripAnsi(string value) => AnsiEscape().Replace(value, "");

    [GeneratedRegex(
        "\\x1B(?:\\[[0-?]*[ -/]*[@-~]|\\][^\\x07\\x1B]*(?:\\x07|\\x1B\\\\)|[P^_][^\\x1B]*(?:\\x1B\\\\)|[@-_])",
        RegexOptions.CultureInvariant)]
    private static partial Regex AnsiEscape();

    private sealed class PersistentSession
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public string? WorkingDirectory { get; set; }

        public IReadOnlyDictionary<string, string?> EnvironmentDelta { get; set; } =
            new Dictionary<string, string?>();
    }

    private readonly record struct PersistentSessionKey(
        string SessionId,
        TerminalShell Shell,
        bool FullAccess);

    private sealed class TrackedProcess
    {
        private readonly object _gate = new();
        private BrokeredProcess? _brokered;
        private readonly int _processId;

        public TrackedProcess(
            string id,
            string ownerSessionId,
            string command,
            string cwd,
            BrokeredProcess brokered,
            DateTimeOffset startedAt,
            bool notifyOnComplete,
            int outputCharacters,
            TerminalShell shell)
        {
            Id = id;
            OwnerSessionId = ownerSessionId;
            Command = command;
            WorkingDirectory = cwd;
            _brokered = brokered;
            _processId = brokered.Process.Id;
            StartedAt = startedAt;
            NotifyOnComplete = notifyOnComplete;
            Shell = shell;
            Output = new RollingOutput(outputCharacters);
        }

        public string Id { get; }
        public string OwnerSessionId { get; }
        public string Command { get; }
        public string WorkingDirectory { get; }
        public DateTimeOffset StartedAt { get; }
        public TerminalShell Shell { get; }
        public bool NotifyOnComplete { get; }
        public RollingOutput Output { get; }
        public TaskCompletionSource Completion { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? ReaderTask { get; set; }
        public Task? WatcherTask { get; set; }
        public bool Exited { get; private set; }
        public int? ExitCode { get; private set; }
        public string CompletionReason { get; private set; } = "running";
        public DateTimeOffset? FinishedAt { get; private set; }

        public long RetainedBytes
        {
            get
            {
                lock (_gate)
                {
                    return Output.RetainedBytes
                           + Encoding.UTF8.GetByteCount(Id)
                           + Encoding.UTF8.GetByteCount(OwnerSessionId)
                           + Encoding.UTF8.GetByteCount(Command)
                           + Encoding.UTF8.GetByteCount(WorkingDirectory)
                           + Encoding.UTF8.GetByteCount(CompletionReason);
                }
            }
        }

        public bool TryGetBrokered(out BrokeredProcess brokered)
        {
            lock (_gate)
            {
                brokered = _brokered!;
                return brokered is not null;
            }
        }

        public async ValueTask ReleaseResourcesAsync()
        {
            BrokeredProcess? brokered;
            lock (_gate)
            {
                brokered = _brokered;
                _brokered = null;
                Output.TrimTo(CompletedOutputCharacters);
            }

            if (brokered is not null)
            {
                await DisposeBrokeredProcessAndLeaseAsync(brokered).ConfigureAwait(false);
            }
        }

        public void MarkExited(
            int exitCode,
            string reason,
            DateTimeOffset finishedAt)
        {
            lock (_gate)
            {
                if (Exited)
                {
                    return;
                }

                Exited = true;
                ExitCode = exitCode;
                CompletionReason = reason;
                FinishedAt = finishedAt;
            }
        }

        public void SignalCompletion() => Completion.TrySetResult();

        public ProcessSnapshot Snapshot()
        {
            lock (_gate)
            {
                return new ProcessSnapshot(
                    Id,
                    Command,
                    WorkingDirectory,
                    Shell,
                    _processId,
                    StartedAt,
                    Exited ? "exited" : "running",
                    ExitCode,
                    CompletionReason,
                    StripAnsi(Output.Tail(1_000)),
                    NotifyOnComplete);
            }
        }
    }

    private sealed class RollingOutput
    {
        private readonly object _gate = new();
        private readonly int _capacity;
        private readonly StringBuilder _text = new();

        public RollingOutput(int capacity)
        {
            _capacity = capacity;
        }

        public void Append(string value)
        {
            lock (_gate)
            {
                _text.Append(value);
                if (_text.Length > _capacity)
                {
                    _text.Remove(0, _text.Length - _capacity);
                }
            }
        }

        public string Snapshot()
        {
            lock (_gate)
            {
                return _text.ToString();
            }
        }

        public string Tail(int count)
        {
            lock (_gate)
            {
                var length = Math.Min(count, _text.Length);
                return _text.ToString(_text.Length - length, length);
            }
        }

        public long RetainedBytes
        {
            get
            {
                lock (_gate)
                {
                    return Encoding.UTF8.GetByteCount(_text.ToString());
                }
            }
        }

        public void TrimTo(int count)
        {
            lock (_gate)
            {
                if (_text.Length > count)
                {
                    _text.Remove(0, _text.Length - count);
                }
            }
        }
    }

    private sealed class HeadTailCapture
    {
        private readonly object _gate = new();
        private readonly int _max;
        private readonly int _headLimit;
        private readonly int _tailLimit;
        private StringBuilder? _all = new();
        private readonly StringBuilder _head = new();
        private readonly StringBuilder _tail = new();

        public HeadTailCapture(int max)
        {
            _max = max;
            _headLimit = (int)(max * 0.4);
            _tailLimit = max - _headLimit;
        }

        public long TotalCharacters { get; private set; }

        public bool WasTruncated => TotalCharacters > _max;

        public void Append(string value)
        {
            lock (_gate)
            {
                TotalCharacters += value.Length;
                if (_all is not null)
                {
                    _all.Append(value);
                    if (_all.Length <= _max)
                    {
                        return;
                    }

                    var text = _all.ToString();
                    _head.Append(text.AsSpan(0, Math.Min(_headLimit, text.Length)));
                    var tailStart = Math.Max(0, text.Length - _tailLimit);
                    _tail.Append(text.AsSpan(tailStart));
                    _all = null;
                    return;
                }

                _tail.Append(value);
                if (_tail.Length > _tailLimit)
                {
                    _tail.Remove(0, _tail.Length - _tailLimit);
                }
            }
        }

        public string Render()
        {
            lock (_gate)
            {
                if (_all is not null)
                {
                    return _all.ToString();
                }

                var omitted = TotalCharacters - _head.Length - _tail.Length;
                return _head +
                    $"\n\n... [OUTPUT TRUNCATED - {omitted:N0} chars omitted out of " +
                    $"{TotalCharacters:N0} total] ...\n\n" +
                    _tail;
            }
        }
    }

    private sealed record TerminalStateSnapshot(
        int ExitCode,
        string WorkingDirectory,
        IReadOnlyDictionary<string, string> Environment,
        IReadOnlyDictionary<string, string>? BaselineEnvironment);

    private sealed record ForegroundLaunch(
        ProcessStartInfo StartInfo,
        string? StandardInputScript);
}

public sealed record ForegroundProcessResult(
    string ProcessId,
    int ExitCode,
    string Output,
    bool TimedOut,
    bool Truncated,
    long TotalCharacters,
    string WorkingDirectory)
{
    public ExecutionTerminationReason TerminationReason { get; init; } =
        ExecutionTerminationReason.Completed;
}

public sealed record ProcessSnapshot(
    string SessionId,
    string Command,
    string WorkingDirectory,
    TerminalShell Shell,
    int ProcessId,
    DateTimeOffset StartedAt,
    string Status,
    int? ExitCode,
    string CompletionReason,
    string OutputPreview,
    bool NotifyOnComplete);

public sealed record ProcessLogSnapshot(
    ProcessSnapshot Process,
    string Output,
    int TotalLines,
    int Showing);

public sealed record ProcessWaitResult(
    ProcessSnapshot Process,
    string Output,
    bool TimedOut);

public sealed record ProcessOperationResult(
    string Status,
    ProcessSnapshot Process,
    string Output,
    int? CharactersWritten = null);
