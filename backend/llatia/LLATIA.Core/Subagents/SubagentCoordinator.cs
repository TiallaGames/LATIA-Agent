
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Agents;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Checkpoints;
using LLATIA.Core.Events;
using LLATIA.Core.Permissions;
using LLATIA.Core.Plugins;

namespace LLATIA.Core.Subagents;

public sealed class SubagentCoordinator : ISubagentCoordinator
{
    private readonly ISubagentSupervisor _supervisor;
    private readonly SubagentPolicyStore _policies;
    private readonly SubagentConfigStore _config;
    private readonly IAgentTaskService? _tasks;
    private readonly IToolPermissionService? _permissions;
    private readonly ICheckpointService? _checkpoints;
    private readonly IArtifactStore? _artifacts;
    private readonly IDomainEventBus? _bus;
    private readonly IAgentPluginService? _plugins;

    public event Action? Changed;

    public SubagentCoordinator(
        ISubagentSupervisor supervisor,
        SubagentPolicyStore policies,
        SubagentConfigStore config,
        IAgentTaskService? tasks = null,
        IToolPermissionService? permissions = null,
        ICheckpointService? checkpoints = null,
        IArtifactStore? artifacts = null,
        IDomainEventBus? bus = null,
        IAgentPluginService? plugins = null)
    {
        _supervisor = supervisor ?? throw new ArgumentNullException(nameof(supervisor));
        _policies = policies ?? throw new ArgumentNullException(nameof(policies));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _tasks = tasks; _permissions = permissions; _checkpoints = checkpoints;
        _artifacts = artifacts; _bus = bus; _plugins = plugins;

        try { _supervisor.Enabled = _policies.Get().Enabled && _supervisor.Enabled; } catch { }
        _supervisor.Changed += RaiseChanged;
        if (_plugins is not null) _plugins.Changed += RaiseChanged;
    }

    public SubagentSupervisorPolicy Policy => _policies.Get();

    public IReadOnlyList<Subagent> Subagents => _supervisor.Subagents;

    public void SetPolicy(SubagentSupervisorPolicy policy)
    {
        if (policy is null) return;
        var old = _policies.Get();
        var next = policy.Normalized();
        _checkpoints?.Create(new CheckpointRequest
        {
            Scope = CheckpointScope.Permissions, Kind = CheckpointKind.PermissionPolicyChange,
            Target = CheckpointTarget.For("subagent-policy", "supervisor", "supervisor"), Source = "SubagentCoordinator",
            Description = "Before subagent supervisor policy change",
            Rollback = async _ => { _policies.Set(old); SyncSupervisorEnabled(old.Enabled); await Task.CompletedTask; return RollbackResult.Ok("Subagent supervisor policy restored."); }
        });
        _policies.Set(next);
        SyncSupervisorEnabled(next.Enabled);
        RaiseChanged();
    }

    public SubagentSelectionResult Select(SubagentSelectionRequest request)
        => SubagentSelector.Select(_supervisor.Subagents, request ?? new SubagentSelectionRequest(), Policy);

    public SubagentHandoff CreateHandoff(SubagentId id, SubagentSelectionRequest request, string? parentTaskId = null, string? correlationId = null)
    {
        request ??= new SubagentSelectionRequest();
        var def = _supervisor.GetSubagent(id)?.Definition;
        var mem = def?.MemoryPolicy ?? SubagentMemoryPolicy.Default;
        var constraints = new List<string>
        {
            "Output is ADVISORY — the parent will verify before acting.",
            def?.RiskLevel is SubagentRiskLevel.Low or null ? "Read-only / suggestion-only." : "Side effects require their own approval.",
            "Use ONLY the tools provided; never request more.",
        };
        var allowedSources = MemoryAccessLabels(mem.Access);
        return new SubagentHandoff
        {
            SubagentId = id,
            CorrelationId = string.IsNullOrWhiteSpace(correlationId) ? Guid.NewGuid().ToString("N") : correlationId!,
            ParentTaskId = parentTaskId,
            Objective = Clip(Redact(request.Objective), 1000),
            Constraints = constraints,
            AllowedSources = allowedSources,
            AllowedTools = def?.AllowedTools ?? Array.Empty<string>(),
            MemoryScope = mem.Access,
            ContextSummary = Clip(Redact(request.TaskKind + (string.IsNullOrWhiteSpace(request.Source) ? "" : $" · {request.Source}")), 400),
            Budget = def?.Budget ?? new SubagentBudget(4, 1200, Policy.DefaultTimeoutSeconds),
            ExpectedOutputSchema = "summary; findings[]; citations[]; openQuestions[]; confidence",
            StopConditions = new[] { "objective met", "budget exhausted", "timeout", "no tool can make progress" },
        };
    }

    public async Task<SubagentResult> InvokeAsync(SubagentHandoff handoff, CancellationToken cancellationToken = default)
    {
        if (handoff is null) return SubagentResult.Fail(default, Guid.NewGuid(), "No handoff supplied.");
        var id = handoff.SubagentId;
        var def = _supervisor.GetSubagent(id)?.Definition;
        if (def is null) return SubagentResult.Fail(id, Guid.NewGuid(), "Subagent not found.");

        var policy = Policy;

        if (def.RequiresApproval && policy.RequireApprovalForSideEffects)
        {
            if (!await Permit(ToolPermissionCategory.Process, "subagent.invoke", $"Run side-effecting subagent '{def.Name}'",
                    "subagent", id.Value, ToolRiskLevel.High, "A subagent that can take side effects was selected", cancellationToken).ConfigureAwait(false))
            {
                Publish(new SubagentFailedEvent(id.Value, "permission denied") { Severity = DomainEventSeverity.Warning }, handoff.CorrelationId);
                return new SubagentResult
                {
                    Success = false, SubagentId = id, InvocationId = Guid.NewGuid(), Status = SubagentStatus.WaitingForApproval,
                    Error = new SubagentError("Blocked by permission policy (side-effecting subagent)."),
                    Warnings = new[] { "Permission denied for a side-effecting subagent." }, Advisory = true,
                };
            }
            _checkpoints?.Create(new CheckpointRequest
            {
                Scope = CheckpointScope.Other, Kind = CheckpointKind.Other,
                Target = CheckpointTarget.For("subagent-side-effect", id.Value), Source = "SubagentCoordinator",
                Description = $"Before side-effecting subagent '{id}' (rollback limited: the subagent's tool calls are individually permission-gated and are NOT auto-reverted)",
                Rollback = async _ => { await Task.CompletedTask; return RollbackResult.Ok("Coordination metadata only; subagent tool effects are not auto-rolled-back."); }
            });
        }

        Publish(new SubagentHandoffCreatedEvent(id.Value, handoff.ParentTaskId), handoff.CorrelationId);
        Publish(new SubagentStartedEvent(id.Value), handoff.CorrelationId);

        var request = new SubagentRequest
        {
            UserRequest = handoff.Objective,
            TaskSummary = handoff.ContextSummary,
            Context = BuildContextBlock(handoff),
        };

        SubagentResult result;
        try { result = await _supervisor.InvokeSubagent(id, request, cancellationToken).ConfigureAwait(false); }
        catch (Exception ex) { result = SubagentResult.Fail(id, Guid.NewGuid(), "Subagent invocation failed.", ex.Message); }

        var childTaskIdStr = LinkChildTask(result.InvocationId, handoff.ParentTaskId, id);

        var enriched = EnrichResult(result, childTaskIdStr);

        enriched = AttachResultArtifact(enriched, def, handoff);

        PublishOutcome(enriched, handoff.CorrelationId);
        RaiseChanged();
        return enriched;
    }

    public async Task<SubagentAggregateResult> CoordinateAsync(SubagentSelectionRequest request, IReadOnlyList<SubagentId>? explicitTeam = null,
        string? parentTaskId = null, CancellationToken cancellationToken = default)
    {
        request ??= new SubagentSelectionRequest();
        var policy = Policy;
        if (!policy.Enabled || !_supervisor.Enabled)
            return SubagentAggregateResult.Empty("The Multi-Agent Supervisor is disabled.", parentTaskId);

        var fanOut = policy.Concurrency.MaxFanOut;

        List<SubagentId> team;
        var selection = Select(request);
        if (explicitTeam is { Count: > 0 })
        {
            var eligible = new HashSet<string>(
                selection.Candidates.Where(c => c.Eligible).Select(c => c.Id.Value), StringComparer.OrdinalIgnoreCase);
            team = explicitTeam.Where(t => eligible.Contains(t.Value)).Distinct().Take(fanOut).ToList();
            if (team.Count == 0) return SubagentAggregateResult.Empty("None of the requested subagents are selectable under policy.", parentTaskId);
        }
        else
        {
            team = selection.Candidates.Where(c => c.Eligible && c.Score > 0.3001)
                .Select(c => c.Id).Distinct().Take(fanOut).ToList();
            if (team.Count == 0) return SubagentAggregateResult.Empty(selection.Reason, parentTaskId);
        }

        bool createdParent = false;
        if (string.IsNullOrWhiteSpace(parentTaskId) && _tasks is not null)
        {
            try
            {
                var s = _tasks.CreateTask(AgentTaskKind.AgenticSearch, $"Coordinate {team.Count} subagent(s): {Clip(Redact(request.Objective), 80)}", "SubagentCoordinator");
                _tasks.Start(s.Id, "Coordination started");
                _tasks.SetPlan(s.Id, $"Run {team.Count} subagent(s) in parallel (fan-out ≤ {fanOut}); aggregate advisory results.",
                    team.Select(t => new AgentTaskPlanStep($"Run {t.Value}", AgentTaskStepStatus.Pending)).ToArray());
                parentTaskId = s.Id.ToString();
                createdParent = true;
            }
            catch { }
        }
        foreach (var t in team)
        {
            var reason = selection.Candidates.FirstOrDefault(c => c.Id.Equals(t))?.Reason ?? "team member";
            Publish(new SubagentSelectedEvent(t.Value, reason), parentTaskId);
        }

        var maxParallel = Math.Max(1, Math.Min(Math.Min(policy.Concurrency.GlobalMaxConcurrent, policy.Concurrency.PerParentMax), team.Count));
        using var sem = new SemaphoreSlim(maxParallel);
        var pid = parentTaskId;

        var runs = team.Select(async tid =>
        {
            await sem.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var handoff = CreateHandoff(tid, request, pid, request.Source);
                var res = await InvokeAsync(handoff, cancellationToken).ConfigureAwait(false);
                return ToChildRef(tid, res);
            }
            catch (OperationCanceledException)
            {
                return new SubagentChildRef { SubagentId = tid.Value, Name = tid.Value, Success = false, StatusText = "Cancelled", Summary = "Cancelled." };
            }
            catch (Exception ex)
            {
                return new SubagentChildRef { SubagentId = tid.Value, Name = tid.Value, Success = false, StatusText = "Failed", Summary = Clip(Redact(ex.Message), 160) };
            }
            finally { sem.Release(); }
        });

        var children = (await Task.WhenAll(runs).ConfigureAwait(false)).ToList();

        var succeeded = children.Count(c => c.Success);
        var failed = children.Count - succeeded;
        var success = policy.AllowPartialResults ? succeeded > 0 : (failed == 0 && succeeded > 0);
        var partial = succeeded > 0 && failed > 0;
        var summary = succeeded == 0
            ? $"All {children.Count} subagent(s) failed — insufficient evidence."
            : (partial ? $"{succeeded}/{children.Count} subagent(s) succeeded (partial)." : $"All {succeeded} subagent(s) succeeded.");

        var warnings = new List<string>();
        if (partial && !policy.AllowPartialResults) warnings.Add("Partial results are disabled by policy; treating as unsuccessful.");

        if (createdParent && _tasks is not null && parentTaskId is not null && Guid.TryParse(parentTaskId, out var pg))
        {
            var ptid = new AgentTaskId(pg);
            try { if (success) _tasks.Complete(ptid, summary); else _tasks.Fail(ptid, summary); } catch { }
        }

        AttachAggregateArtifact(request, summary, children);
        Publish(new SubagentResultAggregatedEvent(children.Count, succeeded, failed) { Severity = success ? DomainEventSeverity.Info : DomainEventSeverity.Warning }, parentTaskId);
        RaiseChanged();

        return new SubagentAggregateResult
        {
            Success = success, Partial = partial, Requested = children.Count, Succeeded = succeeded, Failed = failed,
            Summary = summary, Children = children, Warnings = warnings, ParentTaskId = parentTaskId,
        };
    }

    public async Task<int> ImportPluginSubagentsAsync(CancellationToken cancellationToken = default)
    {
        if (!Policy.AllowPluginContributedSubagents || _plugins is null) return 0;
        if (!await Permit(ToolPermissionCategory.FileWrite, "subagent_plugin_import", "Import plugin-contributed subagents",
                "subagents", "plugins", ToolRiskLevel.Medium, "Import subagent definitions contributed by enabled plugins (disabled)", cancellationToken).ConfigureAwait(false))
            return 0;

        var before = _config.ReadRaw();
        _checkpoints?.Create(new CheckpointRequest
        {
            Scope = CheckpointScope.Settings, Kind = CheckpointKind.Other,
            Target = CheckpointTarget.For("subagents.json", "plugin-import"), Source = "SubagentCoordinator",
            Description = "Before importing plugin-contributed subagents",
            Rollback = async _ => { _config.WriteRaw(before); _supervisor.Reload(); await Task.CompletedTask; return RollbackResult.Ok("Plugin subagent import reverted."); }
        });

        var imported = 0;
        try
        {
            foreach (var p in _plugins.Plugins)
            {
                if (!p.Enabled || string.IsNullOrWhiteSpace(p.InstallPath)) continue;
                try
                {
                    var dir = System.IO.Path.Combine(p.InstallPath, "subagents");
                    if (!System.IO.Directory.Exists(dir)) continue;
                    var defs = new List<SubagentDefinition>();
                    foreach (var file in System.IO.Directory.EnumerateFiles(dir, "*.json", System.IO.SearchOption.TopDirectoryOnly).Take(16))
                    {
                        var parsed = new SubagentConfigStore(file).Load(out _);
                        foreach (var d in parsed) defs.Add(d);
                    }
                    if (defs.Count == 0) continue;
                    var ids = _config.ImportPluginSubagents(p.Id.Value, defs);
                    imported += ids.Count;
                }
                catch {                                                     }
            }
            if (imported > 0) { _supervisor.Reload(); RaiseChanged(); }
        }
        catch { }
        return imported;
    }

    public IReadOnlyList<SubagentInvocation> RecentInvocations(int max = 50) => _supervisor.GetRecentInvocations(max);

    public void CancelInvocation(Guid invocationId)
    {
        var inv = _supervisor.GetRecentInvocations(50).FirstOrDefault(i => i.Id == invocationId);
        _supervisor.CancelInvocation(invocationId);
        if (inv is not null) Publish(new SubagentCancelledEvent(inv.SubagentId.Value), null);
        RaiseChanged();
    }

    private void SyncSupervisorEnabled(bool enabled) { try { _supervisor.Enabled = enabled; } catch { } }

    private string? LinkChildTask(Guid invocationId, string? parentTaskId, SubagentId subagentId)
    {
        try
        {
            var inv = _supervisor.GetRecentInvocations(50).FirstOrDefault(i => i.Id == invocationId);
            var childStr = inv?.AgentTaskId;
            if (_tasks is null || string.IsNullOrEmpty(childStr) || !Guid.TryParse(childStr, out var cg)) return childStr;
            var childId = new AgentTaskId(cg);
            _tasks.LinkSubagent(childId, subagentId.Value);
            if (!string.IsNullOrWhiteSpace(parentTaskId) && Guid.TryParse(parentTaskId, out var pg))
            {
                var parentId = new AgentTaskId(pg);
                _tasks.SetParent(childId, parentId);
                _tasks.AddSource(parentId, new AgentTaskSource("subagent-task", childStr!, inv!.SubagentName));
            }
            return childStr;
        }
        catch { return null; }
    }

    private static SubagentResult EnrichResult(SubagentResult r, string? childTaskId)
    {
        var refs = string.IsNullOrEmpty(childTaskId) ? Array.Empty<string>() : new[] { "task:" + childTaskId };
        return r with
        {
            Citations = r.Sources,
            OpenQuestions = r.NextSteps,
            ArtifactRefs = refs,
            Advisory = true,
        };
    }

    private SubagentResult AttachResultArtifact(SubagentResult r, SubagentDefinition def, SubagentHandoff handoff)
    {
        if (_artifacts is null || !r.Success || string.IsNullOrWhiteSpace(r.Text)) return r;
        try
        {
            var content =
                $"# Subagent result: {def.Name}\nobjective: {Clip(Redact(handoff.Objective), 200)}\n\n" +
                Clip(Redact(r.Text), 4000) +
                (r.Sources.Count == 0 ? "" : "\n\nSources:\n- " + string.Join("\n- ", r.Sources.Take(20).Select(s => Clip(Redact(s), 200))));
            var rec = _artifacts.CreateText(ArtifactKind.Report, $"Subagent: {def.Name}", content,
                new ArtifactSource(ArtifactSourceType.Subagent, def.Id.Value),
                description: "Subagent advisory result (redacted; advisory — verify before acting).",
                tags: new[] { "subagent", def.Role.ToString().ToLowerInvariant(), "advisory" });
            if (rec?.Id is { } aid) return r with { ArtifactRefs = r.ArtifactRefs.Concat(new[] { "artifact:" + aid }).ToArray() };
        }
        catch { }
        return r;
    }

    private void AttachAggregateArtifact(SubagentSelectionRequest request, string summary, IReadOnlyList<SubagentChildRef> children)
    {
        if (_artifacts is null) return;
        try
        {
            var content =
                $"# Subagent coordination\nobjective: {Clip(Redact(request.Objective), 200)}\n{summary}\n\n" +
                string.Join("\n", children.Select(c => $"- [{(c.Success ? "ok" : "fail")}] {c.Name}: {Clip(Redact(c.Summary), 160)}"));
            _artifacts.CreateText(ArtifactKind.DiagnosticSnapshot, "Subagent coordination", content,
                new ArtifactSource(ArtifactSourceType.Subagent, "coordination"),
                description: "Aggregated subagent coordination summary (advisory).",
                tags: new[] { "subagent", "coordination", "advisory" });
        }
        catch { }
    }

    private SubagentChildRef ToChildRef(SubagentId id, SubagentResult r)
    {
        var inv = _supervisor.GetRecentInvocations(50).FirstOrDefault(i => i.Id == r.InvocationId);
        return new SubagentChildRef
        {
            SubagentId = id.Value,
            Name = inv?.SubagentName ?? id.Value,
            TaskId = inv?.AgentTaskId,
            InvocationId = r.InvocationId,
            Success = r.Success,
            StatusText = r.Success ? "Succeeded" : (r.Error?.Message ?? "Failed"),
            Summary = r.Success ? Clip(r.Text, 200) : (r.Error?.Message ?? "Failed"),
            Confidence = r.Confidence,
            Citations = r.Sources,
        };
    }

    private void PublishOutcome(SubagentResult r, string? correlationId)
    {
        if (r.Success) { Publish(new SubagentCompletedEvent(r.SubagentId.Value), correlationId); return; }
        var msg = r.Error?.Message ?? "failed";
        var lower = msg.ToLowerInvariant();
        if (lower.Contains("timed out")) Publish(new SubagentTimedOutEvent(r.SubagentId.Value) { Severity = DomainEventSeverity.Warning }, correlationId);
        else if (lower.Contains("cancel")) Publish(new SubagentCancelledEvent(r.SubagentId.Value), correlationId);
        else Publish(new SubagentFailedEvent(r.SubagentId.Value, Clip(msg, 120)) { Severity = DomainEventSeverity.Warning }, correlationId);
    }

    private static string BuildContextBlock(SubagentHandoff h)
    {
        var parts = new List<string>();
        if (h.Constraints.Count > 0) parts.Add("Constraints: " + string.Join("; ", h.Constraints));
        if (h.AllowedSources.Count > 0) parts.Add("Allowed sources: " + string.Join(", ", h.AllowedSources));
        if (h.StopConditions.Count > 0) parts.Add("Stop when: " + string.Join("; ", h.StopConditions));
        if (!string.IsNullOrWhiteSpace(h.ExpectedOutputSchema)) parts.Add("Expected output: " + h.ExpectedOutputSchema);
        return Clip(string.Join("\n", parts), 800);
    }

    private static IReadOnlyList<string> MemoryAccessLabels(SubagentMemoryAccess a)
    {
        if (a == SubagentMemoryAccess.None) return Array.Empty<string>();
        var list = new List<string>();
        foreach (SubagentMemoryAccess v in Enum.GetValues(typeof(SubagentMemoryAccess)))
            if (v != SubagentMemoryAccess.None && a.HasFlag(v)) list.Add(v.ToString());
        return list;
    }

    private async Task<bool> Permit(ToolPermissionCategory cat, string action, string title, string resKind, string resDisplay,
        ToolRiskLevel risk, string reason, CancellationToken ct)
    {
        if (_permissions is null) return true;
        try
        {
            var verdict = await _permissions.EvaluateAsync(ToolPermissionRequest.Create(
                cat, action, title, resKind, SecretRedactor.Redact(resDisplay), risk, reason), ct).ConfigureAwait(false);
            return verdict.IsAllowed;
        }
        catch { return false; }
    }

    private void Publish(DomainEvent evt, string? correlationId)
    {
        try { _bus?.Publish(evt with { Source = "Subagents", CorrelationId = correlationId }); } catch { }
    }

    private void RaiseChanged() { try { Changed?.Invoke(); } catch { } }

    private static string Redact(string? s) => SecretRedactor.Redact(s ?? "");
    private static string Clip(string s, int max) => string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..max] + "…");
}
