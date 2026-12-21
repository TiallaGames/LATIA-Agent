
using System;
using System.Collections.Generic;
using System.Linq;
using LLATIA.Core.Events;
using LLATIA.Core.Memory;
using SharedTrust = LLATIA.Trust;

namespace LLATIA.Core.Trust;

public enum InformationTrust
{
    TrustedSystem = 0,
    ExplicitUserStatement = 1,
    UserApproved = 2,
    UserCorrected = 3,
    VerifiedResearch = 4,
    CorroboratedExternal = 5,
    ProjectLocal = 6,
    ModelInferred = 7,
    UnverifiedExternal = 8,
    WebUntrusted = 9,
    ToolUntrusted = 10,
    ConnectorUntrusted = 11,
    ImportedUntrusted = 12,
    Rejected = 13,
    Quarantined = 14
}

public enum TrustEscalationSignal
{
    None = 0,
    ExplicitUserApproval = 1,
    UserCorrection = 2,
    IndependentCorroboration = 3,
    VerifiedResearch = 4
}

public enum TrustVerificationStatus { Unverified = 0, UserApproved = 1, Corroborated = 2, Verified = 3, Conflicted = 4 }

public static class InformationTrustPolicy
{
    public static bool IsBlocked(InformationTrust t)
        => SharedTrust.TrustPolicy.IsBlocked(ToShared(t));

    public static bool IsUntrusted(InformationTrust t)
        => SharedTrust.TrustPolicy.IsUntrusted(ToShared(t));

    public static bool EligibleForRetrieval(InformationTrust t)
        => SharedTrust.TrustPolicy.EligibleForRetrieval(ToShared(t));

    public static bool Authoritative(InformationTrust t)
        => SharedTrust.TrustPolicy.Authoritative(ToShared(t));

    public static InformationTrust DeriveCeiling(IEnumerable<InformationTrust> inputs)
        => FromShared(SharedTrust.TrustPolicy.DeriveCeiling(inputs.Select(ToShared)));

    public static InformationTrust Clamp(InformationTrust requested, InformationTrust ceiling)
        => FromShared(SharedTrust.TrustPolicy.Clamp(ToShared(requested), ToShared(ceiling)));

    public static InformationTrust Escalate(InformationTrust current, TrustEscalationSignal signal, out bool accepted)
        => FromShared(SharedTrust.TrustPolicy.Escalate(
            ToShared(current),
            (SharedTrust.TrustEscalationSignal)(int)signal,
            out accepted));

    public static MemoryTrust ToMemoryTrust(InformationTrust t)
    {
        if (IsBlocked(t)) return MemoryTrust.Untrusted;
        if (t <= InformationTrust.UserCorrected) return MemoryTrust.Verified;
        if (t <= InformationTrust.ModelInferred) return MemoryTrust.Normal;
        return MemoryTrust.Low;
    }

    public static InformationTrust FromMemoryTrust(MemoryTrust t) => t switch
    {
        MemoryTrust.Verified => InformationTrust.UserApproved,
        MemoryTrust.Normal => InformationTrust.ModelInferred,
        MemoryTrust.Low => InformationTrust.UnverifiedExternal,
        _ => InformationTrust.Quarantined,
    };

    internal static SharedTrust.TrustLevel ToShared(InformationTrust trust)
        => (SharedTrust.TrustLevel)(int)trust;

    internal static InformationTrust FromShared(SharedTrust.TrustLevel trust)
        => (InformationTrust)(int)trust;
}


public sealed record TrustLineageRef(string Kind, string Id);

public sealed record InformationLineage
{
    public string SourceKind { get; init; } = "unknown";
    public string? SourceId { get; init; }
    public string? ParentArtifactId { get; init; }
    public string? ParentTaskId { get; init; }
    public string? ParentTraceId { get; init; }
    public string? CorrelationId { get; init; }
    public DateTimeOffset CapturedUtc { get; init; } = DateTimeOffset.UtcNow;

    public string? ContentHash { get; init; }

    public InformationTrust Trust { get; init; } = InformationTrust.UnverifiedExternal;
    public TrustVerificationStatus Verification { get; init; } = TrustVerificationStatus.Unverified;

    public IReadOnlyList<TrustLineageRef> SupportingRefs { get; init; } = Array.Empty<TrustLineageRef>();
    public IReadOnlyList<TrustLineageRef> ConflictingRefs { get; init; } = Array.Empty<TrustLineageRef>();

    public IReadOnlyList<string> Stages { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> ReviewDecisions { get; init; } = Array.Empty<string>();

    public const int MaxRefs = 12;
    public const int MaxStages = 10;

    public InformationLineage Derive(string stage, InformationTrust requested)
    {
        var ceiling = InformationTrustPolicy.DeriveCeiling(new[] { Trust });
        return this with
        {
            Trust = InformationTrustPolicy.Clamp(requested, ceiling),
            Stages = Stages.Concat(new[] { stage }).TakeLast(MaxStages).ToList(),
            CapturedUtc = DateTimeOffset.UtcNow,
        };
    }
}

public static class ContentSignature
{
    public static string Compute(string? content) => SharedTrust.ContentSignature.Compute(content);
}


public enum TrustPathAdoption { Enforced = 0, PartiallyEnforced = 1, Pending = 2 }

public sealed record TrustTransformationRule(
    string PathId,
    string From,
    string To,
    string Rule,
    TrustPathAdoption Adoption,
    string EnforcementLocation);

public static class TrustTransformationCatalog
{
    public static IReadOnlyList<TrustTransformationRule> Build() => new[]
    {
        new TrustTransformationRule("web.to.evidence", "Web/Browser content", "Research evidence",
            "evidence trust = source trust (Web/Untrusted); never raised by capture",
            TrustPathAdoption.Enforced, "ResearchOrchestrator source trust + ResearchVerification"),
        new TrustTransformationRule("evidence.to.summary", "Research evidence", "Research summary",
            "summary trust ≤ evidence ceiling; VerifiedResearch only via diverse independent support",
            TrustPathAdoption.Enforced, "ResearchVerification.Assess"),
        new TrustTransformationRule("tool.to.answer", "Tool result", "Agent final answer",
            "boundary-wrapped data, never instructions; flags propagate on the envelope",
            TrustPathAdoption.Enforced, "ToolObservationBoundary.Wrap"),
        new TrustTransformationRule("trace.to.skill", "Tool trace", "Skill Learning draft",
            "flagged/contaminated traces must not seed drafts; drafts ship disabled",
            TrustPathAdoption.PartiallyEnforced, "SkillLearningService (disabled drafts); flag filter pending"),
        new TrustTransformationRule("activity.to.candidate", "Chat/agent activity", "Dreaming memory candidate",
            "candidate trustLevel from extractor maps via DreamingMemoryJson.MapTrust; PII gate fail-closed",
            TrustPathAdoption.Enforced, "MemoryIngestionService gate + DreamingMemoryJson.MapTrust"),
        new TrustTransformationRule("candidate.to.memory", "Dreaming candidate", "Active memory",
            "memory-write gate: scrub→provenance→trust ceiling→temporal→controls→quarantine→policy",
            TrustPathAdoption.Enforced, "MemoryWriteGate.Evaluate"),
        new TrustTransformationRule("memory.to.summary", "Memory", "User-visible summary",
            "excluded classes (quarantined/rejected/sensitive/dont_mention/expired) never summarized",
            TrustPathAdoption.Enforced, "DreamingMemoryContext.BuildSummaryValues"),
        new TrustTransformationRule("memory.to.learning", "Memory/trace", "Agent Learning proposal",
            "untrusted sources never low-risk/unreviewed; secrets rejected; suppression honored",
            TrustPathAdoption.Enforced, "LearningClassifier + AgentLearningService gates"),
        new TrustTransformationRule("learning.to.destination", "Learning proposal", "Skill/persona/eval/memory",
            "destinations disabled/review-only; memory route through the write gate + execution guard",
            TrustPathAdoption.Enforced, "AgentLearningService.ApplyAsync"),
        new TrustTransformationRule("subagent.to.aggregate", "Subagent result", "Supervisor aggregation",
            "advisory results; child outputs remain data; depth/count capped",
            TrustPathAdoption.PartiallyEnforced, "SubagentCoordinator (advisory); explicit trust tag pending"),
        new TrustTransformationRule("import.to.definition", "Imported package content", "Persona/skill/plugin/connector",
            "imports validate + ship disabled; ImportedUntrusted until user enablement",
            TrustPathAdoption.PartiallyEnforced, "Plugin/persona validators; unified trust tag pending"),
    };
}


public sealed record InformationTrustClassified(string SourceKind, InformationTrust Trust) : DomainEvent
{
    public override string EventName => "trust.classified";
    public override string Summary => $"Information classified: {SourceKind} → {Trust}";
}

public sealed record InformationTrustChanged(string RefId, InformationTrust From, InformationTrust To, string ReasonCode) : DomainEvent
{
    public override string EventName => "trust.changed";
    public override string Summary => $"Trust changed {From} → {To} ({ReasonCode})";
}

public sealed record ProvenanceMissing(string Writer, string SourceKind) : DomainEvent
{
    public override string EventName => "trust.provenance.missing";
    public override string Summary => $"Missing provenance on {Writer} write ({SourceKind}) — defaulted to low trust";
}

public sealed record ProvenanceLinked(string RefId, int SupportingRefs, int ConflictingRefs) : DomainEvent
{
    public override string EventName => "trust.provenance.linked";
    public override string Summary => $"Provenance linked ({SupportingRefs} supporting, {ConflictingRefs} conflicting)";
}

public sealed record TrustEscalationRejected(InformationTrust From, InformationTrust Requested, string ReasonCode) : DomainEvent
{
    public override string EventName => "trust.escalation.rejected";
    public override string Summary => $"Trust escalation rejected: {From} → {Requested} ({ReasonCode})";
}

public sealed record ContaminationDetected(string SourceKind, string ReasonCode) : DomainEvent
{
    public override string EventName => "trust.contamination.detected";
    public override string Summary => $"Contamination detected in {SourceKind} ({ReasonCode})";
}

public sealed record InformationQuarantined(string SourceKind, string ReasonCode) : DomainEvent
{
    public override string EventName => "trust.quarantined";
    public override string Summary => $"Information quarantined ({SourceKind}: {ReasonCode})";
}

public sealed record QuarantineReviewed(string EntryId, bool Released) : DomainEvent
{
    public override string EventName => "trust.quarantine.reviewed";
    public override string Summary => $"Quarantine entry {(Released ? "released" : "rejected")} after review";
}

public sealed record ContaminationScanCompleted(int Scanned, int Findings) : DomainEvent
{
    public override string EventName => "trust.scan.completed";
    public override string Summary => $"Contamination scan: {Findings} finding(s) across {Scanned} item(s)";
}

public sealed record ContaminationRepairApplied(string FindingKind, string Action) : DomainEvent
{
    public override string EventName => "trust.repair.applied";
    public override string Summary => $"Contamination repair applied ({FindingKind} → {Action})";
}

public sealed record ConflictingEvidenceDetected(string SourceKind, int Conflicts) : DomainEvent
{
    public override string EventName => "trust.conflict.detected";
    public override string Summary => $"Conflicting evidence detected ({SourceKind}: {Conflicts})";
}
