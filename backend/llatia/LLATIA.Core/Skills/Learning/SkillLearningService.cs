
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Agents;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Checkpoints;
using LLATIA.Core.Events;
using LLATIA.Core.Memory;
using LLATIA.Core.Permissions;

namespace LLATIA.Core.Skills.Learning;

public sealed class SkillLearningService : ISkillLearningService
{
    private readonly IAgentSkillService? _skills;
    private readonly string? _installRoot;
    private readonly SkillLearningPolicy _policy;
    private readonly IAgentTaskService? _tasks;
    private readonly IDomainEventBus? _bus;
    private readonly ICheckpointService? _checkpoints;
    private readonly IToolPermissionService? _permissions;
    private readonly IArtifactStore? _artifacts;
    private readonly MemoryStore? _memory;

    private readonly object _gate = new();
    private readonly Dictionary<string, SkillLearningProposal> _proposals = new();
    private readonly LinkedList<string> _order = new();
    private readonly List<SkillLearningResult> _runs = new();

    private const int MaxRetainedProposals = 300;
    private const int MaxRetainedRuns = 20;
    private const int MaxCandidateEvents = 20;

    private static readonly HashSet<string> HighRiskPermissions = new(StringComparer.OrdinalIgnoreCase)
    { "FileWrite", "Process", "Browser", "ComputerUse", "ExternalScript", "SecretAccess" };

    public event Action? Changed;

    public SkillLearningService(
        IAgentSkillService? skills,
        string? installRoot,
        SkillLearningPolicy? policy = null,
        IAgentTaskService? tasks = null,
        IDomainEventBus? bus = null,
        ICheckpointService? checkpoints = null,
        IToolPermissionService? permissions = null,
        IArtifactStore? artifacts = null,
        MemoryStore? memory = null)
    {
        _skills = skills;
        _installRoot = installRoot;
        _policy = policy ?? SkillLearningPolicy.Default;
        _tasks = tasks;
        _bus = bus;
        _checkpoints = checkpoints;
        _permissions = permissions;
        _artifacts = artifacts;
        _memory = memory;
    }

    public bool CanInstall => _skills is not null && !string.IsNullOrWhiteSpace(_installRoot);

    public async Task<SkillLearningResult> ScanAsync(SkillLearningRequest request, CancellationToken ct = default)
    {
        var req = request ?? SkillLearningRequest.Default;
        var runId = Guid.NewGuid().ToString("N");
        var started = DateTimeOffset.UtcNow;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var correlation = req.CorrelationId ?? runId;

        AgentTaskId? taskId = null;
        if (_tasks is not null)
        {
            var snap = _tasks.CreateTask(AgentTaskKind.Diagnostic, "Skill learning", req.Source ?? "SkillLearning", correlation);
            taskId = snap.Id;
            _tasks.Start(taskId.Value, "Scanning sources");
        }
        void Phase(string p) { if (_tasks is not null && taskId is { } t) _tasks.SetPhase(t, p); }
        void Progress(string m, double? pct = null) { if (_tasks is not null && taskId is { } t) _tasks.ReportProgress(t, m, pct); }

        Publish(new SkillLearningStartedEvent(runId) { Source = "SkillLearning", CorrelationId = correlation });

        try
        {
            ct.ThrowIfCancellationRequested();
            Phase("source scan");
            var scanned = 0;
            var candidates = new List<SkillLearningCandidate>();

            if (req.IncludeTasks && _tasks is not null)
            {
                var tasks = _tasks.RecentTasks(req.MaxScan);
                scanned += tasks.Count;
                candidates.AddRange(FromTasks(tasks, req));
            }

            ct.ThrowIfCancellationRequested();
            if (req.IncludeProceduralMemory && _memory is not null)
            {
                var mem = await _memory.GetAllSemanticMemoriesAsync(ct).ConfigureAwait(false);
                scanned += mem.Count;
                candidates.AddRange(FromProceduralMemory(mem));
            }

            Phase("candidate extraction");
            var emitted = 0;
            foreach (var c in candidates.Take(MaxCandidateEvents))
            {
                Publish(new SkillLearningCandidateFoundEvent(c.Source.ToString(), c.SignalKey) { Source = "SkillLearning", CorrelationId = correlation });
                emitted++;
            }
            Progress($"{candidates.Count} candidate(s)", 55);

            ct.ThrowIfCancellationRequested();
            Phase("deduplication + draft generation");
            var drafts = candidates
                .OrderByDescending(c => c.Confidence)
                .Take(Math.Max(0, req.MaxProposals))
                .Select(DraftProposal)
                .ToList();

            Phase("proposal creation");
            var created = RegisterProposals(drafts, req.MaxProposals);
            foreach (var p in created)
                Publish(new SkillLearningProposalCreatedEvent(p.Id, p.SkillName, p.Source.ToString(), p.Risk.ToString())
                { Source = "SkillLearning", CorrelationId = correlation });

            sw.Stop();
            var summary = BuildSummary(scanned, candidates.Count, created);
            var result = new SkillLearningResult(runId, started, scanned, candidates.Count, created.Count, sw.ElapsedMilliseconds, summary);
            RecordRun(result);
            WriteSummaryArtifact(result, correlation, taskId);

            Publish(new SkillLearningCompletedEvent(runId, created.Count) { Source = "SkillLearning", CorrelationId = correlation });
            if (_tasks is not null && taskId is { } tc) _tasks.Complete(tc, summary);
            Changed?.Invoke();
            return result;
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            if (_tasks is not null && taskId is { } tx) _tasks.Fail(tx, "Skill learning cancelled.");
            Publish(new SkillLearningFailedEvent(runId, "cancelled") { Source = "SkillLearning", CorrelationId = correlation });
            var r = new SkillLearningResult(runId, started, 0, 0, 0, sw.ElapsedMilliseconds, "Cancelled.", "cancelled");
            RecordRun(r); Changed?.Invoke(); return r;
        }
        catch (Exception ex)
        {
            sw.Stop();
            var msg = SecretRedactor.Redact(ex.Message) ?? "error";
            if (_tasks is not null && taskId is { } tf) _tasks.Fail(tf, "Skill learning failed.", msg);
            Publish(new SkillLearningFailedEvent(runId, Clip(msg, 120)) { Source = "SkillLearning", CorrelationId = correlation });
            var r = new SkillLearningResult(runId, started, 0, 0, 0, sw.ElapsedMilliseconds, "Failed.", Clip(msg, 200));
            RecordRun(r); Changed?.Invoke(); return r;
        }
    }


    private IEnumerable<SkillLearningCandidate> FromTasks(IReadOnlyList<AgentTaskSnapshot> tasks, SkillLearningRequest req)
    {
        var clean = tasks.Where(IsCleanLearnable).ToList();

        var groups = clean
            .Select(t => (Task: t, Tools: ExtractToolSequence(t)))
            .Where(x => x.Tools.Count >= _policy.MinToolCalls && x.Tools.Count <= _policy.MaxToolCalls)
            .GroupBy(x => x.Task.Kind + "|" + string.Join(">", CollapseConsecutive(x.Tools)));

        foreach (var g in groups)
        {
            var members = g.ToList();
            var occ = members.Count;
            var rep = members[0].Task;
            var tools = members[0].Tools;
            var refs = members.Take(5).Select(m => "task:" + m.Task.Id).ToList();

            if (occ >= req.MinOccurrences)
            {
                yield return new SkillLearningCandidate
                {
                    Source = SkillLearningSource.RepeatedProcedure,
                    SignalKey = g.Key,
                    Title = KindLabel(rep.Kind) + " workflow",
                    TaskKind = rep.Kind,
                    Occurrences = occ,
                    ToolSequence = tools,
                    SourceRefs = refs,
                    Confidence = Math.Min(0.85, 0.55 + 0.1 * Math.Min(occ, 4)),
                    Rationale = $"Same {KindLabel(rep.Kind)} tool sequence completed successfully {occ} times."
                };
            }
            else if (rep.Artifacts.Count > 0 || !string.IsNullOrWhiteSpace(rep.Summary))
            {
                yield return new SkillLearningCandidate
                {
                    Source = SkillLearningSource.AgentTask,
                    SignalKey = g.Key,
                    Title = KindLabel(rep.Kind) + " workflow",
                    TaskKind = rep.Kind,
                    Occurrences = 1,
                    ToolSequence = tools,
                    SourceRefs = refs,
                    Confidence = 0.5,
                    Rationale = $"A single successful {KindLabel(rep.Kind)} run that produced a useful result."
                };
            }
        }
    }

    private IEnumerable<SkillLearningCandidate> FromProceduralMemory(IReadOnlyList<SemanticMemoryRecord> memories)
    {
        foreach (var m in memories)
        {
            if (m.Layer != MemoryLayer.ProceduralSkill) continue;
            if (m.Visibility == MemoryVisibility.Internal) continue;
            if (string.IsNullOrWhiteSpace(m.Content)) continue;
            if (ContainsSecret(m.Content)) continue;

            var tags = (m.Tags ?? new List<string>()).Where(t => !string.IsNullOrWhiteSpace(t)).Take(6).ToList();
            yield return new SkillLearningCandidate
            {
                Source = SkillLearningSource.ProceduralMemory,
                SignalKey = "mem:" + m.Id,
                Title = FirstWords(m.Content, 6),
                TaskKind = null,
                Occurrences = 1,
                ToolSequence = tags,
                SourceRefs = new List<string> { "memory:" + m.Id },
                Confidence = Math.Clamp(m.Confidence, 0.4, 0.8),
                Rationale = "A ProceduralSkill memory that looks like a reusable procedure."
            };
        }
    }

    private SkillLearningProposal DraftProposal(SkillLearningCandidate c)
    {
        var tools = CollapseConsecutive(c.ToolSequence).Where(t => t.Length > 0).Distinct().Take(12).ToList();
        var perms = InferPermissions(tools);
        var risk = RiskFromPermissions(perms);

        var baseName = c.Source == SkillLearningSource.ProceduralMemory
            ? Clip(c.Title, 40)
            : KindLabel(c.TaskKind ?? AgentTaskKind.Chat) + (tools.Count > 0 ? " " + tools[0] : "") + " workflow";
        var displayName = Redact(baseName);
        var slug = AgentSkillId.From(displayName + "-" + ShortHash(c.SignalKey)).Value;
        if (string.IsNullOrEmpty(slug)) slug = "learned-skill-" + ShortHash(c.SignalKey);

        var area = AreaForKind(c.TaskKind);
        var toolList = string.Join(" → ", tools);
        var description = Redact(c.Source == SkillLearningSource.ProceduralMemory
            ? $"Reusable procedure learned from a ProceduralSkill memory."
            : $"Reusable {KindLabel(c.TaskKind ?? AgentTaskKind.Chat).ToLowerInvariant()} workflow learned from {c.Occurrences} successful run(s)"
              + (tools.Count > 0 ? $" using: {toolList}." : "."));

        var triggers = new List<string>
        {
            $"When the user needs a task similar to: {Redact(c.Title)}.",
        };
        if (tools.Count > 0) triggers.Add($"When the workflow would use: {toolList}.");

        var steps = tools.Count > 0
            ? tools.Select(t => $"Use the `{t}` tool as in the proven workflow.").Append("Synthesize the result and present a clear answer to the user.").ToList()
            : new List<string> { "Follow the proven procedure; confirm each action with the user when unsure." };

        var tags = new List<string> { "learned" };
        if (c.TaskKind is { } k) tags.Add(KindLabel(k).ToLowerInvariant().Replace(' ', '-'));
        tags.AddRange(tools.Take(4));
        tags = tags.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct().Take(8).ToList();

        var safety = new List<string>
        {
            "Only use the tools listed under requiredTools.",
            "Ask for confirmation before any write, delete, or network action.",
        };

        var (isDup, dupOf) = DetectDuplicate(slug, tools, tags);

        var proposal = new SkillLearningProposal
        {
            Source = c.Source,
            SkillName = slug,
            DisplayName = displayName,
            Description = description,
            Triggers = triggers,
            AppliesTo = new List<string> { area },
            Tags = tags,
            RequiredTools = tools,
            RequiredPermissions = perms,
            Steps = steps,
            SafetyRules = safety,
            SourceRefs = c.SourceRefs,
            Confidence = c.Confidence,
            Risk = risk,
            RunId = "",
            IsLikelyDuplicate = isDup,
            DuplicateOf = dupOf,
        };
        proposal.SkillMarkdown = SkillMarkdownWriter.Render(proposal);
        return proposal;
    }

    private (bool IsDuplicate, string? Of) DetectDuplicate(string slug, IReadOnlyList<string> tools, IReadOnlyList<string> tags)
    {
        var installed = _skills?.Skills;
        if (installed is null || installed.Count == 0) return (false, null);

        var exact = installed.FirstOrDefault(s => string.Equals(s.Id.Value, slug, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return (true, exact.Name);

        var toolSet = new HashSet<string>(tools, StringComparer.OrdinalIgnoreCase);
        if (toolSet.Count == 0) return (false, null);
        foreach (var s in installed)
        {
            var overlap = s.RequiredTools.Count(t => toolSet.Contains(t));
            if (overlap >= 2 && overlap >= toolSet.Count * 0.6) return (true, s.Name);
        }
        return (false, null);
    }

    public void Decide(string proposalId, bool approve)
    {
        SkillLearningProposal? p;
        lock (_gate) { _proposals.TryGetValue(proposalId, out p); }
        if (p is null || p.IsResolved) return;

        p.DecidedUtc = DateTimeOffset.UtcNow;
        if (approve)
        {
            p.Status = SkillLearningDecision.Approved;
            Publish(new SkillLearningProposalApprovedEvent(p.Id, p.SkillName) { Source = "SkillLearning", CorrelationId = p.CorrelationId });
        }
        else
        {
            p.Status = SkillLearningDecision.Rejected;
            Publish(new SkillLearningProposalRejectedEvent(p.Id, p.SkillName) { Source = "SkillLearning", CorrelationId = p.CorrelationId });
        }
        Changed?.Invoke();
    }

    public async Task<bool> ExportAsync(string proposalId, CancellationToken ct = default)
    {
        var p = Get(proposalId);
        if (p is null) return false;
        if (p.Status is not (SkillLearningDecision.Approved or SkillLearningDecision.Exported or SkillLearningDecision.Installed)) return false;
        if (_artifacts is null) { Fail(p, "No artifact store to export to."); return false; }

        if (!await RequestPermissionAsync("skill_export", "Export skill draft", p, ToolRiskLevel.Medium, ct).ConfigureAwait(false))
        { Fail(p, "Export not permitted."); return false; }

        try
        {
            var rec = _artifacts.CreateText(ArtifactKind.SkillLearningDraft, $"SKILL.md — {p.DisplayName}", p.SkillMarkdown,
                new ArtifactSource(ArtifactSourceType.Skill, p.TaskId),
                taskId: p.TaskId, correlationId: p.CorrelationId,
                description: "Skill Learning draft (instruction-only, disabled).",
                tags: new[] { "skill", "learned", "draft" });
            p.ExportArtifactId = rec?.Id;
            if (p.Status == SkillLearningDecision.Approved) p.Status = SkillLearningDecision.Exported;
            p.DecidedUtc = DateTimeOffset.UtcNow;
            Changed?.Invoke();
            return rec is not null;
        }
        catch (Exception ex) { Fail(p, SecretRedactor.Redact(ex.Message) ?? "export failed"); return false; }
    }

    public async Task<bool> InstallAsync(string proposalId, CancellationToken ct = default)
    {
        var p = Get(proposalId);
        if (p is null) return false;
        if (p.Status is not (SkillLearningDecision.Approved or SkillLearningDecision.Exported)) return false;
        if (!CanInstall) { Fail(p, "Installing is unavailable (no writable skills folder)."); return false; }

        if (!await RequestPermissionAsync("skill_install", "Install generated skill", p, ToolRiskLevel.High, ct).ConfigureAwait(false))
        { Fail(p, "Install not permitted."); return false; }

        var dir = Path.Combine(_installRoot!, p.SkillName);
        var checkpointId = CreateInstallCheckpoint(p, dir);

        try
        {
            ct.ThrowIfCancellationRequested();
            Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(Path.Combine(dir, "SKILL.md"), p.SkillMarkdown, ct).ConfigureAwait(false);
            _skills?.Rescan();

            p.InstalledPath = dir;
            p.Status = SkillLearningDecision.Installed;
            p.DecidedUtc = DateTimeOffset.UtcNow;
            if (checkpointId is { } okId) _checkpoints?.Commit(okId, "skill installed (disabled)");
            Changed?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            if (checkpointId is { } failId) _checkpoints?.Fail(failId, "skill install failed");
            Fail(p, SecretRedactor.Redact(ex.Message) ?? "install failed");
            return false;
        }
    }

    private async Task<bool> RequestPermissionAsync(string action, string title, SkillLearningProposal p, ToolRiskLevel risk, CancellationToken ct)
    {
        if (_permissions is null) return false;
        var request = ToolPermissionRequest.Create(
            ToolPermissionCategory.FileWrite, actionName: action, actionTitle: title,
            resourceKind: "skill", resourceDisplay: p.SkillName, risk: risk,
            reason: "Skill Learning: write a reviewed skill draft.", correlationId: p.CorrelationId);
        try { return (await _permissions.EvaluateAsync(request, ct).ConfigureAwait(false)).IsAllowed; }
        catch { return false; }
    }

    private CheckpointId? CreateInstallCheckpoint(SkillLearningProposal p, string dir)
    {
        if (_checkpoints is null) return null;
        var req = new CheckpointRequest
        {
            Scope = CheckpointScope.Other,
            Kind = CheckpointKind.Other,
            Target = CheckpointTarget.For("skill-install", p.SkillName),
            Source = "SkillLearning",
            Description = "Install generated skill (disabled) " + p.SkillName,
            CorrelationId = p.CorrelationId,
            TaskId = p.TaskId,
            PayloadSizeBytes = 4096,
            Rollback = _ =>
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); _skills?.Rescan(); return Task.FromResult(RollbackResult.Ok("Generated skill removed.")); }
                catch (Exception ex) { return Task.FromResult(RollbackResult.Fail("Could not remove skill.", SecretRedactor.Redact(ex.Message))); }
            }
        };
        try { return _checkpoints.Create(req)?.Id; } catch { return null; }
    }

    private void Fail(SkillLearningProposal p, string error)
    {
        p.Status = SkillLearningDecision.Failed;
        p.Error = Clip(error, 200);
        p.DecidedUtc = DateTimeOffset.UtcNow;
        Changed?.Invoke();
    }

    public IReadOnlyList<SkillLearningProposal> Proposals(int max = 100)
    {
        lock (_gate) return _proposals.Values.OrderByDescending(p => p.CreatedUtc).Take(Math.Max(0, max)).ToList();
    }

    public IReadOnlyList<SkillLearningProposal> PendingProposals(int max = 100)
    {
        lock (_gate) return _proposals.Values.Where(p => p.Status == SkillLearningDecision.Pending)
                                             .OrderByDescending(p => p.CreatedUtc).Take(Math.Max(0, max)).ToList();
    }

    public SkillLearningProposal? Get(string proposalId)
    {
        lock (_gate) { _proposals.TryGetValue(proposalId, out var p); return p; }
    }

    public int ClearResolved()
    {
        int removed;
        lock (_gate)
        {
            var resolved = _proposals.Values.Where(p => p.IsResolved).Select(p => p.Id).ToList();
            foreach (var id in resolved)
            {
                _proposals.Remove(id);
                var node = _order.Find(id);
                if (node is not null) _order.Remove(node);
            }
            removed = resolved.Count;
        }
        if (removed > 0) Changed?.Invoke();
        return removed;
    }

    public IReadOnlyList<SkillLearningResult> RecentRuns(int max = 20)
    {
        lock (_gate) return _runs.OrderByDescending(r => r.StartedUtc).Take(Math.Max(0, max)).ToList();
    }

    private List<SkillLearningProposal> RegisterProposals(List<SkillLearningProposal> fresh, int maxNew)
    {
        var created = new List<SkillLearningProposal>();
        lock (_gate)
        {
            var pendingSigs = new HashSet<string>(
                _proposals.Values.Where(p => p.Status == SkillLearningDecision.Pending).Select(p => p.Signature()));
            foreach (var p in fresh)
            {
                if (created.Count >= maxNew) break;
                if (!pendingSigs.Add(p.Signature())) continue;
                _proposals[p.Id] = p;
                _order.AddLast(p.Id);
                created.Add(p);
            }
            while (_proposals.Count > MaxRetainedProposals && _order.First is { } first)
            {
                _order.RemoveFirst();
                _proposals.Remove(first.Value);
            }
        }
        return created;
    }

    private void RecordRun(SkillLearningResult r)
    {
        lock (_gate) { _runs.Add(r); while (_runs.Count > MaxRetainedRuns) _runs.RemoveAt(0); }
    }

    private void WriteSummaryArtifact(SkillLearningResult result, string? corr, AgentTaskId? task)
    {
        if (_artifacts is null) return;
        try
        {
            var content = string.Join("\n", new[]
            {
                $"# Skill Learning Run {result.RunId[..8]}",
                $"- Scanned: {result.Scanned}",
                $"- Candidates: {result.CandidatesFound}",
                $"- Drafts proposed: {result.ProposalsCreated}",
                $"- Elapsed: {result.ElapsedMs} ms",
            });
            _artifacts.CreateText(ArtifactKind.SkillLearningSummary, $"Skill learning {result.RunId[..8]}", content,
                new ArtifactSource(ArtifactSourceType.Skill, task?.ToString()),
                taskId: task?.ToString(), correlationId: corr,
                description: "Skill Learning run summary (counts only).",
                tags: new[] { "skill", "learning" });
        }
        catch {                                     }
    }

    private bool IsCleanLearnable(AgentTaskSnapshot t)
    {
        if (t.Status != AgentTaskStatus.Succeeded) return false;
        if (t.Error is not null) return false;
        if (t.Events.Any(e => e.Type == AgentTaskEventType.Error)) return false;
        if (t.Events.Any(e => IsDenialMarker(e.Message))) return false;
        if (ContainsSecret(t.Title) || ContainsSecret(t.Summary)) return false;
        return true;
    }

    private static bool IsDenialMarker(string? msg)
    {
        if (string.IsNullOrEmpty(msg)) return false;
        var m = msg.ToLowerInvariant();
        return m.Contains("deni") || m.Contains("not permitted") || m.Contains("forbidden") || m.Contains("blocked");
    }

    private static List<string> ExtractToolSequence(AgentTaskSnapshot t)
        => t.Events.Where(e => e.Type == AgentTaskEventType.ToolCalled)
                   .Select(e => ToolName(e.Message))
                   .Where(s => s.Length > 0)
                   .ToList();

    private static string ToolName(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "";
        var head = message.Split(" — ", 2)[0];
        head = SecretRedactor.Redact(head) ?? "";
        head = head.Trim();
        return head.Length > 40 ? head[..40] : head;
    }

    private static List<string> CollapseConsecutive(IReadOnlyList<string> seq)
    {
        var outp = new List<string>(seq.Count);
        foreach (var s in seq) if (outp.Count == 0 || !string.Equals(outp[^1], s, StringComparison.OrdinalIgnoreCase)) outp.Add(s);
        return outp;
    }

    private static IReadOnlyList<string> InferPermissions(IReadOnlyList<string> tools)
    {
        var perms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in tools)
        {
            var t = raw.ToLowerInvariant();
            if (t.Contains("web") || t.Contains("fetch") || t.Contains("http") || t.Contains("url") || t.Contains("search")) perms.Add("Network");
            if (t.Contains("browser") || t.Contains("navigate") || t.Contains("click")) perms.Add("Browser");
            if (t.Contains("write") || t.Contains("save")) perms.Add("FileWrite");
            else if (t.Contains("file") || t.Contains("read") || t.Contains("scan")) perms.Add("FileRead");
            if (t.Contains("shell") || t.Contains("exec") || t.Contains("process") || t.Contains("command")) perms.Add("Process");
        }
        return perms.ToList();
    }

    private static SkillLearningRisk RiskFromPermissions(IReadOnlyList<string> perms)
    {
        if (perms.Any(p => HighRiskPermissions.Contains(p))) return SkillLearningRisk.High;
        if (perms.Any(p => string.Equals(p, "Network", StringComparison.OrdinalIgnoreCase))) return SkillLearningRisk.Medium;
        return SkillLearningRisk.Low;
    }

    private static string AreaForKind(AgentTaskKind? kind) => kind switch
    {
        AgentTaskKind.AgenticSearch => "AgenticSearch",
        AgentTaskKind.WebSearch => "Web",
        AgentTaskKind.MemoryMaintenance => "Memory",
        AgentTaskKind.UnityCompanion or AgentTaskKind.UnityGame => "Unity",
        AgentTaskKind.ModelOperation or AgentTaskKind.Diagnostic or AgentTaskKind.Automation => "Diagnostics",
        AgentTaskKind.LocalApiRequest => "Code",
        _ => "Chat"
    };

    private static string KindLabel(AgentTaskKind kind) => kind switch
    {
        AgentTaskKind.AgenticSearch => "Agentic search",
        AgentTaskKind.WebSearch => "Web search",
        AgentTaskKind.MemoryMaintenance => "Memory maintenance",
        AgentTaskKind.ModelOperation => "Model operation",
        AgentTaskKind.UnityCompanion => "Companion",
        AgentTaskKind.UnityGame => "Game",
        AgentTaskKind.LocalApiRequest => "Local API",
        AgentTaskKind.Automation => "Automation",
        AgentTaskKind.Diagnostic => "Diagnostic",
        _ => "Chat"
    };

    private static bool ContainsSecret(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        var red = SecretRedactor.Redact(text);
        return red is not null && !string.Equals(red, text, StringComparison.Ordinal);
    }

    private static string Redact(string? s) => SecretRedactor.Redact(s) ?? "";

    private static string FirstWords(string s, int n)
    {
        var words = Redact(s).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length <= n ? string.Join(' ', words) : string.Join(' ', words.Take(n)) + "…";
    }

    private static string Clip(string s, int n) => string.IsNullOrEmpty(s) ? "" : (s.Length <= n ? s : s[..n] + "…");

    private static string ShortHash(string s)
    {
        unchecked
        {
            uint h = 2166136261;
            foreach (var ch in s ?? "") { h ^= ch; h *= 16777619; }
            return h.ToString("x8")[..4];
        }
    }

    private static string BuildSummary(int scanned, int candidates, List<SkillLearningProposal> created)
        => created.Count == 0
            ? $"Scanned {scanned} item(s), {candidates} candidate(s) — no new skill drafts."
            : $"Scanned {scanned} item(s) — {created.Count} skill draft(s) proposed.";

    private void Publish(IDomainEvent e) { try { _bus?.Publish(e); } catch {                                                 } }
}
