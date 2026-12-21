
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using LLATIA.Core.Agents;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Checkpoints;
using LLATIA.Core.Events;
using LLATIA.Core.Memory;
using LLATIA.Core.Memory.MemoryGraph;
using LLATIA.Core.Permissions;

namespace LLATIA.Core.Memory.Feedback;

public sealed class UserFeedbackService : IUserFeedbackService, IDisposable
{
    private const string Collection = "user_feedback";

    private readonly object _gate = new();
    private readonly LiteDatabase _db;
    private readonly ILiteCollection<UserFeedbackRecord> _col;

    private readonly MemoryStore? _store;
    private readonly ICheckpointService? _checkpoints;
    private readonly IToolPermissionService? _permissions;
    private readonly IDomainEventBus? _bus;
    private readonly IArtifactStore? _artifacts;

    private bool _disposed;

    public FeedbackPolicy Policy { get; }
    public event Action? Changed;

    public UserFeedbackService(
        string databasePath,
        MemoryStore? store = null,
        ICheckpointService? checkpoints = null,
        IToolPermissionService? permissions = null,
        IDomainEventBus? bus = null,
        FeedbackPolicy? policy = null,
        IArtifactStore? artifacts = null)
    {
        if (string.IsNullOrWhiteSpace(databasePath)) throw new ArgumentException("Database path is required.", nameof(databasePath));
        Policy = policy ?? FeedbackPolicy.Default;
        _store = store;
        _checkpoints = checkpoints;
        _permissions = permissions;
        _bus = bus;
        _artifacts = artifacts;

        var dir = Path.GetDirectoryName(Path.GetFullPath(databasePath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        _db = new LiteDatabase(new ConnectionString { Filename = databasePath, Connection = ConnectionType.Shared, Upgrade = true });
        _col = _db.GetCollection<UserFeedbackRecord>(Collection);
        _col.EnsureIndex(x => x.TargetId);
        _col.EnsureIndex(x => x.TargetType);
        _col.EnsureIndex(x => x.TargetReference);
        _col.EnsureIndex(x => x.MemoryId);
        _col.EnsureIndex(x => x.CreatedUtc);
        _col.EnsureIndex(x => x.Kind);
        _col.EnsureIndex(x => x.CorrelationId);
        _col.EnsureIndex(x => x.TaskId);
    }

    public async Task<UserFeedbackRecord?> SubmitAsync(UserFeedbackSubmission submission, CancellationToken cancellationToken = default)
    {
        if (submission is null || string.IsNullOrWhiteSpace(submission.TargetId)) return null;

        UserFeedbackRecord rec;
        try
        {
            rec = BuildRecord(submission);
        }
        catch { return null; }

        if (!TryInsert(rec)) return null;

        try
        {
            _bus?.Publish(new UserFeedbackCreatedEvent(submission.TargetType.ToString(), submission.Kind.ToString())
            { Source = rec.Source, CorrelationId = rec.CorrelationId, TaskId = rec.TaskId });
        }
        catch { }

        if (submission.ApplyToMemory && rec.FromUser && IsMemoryMutating(submission.Kind)
            && submission.TargetType is UserFeedbackTargetType.Memory or UserFeedbackTargetType.RetrievalResult
            && _store is not null)
        {
            var memId = rec.MemoryId ?? rec.TargetId;
            await TryApplyMemoryMutationAsync(rec, memId, cancellationToken).ConfigureAwait(false);
        }

        RaiseChanged();
        return rec;
    }

    private UserFeedbackRecord BuildRecord(UserFeedbackSubmission s)
    {
        var redacted = false;

        string? Clean(string? text, int max)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var r = SecretRedactor.Redact(text);
            if (!string.Equals(r, text, StringComparison.Ordinal)) redacted = true;
            return Clip(r, max);
        }

        Dictionary<string, string>? cleanFields = null;
        if (s.Correction?.Fields is { Count: > 0 } fields)
        {
            cleanFields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in fields)
            {
                var k = Clip(kv.Key, 80);
                var v = Clean(kv.Value, Policy.MaxCorrectionChars);
                if (!string.IsNullOrEmpty(k) && v is not null) cleanFields[k] = v;
            }
            if (cleanFields.Count == 0) cleanFields = null;
        }

        var rec = new UserFeedbackRecord
        {
            TargetType = s.TargetType,
            TargetId = Clip(s.TargetId, 200) ?? s.TargetId,
            TargetReference = Clean(s.TargetReference, 400),
            TargetLabel = Clean(s.TargetLabel, Policy.MaxLabelChars),
            MemoryId = string.IsNullOrWhiteSpace(s.MemoryId) ? null : s.MemoryId.Trim(),
            ArtifactId = string.IsNullOrWhiteSpace(s.ArtifactId) ? null : s.ArtifactId.Trim(),
            TaskId = string.IsNullOrWhiteSpace(s.TaskId) ? null : s.TaskId.Trim(),
            CorrelationId = string.IsNullOrWhiteSpace(s.CorrelationId) ? null : s.CorrelationId.Trim(),
            Kind = s.Kind,
            Rating = s.Rating,
            CorrectionText = Clean(s.Correction?.Text, Policy.MaxCorrectionChars),
            CorrectedFields = cleanFields,
            PreviousValueSummary = Clean(s.Correction?.PreviousValueSummary, Policy.MaxPreviousValueChars),
            Note = Clean(s.Note, Policy.MaxNoteChars),
            Source = string.IsNullOrWhiteSpace(s.Source) ? "User" : Clip(s.Source, 60)!,
            FromUser = s.FromUser,
            Status = UserFeedbackDecision.Recorded
        };
        rec.Redaction = redacted ? FeedbackRedactionStatus.Redacted : FeedbackRedactionStatus.NotNeeded;
        return rec;
    }

    private async Task TryApplyMemoryMutationAsync(UserFeedbackRecord rec, string? memIdStr, CancellationToken ct)
    {
        if (TryParseObjectId(memIdStr) is not { } id) { SetStatus(rec, UserFeedbackDecision.Skipped); return; }

        try
        {
            var current = (await _store!.GetByIdsAsync(new[] { id }, ct).ConfigureAwait(false)).FirstOrDefault();
            if (current is null) { SetStatus(rec, UserFeedbackDecision.Skipped); return; }

            if (rec.Kind == UserFeedbackKind.Correct && string.IsNullOrEmpty(rec.PreviousValueSummary))
            {
                rec.PreviousValueSummary = Clip(SecretRedactor.Redact(current.Content), Policy.MaxPreviousValueChars);
            }

            if (Policy.RequirePermissionToMutateMemory && _permissions is not null)
            {
                var risk = rec.Kind is UserFeedbackKind.Correct or UserFeedbackKind.MarkWrong or UserFeedbackKind.Reject
                    ? ToolRiskLevel.Medium : ToolRiskLevel.Low;
                var verdict = await _permissions.EvaluateAsync(ToolPermissionRequest.Create(
                    ToolPermissionCategory.Memory,
                    actionName: "memory_feedback_apply",
                    actionTitle: $"Apply memory feedback ({rec.Kind})",
                    resourceKind: "memory",
                    resourceDisplay: rec.TargetLabel ?? "memory record",
                    risk: risk,
                    reason: $"User feedback: {rec.Kind}",
                    correlationId: rec.CorrelationId), ct).ConfigureAwait(false);
                if (!verdict.IsAllowed) { SetStatus(rec, UserFeedbackDecision.Skipped); return; }
            }

            var snapshot = Clone(current);
            _checkpoints?.Create(new CheckpointRequest
            {
                Scope = CheckpointScope.Other,
                Kind = CheckpointKind.Other,
                Target = CheckpointTarget.For("memory", rec.TargetLabel ?? "memory record", current.Id.ToString()),
                Source = "UserFeedback",
                Description = $"Before applying feedback: {rec.Kind}",
                CorrelationId = rec.CorrelationId,
                Rollback = async _ => { await _store!.RestoreRecordsAsync(new[] { snapshot }).ConfigureAwait(false); return RollbackResult.Ok("Memory restored."); }
            });

            var ok = await _store!.MutateSemanticMemoryAsync(id, m =>
            {
                var before = $"trust:{m.Trust} vis:{m.Visibility} · {m.Content}";
                ApplyKind(m, rec);
                MemoryProvenanceWriter.Revise(m,
                    actor: rec.Kind == UserFeedbackKind.Correct ? MemorySourceKind.UserCorrection : MemorySourceKind.UserFeedback,
                    actorId: rec.FeedbackId,
                    action: "feedback:" + rec.Kind,
                    changedFields: rec.Kind == UserFeedbackKind.Correct ? "Content,Keywords,Trust,Visibility" : "Trust,Visibility,Tags",
                    previousSummary: before,
                    newSummary: $"trust:{m.Trust} vis:{m.Visibility} · {m.Content}");
            }, ct).ConfigureAwait(false);
            if (!ok) { SetStatus(rec, UserFeedbackDecision.Skipped); return; }
            try
            {
                _bus?.Publish(new MemoryRevisionRecordedEvent("feedback:" + rec.Kind,
                    (rec.Kind == UserFeedbackKind.Correct ? MemorySourceKind.UserCorrection : MemorySourceKind.UserFeedback).ToString())
                { Source = "Memory", CorrelationId = rec.CorrelationId, TaskId = rec.TaskId });
            }
            catch { }

            rec.ResultingMemoryId = current.Id.ToString();
            SetStatus(rec, UserFeedbackDecision.Applied);

            try
            {
                _bus?.Publish(new UserFeedbackAppliedEvent(rec.TargetType.ToString(), rec.Kind.ToString())
                { Source = rec.Source, CorrelationId = rec.CorrelationId, TaskId = rec.TaskId });
                _bus?.Publish(new MemoryFeedbackUpdatedEvent(rec.Kind.ToString())
                { Source = "Memory", CorrelationId = rec.CorrelationId, TaskId = rec.TaskId });
                if (rec.Kind == UserFeedbackKind.Correct)
                    _bus?.Publish(new UserCorrectionProposedEvent(rec.TargetType.ToString())
                    { Source = rec.Source, CorrelationId = rec.CorrelationId, TaskId = rec.TaskId });
            }
            catch { }

            if (rec.Kind == UserFeedbackKind.Correct) WriteFeedbackSummaryArtifact(rec);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            rec.Error = Clip(SecretRedactor.Redact(ex.Message), 200);
            SetStatus(rec, UserFeedbackDecision.Failed);
        }
    }

    private static void ApplyKind(SemanticMemoryRecord m, UserFeedbackRecord rec)
    {
        void Tag(string t) { m.Tags ??= new List<string>(); if (!m.Tags.Contains(t, StringComparer.OrdinalIgnoreCase)) m.Tags.Add(t); }
        void Untag(string t) { m.Tags?.RemoveAll(x => string.Equals(x, t, StringComparison.OrdinalIgnoreCase)); }

        switch (rec.Kind)
        {
            case UserFeedbackKind.Approve:
                m.Trust = MemoryTrust.Verified;
                if (m.Visibility == MemoryVisibility.Internal) m.Visibility = MemoryVisibility.Normal;
                Untag("feedback:rejected"); Untag("feedback:wrong");
                Tag("feedback:approved");
                break;

            case UserFeedbackKind.Reject:
                m.Visibility = MemoryVisibility.Internal;
                Untag("feedback:approved");
                Tag("feedback:rejected");
                break;

            case UserFeedbackKind.MarkWrong:
                m.Trust = MemoryTrust.Untrusted;
                m.Visibility = MemoryVisibility.Internal;
                Untag("feedback:approved");
                Tag("feedback:wrong");
                break;

            case UserFeedbackKind.MarkOutdated:
                if (m.Trust is MemoryTrust.Normal or MemoryTrust.Verified) m.Trust = MemoryTrust.Low;
                Tag("feedback:outdated");
                break;

            case UserFeedbackKind.MarkSensitive:
                m.Visibility = MemoryVisibility.Internal;
                m.Sensitivity = MemorySensitivity.Sensitive;
                Tag("feedback:sensitive");
                break;

            case UserFeedbackKind.MarkImportant:
                m.Importance = Math.Max(m.Importance, 2.0);
                if (m.Trust == MemoryTrust.Untrusted) m.Trust = MemoryTrust.Normal; else m.Trust = MemoryTrust.Verified;
                m.ExpiresUtc = null;
                if (m.Visibility == MemoryVisibility.Internal) m.Visibility = MemoryVisibility.Normal;
                Tag("feedback:important");
                break;

            case UserFeedbackKind.Correct:
                var newText = rec.CorrectionText;
                if (!string.IsNullOrWhiteSpace(newText))
                {
                    m.Content = newText!;
                    m.Keywords = MemoryText.ExtractTerms(newText);
                    m.Embedding = null;
                    m.EmbeddingModelId = null;
                }
                m.Trust = MemoryTrust.Verified;
                m.EpistemicKind = MemoryEpistemicKind.ExplicitUserFact;
                m.LifecycleState = MemoryLifecycleState.Active;
                m.InvalidatedUtc = null;
                m.InvalidationReason = null;
                if (m.Visibility == MemoryVisibility.Internal) m.Visibility = MemoryVisibility.Normal;
                m.PromotedFromId = "feedback:correct";
                Untag("feedback:wrong"); Untag("feedback:rejected"); Untag("feedback:outdated");
                Tag("feedback:corrected");
                break;
        }
    }

    public FeedbackSummary Summarize(UserFeedbackTargetType type, string targetId)
    {
        if (string.IsNullOrWhiteSpace(targetId)) return FeedbackSummary.Empty(type, "");
        var recs = QueryByTarget(type, targetId);
        return Aggregate(type, targetId, recs);
    }

    public IReadOnlyDictionary<string, FeedbackSummary> SummarizeMemories(IReadOnlyCollection<string> memoryIds)
    {
        var result = new Dictionary<string, FeedbackSummary>(StringComparer.Ordinal);
        if (memoryIds is null || memoryIds.Count == 0) return result;

        var want = new HashSet<string>(memoryIds, StringComparer.Ordinal);
        List<UserFeedbackRecord> memRecs;
        lock (_gate)
        {
            if (_disposed) return result;
            try { memRecs = _col.Find(x => x.TargetType == UserFeedbackTargetType.Memory || x.TargetType == UserFeedbackTargetType.RetrievalResult).ToList(); }
            catch { return result; }
        }

        var byId = new Dictionary<string, List<UserFeedbackRecord>>(StringComparer.Ordinal);
        foreach (var r in memRecs)
        {
            var key = string.IsNullOrEmpty(r.MemoryId) ? r.TargetId : r.MemoryId!;
            if (!want.Contains(key)) continue;
            if (!byId.TryGetValue(key, out var list)) byId[key] = list = new List<UserFeedbackRecord>();
            list.Add(r);
        }

        foreach (var id in want)
            result[id] = byId.TryGetValue(id, out var list)
                ? Aggregate(UserFeedbackTargetType.Memory, id, list)
                : FeedbackSummary.Empty(UserFeedbackTargetType.Memory, id);
        return result;
    }

    public double RankingModifier(FeedbackSummary summary) => summary?.Score ?? 0d;

    public double ResearchAdjustmentFor(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference)) return 0d;
        var key = reference.Trim();

        List<UserFeedbackRecord> recs;
        lock (_gate)
        {
            if (_disposed) return 0d;
            try { recs = _col.Find(x => x.TargetReference == key).ToList(); }
            catch { return 0d; }
        }

        var w = Policy.Weights;
        double adj = 0d;
        foreach (var r in recs)
        {
            if (!r.FromUser) continue;
            if (r.TargetType is not (UserFeedbackTargetType.ResearchEvidence or UserFeedbackTargetType.ResearchCitation)) continue;
            switch (r.Kind)
            {
                case UserFeedbackKind.Approve:
                case UserFeedbackKind.RateHelpful: adj += w.ResearchUseful; break;
                case UserFeedbackKind.MarkImportant: adj += w.ResearchTrusted; break;
                case UserFeedbackKind.MarkWrong: adj -= w.ResearchWrong; break;
                case UserFeedbackKind.MarkOutdated: adj -= w.ResearchOutdated; break;
                case UserFeedbackKind.Reject:
                case UserFeedbackKind.RateUnhelpful: adj -= w.ResearchDistrusted; break;
                case UserFeedbackKind.MarkSensitive: adj -= w.ResearchDistrusted; break;
            }
        }
        return Math.Clamp(adj, -w.ResearchMaxAbs, w.ResearchMaxAbs);
    }

    public IReadOnlyList<UserFeedbackRecord> History(UserFeedbackTargetType type, string targetId, int max = 50)
    {
        if (string.IsNullOrWhiteSpace(targetId)) return Array.Empty<UserFeedbackRecord>();
        var recs = QueryByTarget(type, targetId);
        recs.Sort((a, b) => b.CreatedUtc.CompareTo(a.CreatedUtc));
        return max > 0 && recs.Count > max ? recs.GetRange(0, max) : recs;
    }

    public IReadOnlyList<UserFeedbackRecord> Recent(int max = 100)
    {
        lock (_gate)
        {
            if (_disposed) return Array.Empty<UserFeedbackRecord>();
            try { return _col.Query().OrderByDescending(x => x.CreatedUtc).Limit(Math.Max(1, max)).ToList(); }
            catch { return Array.Empty<UserFeedbackRecord>(); }
        }
    }

    public int Count()
    {
        lock (_gate)
        {
            if (_disposed) return 0;
            try { return _col.Count(); } catch { return 0; }
        }
    }

    private FeedbackSummary Aggregate(UserFeedbackTargetType type, string id, List<UserFeedbackRecord> all)
    {
        var recs = all.Where(r => r.FromUser).ToList();
        if (recs.Count == 0) return FeedbackSummary.Empty(type, id);

        DateTime Latest(UserFeedbackKind k)
        {
            var best = DateTime.MinValue;
            foreach (var r in recs) if (r.Kind == k && r.CreatedUtc > best) best = r.CreatedUtc;
            return best;
        }
        bool Has(UserFeedbackKind k) => recs.Any(r => r.Kind == k);
        int CountOf(UserFeedbackKind k) => recs.Count(r => r.Kind == k);

        var approveAt = Latest(UserFeedbackKind.Approve);
        var rejectAt = Latest(UserFeedbackKind.Reject);
        var wrongAt = Latest(UserFeedbackKind.MarkWrong);
        var correctAt = Latest(UserFeedbackKind.Correct);
        var outdatedAt = Latest(UserFeedbackKind.MarkOutdated);

        var positive = approveAt > rejectAt && approveAt > wrongAt && approveAt > DateTime.MinValue;
        var approved = positive || (correctAt > DateTime.MinValue && correctAt >= rejectAt && correctAt >= wrongAt);
        var rejected = Has(UserFeedbackKind.Reject) && rejectAt > approveAt && rejectAt >= correctAt;
        var wrong = Has(UserFeedbackKind.MarkWrong) && wrongAt > approveAt && wrongAt >= correctAt;
        var outdated = Has(UserFeedbackKind.MarkOutdated) && outdatedAt > approveAt && outdatedAt > correctAt;
        var sensitive = Has(UserFeedbackKind.MarkSensitive);
        var important = Has(UserFeedbackKind.MarkImportant);
        var corrected = Has(UserFeedbackKind.Correct);

        var helpful = CountOf(UserFeedbackKind.RateHelpful);
        var unhelpful = CountOf(UserFeedbackKind.RateUnhelpful);
        var notes = CountOf(UserFeedbackKind.AddNote);

        var w = Policy.Weights;
        double score = 0d;
        if (approved) score += w.Approved;
        if (important) score += w.Important;
        if (helpful > unhelpful) score += w.Helpful;
        else if (unhelpful > helpful) score -= w.UnhelpfulPenalty;
        if (rejected) score -= w.RejectedPenalty;
        if (wrong) score -= w.WrongPenalty;
        if (outdated && Policy.DownrankOutdated) score -= w.OutdatedPenalty;
        if (sensitive) score -= w.SensitivePenalty;

        var hidden = (rejected && Policy.ExcludeRejectedByDefault)
                     || (wrong && Policy.ExcludeWrongByDefault)
                     || (sensitive && Policy.ExcludeSensitiveByDefault);

        DateTimeOffset latest = recs.Max(r => r.CreatedUtc);

        return new FeedbackSummary
        {
            TargetType = type,
            TargetId = id,
            Approved = approved,
            Rejected = rejected,
            Corrected = corrected,
            Outdated = outdated,
            Sensitive = sensitive,
            Important = important,
            Wrong = wrong,
            HelpfulCount = helpful,
            UnhelpfulCount = unhelpful,
            NoteCount = notes,
            TotalCount = recs.Count,
            Score = Math.Round(score, 4),
            LatestUtc = latest,
            HiddenByDefault = hidden
        };
    }

    private List<UserFeedbackRecord> QueryByTarget(UserFeedbackTargetType type, string targetId)
    {
        lock (_gate)
        {
            if (_disposed) return new List<UserFeedbackRecord>();
            try
            {
                if (type is UserFeedbackTargetType.Memory or UserFeedbackTargetType.RetrievalResult)
                    return _col.Find(x => x.TargetId == targetId || x.MemoryId == targetId).ToList();
                return _col.Find(x => x.TargetType == type && x.TargetId == targetId).ToList();
            }
            catch { return new List<UserFeedbackRecord>(); }
        }
    }

    private bool TryInsert(UserFeedbackRecord rec)
    {
        lock (_gate)
        {
            if (_disposed) return false;
            try { _col.Insert(rec); return true; } catch { return false; }
        }
    }

    private void SetStatus(UserFeedbackRecord rec, UserFeedbackDecision status)
    {
        rec.Status = status;
        lock (_gate)
        {
            if (_disposed) return;
            try { _col.Update(rec); } catch { }
        }
    }

    private void RaiseChanged() { try { Changed?.Invoke(); } catch { } }

    private void WriteFeedbackSummaryArtifact(UserFeedbackRecord rec)
    {
        if (_artifacts is null) return;
        try
        {
            var memId = rec.ResultingMemoryId ?? rec.MemoryId ?? rec.TargetId;
            var s = Summarize(UserFeedbackTargetType.Memory, memId);
            var flags = new List<string>();
            if (s.Approved) flags.Add("approved");
            if (s.Important) flags.Add("important");
            if (s.Corrected) flags.Add("corrected");
            if (s.Outdated) flags.Add("outdated");
            if (s.Sensitive) flags.Add("sensitive");
            if (s.Rejected) flags.Add("rejected");
            if (s.Wrong) flags.Add("wrong");
            var content =
                "# User feedback summary\n" +
                "target: " + rec.TargetType + " " + (Clip(rec.TargetId, 24) ?? "") + "\n" +
                "kind: " + rec.Kind + "\n" +
                "counts: total=" + s.TotalCount + " helpful=" + s.HelpfulCount + " unhelpful=" + s.UnhelpfulCount + " notes=" + s.NoteCount + "\n" +
                "flags: " + (flags.Count == 0 ? "(none)" : string.Join(", ", flags)) + "\n" +
                (rec.ResultingMemoryId is null ? "" : "resultingMemoryId: " + rec.ResultingMemoryId + "\n") +
                (rec.ResultingProposalId is null ? "" : "resultingProposalId: " + rec.ResultingProposalId + "\n") +
                "(counts/refs only — no raw correction/note/private content)";
            _artifacts.CreateText(ArtifactKind.UserFeedbackSummary,
                "Feedback: " + rec.TargetType + " " + (Clip(rec.TargetId, 12) ?? ""),
                content,
                new ArtifactSource(ArtifactSourceType.Task, rec.TaskId),
                taskId: rec.TaskId, correlationId: rec.CorrelationId,
                description: "User feedback summary (counts/refs only; no raw private content).",
                tags: new[] { "feedback", rec.Kind.ToString().ToLowerInvariant() });
        }
        catch { }
    }

    private static bool IsMemoryMutating(UserFeedbackKind k) => k is
        UserFeedbackKind.Approve or UserFeedbackKind.Reject or UserFeedbackKind.Correct or
        UserFeedbackKind.MarkOutdated or UserFeedbackKind.MarkSensitive or UserFeedbackKind.MarkImportant or
        UserFeedbackKind.MarkWrong;

    private static ObjectId? TryParseObjectId(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        try { return new ObjectId(s.Trim()); } catch { return null; }
    }

    private static string? Clip(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return s;
        return s.Length <= max ? s : s[..Math.Max(0, max)] + "…";
    }

    private static SemanticMemoryRecord Clone(SemanticMemoryRecord r) => new()
    {
        Id = r.Id,
        Kind = r.Kind,
        Key = r.Key,
        Content = r.Content,
        Keywords = r.Keywords is null ? new List<string>() : new List<string>(r.Keywords),
        ConversationId = r.ConversationId,
        OriginSessionId = r.OriginSessionId,
        Importance = r.Importance,
        Embedding = r.Embedding is null ? null : (float[])r.Embedding.Clone(),
        EmbeddingModelId = r.EmbeddingModelId,
        CreatedUtc = r.CreatedUtc,
        LastAccessedUtc = r.LastAccessedUtc,
        SourceMessageId = r.SourceMessageId,
        Layer = r.Layer,
        Confidence = r.Confidence,
        Visibility = r.Visibility,
        Trust = r.Trust,
        ExpiresUtc = r.ExpiresUtc,
        Tags = r.Tags is null ? new List<string>() : new List<string>(r.Tags),
        ConflictGroupId = r.ConflictGroupId,
        TemporalSubject = r.TemporalSubject,
        TemporalPredicate = r.TemporalPredicate,
        TemporalValue = r.TemporalValue,
        TemporalType = r.TemporalType,
        ValidFromUtc = r.ValidFromUtc,
        ValidToUtc = r.ValidToUtc,
        SupersededUtc = r.SupersededUtc,
        SupersededByMemoryId = r.SupersededByMemoryId,
        PromotedFromId = r.PromotedFromId,
        SchemaVersion = r.SchemaVersion,
        SourceMessageIds = r.SourceMessageIds is null ? new List<string>() : new List<string>(r.SourceMessageIds),
        SourceTraceId = r.SourceTraceId,
        SourceArtifactId = r.SourceArtifactId,
        SourceUrl = r.SourceUrl,
        ExtractionVersion = r.ExtractionVersion,
        SourceTurnId = r.SourceTurnId,
        SourceHash = r.SourceHash,
        EpistemicKind = r.EpistemicKind,
        Sensitivity = r.Sensitivity,
        CausalParentMemoryIds = r.CausalParentMemoryIds is null ? new List<string>() : new List<string>(r.CausalParentMemoryIds),
        IsFrozen = r.IsFrozen,
        LifecycleState = r.LifecycleState,
        InvalidatedUtc = r.InvalidatedUtc,
        InvalidationReason = r.InvalidationReason,
        Provenance = CloneProvenance(r.Provenance)
    };

    private static MemoryProvenance? CloneProvenance(MemoryProvenance? p) => p is null ? null : new MemoryProvenance
    {
        SchemaVersion = p.SchemaVersion,
        CreatedBy = p.CreatedBy,
        UpdatedBy = p.UpdatedBy,
        Sources = new List<MemorySourceRef>(p.Sources),
        Extraction = p.Extraction,
        Evidence = new List<MemorySupportEvidence>(p.Evidence),
        Revisions = new List<MemoryRevision>(p.Revisions),
        TaskId = p.TaskId,
        CorrelationId = p.CorrelationId,
        TraceId = p.TraceId,
        ArtifactId = p.ArtifactId,
        IsLegacy = p.IsLegacy
    };

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { _db.Dispose(); } catch { }
        }
    }
}
