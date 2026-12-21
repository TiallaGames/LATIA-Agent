
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.Events;
using LLATIA.Agent.Recovery;

namespace LLATIA.Agent.Cron;

public sealed record CronExecutionRequest(
    CronJob Job,
    string SessionId,
    DateTimeOffset StartedAt);

public sealed record CronExecutionResult(
    bool Succeeded,
    string Output,
    string? Error = null);

public sealed record CronRunRecord(
    string JobId,
    string SessionId,
    bool Succeeded,
    string OutputPath,
    bool DeliveryDeferred,
    string? ExecutionId = null,
    CronExecutionStatus? ExecutionStatus = null);

public sealed record CronSchedulerFailure(
    Exception Exception,
    TimeSpan RetryAfter,
    bool IsResourceExhaustion,
    int ConsecutiveResourceFailures);

public interface ICronJobExecutor
{
    Task<CronExecutionResult> ExecuteAsync(
        CronExecutionRequest request,
        CancellationToken cancellationToken = default);
}

public sealed class CronScheduler
{
    public static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan ResourceExhaustionBackoffLimit = TimeSpan.FromMinutes(15);

    private const int ErrorTooManyOpenFiles = 4;
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;
    private const int UnixTryAgain = 11;
    private const int UnixTooManyOpenFilesSystemWide = 23;
    private const int UnixTooManyOpenFiles = 24;

    private readonly CronStore _store;
    private readonly ICronJobExecutor _executor;
    private readonly IAgentEventBus _events;
    private readonly ICronClock _clock;
    private readonly CronExecutionLedger? _executions;
    private readonly IOperationLedger? _operationLedger;
    private readonly Func<OperationRecord, string?, CancellationToken, Task>? _operationLink;
    private readonly Action<CronSchedulerFailure>? _failureObserver;
    private int _recoveryCompleted;

    public CronScheduler(
        CronStore store,
        ICronJobExecutor executor,
        IAgentEventBus events,
        ICronClock? clock = null,
        CronExecutionLedger? executions = null,
        IOperationLedger? operationLedger = null,
        Func<OperationRecord, string?, CancellationToken, Task>? operationLink = null,
        Action<CronSchedulerFailure>? failureObserver = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _clock = clock ?? new SystemCronClock();
        _executions = executions;
        _operationLedger = operationLedger;
        _operationLink = operationLink;
        _failureObserver = failureObserver;
    }

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        var consecutiveResourceFailures = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var retryAfter = TickInterval;
            try
            {
                await TickAsync(cancellationToken).ConfigureAwait(false);
                consecutiveResourceFailures = 0;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                var resourceExhaustion = IsResourceExhaustion(exception);
                if (resourceExhaustion)
                {
                    consecutiveResourceFailures = Math.Min(
                        consecutiveResourceFailures + 1,
                        31);
                    retryAfter = ResourceBackoff(consecutiveResourceFailures);

                    GC.Collect(
                        GC.MaxGeneration,
                        GCCollectionMode.Optimized,
                        blocking: false,
                        compacting: false);
                }
                else
                {
                    consecutiveResourceFailures = 0;
                }

                NotifyFailureBestEffort(new CronSchedulerFailure(
                    exception,
                    retryAfter,
                    resourceExhaustion,
                    consecutiveResourceFailures));
            }

            await _clock.DelayAsync(retryAfter, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<CronRunRecord>> TickAsync(
        CancellationToken cancellationToken = default)
    {
        await RecoverInterruptedOnceAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(_store.CronDirectory);
        await using var tickLock = TryAcquireTickLock();
        if (tickLock is null)
        {
            return Array.Empty<CronRunRecord>();
        }

        await _store.ReconcileInterruptedRunsAsync(
            _clock.UtcNow,
            cancellationToken).ConfigureAwait(false);
        var due = await _store.ClaimDueAsync(
            _clock.UtcNow,
            cancellationToken).ConfigureAwait(false);
        var records = new List<CronRunRecord>(due.Count);
        var failures = new List<Exception>();
        for (var index = 0; index < due.Count; index++)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                records.Add(await ExecuteClaimAsync(due[index], cancellationToken)
                    .ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await ReleaseUnstartedClaimsBestEffortAsync(due, index + 1).ConfigureAwait(false);
                throw;
            }
            catch (Exception exception)
            {
                failures.Add(exception);
                await ReleaseUnstartedClaimsBestEffortAsync(
                    due,
                    index + 1,
                    "Scheduled fire was deferred because an earlier scheduler handoff failed.")
                    .ConfigureAwait(false);
                break;
            }
        }

        if (failures.Count > 0)
        {
            var representative = failures.FirstOrDefault(IsResourceExhaustion) ?? failures[0];
            throw new InvalidOperationException(
                $"{failures.Count} cron execution(s) failed during this scheduler tick.",
                representative);
        }

        return records;
    }

    private FileStream? TryAcquireTickLock()
    {
        try
        {
            return new FileStream(
                _store.TickLockPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 1,
                FileOptions.None);
        }
        catch (IOException exception) when (IsTickLockContention(exception))
        {
            return null;
        }
    }

    private void NotifyFailureBestEffort(CronSchedulerFailure failure)
    {
        if (_failureObserver is null)
        {
            return;
        }

        try
        {
            _failureObserver(failure);
        }
        catch
        {
        }
    }

    private static TimeSpan ResourceBackoff(int consecutiveFailures)
    {
        var exponent = Math.Min(Math.Max(consecutiveFailures - 1, 0), 30);
        var milliseconds = TickInterval.TotalMilliseconds * Math.Pow(2, exponent);
        return TimeSpan.FromMilliseconds(Math.Min(
            milliseconds,
            ResourceExhaustionBackoffLimit.TotalMilliseconds));
    }

    private static bool IsTickLockContention(IOException exception)
    {
        var nativeCode = NativeErrorCode(exception);
        return OperatingSystem.IsWindows()
            ? nativeCode is ErrorSharingViolation or ErrorLockViolation
            : nativeCode == UnixTryAgain;
    }

    private static bool IsResourceExhaustion(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is IOException ioException)
            {
                var nativeCode = NativeErrorCode(ioException);
                if (nativeCode is ErrorTooManyOpenFiles
                    or UnixTooManyOpenFilesSystemWide
                    or UnixTooManyOpenFiles)
                {
                    return true;
                }
            }

            if (current.Message.Contains(
                    "too many open files",
                    StringComparison.OrdinalIgnoreCase)
                || current.Message.Contains(
                    "too many open handles",
                    StringComparison.OrdinalIgnoreCase)
                || current.Message.Contains(
                    "EMFILE",
                    StringComparison.OrdinalIgnoreCase)
                || current.Message.Contains(
                    "ENFILE",
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static int NativeErrorCode(Exception exception)
        => exception.HResult & 0xFFFF;

    private async Task<CronRunRecord> ExecuteClaimAsync(
        CronJob job,
        CancellationToken cancellationToken)
    {
        var startedAt = _clock.UtcNow;
        var sessionId = CreateSessionId(job.Id, startedAt);
        CronExecutionRecord? execution = null;
        OperationRecord? operation = null;
        var executorStarted = false;
        try
        {
            execution = _executions is null
                ? null
                : await _executions.CreateClaimedAsync(
                    job.Id,
                    "builtin",
                    cancellationToken).ConfigureAwait(false);
            if (_operationLedger is not null)
            {
                operation = await _operationLedger.PrepareAsync(new OperationPrepareRequest
                {
                    Kind = "cron-claim",
                    IdempotencyKey = "cron:" + (execution?.Id ?? sessionId),
                    SessionId = sessionId,
                    LegacyReceiptId = execution?.Id,
                    RetryPolicy = OperationRetryPolicy.ReconcileThenRetry,
                    SafetyRequirements = OperationSafetyRequirement.Approval
                                         | OperationSafetyRequirement.NetworkPolicy
                                         | OperationSafetyRequirement.Sandbox
                                         | OperationSafetyRequirement.Permission
                                         | OperationSafetyRequirement.IdempotentTarget,
                }, cancellationToken).ConfigureAwait(false);
                if (_operationLink is not null)
                {
                    await _operationLink(operation, sessionId, cancellationToken).ConfigureAwait(false);
                }
                if (operation.State != OperationState.Prepared)
                {
                    throw new InvalidOperationException(
                        "This cron claim is already terminal or unresolved; duplicate execution is blocked.");
                }
            }
            RecoveryFaultInjector.Hit(RecoveryFaultInjector.CronAfterClaim);
            if (execution is not null)
            {
                await _executions!.MarkRunningAsync(execution.Id, cancellationToken)
                    .ConfigureAwait(false);
            }
            if (_operationLedger is not null && operation is not null)
            {
                operation = await _operationLedger.MarkStartedAsync(operation.Id, cancellationToken)
                    .ConfigureAwait(false);
            }

            CronExecutionResult result;
            try
            {
                RecoveryFaultInjector.Hit(RecoveryFaultInjector.CronBeforeExecute);
                executorStarted = true;
                result = await _executor.ExecuteAsync(
                    new CronExecutionRequest(job, sessionId, startedAt),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                result = new CronExecutionResult(
                    false,
                    "Cron execution failed.",
                    exception.GetType().Name);
            }
            if (_operationLedger is not null && operation is not null)
            {
                operation = result.Succeeded
                    ? await _operationLedger.MarkSideEffectCommittedAsync(
                        operation.Id,
                        "cron-succeeded",
                        execution?.Id,
                        CancellationToken.None).ConfigureAwait(false)
                    : await _operationLedger.MarkUnknownAsync(
                        operation.Id,
                        "cron-error-result",
                        CancellationToken.None).ConfigureAwait(false);
            }

            var outputPath = await SaveOutputAsync(
                job,
                sessionId,
                startedAt,
                result,
                cancellationToken).ConfigureAwait(false);
            await _store.CompleteRunAsync(
                job.Id,
                result.Succeeded,
                result.Error,
                cancellationToken).ConfigureAwait(false);
            CronExecutionRecord? completedExecution = null;
            if (execution is not null)
            {
                completedExecution = await _executions!.FinishAsync(
                    execution.Id,
                    result.Succeeded,
                    result.Error,
                    cancellationToken).ConfigureAwait(false);
            }

            var deliveryDeferred = !string.Equals(
                job.Deliver,
                "local",
                StringComparison.OrdinalIgnoreCase);
            await PublishCompletionAsync(
                job,
                sessionId,
                outputPath,
                result,
                deliveryDeferred,
                execution?.Id,
                cancellationToken).ConfigureAwait(false);
            if (_operationLedger is not null && operation?.State == OperationState.SideEffectCommitted)
            {
                _ = await _operationLedger.CompleteAsync(
                    operation.Id,
                    "cron-finalized",
                    CancellationToken.None).ConfigureAwait(false);
            }
            return new CronRunRecord(
                job.Id,
                sessionId,
                result.Succeeded,
                outputPath,
                deliveryDeferred,
                execution?.Id,
                completedExecution?.Status);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await MarkOperationUnknownBestEffortAsync(operation, "cron-cancelled").ConfigureAwait(false);
            await SettleFailedClaimBestEffortAsync(
                job,
                executorStarted,
                "Scheduler shutdown interrupted this run; whether side effects occurred is unknown.")
                .ConfigureAwait(false);
            await FinishFailedBestEffortAsync(
                execution,
                "Scheduler shutdown canceled this execution.").ConfigureAwait(false);
            throw;
        }
        catch (Exception exception)
        {
            await MarkOperationUnknownBestEffortAsync(
                operation,
                "cron-" + exception.GetType().Name).ConfigureAwait(false);
            await SettleFailedClaimBestEffortAsync(
                job,
                executorStarted,
                $"Scheduler persistence failed ({exception.GetType().Name}).")
                .ConfigureAwait(false);
            await FinishFailedBestEffortAsync(
                execution,
                $"Scheduler persistence failed ({exception.GetType().Name}).").ConfigureAwait(false);
            throw;
        }
    }

    private async Task SettleFailedClaimBestEffortAsync(
        CronJob job,
        bool executorStarted,
        string error)
    {
        try
        {
            if (!executorStarted && job.LastRunAt is not null)
            {
                _ = await _store.ReleaseUnstartedRunsAsync(
                    [job],
                    _clock.UtcNow,
                    CancellationToken.None,
                    error).ConfigureAwait(false);
                return;
            }

            await _store.CompleteRunAsync(
                job.Id,
                succeeded: false,
                error: error,
                cancellationToken: CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task ReleaseUnstartedClaimsBestEffortAsync(
        IReadOnlyList<CronJob> jobs,
        int startIndex,
        string? fireError = null)
    {
        if (startIndex >= jobs.Count)
        {
            return;
        }

        try
        {
            _ = await _store.ReleaseUnstartedRunsAsync(
                jobs.Skip(startIndex).ToArray(),
                _clock.UtcNow,
                CancellationToken.None,
                fireError).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task MarkOperationUnknownBestEffortAsync(OperationRecord? operation, string code)
    {
        if (_operationLedger is null || operation is null)
        {
            return;
        }
        try
        {
            _ = operation.State == OperationState.Prepared
                ? await _operationLedger.FailAsync(
                    operation.Id,
                    code,
                    definitelyNotStarted: true,
                    CancellationToken.None).ConfigureAwait(false)
                : await _operationLedger.MarkUnknownAsync(
                    operation.Id,
                    code,
                    CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task FinishFailedBestEffortAsync(
        CronExecutionRecord? execution,
        string error)
    {
        if (execution is null || _executions is null)
        {
            return;
        }

        try
        {
            await _executions.FinishAsync(
                execution.Id,
                succeeded: false,
                error,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task RecoverInterruptedOnceAsync(CancellationToken cancellationToken)
    {
        if (_executions is null
            || Interlocked.CompareExchange(ref _recoveryCompleted, 1, 0) != 0)
        {
            return;
        }

        try
        {
            await _executions.RecoverInterruptedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Volatile.Write(ref _recoveryCompleted, 0);
            throw;
        }
    }

    private async Task<string> SaveOutputAsync(
        CronJob job,
        string sessionId,
        DateTimeOffset startedAt,
        CronExecutionResult result,
        CancellationToken cancellationToken)
    {
        var directory = Path.Combine(_store.OutputDirectory, job.Id);
        Directory.CreateDirectory(directory);
        var filename = $"{startedAt.UtcDateTime:yyyy-MM-dd_HH-mm-ss_fff}_{sessionId[^4..]}.md";
        var outputPath = Path.Combine(directory, filename);
        var temporary = outputPath + $".{Guid.NewGuid():N}.tmp";
        var markdown = new StringBuilder()
            .AppendLine($"# {job.Name}")
            .AppendLine()
            .AppendLine($"- Job: `{job.Id}`")
            .AppendLine($"- Session: `{sessionId}`")
            .AppendLine($"- Run time: `{startedAt:O}`")
            .AppendLine($"- Schedule: `{job.Schedule.Display}`")
            .AppendLine($"- Status: `{(result.Succeeded ? "success" : "failed")}`")
            .AppendLine()
            .AppendLine("## Prompt")
            .AppendLine()
            .AppendLine(job.Prompt)
            .AppendLine()
            .AppendLine("## Response")
            .AppendLine()
            .AppendLine(result.Output)
            .ToString();
        if (!string.IsNullOrWhiteSpace(result.Error))
        {
            markdown += $"\n## Error\n\n{result.Error}\n";
        }

        try
        {
            await File.WriteAllTextAsync(
                temporary,
                markdown,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                cancellationToken).ConfigureAwait(false);
            File.Move(temporary, outputPath, overwrite: false);
            return outputPath;
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private async Task PublishCompletionAsync(
        CronJob job,
        string sessionId,
        string outputPath,
        CronExecutionResult result,
        bool deliveryDeferred,
        string? executionId,
        CancellationToken cancellationToken)
    {
        var originSessionId = job.Origin?["session_id"]?.GetValue<string>();
        var targetSessionId = string.IsNullOrWhiteSpace(originSessionId)
            ? sessionId
            : originSessionId;
        var payload = new JsonObject
        {
            ["kind"] = "cron",
            ["job_id"] = job.Id,
            ["job_name"] = job.Name,
            ["cron_session_id"] = sessionId,
            ["status"] = result.Succeeded ? "success" : "failed",
            ["output_path"] = outputPath,
            ["deliver"] = job.Deliver,
            ["delivery_deferred"] = deliveryDeferred,
            ["execution_id"] = executionId,
        };
        await _events.PublishAsync(
            new AgentEvent(
                AgentEventType.BackgroundComplete,
                targetSessionId,
                JsonSerializer.SerializeToElement(payload)),
            cancellationToken).ConfigureAwait(false);
        await _events.PublishAsync(
            new AgentEvent(
                AgentEventType.NotificationShow,
                targetSessionId,
                JsonSerializer.SerializeToElement(new JsonObject
                {
                    ["title"] = $"Cron: {job.Name}",
                    ["message"] = result.Succeeded
                        ? "Scheduled task completed."
                        : "Scheduled task failed.",
                    ["job_id"] = job.Id,
                    ["cron_session_id"] = sessionId,
                    ["output_path"] = outputPath,
                })),
            cancellationToken).ConfigureAwait(false);
    }

    private static string CreateSessionId(string jobId, DateTimeOffset now)
    {
        Span<byte> suffix = stackalloc byte[2];
        RandomNumberGenerator.Fill(suffix);
        return $"cron_{jobId}_{now.UtcDateTime:yyyyMMdd_HHmmss}_{Convert.ToHexStringLower(suffix)}";
    }
}
