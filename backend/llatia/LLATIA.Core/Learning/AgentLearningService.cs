
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using LLATIA.Core.Agents;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Checkpoints;
using LLATIA.Core.Events;
using LLATIA.Core.Memory;
using LLATIA.Core.Memory.MemoryGraph;
using LLATIA.Core.Privacy;
using LLATIA.Core.Redaction;
using LLATIA.Core.Security;
using LLATIA.Core.Skills.Learning;

namespace LLATIA.Core.Learning;

public sealed class AgentLearningService : IAgentLearningService, IDisposable
{
    private const string ProposalsCollection = "learning_proposals";
    private const string JournalCollection = "evolution_journal";
    private const string EffectivenessCollection = "learning_effectiveness";

    private readonly LiteDatabase _db;
    private readonly object _gate = new();
    private readonly Func<LearningPolicy> _policy;

    private readonly IRedactionService? _redaction;
    private readonly IPiiScrubber? _pii;
    private readonly ISecurityPolicyCenter? _security;
    private readonly MemoryStore? _memory;
    private readonly ISkillLearningService? _skills;
    private readonly IArtifactStore? _artifacts;
    private readonly ICheckpointService? _checkpoints;
    private readonly IDomainEventBus? _bus;
    private readonly IAgentTaskService? _tasks;
    private readonly string? _evalsFolder;
    private readonly Permissions.IExecutionBoundaryGuard? _guard;
    private readonly Trust.IMemoryWriteGate? _writeGate;
    private readonly Trust.IQuarantineStore? _quarantine;

    private readonly List<LearningRunResult> _recentRuns = new();
    private long _runs, _signals, _signalsRejected, _proposals, _autoApplied, _approved, _rejected, _expired;
    private bool _disposed;

    public AgentLearningService(
        string databasePath,
        Func<LearningPolicy>? policy = null,
        IRedactionService? redaction = null,
        IPiiScrubber? piiScrubber = null,
        ISecurityPolicyCenter? securityPolicy = null,
        MemoryStore? memoryStore = null,
        ISkillLearningService? skillLearning = null,
        IArtifactStore? artifactStore = null,
        ICheckpointService? checkpointService = null,
        IDomainEventBus? bus = null,
        IAgentTaskService? tasks = null,
        string? evalsFolder = null,
        Permissions.IExecutionBoundaryGuard? executionGuard = null,
        Trust.IMemoryWriteGate? writeGate = null,
        Trust.IQuarantineStore? quarantineStore = null)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
            throw new ArgumentException("Database path is required.", nameof(databasePath));
        var dir = Path.GetDirectoryName(Path.GetFullPath(databasePath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        _db = new LiteDatabase(new ConnectionString { Filename = databasePath, Connection = ConnectionType.Shared });
        _policy = policy ?? (static () => LearningPolicy.Default);
        _redaction = redaction;
        _pii = piiScrubber;
        _security = securityPolicy;
        _memory = memoryStore;
        _skills = skillLearning;
        _artifacts = artifactStore;
        _checkpoints = checkpointService;
        _bus = bus;
        _tasks = tasks;
        _evalsFolder = evalsFolder;
        _guard = executionGuard;
        _writeGate = writeGate;
        _quarantine = quarantineStore;

        lock (_gate)
        {
            _db.GetCollection<LearningProposal>(ProposalsCollection).EnsureIndex(p => p.Status);
            _db.GetCollection<LearningProposal>(ProposalsCollection).EnsureIndex(p => p.CreatedUtc);
            _db.GetCollection<EvolutionJournalEntry>(JournalCollection).EnsureIndex(j => j.TimestampUtc);
            _db.GetCollection<LearningEffectivenessRecord>(EffectivenessCollection).EnsureIndex(e => e.LearningItemId);
        }
    }

    public LearningPolicy Policy => SafePolicy();

    public event Action? Changed;

    public async Task<LearningRunResult> AnalyzeAsync(LearningRunRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var policy = SafePolicy();
        var runId = "lr_" + Guid.NewGuid().ToString("N")[..8];
        var sw = Stopwatch.StartNew();
        var proposalIds = new List<string>();
        int rejected = 0, noLearning = 0, created = 0, autoApplied = 0, collected = 0;
        string? artifactId = null;
        AgentTaskId? learningTaskId = null;

        try
        {
            var signals = (request.Signals ?? Array.Empty<LearningSignal>())
                .Where(s => s is not null).Take(Math.Max(1, policy.MaxSignalsPerRun)).ToList();
            if (_tasks is not null)
            {
                var snap = _tasks.CreateTask(AgentTaskKind.MemoryMaintenance, "Agent learning run", "AgentLearning",
                    request.CorrelationId ?? runId);
                learningTaskId = snap.Id;
                _tasks.Start(learningTaskId.Value, $"Analyzing {signals.Count} learning signal(s).");
                _tasks.SetPlan(learningTaskId.Value, "Classify signals, generate review proposals, and auto-apply only low-risk memory.",
                    new[]
                    {
                        new AgentTaskPlanStep("Collect signals", AgentTaskStepStatus.Completed),
                        new AgentTaskPlanStep("Classify and gate", AgentTaskStepStatus.Running),
                        new AgentTaskPlanStep("Create proposals"),
                        new AgentTaskPlanStep("Route auto-applies"),
                        new AgentTaskPlanStep("Write journal/artifact"),
                    });
            }
            Publish(new AgentLearningRunStarted(runId, request.Source, signals.Count));

            var newProposals = new List<LearningProposal>();
            foreach (var raw in signals)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (created >= policy.MaxProposalsPerRun) break;
                collected++;
                Publish(new AgentLearningSignalCollected(runId, raw.Source, raw.UserAuthored));

                var summary = Bound(raw.Summary, policy.MaxSummaryChars);
                var redaction = _redaction?.Redact(new RedactionRequest(summary, RedactionScope.Trace) { Label = "learning" });
                if (redaction is { RejectedSensitive: true } || LearningClassifier.LooksSecretLike(summary))
                {
                    rejected++;
                    Interlocked.Increment(ref _signalsRejected);
                    if (!request.DryRun)
                        AppendJournal(new EvolutionJournalEntry
                        {
                            Action = "rejected-secret",
                            Source = raw.Source,
                            Summary = "A learning signal was rejected because it contained secret-like content.",
                            Actor = "system",
                            RunId = runId,
                            CorrelationId = raw.CorrelationId,
                        });
                    continue;
                }
                var safeSummary = redaction?.RedactedText ?? summary;

                bool pii = false, sensitive = false;
                if (_pii is not null)
                {
                    var det = _pii.Detect(new PiiDetectionRequest(safeSummary)
                    {
                        Source = raw.UserAuthored ? PiiContentSource.UserAuthored
                            : raw.FromUntrustedContent ? PiiContentSource.WebDerived : PiiContentSource.ModelExtracted,
                        Surface = "learning",
                    });
                    if (det.Action == PiiScrubAction.RejectStorage)
                    {
                        rejected++;
                        Interlocked.Increment(ref _signalsRejected);
                        continue;
                    }
                    pii = det.HasFindings;
                    sensitive = det.Action is PiiScrubAction.MarkSensitive or PiiScrubAction.RequireUserReview;
                    if (det.HasFindings) safeSummary = det.RedactedText;
                }

                if (Trust.ContaminationHeuristics.LooksInjected(safeSummary) || Trust.ContaminationHeuristics.LooksTampering(safeSummary))
                {
                    rejected++;
                    Interlocked.Increment(ref _signalsRejected);
                    var tampering = Trust.ContaminationHeuristics.LooksTampering(safeSummary);
                    _quarantine?.Quarantine(new Trust.QuarantineEntry
                    {
                        Reason = tampering ? Trust.QuarantineReason.InstructionTampering : Trust.QuarantineReason.PromptInjection,
                        SourceKind = "learning-signal",
                        RedactedSummary = "learning signal quarantined: contamination marker",
                        Signature = Trust.ContentSignature.Compute(safeSummary),
                        CorrelationId = raw.CorrelationId,
                    });
                    _quarantine?.Suppress(Trust.ContentSignature.Compute(safeSummary), "learning", "contaminated signal");
                    Publish(new Trust.ContaminationDetected("learning-signal", tampering ? "InstructionTampering" : "PromptInjection") { Source = "AgentLearning" });
                    if (!request.DryRun)
                        AppendJournal(new EvolutionJournalEntry
                        {
                            Action = "rejected-contaminated",
                            Source = raw.Source,
                            Summary = "A learning signal was quarantined because it contained contamination markers.",
                            Actor = "system",
                            RunId = runId,
                            CorrelationId = raw.CorrelationId,
                        });
                    continue;
                }

                if (_quarantine?.IsSuppressed(Trust.ContentSignature.Compute(safeSummary), "learning") == true)
                {
                    rejected++;
                    Interlocked.Increment(ref _signalsRejected);
                    continue;
                }

                var sanitized = raw with { Summary = safeSummary };
                var c = LearningClassifier.Classify(sanitized, policy);
                if (c.Type == LearningProposalType.NoLearning) { noLearning++; continue; }

                var decision = EvaluatePolicy(c, raw);
                var denied = decision is { Decision: SecurityPolicyDecisionKind.Deny };

                var proposal = new LearningProposal
                {
                    Type = c.Type,
                    Source = raw.Source,
                    Risk = c.Risk,
                    Summary = safeSummary,
                    Detail = Bound(RedactSafe(raw.Key + " — " + c.Reason, RedactionScope.Trace), policy.MaxDetailChars),
                    ExpectedBenefit = c.ExpectedBenefit,
                    Confidence = c.Confidence,
                    ContainsPii = pii,
                    Sensitive = sensitive,
                    FromUntrustedContent = raw.FromUntrustedContent,
                    RequiresReview = c.RequiresReview || pii || sensitive || denied,
                    PolicyDecision = decision is null ? null : $"{decision.Decision} ({decision.Risk}): {Bound(decision.Reason, 160)}",
                    SourceRefs = raw.SourceRefs.Where(r => !string.IsNullOrWhiteSpace(r)).Take(12).ToList(),
                    ConversationId = raw.ConversationId,
                    TaskId = raw.TaskId ?? request.TaskId,
                    CorrelationId = raw.CorrelationId ?? request.CorrelationId,
                    ArtifactIds = raw.ArtifactIds.Where(a => !string.IsNullOrWhiteSpace(a)).Take(8).ToList(),
                    RunId = runId,
                    ReviewDeadlineUtc = DateTime.UtcNow.AddDays(Math.Max(1, policy.ReviewDeadlineDays)),
                };

                if (IsDuplicate(proposal)) { noLearning++; continue; }
                if (request.DryRun) { created++; continue; }

                InsertProposal(proposal, policy);
                created++;
                proposalIds.Add(proposal.Id);
                Interlocked.Increment(ref _proposals);
                AppendJournal(JournalFor(proposal, "proposed", "system"));
                Publish(new AgentLearningProposalCreated(proposal.Id, proposal.Type, proposal.Risk, proposal.RequiresReview));
                newProposals.Add(proposal);

                if (CanAutoApply(proposal, raw, policy, denied))
                {
                    var applied = await ApplyAsync(proposal, auto: true, cancellationToken).ConfigureAwait(false);
                    if (applied) { autoApplied++; Interlocked.Increment(ref _autoApplied); }
                }
            }

            if (!request.DryRun && created > 0)
                artifactId = WriteRunArtifact(runId, request.Source, newProposals, autoApplied);
            if (_tasks is not null && learningTaskId is { } tid)
            {
                _tasks.UpdatePlanStep(tid, 1, AgentTaskStepStatus.Completed);
                _tasks.UpdatePlanStep(tid, 2, AgentTaskStepStatus.Completed, $"{created} proposal(s)");
                _tasks.UpdatePlanStep(tid, 3, AgentTaskStepStatus.Completed, $"{autoApplied} auto-applied");
                _tasks.UpdatePlanStep(tid, 4, AgentTaskStepStatus.Completed);
                if (artifactId is not null)
                    _tasks.AddArtifact(tid, new AgentTaskArtifactRef("artifact", "Learning run summary", artifactId, "text/markdown"));
            }

            sw.Stop();
            Interlocked.Increment(ref _runs);
            Interlocked.Add(ref _signals, collected);
            var result = new LearningRunResult
            {
                RunId = runId,
                Source = request.Source,
                SignalsCollected = collected,
                SignalsRejected = rejected,
                NoLearningCount = noLearning,
                ProposalsCreated = created,
                AutoApplied = autoApplied,
                ProposalIds = proposalIds,
                SummaryArtifactId = artifactId,
                ElapsedMs = sw.Elapsed.TotalMilliseconds,
            };
            RememberRun(result);
            Publish(new AgentLearningRunCompleted(runId, created, autoApplied, noLearning, result.ElapsedMs));
            if (_tasks is not null && learningTaskId is { } done)
                _tasks.Complete(done, $"Learning run complete: {created} proposal(s), {autoApplied} auto-applied, {noLearning} no-op.");
            RaiseChanged();
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            Publish(new AgentLearningRunFailed(runId, ex.GetType().Name));
            if (_tasks is not null && learningTaskId is { } failed)
                _tasks.Fail(failed, "Agent learning run failed.", ex.GetType().Name);
            var result = new LearningRunResult
            {
                RunId = runId,
                Source = request.Source,
                SignalsCollected = collected,
                SignalsRejected = rejected,
                NoLearningCount = noLearning,
                ProposalsCreated = created,
                AutoApplied = autoApplied,
                ProposalIds = proposalIds,
                Error = ex.GetType().Name,
                ElapsedMs = sw.Elapsed.TotalMilliseconds,
            };
            RememberRun(result);
            return result;
        }
    }

    private bool CanAutoApply(LearningProposal p, LearningSignal signal, LearningPolicy policy, bool policyDenied)
        => !policyDenied
           && policy.AutoApplyLowRiskMemory
           && !policy.AskBeforeLearning
           && p.Type is LearningProposalType.MemoryCandidate or LearningProposalType.Preference
           && p.Risk == LearningRiskLevel.Low
           && !p.RequiresReview && !p.ContainsPii && !p.Sensitive && !p.FromUntrustedContent
           && signal.UserAuthored
           && p.Confidence >= policy.MinConfidenceToAutoApply;

    public Task<IReadOnlyList<LearningProposal>> GetPendingProposalsAsync(CancellationToken cancellationToken = default)
        => GetProposalsAsync(100, LearningProposalStatus.Pending, cancellationToken);

    public Task<IReadOnlyList<LearningProposal>> GetProposalsAsync(
        int max = 100, LearningProposalStatus? status = null, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<LearningProposal> list;
        lock (_gate)
        {
            var all = _db.GetCollection<LearningProposal>(ProposalsCollection).FindAll();
            var q = status is { } s ? all.Where(p => p.Status == s) : all;
            list = q.OrderByDescending(p => p.CreatedUtc).Take(Math.Clamp(max, 1, 500)).ToList();
        }
        return Task.FromResult(list);
    }

    public async Task<LearningReviewDecision> ApproveAsync(string proposalId, CancellationToken cancellationToken = default)
    {
        var p = FindProposal(proposalId);
        if (p is null)
            return new LearningReviewDecision(proposalId ?? "", false, LearningProposalStatus.Failed) { Error = "not found" };
        if (!p.IsPending)
            return new LearningReviewDecision(p.Id, false, p.Status) { Error = "not pending" };

        p.Status = LearningProposalStatus.Approved;
        p.DecidedUtc = DateTime.UtcNow;
        p.UpdatedUtc = DateTime.UtcNow;
        UpdateProposal(p);
        Interlocked.Increment(ref _approved);
        AppendJournal(JournalFor(p, "approved", "user"));
        Publish(new AgentLearningProposalApproved(p.Id, p.Type));

        var applied = await ApplyAsync(p, auto: false, cancellationToken).ConfigureAwait(false);
        var final = FindProposal(p.Id) ?? p;
        RaiseChanged();
        return new LearningReviewDecision(p.Id, true, final.Status)
        {
            AppliedRefId = final.AppliedRefId,
            AppliedRefKind = final.AppliedRefKind,
            Error = final.Status == LearningProposalStatus.Failed ? final.Error : null,
            Reason = applied ? null : final.DecisionNote,
        };
    }

    public Task<LearningReviewDecision> RejectAsync(string proposalId, string? reason, CancellationToken cancellationToken = default)
    {
        var p = FindProposal(proposalId);
        if (p is null)
            return Task.FromResult(new LearningReviewDecision(proposalId ?? "", false, LearningProposalStatus.Failed) { Error = "not found" });
        if (!p.IsPending)
            return Task.FromResult(new LearningReviewDecision(p.Id, false, p.Status) { Error = "not pending" });

        p.Status = LearningProposalStatus.Rejected;
        p.DecidedUtc = DateTime.UtcNow;
        p.UpdatedUtc = DateTime.UtcNow;
        p.DecisionNote = RedactSafe(reason, RedactionScope.Trace);
        UpdateProposal(p);
        Interlocked.Increment(ref _rejected);
        AppendJournal(JournalFor(p, "rejected", "user"));
        Publish(new AgentLearningProposalRejected(p.Id, p.Type));
        RaiseChanged();
        return Task.FromResult(new LearningReviewDecision(p.Id, false, LearningProposalStatus.Rejected) { Reason = p.DecisionNote });
    }

    private async Task<bool> ApplyAsync(LearningProposal p, bool auto, CancellationToken ct)
    {
        try
        {
            switch (p.Type)
            {
                case LearningProposalType.MemoryCandidate:
                case LearningProposalType.Preference:
                case LearningProposalType.ResearchFinding:
                {
                    var store = await StoreLearnedMemoryAsync(p, auto, ct).ConfigureAwait(false);
                    if (store.MemoryId is null)
                    {
                        if (auto && store.NeedsApproval)
                        {
                            p.Status = LearningProposalStatus.Pending;
                            p.DecisionNote = "Waiting for your approval (memory writes need your OK on this profile).";
                            p.UpdatedUtc = DateTime.UtcNow;
                            UpdateProposal(p);
                            return false;
                        }
                        MarkFailed(p, store.Note ?? "memory store unavailable or storage rejected");
                        return false;
                    }
                    MarkApplied(p, store.MemoryId, "memory", auto);
                    return true;
                }

                case LearningProposalType.ProceduralSkill:
                case LearningProposalType.ToolWorkflow:
                {
                    if (_skills is null) { MarkSuggestion(p, "skill learning unavailable — recorded as a suggestion"); return false; }
                    var run = await _skills.ScanAsync(new SkillLearningRequest
                    {
                        MaxProposals = 5,
                        MaxScan = 200,
                        MinOccurrences = 2,
                    }, ct).ConfigureAwait(false);
                    MarkApplied(p, run.RunId, "skill-run", auto,
                        note: $"skill learning scan produced {run.ProposalsCreated} draft(s) (disabled by default)");
                    return true;
                }

                case LearningProposalType.EvalCase:
                {
                    var fileName = WriteEvalDraft(p);
                    if (fileName is null) { MarkSuggestion(p, "evals folder unavailable — recorded as a suggestion"); return false; }
                    MarkApplied(p, fileName, "eval-draft", auto, note: "draft eval case written (disabled by default)");
                    return true;
                }

                case LearningProposalType.PersonaAdjustment:
                case LearningProposalType.SafetyRule:
                default:
                    MarkSuggestion(p, p.Type == LearningProposalType.PersonaAdjustment
                        ? "persona adjustment recorded — apply it yourself in Persona Lab"
                        : "safety suggestion recorded — review it in Settings");
                    return false;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            MarkFailed(p, ex.GetType().Name);
            return false;
        }
    }

    private sealed record StoredMemoryResult(string? MemoryId, bool NeedsApproval = false, string? Note = null);

    private async Task<StoredMemoryResult> StoreLearnedMemoryAsync(LearningProposal p, bool auto, CancellationToken ct)
    {
        if (_memory is null) return new StoredMemoryResult(null, Note: "memory store unavailable");

        var content = p.Summary.Trim();
        if (content.Length == 0) return new StoredMemoryResult(null, Note: "empty content");

        var record = new SemanticMemoryRecord
        {
            Kind = p.Type == LearningProposalType.Preference ? SemanticMemoryKind.Preference : SemanticMemoryKind.Fact,
            Layer = MemoryLayer.Semantic,
            Key = string.Empty,
            Content = content,
            Keywords = MemoryText.ExtractTerms(content),
            Tags = new List<string> { "learned", p.Type.ToString().ToLowerInvariant() },
            ConversationId = null,
            OriginSessionId = p.ConversationId ?? "learning",
            Importance = 1.0,
            Confidence = Math.Clamp(p.Confidence, 0.0, 1.0),
            Trust = p.FromUntrustedContent ? MemoryTrust.Low : MemoryTrust.Normal,
            SchemaVersion = 2,
            ExtractionVersion = "agent-learning-v1",
            EpistemicKind = p.Source is LearningSignalSource.UserFeedback
                or LearningSignalSource.PersonaProfileCorrection or LearningSignalSource.Manual
                ? MemoryEpistemicKind.ExplicitUserFact
                : MemoryEpistemicKind.ModelInference,
            Sensitivity = p.Sensitive ? MemorySensitivity.Sensitive : MemorySensitivity.Normal,
            CausalParentMemoryIds = p.SourceRefs
                .Where(static id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(64)
                .ToList(),
        };
        if (p.Type == LearningProposalType.ResearchFinding)
        {
            record.Trust = MemoryTrust.Low;
            record.Tags.Add("research");
        }

        if (_writeGate is null && _pii is not null)
        {
            var det = _pii.Detect(new PiiDetectionRequest(record.Content)
            { Source = PiiContentSource.ModelExtracted, Surface = "memory" });
            switch (det.Action)
            {
                case PiiScrubAction.RejectStorage:
                    return new StoredMemoryResult(null, Note: "PII gate rejected storage");
                case PiiScrubAction.RequireUserReview:
                case PiiScrubAction.MarkSensitive:
                    record.Visibility = MemoryVisibility.Internal;
                    if (!record.Tags.Contains("sensitive")) record.Tags.Add("sensitive");
                    break;
                case PiiScrubAction.Redact:
                case PiiScrubAction.StoreSummaryOnly:
                case PiiScrubAction.Hash:
                    record.Content = det.RedactedText;
                    record.Tags.Add("pii-redacted");
                    break;
            }
        }

        MemoryProvenanceWriter.Attach(record, new MemoryProvenance
        {
            CreatedBy = MapSourceKind(p.Source),
            UpdatedBy = MapSourceKind(p.Source),
            CorrelationId = p.CorrelationId ?? p.RunId,
            Sources =
            {
                new MemorySourceRef
                {
                    Kind = MapSourceKind(p.Source),
                    SourceId = p.SourceRefs.FirstOrDefault() ?? p.RunId,
                    Title = "agent learning proposal " + p.Id,
                    SourceTimestampUtc = DateTime.UtcNow,
                },
            },
            Extraction = new MemoryExtractionInfo
            {
                CapturedAtUtc = DateTime.UtcNow,
                ExtractedAtUtc = DateTime.UtcNow,
                SchemaVersion = 2,
                ExtractionVersion = "agent-learning-v1",
                ExtractorProvider = "learning-loop",
                Confidence = record.Confidence,
            },
        });
        MemoryProvenanceWriter.Revise(record, MapSourceKind(p.Source), p.Id, "create",
            changedFields: "Content,Keywords,Layer", newSummary: record.Content);

        if (_writeGate is not null)
        {
            var verdict = _writeGate.Evaluate(new Trust.MemoryWriteRequest
            {
                Record = record,
                Writer = p.Type == LearningProposalType.ResearchFinding
                    ? Trust.MemoryWriterKind.Research : Trust.MemoryWriterKind.AgentLearning,
                SourceTrust = p.FromUntrustedContent
                    ? Trust.InformationTrust.WebUntrusted
                    : Trust.InformationTrustPolicy.FromMemoryTrust(record.Trust),
                ContentSource = p.FromUntrustedContent ? PiiContentSource.WebDerived : PiiContentSource.ModelExtracted,
                CorrelationId = p.CorrelationId ?? p.RunId,
            });
            record = verdict.Record;
            if (verdict.Action == Trust.MemoryWriteAction.Reject)
                return new StoredMemoryResult(null, Note: "trust gate rejected: " + string.Join(",", verdict.Reasons));
            if (verdict.Action == Trust.MemoryWriteAction.Quarantine)
            {
                _quarantine?.Suppress(Trust.ContentSignature.Compute(record.Content), "learning", "quarantined learning proposal");
                return new StoredMemoryResult(null, Note: "trust gate quarantined: " + string.Join(",", verdict.Reasons));
            }
        }

        var memory = _memory;
        var memoryId = record.Id.ToString();

        CheckpointRequest BuildCheckpointRequest() => new()
        {
            Scope = CheckpointScope.Other,
            Kind = CheckpointKind.Other,
            Target = CheckpointTarget.For("learned-memory", Bound(record.Content, 120), memoryId),
            Source = "AgentLearning",
            Description = "Applied learning proposal " + p.Id,
            CorrelationId = p.CorrelationId,
            TaskId = p.TaskId,
            PayloadSizeBytes = record.Content.Length,
            Rollback = async tk =>
            {
                await memory.DeleteByIdsAsync(new[] { record.Id }, tk).ConfigureAwait(false);
                return RollbackResult.Ok("learned memory removed");
            },
        };

        if (_guard is not null)
        {
            var run = await _guard.RunAsync(new Permissions.EnforcedActionContext
            {
                ActionId = "learning.memory_apply",
                ResourceKind = "memory",
                ResourceDisplay = Bound(record.Content, 80),
                Reason = "apply learning proposal " + p.Id,
                CorrelationId = p.CorrelationId ?? p.RunId,
                NonInteractive = auto,
                Revalidate = () =>
                {
                    var cur = FindProposal(p.Id);
                    return cur is not null
                           && string.Equals(cur.Summary, p.Summary, StringComparison.Ordinal)
                           && cur.Status is LearningProposalStatus.Pending or LearningProposalStatus.Approved;
                },
                Checkpoint = BuildCheckpointRequest,
            }, tk => memory.UpsertSemanticMemoryAsync(record, tk), ct).ConfigureAwait(false);

            if (!run.Executed)
                return new StoredMemoryResult(null,
                    NeedsApproval: run.Outcome is Permissions.EnforcementOutcome.Rejected
                        or Permissions.EnforcementOutcome.ApprovalRequired,
                    Note: run.Note);

            p.CheckpointId = run.CheckpointId;
            return new StoredMemoryResult(memoryId);
        }

        await _memory.UpsertSemanticMemoryAsync(record, ct).ConfigureAwait(false);
        var cp = _checkpoints?.Create(BuildCheckpointRequest());
        if (cp is not null) p.CheckpointId = cp.Id.ToString();
        return new StoredMemoryResult(memoryId);
    }

    private string? WriteEvalDraft(LearningProposal p)
    {
        if (string.IsNullOrWhiteSpace(_evalsFolder)) return null;
        try
        {
            Directory.CreateDirectory(_evalsFolder!);
            var path = Path.Combine(_evalsFolder!, "learned-draft-cases.json");

            JsonObject root;
            if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject existing)
                root = existing;
            else
                root = new JsonObject
                {
                    ["schemaVersion"] = 1,
                    ["id"] = "learned-drafts",
                    ["name"] = "Learned draft cases",
                    ["description"] = "Draft eval cases proposed by the Agent Learning loop. " +
                                      "All cases ship DISABLED — review, edit, and enable them explicitly.",
                    ["defaultMode"] = "Static",
                    ["cases"] = new JsonArray(),
                };

            var cases = root["cases"] as JsonArray ?? new JsonArray();
            if (cases.Count >= 50) return Path.GetFileName(path);

            cases.Add(new JsonObject
            {
                ["id"] = "learned-" + p.Id[..Math.Min(8, p.Id.Length)],
                ["title"] = Bound(p.Summary, 160),
                ["kind"] = "ChatBehavior",
                ["enabled"] = false,
                ["tags"] = new JsonArray("learned", p.Source.ToString().ToLowerInvariant()),
                ["input"] = new JsonObject { ["prompt"] = Bound(p.Summary, 400) },
                ["expected"] = new JsonObject { ["mustContain"] = new JsonArray() },
            });
            root["cases"] = cases;

            File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            return Path.GetFileName(path);
        }
        catch { return null; }
    }

    private void MarkApplied(LearningProposal p, string refId, string refKind, bool auto, string? note = null)
    {
        p.Status = LearningProposalStatus.Applied;
        p.AppliedRefId = refId;
        p.AppliedRefKind = refKind;
        p.DecisionNote = note;
        p.DecidedUtc ??= DateTime.UtcNow;
        p.UpdatedUtc = DateTime.UtcNow;
        UpdateProposal(p);
        AppendJournal(JournalFor(p, auto ? "auto-applied" : "applied", auto ? "auto" : "user"));
        Publish(new AgentLearningProposalApplied(p.Id, p.Type, refKind, auto));
    }

    private string? WriteSuggestionDraft(LearningProposal p)
    {
        if (_artifacts is null) return null;
        if (p.Type is not (LearningProposalType.PersonaAdjustment or LearningProposalType.SafetyRule)) return null;
        try
        {
            var isPersona = p.Type == LearningProposalType.PersonaAdjustment;
            var title = isPersona ? "Persona adjustment draft" : "Safety rule draft";
            var body =
                "# " + title + "\n\n" +
                "- proposal: " + p.Id + "\n" +
                "- source: " + p.Source + "\n" +
                "- risk: " + p.Risk + "\n" +
                "- confidence: " + p.Confidence.ToString("0.00") + "\n\n" +
                "## Proposed Change\n\n" +
                RedactSafe(p.Summary, RedactionScope.Artifact) + "\n\n" +
                "## Rationale\n\n" +
                RedactSafe(string.IsNullOrWhiteSpace(p.ExpectedBenefit) ? p.Detail : p.ExpectedBenefit, RedactionScope.Artifact) + "\n\n" +
                "## Apply Guidance\n\n" +
                (isPersona
                    ? "Review this draft in Persona Lab and copy only the intended behavior into the active persona/profile."
                    : "Review this draft in Settings or the security policy surface before enabling any enforcement.") + "\n";

            var artifact = _artifacts.CreateText(
                ArtifactKind.Report,
                title + " " + p.Id[..Math.Min(8, p.Id.Length)],
                body,
                new ArtifactSource(ArtifactSourceType.Diagnostic, "AgentLearning"),
                taskId: p.TaskId,
                correlationId: p.CorrelationId ?? p.RunId,
                description: "Review-only draft generated by the agent learning loop.",
                tags: new[] { "learning", isPersona ? "persona-adjustment" : "safety-rule", "draft" },
                retention: ArtifactRetentionPolicy.Pinned);
            if (artifact is null) return null;
            if (!p.ArtifactIds.Contains(artifact.Id)) p.ArtifactIds.Add(artifact.Id);
            return artifact.Id;
        }
        catch { return null; }
    }

    private void MarkSuggestion(LearningProposal p, string note)
    {
        var draftArtifactId = WriteSuggestionDraft(p);
        p.Status = LearningProposalStatus.Approved;
        p.AppliedRefId = draftArtifactId;
        p.AppliedRefKind = "suggestion";
        p.DecisionNote = note;
        p.UpdatedUtc = DateTime.UtcNow;
        UpdateProposal(p);
        AppendJournal(JournalFor(p, "suggested", "system"));
    }

    private void MarkFailed(LearningProposal p, string error)
    {
        p.Status = LearningProposalStatus.Failed;
        p.Error = error;
        p.UpdatedUtc = DateTime.UtcNow;
        UpdateProposal(p);
        AppendJournal(JournalFor(p, "failed", "system"));
    }

    public Task RecordUsageAsync(string learningItemId, string usedAs, string outcome, double scoreDelta,
        string? taskId = null, string? correlationId = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(learningItemId)) return Task.CompletedTask;
        var policy = SafePolicy();
        var p = FindProposal(learningItemId);

        var record = new LearningEffectivenessRecord
        {
            LearningItemId = learningItemId,
            AppliedRefId = p?.AppliedRefId,
            UsedAs = string.IsNullOrWhiteSpace(usedAs) ? "memory" : usedAs.Trim().ToLowerInvariant(),
            Outcome = string.IsNullOrWhiteSpace(outcome) ? "neutral" : outcome.Trim().ToLowerInvariant(),
            ScoreDelta = Math.Clamp(scoreDelta, -1.0, 1.0),
            UsedByTaskId = taskId,
            UsedByCorrelationId = correlationId,
        };
        lock (_gate)
        {
            var col = _db.GetCollection<LearningEffectivenessRecord>(EffectivenessCollection);
            col.Insert(record);
            var count = col.Count();
            if (count > policy.MaxEffectivenessRecords)
                foreach (var old in col.FindAll().OrderBy(e => e.UsedAtUtc).Take(count - policy.MaxEffectivenessRecords))
                    col.Delete(old.Id);
        }
        AppendJournal(new EvolutionJournalEntry
        {
            Action = record.ScoreDelta < 0 ? "feedback" : "used",
            Type = p?.Type ?? LearningProposalType.NoLearning,
            Source = p?.Source ?? LearningSignalSource.Manual,
            Summary = $"Learned item was used as {record.UsedAs} ({record.Outcome}).",
            Actor = "system",
            ProposalId = learningItemId,
            CorrelationId = correlationId,
            AppliedRefId = p?.AppliedRefId,
        });
        Publish(new AgentLearningEffectivenessRecorded(learningItemId, record.UsedAs, record.Outcome));
        RaiseChanged();
        return Task.CompletedTask;
    }

    public Task RecordAppliedRefUsageAsync(string appliedRefId, string usedAs, string outcome, double scoreDelta,
        string? taskId = null, string? correlationId = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(appliedRefId)) return Task.CompletedTask;
        LearningProposal? proposal;
        lock (_gate)
        {
            proposal = _db.GetCollection<LearningProposal>(ProposalsCollection).FindAll()
                .Where(p => p.Status == LearningProposalStatus.Applied
                            && string.Equals(p.AppliedRefId, appliedRefId, StringComparison.Ordinal))
                .OrderByDescending(p => p.UpdatedUtc)
                .FirstOrDefault();
        }
        return proposal is null
            ? Task.CompletedTask
            : RecordUsageAsync(proposal.Id, usedAs, outcome, scoreDelta, taskId, correlationId, cancellationToken);
    }

    public Task<LearningEffectivenessSummary> GetEffectivenessAsync(string learningItemId, CancellationToken cancellationToken = default)
    {
        List<LearningEffectivenessRecord> rows;
        lock (_gate)
        {
            rows = _db.GetCollection<LearningEffectivenessRecord>(EffectivenessCollection)
                .Find(e => e.LearningItemId == learningItemId).ToList();
        }
        var summary = new LearningEffectivenessSummary(
            learningItemId,
            rows.Count,
            rows.Count(r => r.ScoreDelta > 0),
            rows.Count(r => r.ScoreDelta < 0),
            Math.Round(rows.Sum(r => r.ScoreDelta), 4),
            rows.Count == 0 ? null : new DateTimeOffset(rows.Max(r => r.UsedAtUtc), TimeSpan.Zero));
        return Task.FromResult(summary);
    }

    public Task<int> RunDecayAsync(CancellationToken cancellationToken = default)
        => RunDecayAsync(DateTime.UtcNow, cancellationToken);

    internal Task<int> RunDecayAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        var policy = SafePolicy();
        var now = nowUtc;
        int expired = 0, lowValue = 0;

        List<LearningProposal> pendingPast, appliedOld;
        lock (_gate)
        {
            var all = _db.GetCollection<LearningProposal>(ProposalsCollection).FindAll().ToList();
            pendingPast = all
                .Where(p => p.Status == LearningProposalStatus.Pending && p.ReviewDeadlineUtc is { } d && d <= now)
                .ToList();
            appliedOld = all
                .Where(p => p.Status == LearningProposalStatus.Applied
                            && p.CreatedUtc <= now.AddDays(-Math.Max(1, policy.LowValueAfterDays))
                            && (p.DecisionNote is null || !p.DecisionNote.Contains("[low-value]", StringComparison.Ordinal)))
                .ToList();
        }

        foreach (var p in pendingPast)
        {
            cancellationToken.ThrowIfCancellationRequested();
            p.Status = LearningProposalStatus.Expired;
            p.UpdatedUtc = now;
            UpdateProposal(p);
            expired++;
            Interlocked.Increment(ref _expired);
            AppendJournal(JournalFor(p, "expired", "system"));
        }

        foreach (var p in appliedOld)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LearningEffectivenessSummary eff;
            lock (_gate)
            {
                var rows = _db.GetCollection<LearningEffectivenessRecord>(EffectivenessCollection)
                    .Find(e => e.LearningItemId == p.Id).ToList();
                eff = new LearningEffectivenessSummary(p.Id, rows.Count,
                    rows.Count(r => r.ScoreDelta > 0), rows.Count(r => r.ScoreDelta < 0),
                    rows.Sum(r => r.ScoreDelta),
                    rows.Count == 0 ? null : new DateTimeOffset(rows.Max(r => r.UsedAtUtc), TimeSpan.Zero));
            }
            var unused = !eff.EverUsed || (eff.LastUsedUtc is { } last && last <= now.AddDays(-policy.LowValueAfterDays));
            var negative = eff.Score < 0;
            if (!unused && !negative) continue;

            p.DecisionNote = (p.DecisionNote ?? "") + " [low-value]";
            p.UpdatedUtc = now;
            UpdateProposal(p);
            lowValue++;
            AppendJournal(JournalFor(p, "decayed", "system"));
        }

        TrimJournal(policy);
        if (expired > 0 || lowValue > 0)
        {
            Publish(new AgentLearningDecayApplied(expired, lowValue));
            RaiseChanged();
        }
        return Task.FromResult(expired + lowValue);
    }

    public IReadOnlyList<EvolutionJournalEntry> Journal(int max = 100)
    {
        lock (_gate)
        {
            return _db.GetCollection<EvolutionJournalEntry>(JournalCollection)
                .FindAll().OrderByDescending(j => j.TimestampUtc).Take(Math.Clamp(max, 1, 500)).ToList();
        }
    }

    public IReadOnlyList<LearningRunResult> RecentRuns(int max = 20)
    {
        lock (_gate) return _recentRuns.Take(Math.Clamp(max, 1, 50)).ToList();
    }

    public LearningStats GetStats()
    {
        int pending;
        lock (_gate)
            pending = _db.GetCollection<LearningProposal>(ProposalsCollection)
                .FindAll().Count(p => p.Status == LearningProposalStatus.Pending);
        return new LearningStats(
            Interlocked.Read(ref _runs), Interlocked.Read(ref _signals), Interlocked.Read(ref _signalsRejected),
            Interlocked.Read(ref _proposals), Interlocked.Read(ref _autoApplied),
            Interlocked.Read(ref _approved), Interlocked.Read(ref _rejected), Interlocked.Read(ref _expired), pending);
    }

    private LearningPolicy SafePolicy()
    {
        try { return _policy() ?? LearningPolicy.Default; } catch { return LearningPolicy.Default; }
    }

    private SecurityPolicyDecision? EvaluatePolicy(LearningClassification c, LearningSignal s)
    {
        if (_security is null) return null;
        try
        {
            var category = c.Type switch
            {
                LearningProposalType.SafetyRule => SecurityPolicyCategory.SensitiveMemory,
                LearningProposalType.PersonaAdjustment => SecurityPolicyCategory.SensitiveMemory,
                _ => SecurityPolicyCategory.MemoryWrite,
            };
            return _security.Evaluate(new SecurityPolicyRequest(category, "learning.apply." + c.Type.ToString().ToLowerInvariant())
            {
                SourceModule = "AgentLearning",
                CorrelationId = s.CorrelationId,
                TaskId = s.TaskId,
                Mode = SecurityOperationMode.Background,
                RiskHint = c.Risk switch
                {
                    LearningRiskLevel.Critical => SecurityPolicyRiskLevel.Critical,
                    LearningRiskLevel.High => SecurityPolicyRiskLevel.High,
                    LearningRiskLevel.Medium => SecurityPolicyRiskLevel.Medium,
                    _ => SecurityPolicyRiskLevel.Low,
                },
            });
        }
        catch { return null; }
    }

    private static MemorySourceKind MapSourceKind(LearningSignalSource source) => source switch
    {
        LearningSignalSource.ChatCompleted => MemorySourceKind.ChatMessage,
        LearningSignalSource.UserFeedback => MemorySourceKind.UserFeedback,
        LearningSignalSource.PersonaProfileCorrection => MemorySourceKind.UserCorrection,
        LearningSignalSource.AgentTaskCompleted => MemorySourceKind.AgentTask,
        LearningSignalSource.AutomationCompleted => MemorySourceKind.AgentTask,
        LearningSignalSource.ResearchCompleted => MemorySourceKind.ResearchEvidence,
        LearningSignalSource.MemoryCurationApplied => MemorySourceKind.MemoryCurationProposal,
        LearningSignalSource.SkillLearningApproved => MemorySourceKind.SkillLearningDraft,
        _ => MemorySourceKind.ManualEntry,
    };

    private bool IsDuplicate(LearningProposal candidate)
    {
        var sig = candidate.Signature();
        lock (_gate)
        {
            return _db.GetCollection<LearningProposal>(ProposalsCollection).FindAll()
                .Any(p => (p.Status is LearningProposalStatus.Pending or LearningProposalStatus.Applied
                               or LearningProposalStatus.Approved)
                          && p.Signature() == sig);
        }
    }

    private void InsertProposal(LearningProposal p, LearningPolicy policy)
    {
        lock (_gate)
        {
            var col = _db.GetCollection<LearningProposal>(ProposalsCollection);
            col.Insert(p);
            var count = col.Count();
            if (count > policy.MaxStoredProposals)
                foreach (var old in col.FindAll().Where(x => x.IsResolved)
                             .OrderBy(x => x.UpdatedUtc).Take(count - policy.MaxStoredProposals))
                    col.Delete(old.Id);
        }
    }

    private void UpdateProposal(LearningProposal p)
    {
        lock (_gate) _db.GetCollection<LearningProposal>(ProposalsCollection).Update(p);
    }

    private LearningProposal? FindProposal(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        lock (_gate) return _db.GetCollection<LearningProposal>(ProposalsCollection).FindById(id);
    }

    private EvolutionJournalEntry JournalFor(LearningProposal p, string action, string actor) => new()
    {
        Action = action,
        Type = p.Type,
        Source = p.Source,
        Summary = p.Summary,
        Actor = actor,
        ProposalId = p.Id,
        RunId = p.RunId,
        SourceRefs = p.SourceRefs.ToList(),
        CorrelationId = p.CorrelationId,
        AppliedRefId = p.AppliedRefId,
    };

    private void AppendJournal(EvolutionJournalEntry entry)
    {
        entry.Summary = RedactSafe(entry.Summary, RedactionScope.Trace);
        lock (_gate) _db.GetCollection<EvolutionJournalEntry>(JournalCollection).Insert(entry);
    }

    private void TrimJournal(LearningPolicy policy)
    {
        lock (_gate)
        {
            var col = _db.GetCollection<EvolutionJournalEntry>(JournalCollection);
            var count = col.Count();
            if (count > policy.MaxJournalEntries)
                foreach (var old in col.FindAll().OrderBy(j => j.TimestampUtc).Take(count - policy.MaxJournalEntries))
                    col.Delete(old.Id);
        }
    }

    private string? WriteRunArtifact(string runId, LearningSignalSource source, List<LearningProposal> proposals, int autoApplied)
    {
        if (_artifacts is null || proposals.Count == 0) return null;
        try
        {
            var sb = new StringBuilder();
            sb.Append("# Learning run ").Append(runId).Append('\n');
            sb.Append("- trigger: ").Append(source).Append('\n');
            sb.Append("- proposals: ").Append(proposals.Count)
              .Append(" (auto-applied: ").Append(autoApplied).Append(")\n\n");
            foreach (var p in proposals.Take(12))
                sb.Append("- [").Append(p.Type).Append('/').Append(p.Risk).Append("] ")
                  .Append(p.Summary).Append(" (proposal ").Append(p.Id).Append(")\n");

            var artifact = _artifacts.CreateText(
                ArtifactKind.Report, "Learning run " + runId,
                RedactSafe(sb.ToString(), RedactionScope.Artifact),
                new ArtifactSource(ArtifactSourceType.Diagnostic, "AgentLearning"),
                correlationId: runId, description: "Redacted agent-learning run summary",
                tags: new[] { "learning" });
            return artifact?.Id;
        }
        catch { return null; }
    }

    private string RedactSafe(string? text, RedactionScope scope)
    {
        if (string.IsNullOrEmpty(text)) return "";
        try { return _redaction?.RedactText(text, scope) ?? text!; }
        catch { return "[redaction failed — content withheld]"; }
    }

    private static string Bound(string? s, int max)
    {
        var t = (s ?? "").Trim();
        return t.Length <= max ? t : t[..max];
    }

    private void RememberRun(LearningRunResult result)
    {
        lock (_gate)
        {
            _recentRuns.Insert(0, result);
            if (_recentRuns.Count > 50) _recentRuns.RemoveAt(_recentRuns.Count - 1);
        }
    }

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "AgentLearning" }); } catch { }
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_gate) _db.Dispose();
    }
}
