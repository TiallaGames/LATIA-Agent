
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Agents;
using LLATIA.Core.Events;
using LLATIA.Core.Memory.Curator;
using LLATIA.Core.Memory.Feedback;
using LLATIA.Core.Persona;

namespace LLATIA.Core.Memory.Profile;

public interface IMemoryProfileService
{
    Task<EditableUserProfile> BuildProfileAsync(CancellationToken ct = default);

    MemoryProfileSection Classify(SemanticMemoryRecord record);

    MemoryVisibilityState VisibilityOf(SemanticMemoryRecord record);

    Task<MemoryEditResult> EditAsync(MemoryEditRequest request, CancellationToken ct = default);

    IReadOnlyList<MemoryChangeRecord> ChangeHistory(int max = 100);

    int PendingProposalCountFor(string memoryId);

    string PersonaMemoryPolicySummary();

    void NotifyViewed(MemoryProfileSection section, int items);
}

public sealed class MemoryProfileService : IMemoryProfileService
{
    private const int MaxCorrectionChars = 2000;
    private const int SummaryClip = 80;

    private readonly MemoryStore _store;
    private readonly IUserFeedbackService? _feedback;
    private readonly IMemoryCurator? _curator;
    private readonly IPersonaProfileService? _personaProfiles;
    private readonly IDomainEventBus? _bus;

    public MemoryProfileService(
        MemoryStore store,
        IUserFeedbackService? feedback = null,
        IMemoryCurator? curator = null,
        IPersonaProfileService? personaProfiles = null,
        IDomainEventBus? bus = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _feedback = feedback;
        _curator = curator;
        _personaProfiles = personaProfiles;
        _bus = bus;
    }


    public async Task<EditableUserProfile> BuildProfileAsync(CancellationToken ct = default)
    {
        List<SemanticMemoryRecord> records;
        try { records = await _store.GetAllSemanticMemoriesAsync(ct).ConfigureAwait(false); }
        catch { records = new List<SemanticMemoryRecord>(); }

        var facts = new List<ProfileFact>();
        var prefs = new List<UserPreference>();
        foreach (var r in records)
        {
            if (VisibilityOf(r) is MemoryVisibilityState.Hidden or MemoryVisibilityState.Sensitive) continue;
            var verified = r.Trust == MemoryTrust.Verified || HasTag(r, "feedback:approved") || HasTag(r, "feedback:corrected");
            if (r.Visibility == MemoryVisibility.UserProfile)
                facts.Add(new ProfileFact
                {
                    MemoryId = r.Id.ToString(),
                    Key = r.Key,
                    Content = SecretRedactor.Redact(r.Content) ?? "",
                    Trust = r.Trust.ToString(),
                    Confidence = r.Confidence,
                    UpdatedUtc = r.LastAccessedUtc,
                    IsUserVerified = verified,
                });
            else if (r.Kind == SemanticMemoryKind.Preference)
                prefs.Add(new UserPreference
                {
                    MemoryId = r.Id.ToString(),
                    Content = SecretRedactor.Redact(r.Content) ?? "",
                    UpdatedUtc = r.LastAccessedUtc,
                    IsUserVerified = verified,
                });
        }

        return new EditableUserProfile
        {
            Facts = facts.OrderByDescending(f => f.IsUserVerified).ThenByDescending(f => f.UpdatedUtc).ToList(),
            Preferences = prefs.OrderByDescending(p => p.IsUserVerified).ThenByDescending(p => p.UpdatedUtc).ToList(),
        };
    }

    public MemoryProfileSection Classify(SemanticMemoryRecord record)
    {
        if (VisibilityOf(record) is MemoryVisibilityState.Hidden or MemoryVisibilityState.Sensitive)
            return MemoryProfileSection.SensitiveHidden;
        if (record.Visibility == MemoryVisibility.UserProfile) return MemoryProfileSection.UserProfile;
        if (record.Kind == SemanticMemoryKind.Preference) return MemoryProfileSection.Preferences;
        return record.Layer switch
        {
            MemoryLayer.Episodic or MemoryLayer.Working => MemoryProfileSection.Episodic,
            MemoryLayer.ProceduralSkill => MemoryProfileSection.ProceduralSkill,
            _ => MemoryProfileSection.ProjectFacts,
        };
    }

    public MemoryVisibilityState VisibilityOf(SemanticMemoryRecord record)
    {
        if (HasTag(record, "feedback:sensitive")) return MemoryVisibilityState.Sensitive;
        if (record.Visibility == MemoryVisibility.Internal || record.Trust == MemoryTrust.Untrusted ||
            HasTag(record, "feedback:rejected") || HasTag(record, "feedback:wrong"))
            return MemoryVisibilityState.Hidden;
        if (record.IsExpired) return MemoryVisibilityState.Expired;
        return MemoryVisibilityState.Visible;
    }

    private static bool HasTag(SemanticMemoryRecord r, string tag) =>
        r.Tags is { Count: > 0 } && r.Tags.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase));


    public async Task<MemoryEditResult> EditAsync(MemoryEditRequest request, CancellationToken ct = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.MemoryId))
            return MemoryEditResult.Fail(request?.MemoryId ?? "", request?.Action ?? MemoryEditAction.AddNote, "Memory id is required.");
        if (_feedback is null)
            return MemoryEditResult.Fail(request.MemoryId, request.Action, "Feedback service unavailable — edits are disabled.");

        SemanticMemoryRecord? record = null;
        try
        {
            var oid = new LiteDB.ObjectId(request.MemoryId);
            record = (await _store.GetByIdsAsync(new[] { oid }, ct).ConfigureAwait(false)).FirstOrDefault();
        }
        catch {                                                 }
        var layer = record?.Layer.ToString() ?? "Unknown";

        Publish(new MemoryEditRequestedEvent(request.Action.ToString(), layer));

        var kind = MapKind(request.Action);
        if (kind is null)
            return MemoryEditResult.Fail(request.MemoryId, request.Action, "Unsupported action.");

        UserCorrection? correction = null;
        if (request.Action == MemoryEditAction.Correct)
        {
            var text = request.CorrectionText?.Trim();
            if (string.IsNullOrEmpty(text))
                return MemoryEditResult.Fail(request.MemoryId, request.Action, "Correction text is required.");
            if (text.Length > MaxCorrectionChars) text = text[..MaxCorrectionChars];
            correction = new UserCorrection
            {
                Text = SecretRedactor.Redact(text),
                PreviousValueSummary = Clip(SecretRedactor.Redact(record?.Content), SummaryClip),
            };
        }

        try
        {
            var stored = await _feedback.SubmitAsync(new UserFeedbackSubmission
            {
                TargetType = UserFeedbackTargetType.Memory,
                TargetId = request.MemoryId,
                MemoryId = request.MemoryId,
                Kind = kind.Value,
                TargetLabel = record is null ? "memory" : $"{record.Kind} · {record.Layer}",
                Correction = correction,
                Note = string.IsNullOrWhiteSpace(request.Note) ? null : SecretRedactor.Redact(request.Note!.Trim()),
                Source = request.Source,
                ApplyToMemory = true,
            }, ct).ConfigureAwait(false);

            if (stored is null)
                return MemoryEditResult.Fail(request.MemoryId, request.Action, "The edit was rejected (sensitive content) or could not be stored.");

            var applied = stored.Status == UserFeedbackDecision.Applied;
            Publish(new MemoryEditedEvent(request.Action.ToString(), applied));
            Publish(new MemoryChangeHistoryRecordedEvent(request.Action.ToString()));
            if (request.Action == MemoryEditAction.Correct)
                Publish(new MemoryCorrectionSubmittedEvent(layer));
            if (request.Action is MemoryEditAction.Hide or MemoryEditAction.Unhide or MemoryEditAction.Reject
                or MemoryEditAction.MarkSensitive or MemoryEditAction.RequestForget or MemoryEditAction.Approve)
                Publish(new MemoryVisibilityChangedEvent(VisibilityStateAfter(request.Action).ToString()));
            if (record?.Visibility == MemoryVisibility.UserProfile)
                Publish(new UserProfileFactUpdatedEvent(request.Action.ToString()));

            return MemoryEditResult.Ok(request.MemoryId, request.Action, stored.FeedbackId);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return MemoryEditResult.Fail(request.MemoryId, request.Action, Clip(SecretRedactor.Redact(ex.Message), 160) ?? "Edit failed.");
        }
    }

    private static UserFeedbackKind? MapKind(MemoryEditAction action) => action switch
    {
        MemoryEditAction.Correct => UserFeedbackKind.Correct,
        MemoryEditAction.Approve => UserFeedbackKind.Approve,
        MemoryEditAction.Reject => UserFeedbackKind.Reject,
        MemoryEditAction.MarkImportant => UserFeedbackKind.MarkImportant,
        MemoryEditAction.MarkOutdated => UserFeedbackKind.MarkOutdated,
        MemoryEditAction.MarkSensitive => UserFeedbackKind.MarkSensitive,
        MemoryEditAction.Hide => UserFeedbackKind.Reject,
        MemoryEditAction.Unhide => UserFeedbackKind.Approve,
        MemoryEditAction.AddNote => UserFeedbackKind.AddNote,
        MemoryEditAction.RequestForget => UserFeedbackKind.Reject,
        _ => null,
    };

    private static MemoryVisibilityState VisibilityStateAfter(MemoryEditAction action) => action switch
    {
        MemoryEditAction.MarkSensitive => MemoryVisibilityState.Sensitive,
        MemoryEditAction.Approve or MemoryEditAction.Unhide => MemoryVisibilityState.Visible,
        _ => MemoryVisibilityState.Hidden,
    };


    public IReadOnlyList<MemoryChangeRecord> ChangeHistory(int max = 100)
    {
        if (_feedback is null) return Array.Empty<MemoryChangeRecord>();
        try
        {
            return _feedback.Recent(Math.Clamp(max, 1, 500))
                .Where(f => f.TargetType == UserFeedbackTargetType.Memory)
                .Select(f => new MemoryChangeRecord
                {
                    WhenUtc = f.CreatedUtc,
                    MemoryId = f.MemoryId ?? f.TargetId,
                    Action = f.Kind.ToString(),
                    TargetLabel = f.TargetLabel ?? "memory",
                    PreviousValueSummary = null,
                    Detail = Clip(f.CorrectionText ?? f.Note, SummaryClip),
                    Source = f.Kind == UserFeedbackKind.Correct ? "correction" : "feedback",
                })
                .ToList();
        }
        catch { return Array.Empty<MemoryChangeRecord>(); }
    }

    public int PendingProposalCountFor(string memoryId)
    {
        if (_curator is null || string.IsNullOrWhiteSpace(memoryId)) return 0;
        try
        {
            return _curator.PendingProposals(500)
                .Count(p => p.MemoryIds.Any(id => string.Equals(id, memoryId, StringComparison.OrdinalIgnoreCase)));
        }
        catch { return 0; }
    }

    public string PersonaMemoryPolicySummary()
    {
        try
        {
            var caps = _personaProfiles?.ActiveProfile?.Capabilities;
            if (caps is null)
                return "No active persona memory policy — all layers available. User-owned profile facts are never hidden by a persona.";
            var p = caps.MemoryPolicy;
            return $"Active persona memory policy: read {(p.AllowMemoryRead ? "✓" : "✗")}, write {(p.AllowMemoryWrite ? "✓" : "✗")}, " +
                   $"layers [{string.Join(", ", p.PreferredLayers)}], sensitivity {p.Sensitivity}. " +
                   "User-owned profile facts are never hidden by a persona.";
        }
        catch { return "Persona memory policy unavailable."; }
    }

    public void NotifyViewed(MemoryProfileSection section, int items) =>
        Publish(new MemoryProfileViewedEvent(section.ToString(), items));

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "MemoryProfile" }); } catch {                   }
    }

    private static string? Clip(string? s, int max) =>
        string.IsNullOrEmpty(s) ? s : (s!.Length <= max ? s : s[..max] + "…");
}
