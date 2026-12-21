
using LLATIA.Core.Events;

namespace LLATIA.Core.Research;

public sealed record ResearchStartedEvent(string RunId, string Mode) : DomainEvent
{
    public override string EventName => "ResearchStarted";
    public override string Summary => $"Research started ({Mode})";
}

public sealed record ResearchPlanCreatedEvent(string RunId, int Questions, int Queries) : DomainEvent
{
    public override string EventName => "ResearchPlanCreated";
    public override string Summary => $"Research plan: {Questions} question(s), {Queries} query(ies)";
}

public sealed record ResearchSourceFoundEvent(string RunId, string Kind, string Where) : DomainEvent
{
    public override string EventName => "ResearchSourceFound";
    public override string Summary => $"Source found [{Kind}] {Where}";
}

public sealed record ResearchSourceInspectedEvent(string RunId, string Host) : DomainEvent
{
    public override string EventName => "ResearchSourceInspected";
    public override string Summary => $"Page inspected (read-only): {Host}";
}

public sealed record ResearchEvidenceSelectedEvent(string RunId, int Evidence, int Discarded) : DomainEvent
{
    public override string EventName => "ResearchEvidenceSelected";
    public override string Summary => $"Evidence selected: {Evidence} kept, {Discarded} discarded";
}

public sealed record ResearchSynthesisCompletedEvent(string RunId, int Citations, bool LlmGenerated) : DomainEvent
{
    public override string EventName => "ResearchSynthesisCompleted";
    public override string Summary => $"Synthesis complete: {Citations} citation(s)" + (LlmGenerated ? " (LLM)" : " (structured)");
}

public sealed record ResearchCompletedEvent(string RunId, int Sources, int Citations) : DomainEvent
{
    public override string EventName => "ResearchCompleted";
    public override string Summary => $"Research complete: {Sources} source(s), {Citations} citation(s)";
}

public sealed record ResearchFailedEvent(string RunId, string Reason) : DomainEvent
{
    public override string EventName => "ResearchFailed";
    public override string Summary => $"Research failed: {Reason}";
}
