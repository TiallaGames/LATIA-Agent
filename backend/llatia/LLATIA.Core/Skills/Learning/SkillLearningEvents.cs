
using LLATIA.Core.Events;

namespace LLATIA.Core.Skills.Learning;

public sealed record SkillLearningStartedEvent(string RunId) : DomainEvent
{
    public override string EventName => "SkillLearningStarted";
    public override string Summary => "Skill learning scan started";
}

public sealed record SkillLearningCandidateFoundEvent(string Source, string SignalKey) : DomainEvent
{
    public override string EventName => "SkillLearningCandidateFound";
    public override string Summary => $"Skill candidate found [{Source}]";
}

public sealed record SkillLearningProposalCreatedEvent(string ProposalId, string SkillName, string Source, string Risk) : DomainEvent
{
    public override string EventName => "SkillLearningProposalCreated";
    public override string Summary => $"Skill draft proposed: {SkillName} [{Source}/{Risk}]";
}

public sealed record SkillLearningProposalApprovedEvent(string ProposalId, string SkillName) : DomainEvent
{
    public override string EventName => "SkillLearningProposalApproved";
    public override string Summary => $"Skill draft approved: {SkillName}";
}

public sealed record SkillLearningProposalRejectedEvent(string ProposalId, string SkillName) : DomainEvent
{
    public override string EventName => "SkillLearningProposalRejected";
    public override string Summary => $"Skill draft rejected: {SkillName}";
}

public sealed record SkillLearningCompletedEvent(string RunId, int ProposalsCreated) : DomainEvent
{
    public override string EventName => "SkillLearningCompleted";
    public override string Summary => $"Skill learning complete: {ProposalsCreated} draft(s)";
}

public sealed record SkillLearningFailedEvent(string RunId, string Reason) : DomainEvent
{
    public override string EventName => "SkillLearningFailed";
    public override string Summary => $"Skill learning failed: {Reason}";
}
