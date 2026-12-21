
using LLATIA.Core.Events;

namespace LLATIA.Core.Learning;

public sealed record AgentLearningRunStarted(string RunId, LearningSignalSource TriggerSource, int SignalCount) : DomainEvent
{
    public override string EventName => "learning.run.started";
    public override string Summary => $"Learning run started ({TriggerSource}; {SignalCount} signal(s))";
}

public sealed record AgentLearningSignalCollected(string RunId, LearningSignalSource SignalSource, bool UserAuthored) : DomainEvent
{
    public override string EventName => "learning.signal.collected";
    public override string Summary => $"Learning signal collected ({SignalSource}{(UserAuthored ? "; user-authored" : "")})";
}

public sealed record AgentLearningProposalCreated(string ProposalId, LearningProposalType Type, LearningRiskLevel Risk, bool RequiresReview) : DomainEvent
{
    public override string EventName => "learning.proposal.created";
    public override string Summary => $"Learning proposal created ({Type}; risk {Risk}{(RequiresReview ? "; review required" : "")})";
}

public sealed record AgentLearningProposalApproved(string ProposalId, LearningProposalType Type) : DomainEvent
{
    public override string EventName => "learning.proposal.approved";
    public override string Summary => $"Learning proposal approved ({Type})";
}

public sealed record AgentLearningProposalRejected(string ProposalId, LearningProposalType Type) : DomainEvent
{
    public override string EventName => "learning.proposal.rejected";
    public override string Summary => $"Learning proposal rejected ({Type})";
}

public sealed record AgentLearningProposalApplied(string ProposalId, LearningProposalType Type, string AppliedRefKind, bool AutoApplied) : DomainEvent
{
    public override string EventName => "learning.proposal.applied";
    public override string Summary => $"Learning proposal applied ({Type} → {AppliedRefKind}{(AutoApplied ? "; auto" : "")})";
}

public sealed record AgentLearningEffectivenessRecorded(string LearningItemId, string UsedAs, string Outcome) : DomainEvent
{
    public override string EventName => "learning.effectiveness.recorded";
    public override string Summary => $"Learning effectiveness recorded ({UsedAs}: {Outcome})";
}

public sealed record AgentLearningDecayApplied(int ExpiredProposals, int LowValueItems) : DomainEvent
{
    public override string EventName => "learning.decay.applied";
    public override string Summary => $"Learning decay pass: {ExpiredProposals} expired, {LowValueItems} low-value";
}

public sealed record AgentLearningRunCompleted(string RunId, int ProposalsCreated, int AutoApplied, int NoLearning, double ElapsedMs) : DomainEvent
{
    public override string EventName => "learning.run.completed";
    public override string Summary => $"Learning run completed: {ProposalsCreated} proposal(s), {AutoApplied} auto-applied, {NoLearning} no-learning in {ElapsedMs:0} ms";
}

public sealed record AgentLearningRunFailed(string RunId, string Reason) : DomainEvent
{
    public override string EventName => "learning.run.failed";
    public override string Summary => $"Learning run failed ({Reason})";
}
