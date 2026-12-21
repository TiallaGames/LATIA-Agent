
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Events;

namespace LLATIA.Core.Shutdown;


public enum ShutdownPhase
{
    StopAcceptingWork = 0,
    MarkHostNotReady = 1,
    StopExternalIngress = 2,
    CancelInteractiveWork = 3,
    DrainAgentTasks = 4,
    StopAutomationsAndBackgroundJobs = 5,
    StopSubagentsResearchAndBrowserSessions = 6,
    StopConnectorsMcpAndExternalProcesses = 7,
    StopUnityCommandsAndProcesses = 8,
    FlushLearningDreamingAndMemoryJobs = 9,
    FlushArtifactsTracesSettingsAndStores = 10,
    StopIpcAndLocalApi = 11,
    DisposeContextsEmbeddingsAndModel = 12,
    CompleteShutdown = 13
}

public sealed record ShutdownPhaseDefinition(ShutdownPhase Phase, string PlainLanguageLabel, string OrderingReason);

public static class ShutdownPhaseCatalog
{
    public static IReadOnlyList<ShutdownPhaseDefinition> Build() => new[]
    {
        new ShutdownPhaseDefinition(ShutdownPhase.StopAcceptingWork, "Finishing current work",
            "Admission gates close first so nothing new races the teardown."),
        new ShutdownPhaseDefinition(ShutdownPhase.MarkHostNotReady, "Finishing current work",
            "Health/readiness flips NotReady before any consumer-visible stop."),
        new ShutdownPhaseDefinition(ShutdownPhase.StopExternalIngress, "Finishing current work",
            "New API work must stop BEFORE inference drains, or drains never settle."),
        new ShutdownPhaseDefinition(ShutdownPhase.CancelInteractiveWork, "Finishing current work",
            "Queued work cancels immediately; bounded interactive work gets a short graceful window."),
        new ShutdownPhaseDefinition(ShutdownPhase.DrainAgentTasks, "Finishing current work",
            "Agent tasks drain after admission closes; interrupted tasks are recorded Interrupted, not Failed."),
        new ShutdownPhaseDefinition(ShutdownPhase.StopAutomationsAndBackgroundJobs, "Finishing current work",
            "Automations stop BEFORE the tools/connectors they may invoke disappear under them."),
        new ShutdownPhaseDefinition(ShutdownPhase.StopSubagentsResearchAndBrowserSessions, "Closing connected tools",
            "Subagent/research/browser consumers stop before connector/process owners below them."),
        new ShutdownPhaseDefinition(ShutdownPhase.StopConnectorsMcpAndExternalProcesses, "Closing connected tools",
            "Connector/MCP stdio children stop before host disposal so no child outlives the host."),
        new ShutdownPhaseDefinition(ShutdownPhase.FlushLearningDreamingAndMemoryJobs, "Saving memory",
            "Dreaming/Learning PRODUCERS stop before the memory/artifact stores they write to are flushed."),
        new ShutdownPhaseDefinition(ShutdownPhase.FlushArtifactsTracesSettingsAndStores, "Saving memory",
            "Stores flush BEFORE they are disposed; bounded timeouts; failures become recovery markers."),
        new ShutdownPhaseDefinition(ShutdownPhase.StopIpcAndLocalApi, "Closing connected tools",
            "The API and AI host stop after flushes (read-only status stayed available until here)."),
        new ShutdownPhaseDefinition(ShutdownPhase.DisposeContextsEmbeddingsAndModel, "Releasing the AI model",
            "Independent contexts (pool/API/agentic/embedding/chat) dispose BEFORE shared resident weights; never thread-abort during inference."),
        new ShutdownPhaseDefinition(ShutdownPhase.CompleteShutdown, "Done",
            "Terminal bookkeeping: lifecycle Stopped, recovery marker cleared, report persisted."),
    };
}


public enum ShutdownReason
{
    TrayExit = 0,
    OsSessionEnding = 1,
    MainProcessTermination = 2,
    FatalHostRecovery = 3,
    RestartRequired = 4,
    UpdateRelaunch = 5,
    DeveloperRestart = 6,
    TestHost = 7
}

public enum ShutdownParticipantCriticality
{
    Critical = 0,
    Optional = 1
}

public enum ShutdownParticipantOutcome
{
    Completed = 0,
    Skipped = 1,
    Cancelled = 2,
    TimedOut = 3,
    ForceStopped = 4,
    Failed = 5
}

public enum ShutdownOutcome
{
    Completed = 0,
    CompletedWithWarnings = 1,
    Forced = 2,
    FailedCriticalCleanup = 3
}

public sealed record ShutdownRequest(ShutdownReason Reason)
{
    public string AttemptId { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public string? CorrelationId { get; init; }
    public bool RestartIntent { get; init; }
}

public sealed record ShutdownPolicy
{
    public TimeSpan DefaultGracefulTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan DefaultForceTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan HardTimeout { get; init; } = TimeSpan.FromSeconds(90);
    public int MaxPhaseParallelism { get; init; } = 4;
    public bool AllowRestartAfterForced { get; init; }
}

public sealed record ShutdownParticipantDependency(string ParticipantId, bool Required = true);

public sealed record ShutdownParticipantContext(
    string AttemptId,
    ShutdownReason Reason,
    CancellationToken GracefulToken,
    CancellationToken ForceToken)
{
    public string? CorrelationId { get; init; }
}

public sealed record ShutdownParticipant
{
    public required string Id { get; init; }
    public required string OwningModule { get; init; }
    public required ShutdownPhase Phase { get; init; }
    public IReadOnlyList<ShutdownParticipantDependency> Dependencies { get; init; } = Array.Empty<ShutdownParticipantDependency>();
    public ShutdownParticipantCriticality Criticality { get; init; } = ShutdownParticipantCriticality.Optional;
    public TimeSpan? GracefulTimeout { get; init; }
    public TimeSpan? ForceTimeout { get; init; }
    public string CancellationBehavior { get; init; } = "cooperative-cancel";
    public bool Idempotent { get; init; } = true;
    public string RecoveryBehavior { get; init; } = "none";
    public bool OwnsChildProcesses { get; init; }
    public bool OwnsStores { get; init; }
    public bool OwnsNativeResources { get; init; }

    public required Func<ShutdownParticipantContext, Task> StopAsync { get; init; }
    public Func<ShutdownParticipantContext, Task>? ForceStopAsync { get; init; }
    public Func<string>? StatusProbe { get; init; }
}

public sealed record ShutdownFailure(string ParticipantId, ShutdownPhase Phase, string Kind, string RedactedNote, bool Critical);

public sealed record ShutdownParticipantResult(
    string ParticipantId, ShutdownPhase Phase, ShutdownParticipantOutcome Outcome, double ElapsedMs, string Note);

public sealed record ShutdownPhaseResult(
    ShutdownPhase Phase, IReadOnlyList<ShutdownParticipantResult> Participants, double ElapsedMs)
{
    public bool HadFailures
    {
        get
        {
            foreach (var p in Participants)
                if (p.Outcome is ShutdownParticipantOutcome.Failed or ShutdownParticipantOutcome.TimedOut
                    or ShutdownParticipantOutcome.ForceStopped) return true;
            return false;
        }
    }
}

public sealed record ShutdownPlan(
    string AttemptId,
    IReadOnlyList<ShutdownPhaseDefinition> Phases,
    IReadOnlyList<ShutdownParticipant> Participants,
    IReadOnlyList<string> ValidationErrors)
{
    public bool Valid => ValidationErrors.Count == 0;
}

public sealed record ShutdownExecutionResult(
    string AttemptId,
    ShutdownReason Reason,
    ShutdownOutcome Outcome,
    IReadOnlyList<ShutdownPhaseResult> PhaseResults,
    IReadOnlyList<ShutdownFailure> Failures,
    double ElapsedMs)
{
    public bool RestartIntent { get; init; }
    public bool RestartAllowed { get; init; }
    public IReadOnlyList<string> FailedFlushCategories { get; init; } = Array.Empty<string>();
    public bool ModelResourcesReleasedCleanly { get; init; } = true;
}

public sealed record ShutdownSnapshot(
    string AttemptId,
    ShutdownReason Reason,
    bool Active,
    ShutdownPhase CurrentPhase,
    string CurrentPhaseLabel,
    int PhasesCompleted,
    int PhaseCount,
    double ElapsedMs,
    bool GracefulWindowElapsed,
    IReadOnlyList<ShutdownParticipantResult> CompletedParticipants);


public enum ChildProcessShutdownState { Running = 0, GracefulRequested = 1, Exited = 2, ForceKilled = 3, NotOurs = 4, Unknown = 5 }

public sealed record ChildProcessRecord
{
    public required string Id { get; init; }
    public required string OwnerModule { get; init; }
    public int ProcessId { get; init; }
    public DateTime StartTimeUtc { get; init; }
    public string ProcessName { get; init; } = "";
    public string? TaskId { get; init; }
    public string? CorrelationId { get; init; }
    public string GracefulStopMethod { get; init; } = "dispose";
    public bool ProcessTreeKillAllowed { get; init; }
    public ChildProcessShutdownState State { get; init; } = ChildProcessShutdownState.Running;
    public string LastExitResult { get; init; } = "";
    public Func<CancellationToken, Task>? GracefulStopAsync { get; init; }
}

public sealed record ChildProcessAuditEntry(
    string Id, int ProcessId, string Action, string Detail, DateTimeOffset TimestampUtc);

public interface IChildProcessRegistry
{
    void Register(ChildProcessRecord record);
    void ReportExited(string id, string exitResult);
    IReadOnlyList<ChildProcessRecord> Snapshot();
    IReadOnlyList<ChildProcessAuditEntry> Audit(int max = 50);

    Task<ChildProcessShutdownState> StopAsync(string id, TimeSpan gracefulTimeout, TimeSpan forceTimeout, CancellationToken ct = default);

    Task StopAllAsync(TimeSpan gracefulTimeout, TimeSpan forceTimeout, CancellationToken ct = default);

    bool AnyAlive();
}


public sealed record ShutdownRecoveryMarker
{
    public string AttemptId { get; init; } = "";
    public DateTimeOffset StartedUtc { get; init; }
    public DateTimeOffset? CompletedUtc { get; init; }
    public ShutdownReason Reason { get; init; }
    public ShutdownPhase LastCompletedPhase { get; init; } = ShutdownPhase.StopAcceptingWork;
    public IReadOnlyList<string> IncompleteCriticalParticipants { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> InterruptedTaskIds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> OwnedChildProcesses { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> FailedFlushCategories { get; init; } = Array.Empty<string>();
    public string AppVersion { get; init; } = "";
    public int SchemaVersion { get; init; } = 1;
}

public sealed record StartupRecoveryReport(
    bool PreviousShutdownIncomplete,
    string PreviousAttemptId,
    ShutdownPhase LastCompletedPhase,
    int OrphanedChildrenFound,
    int OrphanedChildrenCleaned,
    int TasksReconciledToInterrupted,
    IReadOnlyList<string> ChecksRun,
    IReadOnlyList<string> Warnings,
    string PlainLanguageNotice);


public interface IShutdownCoordinator
{
    bool IsShutdownActive { get; }
    CancellationToken ShutdownToken { get; }

    ShutdownSnapshot? Snapshot { get; }
    ShutdownExecutionResult? LastResult { get; }
    event Action? Changed;

    void RegisterParticipant(ShutdownParticipant participant);
    ShutdownPlan BuildPlan(string? attemptId = null);

    Task<ShutdownExecutionResult> RequestShutdownAsync(ShutdownRequest request);
}


public sealed record ShutdownRequested(string AttemptId, ShutdownReason Reason, bool Joined) : DomainEvent
{
    public override string EventName => "shutdown.requested";
    public override string Summary => $"Shutdown requested ({Reason}; attempt {AttemptId}{(Joined ? "; joined active" : "")})";
}

public sealed record ShutdownPlanCreated(string AttemptId, int Phases, int Participants, int ValidationErrors) : DomainEvent
{
    public override string EventName => "shutdown.plan.created";
    public override string Summary => $"Shutdown plan created: {Participants} participants over {Phases} phases ({ValidationErrors} validation errors)";
}

public sealed record ShutdownPhaseStarted(string AttemptId, ShutdownPhase Phase, int Participants) : DomainEvent
{
    public override string EventName => "shutdown.phase.started";
    public override string Summary => $"Shutdown phase {Phase} started ({Participants} participants)";
}

public sealed record ShutdownPhaseCompleted(string AttemptId, ShutdownPhase Phase, double ElapsedMs, bool HadFailures) : DomainEvent
{
    public override string EventName => "shutdown.phase.completed";
    public override string Summary => $"Shutdown phase {Phase} completed in {ElapsedMs:0} ms{(HadFailures ? " (with failures)" : "")}";
}

public sealed record ShutdownParticipantStarted(string AttemptId, string ParticipantId, ShutdownPhase Phase) : DomainEvent
{
    public override string EventName => "shutdown.participant.started";
    public override string Summary => $"Shutdown participant '{ParticipantId}' started ({Phase})";
}

public sealed record ShutdownParticipantCompleted(string AttemptId, string ParticipantId, double ElapsedMs) : DomainEvent
{
    public override string EventName => "shutdown.participant.completed";
    public override string Summary => $"Shutdown participant '{ParticipantId}' completed in {ElapsedMs:0} ms";
}

public sealed record ShutdownParticipantFailed(string AttemptId, string ParticipantId, string Kind, bool Critical) : DomainEvent
{
    public override string EventName => "shutdown.participant.failed";
    public override string Summary => $"Shutdown participant '{ParticipantId}' failed ({Kind}; critical: {Critical})";
}

public sealed record ShutdownParticipantTimedOut(string AttemptId, string ParticipantId, double GracefulMs) : DomainEvent
{
    public override string EventName => "shutdown.participant.timed_out";
    public override string Summary => $"Shutdown participant '{ParticipantId}' exceeded its {GracefulMs:0} ms graceful window";
}

public sealed record ShutdownParticipantForceStopped(string AttemptId, string ParticipantId) : DomainEvent
{
    public override string EventName => "shutdown.participant.force_stopped";
    public override string Summary => $"Shutdown participant '{ParticipantId}' was force-stopped";
}

public sealed record ShutdownFlushFailed(string AttemptId, string Category) : DomainEvent
{
    public override string EventName => "shutdown.flush.failed";
    public override string Summary => $"Shutdown flush failed for '{Category}' (recovery marker written)";
}

public sealed record ShutdownCompleted(string AttemptId, ShutdownOutcome Outcome, double ElapsedMs, int Failures) : DomainEvent
{
    public override string EventName => "shutdown.completed";
    public override string Summary => $"Shutdown completed: {Outcome} in {ElapsedMs:0} ms ({Failures} failures)";
}

public sealed record PreviousShutdownIncomplete(string PreviousAttemptId, ShutdownPhase LastCompletedPhase) : DomainEvent
{
    public override string EventName => "shutdown.previous.incomplete";
    public override string Summary => $"Previous shutdown {PreviousAttemptId} was incomplete (last phase: {LastCompletedPhase})";
}

public sealed record StartupRecoveryCompleted(int OrphansCleaned, int TasksReconciled, int Warnings) : DomainEvent
{
    public override string EventName => "shutdown.recovery.completed";
    public override string Summary => $"Startup recovery completed: {OrphansCleaned} orphan(s) cleaned, {TasksReconciled} task(s) reconciled, {Warnings} warning(s)";
}
