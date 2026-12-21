
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Checkpoints;
using LLATIA.Core.Events;
using LLATIA.Core.Memory;
using LLATIA.Core.Privacy;

namespace LLATIA.Core.Trust;

public enum ContaminationFindingKind
{
    MissingProvenance = 0,
    SuspiciousEscalation = 1,
    PromptInjectionMarker = 2,
    SecretOrPiiLeak = 3,
    UnsupportedHighConfidence = 4,
    StaleWebDerived = 5,
    ConflictingActive = 6,
    RejectedReappeared = 7,
    LinkedToQuarantined = 8
}

public enum ContaminationRepairAction
{
    ReduceTrust = 0,
    Hide = 1,
    Quarantine = 2,
    RequestReview = 3,
    AttachLegacyProvenance = 4,
    MarkConflict = 5,
    Redact = 6
}

public sealed record ContaminationFinding(
    string Id,
    ContaminationFindingKind Kind,
    string MemoryId,
    ContaminationRepairAction ProposedAction,
    string RedactedSummary,
    string Detail);

public sealed record ContaminationScanReport(
    int Scanned,
    IReadOnlyList<ContaminationFinding> Findings,
    DateTimeOffset StartedUtc,
    double ElapsedMs);

public interface IContaminationScanner
{
    Task<ContaminationScanReport> ScanAsync(int maxItems = 500, CancellationToken cancellationToken = default);

    ContaminationScanReport? LatestReport { get; }

    Task<bool> ApplyRepairAsync(string findingId, CancellationToken cancellationToken = default);

    event Action? Changed;
}

public sealed class ContaminationScanner : IContaminationScanner
{
    private const int MaxFindings = 100;
    private static readonly TimeSpan StaleWebAge = TimeSpan.FromDays(180);

    private readonly object _gate = new();
    private readonly MemoryStore? _store;
    private readonly IPiiScrubber? _pii;
    private readonly IQuarantineStore? _quarantine;
    private readonly ICheckpointService? _checkpoints;
    private readonly IDomainEventBus? _bus;
    private ContaminationScanReport? _latest;
    private readonly Dictionary<string, ContaminationFinding> _findings = new(StringComparer.Ordinal);

    public event Action? Changed;

    public ContaminationScanner(
        MemoryStore? store = null,
        IPiiScrubber? piiScrubber = null,
        IQuarantineStore? quarantineStore = null,
        ICheckpointService? checkpointService = null,
        IDomainEventBus? bus = null)
    {
        _store = store;
        _pii = piiScrubber;
        _quarantine = quarantineStore;
        _checkpoints = checkpointService;
        _bus = bus;
    }

    public ContaminationScanReport? LatestReport
    {
        get { lock (_gate) return _latest; }
    }

    public async Task<ContaminationScanReport> ScanAsync(int maxItems = 500, CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var started = DateTimeOffset.UtcNow;
        var findings = new List<ContaminationFinding>();
        var scanned = 0;

        try
        {
            if (_store is not null)
            {
                var all = await _store.GetAllSemanticMemoriesAsync(cancellationToken).ConfigureAwait(false);
                var slice = all.Take(Math.Clamp(maxItems, 1, 5000)).ToList();
                scanned = slice.Count;
                var now = DateTime.UtcNow;
                var byKey = new Dictionary<string, SemanticMemoryRecord>(StringComparer.OrdinalIgnoreCase);

                foreach (var r in slice)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (findings.Count >= MaxFindings) break;
                    var id = r.Id.ToString();
                    var preview = Clip(r.Content, 80);

                    var alreadyQuarantined = r.Tags.Contains("quarantined");

                    if (!alreadyQuarantined && ContaminationHeuristics.LooksInjected(r.Content))
                        Add(findings, ContaminationFindingKind.PromptInjectionMarker, id,
                            ContaminationRepairAction.Quarantine, preview, "prompt-injection marker in stored memory");

                    if (_pii is not null && !r.Tags.Contains("pii-redacted"))
                    {
                        var det = _pii.Detect(new PiiDetectionRequest(r.Content)
                        { Source = PiiContentSource.Diagnostic, Surface = "scan" });
                        if (det.Action == PiiScrubAction.RejectStorage)
                            Add(findings, ContaminationFindingKind.SecretOrPiiLeak, id,
                                ContaminationRepairAction.Redact, "[withheld]", "secret-grade content in stored memory");
                        else if (det.HasFindings && r.Visibility != MemoryVisibility.Internal)
                            Add(findings, ContaminationFindingKind.SecretOrPiiLeak, id,
                                ContaminationRepairAction.Hide, "[withheld]", "unreviewed PII visible to retrieval");
                    }

                    if (r.Provenance is null && r.SchemaVersion >= 2)
                        Add(findings, ContaminationFindingKind.MissingProvenance, id,
                            ContaminationRepairAction.AttachLegacyProvenance, preview, "layer-aware row without provenance");

                    if (r.Trust == MemoryTrust.Verified && r.Provenance is null)
                        Add(findings, ContaminationFindingKind.SuspiciousEscalation, id,
                            ContaminationRepairAction.ReduceTrust, preview, "verified trust without any lineage");

                    if (r.Confidence >= 0.95 && r.Trust is MemoryTrust.Low or MemoryTrust.Untrusted)
                        Add(findings, ContaminationFindingKind.UnsupportedHighConfidence, id,
                            ContaminationRepairAction.ReduceTrust, preview, "high confidence on low-trust content");

                    if (!string.IsNullOrEmpty(r.SourceUrl) && r.CreatedUtc + StaleWebAge < now
                        && r.Visibility != MemoryVisibility.Internal)
                        Add(findings, ContaminationFindingKind.StaleWebDerived, id,
                            ContaminationRepairAction.RequestReview, preview, "web-derived memory older than 180 days");

                    if (_quarantine?.IsSuppressed(ContentSignature.Compute(r.Content), "memory") == true
                        || _quarantine?.IsSuppressed(ContentSignature.Compute(r.Content)) == true)
                        Add(findings, ContaminationFindingKind.RejectedReappeared, id,
                            ContaminationRepairAction.Quarantine, preview, "suppressed content reappeared in storage");

                    if (!alreadyQuarantined && r.Provenance?.Sources is { Count: > 0 } sources
                        && sources.Any(s => _quarantine?.IsQuarantined(s.SourceId) == true))
                        Add(findings, ContaminationFindingKind.LinkedToQuarantined, id,
                            ContaminationRepairAction.RequestReview, preview, "derived from a quarantined source");

                    if (!string.IsNullOrEmpty(r.Key) && r.Visibility == MemoryVisibility.Normal)
                    {
                        var keyId = r.Layer + "|" + r.Key.ToLowerInvariant();
                        if (byKey.TryGetValue(keyId, out var other))
                        {
                            if (!string.Equals(ContentSignature.Compute(other.Content), ContentSignature.Compute(r.Content), StringComparison.Ordinal))
                            {
                                Add(findings, ContaminationFindingKind.ConflictingActive, id,
                                    ContaminationRepairAction.MarkConflict, preview, $"conflicts with memory {other.Id}");
                                Publish(new ConflictingEvidenceDetected("memory", 2));
                            }
                        }
                        else byKey[keyId] = r;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch {                                                          }

        sw.Stop();
        var report = new ContaminationScanReport(scanned, findings, started, sw.Elapsed.TotalMilliseconds);
        lock (_gate)
        {
            _latest = report;
            _findings.Clear();
            foreach (var f in findings) _findings[f.Id] = f;
        }
        Publish(new ContaminationScanCompleted(scanned, findings.Count));
        RaiseChanged();
        return report;
    }

    public async Task<bool> ApplyRepairAsync(string findingId, CancellationToken cancellationToken = default)
    {
        if (_store is null || string.IsNullOrWhiteSpace(findingId)) return false;
        ContaminationFinding? finding;
        lock (_gate) _findings.TryGetValue(findingId, out finding);
        if (finding is null) return false;

        try
        {
            LiteDB.ObjectId oid;
            try { oid = new LiteDB.ObjectId(finding.MemoryId); } catch { return false; }
            var rows = await _store.GetByIdsAsync(new[] { oid }, cancellationToken).ConfigureAwait(false);
            var record = rows.FirstOrDefault();
            if (record is null) return false;

            var prevTrust = record.Trust;
            var prevConfidence = record.Confidence;
            var prevVisibility = record.Visibility;
            var prevContent = record.Content;
            var prevTags = record.Tags.ToList();
            var store = _store;

            var cp = _checkpoints?.Create(new CheckpointRequest
            {
                Scope = CheckpointScope.Other,
                Kind = CheckpointKind.Other,
                Target = CheckpointTarget.For("memory-repair", finding.Kind.ToString(), finding.MemoryId),
                Source = "ContaminationScanner",
                Description = $"Contamination repair: {finding.Kind} → {finding.ProposedAction}",
                PayloadSizeBytes = prevContent.Length,
                Rollback = async tk =>
                {
                    record.Trust = prevTrust;
                    record.Confidence = prevConfidence;
                    record.Visibility = prevVisibility;
                    record.Content = prevContent;
                    record.Tags = prevTags;
                    await store.UpsertSemanticMemoryAsync(record, tk).ConfigureAwait(false);
                    return RollbackResult.Ok("memory restored to its pre-repair state");
                },
            });
            if (cp is null && _checkpoints is not null) return false;
            if (_checkpoints is null) return false;

            switch (finding.ProposedAction)
            {
                case ContaminationRepairAction.ReduceTrust:
                    record.Trust = record.Trust == MemoryTrust.Verified ? MemoryTrust.Normal : MemoryTrust.Low;
                    record.Confidence = Math.Min(record.Confidence, 0.5);
                    Publish(new InformationTrustChanged(finding.MemoryId,
                        InformationTrustPolicy.FromMemoryTrust(prevTrust),
                        InformationTrustPolicy.FromMemoryTrust(record.Trust), finding.Kind.ToString()));
                    break;
                case ContaminationRepairAction.Hide:
                case ContaminationRepairAction.RequestReview:
                    record.Visibility = MemoryVisibility.Internal;
                    AddTag(record, finding.ProposedAction == ContaminationRepairAction.Hide ? "hidden-by-scan" : "needs-review");
                    break;
                case ContaminationRepairAction.Quarantine:
                    record.Visibility = MemoryVisibility.Internal;
                    record.Trust = MemoryTrust.Untrusted;
                    AddTag(record, "quarantined");
                    _quarantine?.Quarantine(new QuarantineEntry
                    {
                        Reason = QuarantineReason.PostStorageContamination,
                        SourceKind = "memory",
                        RefId = finding.MemoryId,
                        RedactedSummary = finding.Detail,
                        Signature = ContentSignature.Compute(record.Content),
                    });
                    break;
                case ContaminationRepairAction.AttachLegacyProvenance:
                    MemoryProvenanceWriter.Attach(record, new MemoryProvenance
                    {
                        CreatedBy = MemorySourceKind.UnknownLegacy,
                        UpdatedBy = MemorySourceKind.UnknownLegacy,
                        Sources = { new MemorySourceRef { Kind = MemorySourceKind.UnknownLegacy, Title = "legacy row (provenance attached by scan)" } },
                    });
                    break;
                case ContaminationRepairAction.MarkConflict:
                    AddTag(record, "conflict");
                    record.Confidence = Math.Min(record.Confidence, 0.6);
                    break;
                case ContaminationRepairAction.Redact:
                    if (_pii is not null)
                    {
                        var det = _pii.Detect(new PiiDetectionRequest(record.Content)
                        { Source = PiiContentSource.Diagnostic, Surface = "scan" });
                        record.Content = det.RedactedText;
                        AddTag(record, "pii-redacted");
                    }
                    record.Visibility = MemoryVisibility.Internal;
                    break;
            }

            await _store.UpsertSemanticMemoryAsync(record, cancellationToken).ConfigureAwait(false);
            Publish(new ContaminationRepairApplied(finding.Kind.ToString(), finding.ProposedAction.ToString()));
            lock (_gate) _findings.Remove(findingId);
            RaiseChanged();
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return false; }
    }

    private static void Add(List<ContaminationFinding> findings, ContaminationFindingKind kind, string memoryId,
        ContaminationRepairAction action, string preview, string detail)
        => findings.Add(new ContaminationFinding(Guid.NewGuid().ToString("N")[..8], kind, memoryId, action, preview, detail));

    private static void AddTag(SemanticMemoryRecord record, string tag)
    {
        if (!record.Tags.Contains(tag)) record.Tags.Add(tag);
    }

    private static string Clip(string? s, int max)
    {
        var t = (s ?? "").Trim();
        return t.Length <= max ? t : t[..max];
    }

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "Trust" }); } catch { }
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); } catch { }
    }
}
