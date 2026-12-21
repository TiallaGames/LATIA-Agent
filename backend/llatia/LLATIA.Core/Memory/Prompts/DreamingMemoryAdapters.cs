
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using LLATIA.Core.Memory.Curator;

namespace LLATIA.Core.Memory.Prompts;


public sealed record MemoryRetrievalDecision
{
    public bool ShouldRetrieve { get; init; }
    public string? Reason { get; init; }
    public double Confidence { get; init; }
    public IReadOnlyList<string> Queries { get; init; } = Array.Empty<string>();
    public IReadOnlyList<MemoryLayer> Layers { get; init; } = Array.Empty<MemoryLayer>();
    public IReadOnlyList<string> MemoryTypes { get; init; } = Array.Empty<string>();
    public bool IncludeProceduralSkills { get; init; }
    public bool IncludeWorkingMemory { get; init; }
    public bool RequiresFreshnessCheck { get; init; }
    public string Risk { get; init; } = "low";
    public string? PrivacyNotes { get; init; }
}

public sealed record MemorySynthUpsert
{
    public string? Id { get; init; }
    public MemoryLayer Layer { get; init; } = MemoryLayer.Semantic;
    public string Content { get; init; } = "";
    public string? NormalizedKey { get; init; }
    public string? Type { get; init; }
    public double? Confidence { get; init; }
    public double? Importance { get; init; }
    public string? TrustLevel { get; init; }
    public string? TemporalType { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
}

public sealed record MemorySynthAction(string MemoryId, string? Reason);

public sealed record MemorySynthRejection(string CandidateId, string? Reason);

public sealed record MemorySynthReviewProposal
{
    public string ProposalType { get; init; } = "";
    public IReadOnlyList<string> AffectedMemoryIds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AffectedCandidateIds { get; init; } = Array.Empty<string>();
    public string RiskLevel { get; init; } = "Low";
    public string? Reason { get; init; }
    public string? BeforeSummary { get; init; }
    public string? ProposedAfterSummary { get; init; }
}

public sealed record MemorySynthesisPlan
{
    public IReadOnlyList<MemorySynthUpsert> Upserts { get; init; } = Array.Empty<MemorySynthUpsert>();
    public IReadOnlyList<MemorySynthAction> Supersede { get; init; } = Array.Empty<MemorySynthAction>();
    public IReadOnlyList<MemorySynthAction> Archive { get; init; } = Array.Empty<MemorySynthAction>();
    public IReadOnlyList<MemorySynthAction> MarkSensitive { get; init; } = Array.Empty<MemorySynthAction>();
    public IReadOnlyList<MemorySynthRejection> RejectCandidates { get; init; } = Array.Empty<MemorySynthRejection>();
    public IReadOnlyList<MemorySynthReviewProposal> ReviewProposals { get; init; } = Array.Empty<MemorySynthReviewProposal>();
    public bool ShouldRegenerateSummary { get; init; }
    public string? SummaryReason { get; init; }

    public bool IsEmpty =>
        Upserts.Count == 0 && Supersede.Count == 0 && Archive.Count == 0 && MarkSensitive.Count == 0 &&
        RejectCandidates.Count == 0 && ReviewProposals.Count == 0;
}


public static class DreamingMemoryJson
{
    public static IReadOnlyList<ExtractedMemory> ParseExtractorCandidates(
        string? raw, int maxCandidates = 8, double maxImportance = 2.0)
    {
        var json = ExtractJsonObject(raw);
        if (json is null) return Array.Empty<ExtractedMemory>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("candidates", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return Array.Empty<ExtractedMemory>();

            var list = new List<ExtractedMemory>();
            foreach (var el in arr.EnumerateArray())
            {
                if (list.Count >= maxCandidates) break;
                if (el.ValueKind != JsonValueKind.Object) continue;
                if (!GetBool(el, "shouldStore", true)) continue;

                var content = GetString(el, "content");
                if (string.IsNullOrWhiteSpace(content)) continue;

                var type = GetString(el, "type");
                var subject = GetString(el, "subject");
                var tags = MergeTags(GetStringArray(el, "tags"), type);
                var importance = Math.Clamp(GetDouble(el, "importance", 1.0) ?? 1.0, 0.0, maxImportance);

                list.Add(new ExtractedMemory
                {
                    Kind = MapKind(type),
                    Layer = ParseLayer(el),
                    Key = string.IsNullOrWhiteSpace(subject) ? null : subject!.Trim(),
                    Content = content!.Trim(),
                    Tags = tags,
                    Importance = importance,
                    ShouldStore = true,
                    Subject = subject,
                    Predicate = GetString(el, "predicate"),
                    Value = GetString(el, "value"),
                    Confidence = GetDouble(el, "confidence", null),
                    Sensitivity = GetString(el, "sensitivity"),
                    PiiActionHint = GetString(el, "piiAction"),
                    TrustLevel = GetString(el, "trustLevel"),
                    TemporalType = GetString(el, "temporalType"),
                    ValidFromUtc = GetDate(el, "validFrom"),
                    ValidUntilUtc = GetDate(el, "validUntil"),
                    EvidenceSummary = GetString(el, "evidenceSummary"),
                    SourceMessageIds = GetStringArray(el, "sourceMessageIds"),
                    SourceConversationId = GetString(el, "sourceConversationId"),
                    SourceTaskId = GetString(el, "sourceTaskId"),
                    SourceArtifactIds = GetStringArray(el, "sourceArtifactIds"),
                    CorrelationId = GetString(el, "correlationId"),
                    Reason = GetString(el, "reason"),
                });
            }
            return list;
        }
        catch (JsonException) { return Array.Empty<ExtractedMemory>(); }
    }

    public static MemoryRetrievalDecision? ParseRetrievalDecision(string? raw)
    {
        var json = ExtractJsonObject(raw);
        if (json is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;

            return new MemoryRetrievalDecision
            {
                ShouldRetrieve = GetBool(r, "shouldRetrieve", false),
                Reason = GetString(r, "reason"),
                Confidence = Math.Clamp(GetDouble(r, "confidence", 0.0) ?? 0.0, 0.0, 1.0),
                Queries = GetStringArray(r, "queries") ?? Array.Empty<string>(),
                Layers = ParseLayerList(r, "layers"),
                MemoryTypes = GetStringArray(r, "memoryTypes") ?? Array.Empty<string>(),
                IncludeProceduralSkills = GetBool(r, "includeProceduralSkills", false),
                IncludeWorkingMemory = GetBool(r, "includeWorkingMemory", false),
                RequiresFreshnessCheck = GetBool(r, "requiresFreshnessCheck", false),
                Risk = GetString(r, "risk") ?? "low",
                PrivacyNotes = GetString(r, "privacyNotes"),
            };
        }
        catch (JsonException) { return null; }
    }

    public static MemorySynthesisPlan? ParseSynthesisPlan(string? raw)
    {
        var json = ExtractJsonObject(raw);
        if (json is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;

            return new MemorySynthesisPlan
            {
                Upserts = ParseUpserts(r),
                Supersede = ParseActions(r, "supersede"),
                Archive = ParseActions(r, "archive"),
                MarkSensitive = ParseActions(r, "markSensitive"),
                RejectCandidates = ParseRejections(r),
                ReviewProposals = ParseReviewProposals(r),
                ShouldRegenerateSummary = r.TryGetProperty("summaryUpdate", out var su) && su.ValueKind == JsonValueKind.Object
                    && GetBool(su, "shouldRegenerate", false),
                SummaryReason = r.TryGetProperty("summaryUpdate", out var su2) && su2.ValueKind == JsonValueKind.Object
                    ? GetString(su2, "reason") : null,
            };
        }
        catch (JsonException) { return null; }
    }

    private static IReadOnlyList<MemorySynthUpsert> ParseUpserts(JsonElement r)
    {
        if (!r.TryGetProperty("upserts", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return Array.Empty<MemorySynthUpsert>();
        var list = new List<MemorySynthUpsert>();
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var content = GetString(el, "content");
            if (string.IsNullOrWhiteSpace(content)) continue;
            list.Add(new MemorySynthUpsert
            {
                Id = GetString(el, "id"),
                Layer = ParseLayer(el),
                Content = content!.Trim(),
                NormalizedKey = GetString(el, "normalizedKey"),
                Type = GetString(el, "type"),
                Confidence = GetDouble(el, "confidence", null),
                Importance = GetDouble(el, "importance", null),
                TrustLevel = GetString(el, "trustLevel"),
                TemporalType = GetString(el, "temporalType"),
                Tags = GetStringArray(el, "tags") ?? Array.Empty<string>(),
            });
        }
        return list;
    }

    private static IReadOnlyList<MemorySynthAction> ParseActions(JsonElement r, string prop)
    {
        if (!r.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return Array.Empty<MemorySynthAction>();
        var list = new List<MemorySynthAction>();
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var id = GetString(el, "memoryId");
            if (string.IsNullOrWhiteSpace(id)) continue;
            list.Add(new MemorySynthAction(id!.Trim(), GetString(el, "reason")));
        }
        return list;
    }

    private static IReadOnlyList<MemorySynthRejection> ParseRejections(JsonElement r)
    {
        if (!r.TryGetProperty("rejectCandidates", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return Array.Empty<MemorySynthRejection>();
        var list = new List<MemorySynthRejection>();
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var id = GetString(el, "candidateId");
            if (string.IsNullOrWhiteSpace(id)) continue;
            list.Add(new MemorySynthRejection(id!.Trim(), GetString(el, "reason")));
        }
        return list;
    }

    private static IReadOnlyList<MemorySynthReviewProposal> ParseReviewProposals(JsonElement r)
    {
        if (!r.TryGetProperty("reviewProposals", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return Array.Empty<MemorySynthReviewProposal>();
        var list = new List<MemorySynthReviewProposal>();
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var type = GetString(el, "proposalType");
            if (string.IsNullOrWhiteSpace(type)) continue;
            list.Add(new MemorySynthReviewProposal
            {
                ProposalType = type!.Trim(),
                AffectedMemoryIds = GetStringArray(el, "affectedMemoryIds") ?? Array.Empty<string>(),
                AffectedCandidateIds = GetStringArray(el, "affectedCandidateIds") ?? Array.Empty<string>(),
                RiskLevel = GetString(el, "riskLevel") ?? "Low",
                Reason = GetString(el, "reason"),
                BeforeSummary = GetString(el, "beforeSummary"),
                ProposedAfterSummary = GetString(el, "proposedAfterSummary"),
            });
        }
        return list;
    }

    internal static string? ExtractJsonObject(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var start = s.IndexOf('{');
        var end = s.LastIndexOf('}');
        return (start >= 0 && end > start) ? s.Substring(start, end - start + 1) : null;
    }

    private static MemoryLayer ParseLayer(JsonElement el)
        => MemoryLayerPolicy.Parse(GetString(el, "layer"));

    private static IReadOnlyList<MemoryLayer> ParseLayerList(JsonElement r, string prop)
    {
        var raw = GetStringArray(r, prop);
        if (raw is null || raw.Count == 0) return Array.Empty<MemoryLayer>();
        return raw.Select(MemoryLayerPolicy.Parse).Distinct().ToList();
    }

    private static SemanticMemoryKind MapKind(string? type) => (type ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "preference" => SemanticMemoryKind.Preference,
        "profile" or "location" or "relationship" => SemanticMemoryKind.Entity,
        _ => SemanticMemoryKind.Fact
    };

    public static MemoryTrust MapTrust(string? trustLevel) => (trustLevel ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "userprovided" or "projectlocal" or "memory" => MemoryTrust.Normal,
        "webuntrusted" or "fileuntrusted" or "connectoruntrusted" or "browseruntrusted" => MemoryTrust.Low,
        "unknownuntrusted" => MemoryTrust.Untrusted,
        _ => MemoryTrust.Normal
    };

    private static IReadOnlyList<string> MergeTags(IReadOnlyList<string>? tags, string? type)
    {
        var set = new List<string>();
        if (tags is { Count: > 0 })
            foreach (var t in tags)
            {
                var s = t?.Trim().ToLowerInvariant();
                if (!string.IsNullOrEmpty(s) && !set.Contains(s)) set.Add(s!);
            }
        var ty = type?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(ty) && ty != "other" && !set.Contains(ty!)) set.Add(ty!);
        return set;
    }

    private static string? GetString(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? (string.IsNullOrWhiteSpace(v.GetString()) ? null : v.GetString()) : null;

    private static bool GetBool(JsonElement el, string prop, bool fallback)
        => el.TryGetProperty(prop, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => fallback
            }
            : fallback;

    private static double? GetDouble(JsonElement el, string prop, double? fallback)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)
            ? d : fallback;

    private static DateTime? GetDate(JsonElement el, string prop)
    {
        var s = GetString(el, prop);
        if (string.IsNullOrWhiteSpace(s)) return null;
        return DateTime.TryParse(s, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt) ? dt : null;
    }

    private static IReadOnlyList<string>? GetStringArray(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v) || v.ValueKind != JsonValueKind.Array) return null;
        var list = new List<string>();
        foreach (var item in v.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String)
            {
                var s = item.GetString();
                if (!string.IsNullOrWhiteSpace(s)) list.Add(s!);
            }
        return list.Count > 0 ? list : null;
    }
}


public static class DreamingSynthesisMapper
{
    public static IReadOnlyList<MemoryCurationProposal> ToCurationProposals(
        MemorySynthesisPlan plan, string runId, string? correlationId = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var list = new List<MemoryCurationProposal>();

        foreach (var u in plan.Upserts)
            list.Add(new MemoryCurationProposal
            {
                Type = MemoryCurationProposalType.CreateMemory,
                Layer = u.Layer,
                Reason = string.IsNullOrWhiteSpace(u.NormalizedKey)
                    ? "synthesized memory candidate"
                    : "synthesized memory candidate: " + u.NormalizedKey,
                Confidence = Math.Clamp(u.Confidence ?? 0.65, 0.0, 1.0),
                Risk = MapCreateRisk(u),
                BeforeSummary = "(new memory)",
                AfterSummary = Clip(u.Content, 160),
                TargetLayer = u.Layer,
                TargetKey = u.NormalizedKey,
                TargetContent = u.Content,
                TargetKind = MapKindForProposal(u.Type),
                TargetConfidence = Math.Clamp(u.Confidence ?? 0.65, 0.0, 1.0),
                TargetImportance = Math.Clamp(u.Importance ?? 1.0, 0.0, 3.0),
                TargetTrust = DreamingMemoryJson.MapTrust(u.TrustLevel),
                TargetTags = u.Tags.Select(t => t.Trim().ToLowerInvariant())
                    .Where(t => t.Length > 0).Distinct().Take(12).ToList(),
                RunId = runId,
                Source = "MemorySynthesizer",
                CorrelationId = correlationId,
            });

        foreach (var a in plan.Supersede)
            list.Add(Make(MemoryCurationProposalType.MarkStale, new[] { a.MemoryId },
                a.Reason ?? "superseded by newer memory", MemoryCurationRisk.Medium, runId, correlationId,
                before: "active memory", after: "soft-hidden (superseded)"));

        foreach (var a in plan.Archive)
            list.Add(Make(MemoryCurationProposalType.ExpireMemory, new[] { a.MemoryId },
                a.Reason ?? "archived (no longer current)", MemoryCurationRisk.Medium, runId, correlationId,
                before: "active memory", after: "expired (lifecycle will clean up)"));

        foreach (var a in plan.MarkSensitive)
            list.Add(Make(MemoryCurationProposalType.UpdateTags, new[] { a.MemoryId },
                a.Reason ?? "flagged sensitive", MemoryCurationRisk.High, runId, correlationId,
                before: "memory", after: "tagged sensitive (excluded from default retrieval)",
                tags: new List<string> { "sensitive" }));

        foreach (var p in plan.ReviewProposals)
        {
            if (p.AffectedMemoryIds.Count == 0) continue;
            list.Add(Make(MapProposalType(p.ProposalType), p.AffectedMemoryIds, p.Reason ?? p.ProposalType,
                MapRisk(p.RiskLevel), runId, correlationId,
                before: p.BeforeSummary ?? "", after: p.ProposedAfterSummary ?? "",
                tags: IsSensitiveReview(p.ProposalType) ? new List<string> { "sensitive-review" } : null));
        }

        return list;
    }

    private static MemoryCurationProposal Make(
        MemoryCurationProposalType type, IEnumerable<string> ids, string reason, MemoryCurationRisk risk,
        string runId, string? correlationId, string before, string after, List<string>? tags = null)
        => new()
        {
            Type = type,
            MemoryIds = ids.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToList(),
            Reason = reason,
            Risk = risk,
            RunId = runId,
            Source = "MemorySynthesizer",
            CorrelationId = correlationId,
            BeforeSummary = before,
            AfterSummary = after,
            Decision = MemoryCurationDecision.Pending,
            TargetTags = tags,
        };

    private static bool IsSensitiveReview(string? t)
        => string.Equals(t, "SensitiveReview", StringComparison.OrdinalIgnoreCase);

    private static MemoryCurationProposalType MapProposalType(string? t) => (t ?? string.Empty).Trim() switch
    {
        "MergeDuplicates" => MemoryCurationProposalType.MergeDuplicates,
        "MarkDuplicate" => MemoryCurationProposalType.MarkDuplicate,
        "MarkStale" => MemoryCurationProposalType.MarkStale,
        "ReduceConfidence" => MemoryCurationProposalType.ReduceConfidence,
        "IncreaseConfidence" => MemoryCurationProposalType.IncreaseConfidence,
        "PromoteLayer" => MemoryCurationProposalType.PromoteLayer,
        "DemoteLayer" => MemoryCurationProposalType.DemoteLayer,
        "MarkConflict" => MemoryCurationProposalType.MarkConflict,
        "ResolveConflict" => MemoryCurationProposalType.ResolveConflict,
        "UpdateTags" => MemoryCurationProposalType.UpdateTags,
        "ExpireMemory" => MemoryCurationProposalType.ExpireMemory,
        "DeleteMemory" => MemoryCurationProposalType.DeleteMemory,
        _                                          => MemoryCurationProposalType.UpdateTags
    };

    private static MemoryCurationRisk MapRisk(string? r) => (r ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "high" or "critical" => MemoryCurationRisk.High,
        "medium" => MemoryCurationRisk.Medium,
        _ => MemoryCurationRisk.Low
    };

    private static MemoryCurationRisk MapCreateRisk(MemorySynthUpsert u)
    {
        var trust = (u.TrustLevel ?? string.Empty).Trim().ToLowerInvariant();
        if (trust.Contains("untrusted", StringComparison.OrdinalIgnoreCase)) return MemoryCurationRisk.High;
        var tags = u.Tags ?? Array.Empty<string>();
        if (tags.Any(t => t.Contains("sensitive", StringComparison.OrdinalIgnoreCase) ||
                          t.Contains("pii", StringComparison.OrdinalIgnoreCase))) return MemoryCurationRisk.High;
        return (u.Confidence ?? 0.65) < 0.55 ? MemoryCurationRisk.Medium : MemoryCurationRisk.Low;
    }

    private static SemanticMemoryKind MapKindForProposal(string? type) => (type ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "preference" => SemanticMemoryKind.Preference,
        "profile" or "location" or "relationship" => SemanticMemoryKind.Entity,
        "summary" => SemanticMemoryKind.Summary,
        _ => SemanticMemoryKind.Fact
    };

    private static string Clip(string? s, int n)
    {
        var t = (s ?? string.Empty).Trim();
        return t.Length <= n ? t : t[..n] + "...";
    }
}
