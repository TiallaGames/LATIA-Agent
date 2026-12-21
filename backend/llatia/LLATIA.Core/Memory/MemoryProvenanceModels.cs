
using System;
using System.Collections.Generic;
using LLATIA.Core.Agents;
using LLATIA.Core.Events;

namespace LLATIA.Core.Memory;

public enum MemorySourceKind
{
    UnknownLegacy = 0,
    ChatMessage = 1,
    ConversationSummary = 2,
    UserCorrection = 3,
    UserFeedback = 4,
    ToolTrace = 5,
    AgentTask = 6,
    Artifact = 7,
    WebUrl = 8,
    BrowserSnapshot = 9,
    ResearchEvidence = 10,
    MemoryCurationProposal = 11,
    SkillLearningDraft = 12,
    ManualEntry = 13,
    ImportedPersona = 14,
    ImportedProfile = 15,
}

public sealed class MemorySourceRef
{
    public MemorySourceKind Kind { get; set; } = MemorySourceKind.UnknownLegacy;
    public string? SourceId { get; set; }
    public string? Title { get; set; }
    public string? Url { get; set; }
    public string? ContentHash { get; set; }
    public DateTime? SourceTimestampUtc { get; set; }
}

public sealed class MemoryExtractionInfo
{
    public DateTime? CapturedAtUtc { get; set; }
    public DateTime? ExtractedAtUtc { get; set; }
    public int SchemaVersion { get; set; } = 1;
    public string? ExtractionVersion { get; set; }
    public string? ExtractorModelId { get; set; }
    public string? ExtractorProvider { get; set; }
    public double Confidence { get; set; } = 1.0;
}

public sealed class MemorySupportEvidence
{
    public string? RefId { get; set; }
    public MemorySourceKind Kind { get; set; } = MemorySourceKind.Artifact;
    public string? Summary { get; set; }
    public bool Supports { get; set; } = true;
    public DateTime AddedUtc { get; set; } = DateTime.UtcNow;
}

public sealed class MemoryRevision
{
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public MemorySourceKind Actor { get; set; } = MemorySourceKind.UnknownLegacy;
    public string? ActorId { get; set; }
    public string Action { get; set; } = "";
    public string? ChangedFields { get; set; }
    public string? PreviousSummary { get; set; }
    public string? NewSummary { get; set; }
    public string? CheckpointId { get; set; }
}

public sealed class MemoryProvenance
{
    public int SchemaVersion { get; set; } = 1;
    public MemorySourceKind CreatedBy { get; set; } = MemorySourceKind.UnknownLegacy;
    public MemorySourceKind UpdatedBy { get; set; } = MemorySourceKind.UnknownLegacy;
    public List<MemorySourceRef> Sources { get; set; } = new();
    public MemoryExtractionInfo? Extraction { get; set; }
    public List<MemorySupportEvidence> Evidence { get; set; } = new();
    public List<MemoryRevision> Revisions { get; set; } = new();
    public string? TaskId { get; set; }
    public string? CorrelationId { get; set; }
    public string? TraceId { get; set; }
    public string? ArtifactId { get; set; }
    public bool IsLegacy { get; set; }
}

public sealed record MemoryProvenanceSummary(
    MemorySourceKind SourceKind,
    string TrustLabel,
    DateTime? ExtractedAtUtc,
    int SupportCount,
    int ConflictCount,
    bool HasConflict,
    bool IsLegacy,
    int RevisionCount,
    string SimpleSource);

public sealed record MemoryProvenancePolicy
{
    public int MaxSources { get; init; } = 8;
    public int MaxEvidence { get; init; } = 12;
    public int MaxRevisions { get; init; } = 16;
    public int MaxSummaryChars { get; init; } = 200;
    public int MaxTitleChars { get; init; } = 120;

    public static MemoryProvenancePolicy Default { get; } = new();

    public MemoryProvenancePolicy Normalized() => this with
    {
        MaxSources = Math.Clamp(MaxSources, 1, 32),
        MaxEvidence = Math.Clamp(MaxEvidence, 1, 64),
        MaxRevisions = Math.Clamp(MaxRevisions, 2, 64),
        MaxSummaryChars = Math.Clamp(MaxSummaryChars, 40, 1000),
        MaxTitleChars = Math.Clamp(MaxTitleChars, 20, 400),
    };
}


public static class MemoryProvenanceWriter
{
    public static MemoryProvenance ProvenanceOrLegacy(SemanticMemoryRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Provenance is { } p) return p;

        var legacy = new MemoryProvenance
        {
            IsLegacy = true,
            CreatedBy = !string.IsNullOrEmpty(record.SourceUrl) ? MemorySourceKind.WebUrl
                      : record.SourceMessageIds is { Count: > 0 } || record.SourceMessageId is not null || !string.IsNullOrEmpty(record.OriginSessionId)
                        ? MemorySourceKind.ChatMessage
                        : MemorySourceKind.UnknownLegacy,
            UpdatedBy = MemorySourceKind.UnknownLegacy,
            TraceId = record.SourceTraceId,
            ArtifactId = record.SourceArtifactId,
            Extraction = new MemoryExtractionInfo
            {
                ExtractedAtUtc = record.CreatedUtc,
                ExtractionVersion = record.ExtractionVersion,
                Confidence = record.Confidence,
                SchemaVersion = record.SchemaVersion,
            },
        };
        if (!string.IsNullOrEmpty(record.OriginSessionId))
            legacy.Sources.Add(new MemorySourceRef { Kind = MemorySourceKind.ChatMessage, SourceId = record.OriginSessionId, Title = "chat session (legacy ref)" });
        if (!string.IsNullOrEmpty(record.SourceUrl))
            legacy.Sources.Add(new MemorySourceRef { Kind = MemorySourceKind.WebUrl, Url = record.SourceUrl, Title = "web source (legacy ref)" });
        if (!string.IsNullOrEmpty(record.SourceArtifactId))
            legacy.Sources.Add(new MemorySourceRef { Kind = MemorySourceKind.Artifact, SourceId = record.SourceArtifactId, Title = "artifact (legacy ref)" });
        return legacy;
    }

    public static void Attach(SemanticMemoryRecord record, MemoryProvenance provenance, MemoryProvenancePolicy? policy = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(provenance);
        var pol = (policy ?? MemoryProvenancePolicy.Default).Normalized();

        if (provenance.Sources.Count > pol.MaxSources)
            provenance.Sources = provenance.Sources.GetRange(0, pol.MaxSources);
        foreach (var s in provenance.Sources)
        {
            s.Title = Bound(SecretRedactor.Redact(s.Title), pol.MaxTitleChars);
            s.Url = Bound(SecretRedactor.Redact(s.Url), pol.MaxTitleChars);
        }
        if (provenance.Evidence.Count > pol.MaxEvidence)
            provenance.Evidence = provenance.Evidence.GetRange(0, pol.MaxEvidence);
        foreach (var e in provenance.Evidence)
            e.Summary = Bound(SecretRedactor.Redact(e.Summary), pol.MaxSummaryChars);
        TrimRevisions(provenance, pol);

        record.Provenance = provenance;
    }

    public static MemoryRevision Revise(
        SemanticMemoryRecord record, MemorySourceKind actor, string? actorId, string action,
        string? changedFields = null, string? previousSummary = null, string? newSummary = null,
        string? checkpointId = null, MemoryProvenancePolicy? policy = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        var pol = (policy ?? MemoryProvenancePolicy.Default).Normalized();
        var p = record.Provenance ?? ProvenanceOrLegacy(record);

        var rev = new MemoryRevision
        {
            Actor = actor,
            ActorId = actorId,
            Action = Bound(action, 60) ?? "",
            ChangedFields = Bound(changedFields, 120),
            PreviousSummary = Bound(SecretRedactor.Redact(previousSummary), pol.MaxSummaryChars),
            NewSummary = Bound(SecretRedactor.Redact(newSummary), pol.MaxSummaryChars),
            CheckpointId = checkpointId,
        };
        p.Revisions.Add(rev);
        p.UpdatedBy = actor;
        TrimRevisions(p, pol);
        record.Provenance = p;
        return rev;
    }

    public static void LinkSource(SemanticMemoryRecord record, MemorySourceRef source, MemoryProvenancePolicy? policy = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(source);
        var pol = (policy ?? MemoryProvenancePolicy.Default).Normalized();
        var p = record.Provenance ?? ProvenanceOrLegacy(record);

        source.Title = Bound(SecretRedactor.Redact(source.Title), pol.MaxTitleChars);
        source.Url = Bound(SecretRedactor.Redact(source.Url), pol.MaxTitleChars);
        p.Sources.Add(source);
        if (p.Sources.Count > pol.MaxSources) p.Sources.RemoveAt(0);
        record.Provenance = p;
    }

    public static MemoryProvenanceSummary Summarize(SemanticMemoryRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var p = ProvenanceOrLegacy(record);
        int support = 0, conflict = 0;
        foreach (var e in p.Evidence) { if (e.Supports) support++; else conflict++; }

        return new MemoryProvenanceSummary(
            p.CreatedBy,
            record.Trust.ToString(),
            p.Extraction?.ExtractedAtUtc,
            support,
            conflict,
            conflict > 0 || !string.IsNullOrEmpty(record.ConflictGroupId),
            p.IsLegacy,
            p.Revisions.Count,
            SimpleSourceLabel(p.CreatedBy));
    }

    public static string SimpleSourceLabel(MemorySourceKind kind) => kind switch
    {
        MemorySourceKind.UserCorrection or MemorySourceKind.ManualEntry => "you told me",
        MemorySourceKind.UserFeedback => "your feedback",
        MemorySourceKind.ChatMessage or MemorySourceKind.ConversationSummary => "chat history",
        MemorySourceKind.WebUrl or MemorySourceKind.BrowserSnapshot => "the web",
        MemorySourceKind.ResearchEvidence => "research",
        MemorySourceKind.ToolTrace or MemorySourceKind.AgentTask => "an agent task",
        MemorySourceKind.Artifact => "a saved report",
        MemorySourceKind.MemoryCurationProposal => "memory curation",
        MemorySourceKind.SkillLearningDraft => "skill learning",
        MemorySourceKind.ImportedPersona or MemorySourceKind.ImportedProfile => "imported",
        _ => "an older memory (source unknown)",
    };

    private static void TrimRevisions(MemoryProvenance p, MemoryProvenancePolicy pol)
    {
        while (p.Revisions.Count > pol.MaxRevisions)
            p.Revisions.RemoveAt(1);
    }

    private static string? Bound(string? s, int max)
        => string.IsNullOrEmpty(s) ? s : (s!.Length <= max ? s : s[..max] + "…");
}


public sealed record MemoryProvenanceAttachedEvent(string SourceKindName, int SourceCount, string Layer) : DomainEvent
{
    public override string EventName => "MemoryProvenanceAttached";
    public override string Summary => $"Memory provenance attached ({SourceKindName}; {SourceCount} source ref(s); {Layer})";
}

public sealed record MemoryRevisionRecordedEvent(string Action, string ActorKindName) : DomainEvent
{
    public override string EventName => "MemoryRevisionRecorded";
    public override string Summary => $"Memory revision recorded: {Action} by {ActorKindName}";
}

public sealed record MemorySourceLinkedEvent(string SourceKindName) : DomainEvent
{
    public override string EventName => "MemorySourceLinked";
    public override string Summary => $"Memory source linked ({SourceKindName})";
}

public sealed record MemoryProvenanceMissingEvent(string Writer) : DomainEvent
{
    public override string EventName => "MemoryProvenanceMissing";
    public override string Summary => $"Memory stored WITHOUT provenance (writer: {Writer}) — legacy view will be synthesized";
}
