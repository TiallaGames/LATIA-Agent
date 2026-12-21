using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Events;

namespace LLATIA.Core.Lifecycle
{

    public enum HostLifecycleState
    {
        NotStarted = 0, Starting = 1, Running = 2, Degraded = 3, Stopping = 4, Stopped = 5, Failed = 6,
    }

    public enum ServiceLifecycleState
    {
        NotInitialized = 0, Initializing = 1, Ready = 2, Degraded = 3, Unavailable = 4,
        Stopping = 5, Stopped = 6, Failed = 7,
    }

    public enum LifecyclePhase
    {
        LoadSettings, ValidateConfiguration, InitializeStorage, InitializeAi, InitializeMemory,
        InitializeAgentRuntime, InitializeExtensions, InitializePersona,
        StartLocalApi, StartIpc, StartBackgroundServices, Ready,
        ShutdownBackgroundServices, StopIpc, StopLocalApi, StopConnectors,
        FlushStores, DisposeModel, CompleteShutdown,
    }

    public sealed record LifecycleDegradedReason(string Code, string Message, string? Participant = null);

    public sealed record LifecycleTransition(
        HostLifecycleState From, HostLifecycleState To, LifecyclePhase Phase, string? Reason = null);

    public sealed record LifecycleTransitionResult(bool Success, HostLifecycleState State, string? Error = null);

    public sealed record LifecycleParticipant(
        string Id,
        string DisplayName,
        bool IsRequired,
        LifecyclePhase StartPhase,
        LifecyclePhase StopPhase,
        int Order = 0);

    public interface IHostedLifecycleParticipant
    {
        LifecycleParticipant Descriptor { get; }
        ServiceLifecycleState GetState();
        Task StopAsync(CancellationToken ct);
    }

    public sealed class DelegateLifecycleParticipant : IHostedLifecycleParticipant
    {
        private readonly Func<ServiceLifecycleState> _getState;
        private readonly Func<CancellationToken, Task>? _stop;

        public DelegateLifecycleParticipant(LifecycleParticipant descriptor,
            Func<ServiceLifecycleState> getState, Func<CancellationToken, Task>? stop = null)
        { Descriptor = descriptor; _getState = getState; _stop = stop; }

        public LifecycleParticipant Descriptor { get; }

        public ServiceLifecycleState GetState()
        {
            try { return _getState(); }
            catch { return ServiceLifecycleState.Failed; }
        }

        public Task StopAsync(CancellationToken ct) => _stop?.Invoke(ct) ?? Task.CompletedTask;
    }

    public sealed record LifecycleParticipantState(
        string Id, string DisplayName, bool IsRequired, ServiceLifecycleState State);

    public sealed record LifecycleShutdownProgress(LifecyclePhase CurrentPhase, int CompletedPhases, int TotalPhases);

    public sealed record LifecycleSnapshot(
        HostLifecycleState HostState,
        LifecyclePhase CurrentPhase,
        IReadOnlyList<LifecycleParticipantState> Participants,
        string ReadinessSummary,
        IReadOnlyList<LifecycleDegradedReason> DegradedReasons,
        DateTimeOffset LastTransitionUtc,
        IReadOnlyList<string> ActiveBlockers,
        LifecycleShutdownProgress? ShutdownProgress,
        string? ErrorSummary)
    {
        public string PlainSummary() => HostState switch
        {
            HostLifecycleState.NotStarted => "Starting up…",
            HostLifecycleState.Starting => "Starting up…",
            HostLifecycleState.Running => "Running normally.",
            HostLifecycleState.Degraded => DegradedReasons.Count > 0
                ? $"Running with {DegradedReasons.Count} issue(s) — see Settings → Health."
                : "Running with warnings.",
            HostLifecycleState.Stopping => "Shutting down…",
            HostLifecycleState.Stopped => "Stopped.",
            HostLifecycleState.Failed => "Something critical failed at startup — see Settings → Health.",
            _ => "Unknown.",
        };
    }

    public sealed record LifecyclePolicy
    {
        public TimeSpan ShutdownPhaseBudget { get; init; } = TimeSpan.FromSeconds(5);

        public bool RefreshHealthOnTransition { get; init; } = true;
    }

    public interface IHostLifecycleService
    {
        HostLifecycleState State { get; }
        LifecyclePhase Phase { get; }

        event Action<LifecycleSnapshot>? Changed;

        void RegisterParticipant(IHostedLifecycleParticipant participant);

        LifecycleSnapshot Snapshot();

        void ReportPhase(LifecyclePhase phase);

        void MarkRunning();

        void MarkFailed(string redactedReason);

        void ApplyHealth(Health.HealthSnapshot snapshot);

        Task<LifecycleTransitionResult> BeginShutdownAsync(CancellationToken ct = default);

        void ReportShutdownPhase(LifecyclePhase phase);

        void CompleteShutdown(string? redactedErrorSummary = null);
    }


    public sealed record HostLifecycleTransitionStarted(HostLifecycleState From, HostLifecycleState To, LifecyclePhase Phase) : DomainEvent
    {
        public override string EventName => "lifecycle.transition.started";
        public override string Summary => $"Lifecycle transition {From} → {To} ({Phase})";
    }

    public sealed record HostLifecycleTransitionCompleted(HostLifecycleState State, LifecyclePhase Phase, double DurationMs) : DomainEvent
    {
        public override string EventName => "lifecycle.transition.completed";
        public override string Summary => $"Lifecycle now {State} ({Phase}) after {DurationMs:0} ms";
    }

    public sealed record HostLifecycleStateChanged(HostLifecycleState Previous, HostLifecycleState Current) : DomainEvent
    {
        public override string EventName => "lifecycle.state.changed";
        public override string Summary => $"Host state changed: {Previous} → {Current}";
    }

    public sealed record ServiceLifecycleStateChanged(string ParticipantId, ServiceLifecycleState Previous, ServiceLifecycleState Current) : DomainEvent
    {
        public override string EventName => "lifecycle.service.changed";
        public override string Summary => $"Service '{ParticipantId}' state: {Previous} → {Current}";
    }

    public sealed record LifecycleParticipantFailed(string ParticipantId, bool IsRequired) : DomainEvent
    {
        public override string EventName => "lifecycle.participant.failed";
        public override string Summary => $"{(IsRequired ? "REQUIRED" : "Optional")} participant '{ParticipantId}' failed";
    }

    public sealed record ShutdownPhaseStarted(LifecyclePhase Phase) : DomainEvent
    {
        public override string EventName => "lifecycle.shutdown.phase.started";
        public override string Summary => $"Shutdown phase started: {Phase}";
    }

    public sealed record ShutdownPhaseCompleted(LifecyclePhase Phase, double DurationMs, bool Succeeded) : DomainEvent
    {
        public override string EventName => "lifecycle.shutdown.phase.completed";
        public override string Summary => $"Shutdown phase {Phase} {(Succeeded ? "completed" : "FAILED")} in {DurationMs:0} ms";
    }
}
