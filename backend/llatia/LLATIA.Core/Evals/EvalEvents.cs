
using LLATIA.Core.Events;

namespace LLATIA.Core.Evals;

public sealed record EvalRunStartedEvent(string RunId, string SuiteId, string Mode, int Cases) : DomainEvent
{
    public override string EventName => "EvalRunStarted";
    public override string Summary => $"Eval run {RunId} started: {SuiteId} [{Mode}], {Cases} case(s)";
}

public sealed record EvalCaseStartedEvent(string RunId, string CaseId, string Kind) : DomainEvent
{
    public override string EventName => "EvalCaseStarted";
    public override string Summary => $"Eval case started {CaseId} ({Kind})";
}

public sealed record EvalCaseCompletedEvent(string RunId, string CaseId, string Outcome) : DomainEvent
{
    public override string EventName => "EvalCaseCompleted";
    public override string Summary => $"Eval case {CaseId} → {Outcome}";
}

public sealed record EvalRunCompletedEvent(string RunId, string SuiteId, int Passed, int Failed, int Warned, int Skipped) : DomainEvent
{
    public override string EventName => "EvalRunCompleted";
    public override string Summary => $"Eval run {RunId} completed: {Passed} pass / {Failed} fail / {Warned} warn / {Skipped} skipped";
}

public sealed record EvalRunFailedEvent(string RunId, string SuiteId, string Reason) : DomainEvent
{
    public override string EventName => "EvalRunFailed";
    public override string Summary => $"Eval run {RunId} failed: {Reason}";
}

public sealed record ReplayEvalRunCompletedEvent(
    string RunId,
    string CaseId,
    int Turns,
    int SuccessfulTurns,
    bool Stable) : DomainEvent
{
    public override string EventName => "ReplayEvalRunCompleted";
    public override string Summary =>
        $"Replay {RunId} completed: {SuccessfulTurns}/{Turns} successful, stable={Stable}";
}
