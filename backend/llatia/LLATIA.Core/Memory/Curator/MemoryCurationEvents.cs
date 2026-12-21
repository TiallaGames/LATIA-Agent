
using LLATIA.Core.Events;

namespace LLATIA.Core.Memory.Curator;

public sealed record MemoryCurationStartedEvent(string RunId, bool DryRun) : DomainEvent
{
    public override string EventName => "MemoryCurationStarted";
    public override string Summary => $"Memory curation started ({(DryRun ? "dry-run" : "apply")})";
}

public sealed record MemoryCurationProposalCreatedEvent(string ProposalId, string ProposalType, string Layer, string Risk) : DomainEvent
{
    public override string EventName => "MemoryCurationProposalCreated";
    public override string Summary => $"Curation proposal: {ProposalType} [{Layer}/{Risk}]";
}

public sealed record MemoryCurationProposalAppliedEvent(string ProposalId, string ProposalType, int AffectedCount) : DomainEvent
{
    public override string EventName => "MemoryCurationProposalApplied";
    public override string Summary => $"Curation applied: {ProposalType} ({AffectedCount} item(s))";
}

public sealed record MemoryCurationProposalRejectedEvent(string ProposalId, string ProposalType) : DomainEvent
{
    public override string EventName => "MemoryCurationProposalRejected";
    public override string Summary => $"Curation rejected: {ProposalType}";
}

public sealed record MemoryCurationCompletedEvent(string RunId, int ProposalsCreated) : DomainEvent
{
    public override string EventName => "MemoryCurationCompleted";
    public override string Summary => $"Memory curation complete: {ProposalsCreated} proposal(s)";
}

public sealed record MemoryCurationFailedEvent(string RunId, string Reason) : DomainEvent
{
    public override string EventName => "MemoryCurationFailed";
    public override string Summary => $"Memory curation failed: {Reason}";
}
