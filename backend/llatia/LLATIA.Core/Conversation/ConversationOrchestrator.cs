
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Agents;
using LLATIA.Core.Events;
using LLATIA.Core.Planning;
using LLATIA.Core.Security;

namespace LLATIA.Core.Conversation;

public sealed class ConversationOrchestrator : IConversationOrchestrator
{
    private const int MaxRecentPlans = 30;
    private static readonly Regex SubagentRx = new(
        @"\b(delegate|in parallel|split (this|it|the work)|deep[- ]dive with helpers|multiple (angles|agents))\b|并行|分给|拆成子任务",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private readonly object _gate = new();
    private readonly Func<ConversationCapabilitySnapshot> _snapshot;
    private readonly IReadOnlyDictionary<ConversationExecutionMode, IConversationModeAdapter> _adapters;
    private readonly ConversationExecutionPolicy _policy;
    private readonly ISecurityPolicyCenter? _security;
    private readonly IAgentTaskService? _tasks;
    private readonly IDomainEventBus? _bus;
    private readonly List<ConversationExecutionPlan> _recentPlans = new();

    public event Action? Changed;

    public ConversationOrchestrator(
        Func<ConversationCapabilitySnapshot>? snapshotProvider = null,
        IEnumerable<IConversationModeAdapter>? adapters = null,
        ConversationExecutionPolicy? policy = null,
        ISecurityPolicyCenter? securityPolicy = null,
        IAgentTaskService? agentTasks = null,
        IDomainEventBus? bus = null)
    {
        _snapshot = snapshotProvider ?? (static () => ConversationCapabilitySnapshot.ChatOnlyFallback);
        _adapters = (adapters ?? Array.Empty<IConversationModeAdapter>())
            .GroupBy(a => a.Mode).ToDictionary(g => g.Key, g => g.First());
        _policy = policy ?? ConversationExecutionPolicy.Default;
        _security = securityPolicy;
        _tasks = agentTasks;
        _bus = bus;
    }

    public ConversationExecutionPlan Plan(ConversationRequest request)
    {
        try
        {
            return PlanCore(request ?? new ConversationRequest { Prompt = "" });
        }
        catch
        {
            return Remember(new ConversationExecutionPlan
            {
                Mode = ConversationExecutionMode.DirectChat,
                Reasons = new[] { new ConversationExecutionReason("planner-failed", "deterministic fallback to plain chat") },
                Surface = request?.Surface ?? "Chat",
                ConversationId = request?.ConversationId ?? "default",
                CorrelationId = request?.CorrelationId,
                TaskId = request?.TaskId,
                StopConditions = Stops(),
            });
        }
    }

    private ConversationExecutionPlan PlanCore(ConversationRequest request)
    {
        var snapshot = SafeSnapshot();
        var reasons = new List<ConversationExecutionReason>();

        if (!snapshot.ChatEngineReady && !snapshot.AgenticEngineReady)
            return Finalize(request, snapshot, ConversationExecutionMode.OfflineFallback,
                new() { new("engines-unavailable", "no model is loaded") }, qp: null);

        var qp = HeuristicQueryPlanner.Plan(new QueryPlanRequest(request.Prompt)
        {
            Surface = request.Surface,
            ConversationId = request.ConversationId,
            HasConversationHistory = request.HasConversationHistory,
            MemoryAvailable = snapshot.MemoryAvailable,
            WebSearchAllowed = snapshot.WebSearchAllowed,
            LocalOnly = snapshot.LocalOnly,
            WorkspaceAvailable = snapshot.WorkspaceAvailable,
            BrowserAllowed = snapshot.BrowserAllowed,
            SkillsAvailable = true,
            McpToolsAvailable = snapshot.McpToolsAvailable,
            ResearchAvailable = snapshot.ResearchAvailable,
        }, new QueryPlanPolicy(), "cvq_" + Guid.NewGuid().ToString("N")[..8]);

        if (qp.Decision == QueryPlanDecision.AskClarification)
        {
            var code = qp.Selected.FirstOrDefault()?.Code ?? "ambiguous";
            reasons.Add(new(code, qp.ClarificationHint ?? "the request has several materially different readings"));
            return Finalize(request, snapshot, ConversationExecutionMode.ClarificationRequired, reasons, qp);
        }

        var tier = 0;
        void Want(int t, string code, string detail)
        {
            if (t > tier) tier = t;
            reasons.Add(new(code, detail));
        }

        if (qp.Selects(QuerySourceKind.Memory) &&
            qp.Selected.Any(r => r.Source == QuerySourceKind.Memory && r.Code == "memory-signal"))
            Want(1, "memory-signal", "personal/preference/history phrasing");
        if (qp.Selects(QuerySourceKind.WebSearch))
            Want(2, "freshness-signal", "current/latest phrasing");
        if (qp.Selects(QuerySourceKind.WorkspaceFiles)) Want(3, "files-signal", "file/project phrasing");
        if (qp.Selects(QuerySourceKind.ProceduralSkills)) Want(3, "skill-signal", "workflow phrasing");
        if (qp.Selects(QuerySourceKind.McpTools)) Want(3, "mcp-signal", "connector phrasing");
        if (qp.Selects(QuerySourceKind.BrowserInspection)) Want(3, "browser-signal", "page-inspection phrasing");
        if (qp.Selects(QuerySourceKind.ResearchMode)) Want(4, "research-signal", "verification/citation phrasing");
        if (Hit(SubagentRx, request.Prompt) && snapshot.SubagentsAvailable)
            Want(5, "subagent-signal", "parallel/delegation phrasing");

        var cap = int.MaxValue;
        switch (request.Override)
        {
            case ConversationModeOverride.ChatOnly:
                cap = 0; reasons.Add(new("override-chat-only", "memory/web/tools disabled for this request")); break;
            case ConversationModeOverride.MemoryAllowed:
                cap = 1; reasons.Add(new("override-memory-only", "web/tools disabled for this request")); break;
            case ConversationModeOverride.ToolsAllowed:
                cap = 3; reasons.Add(new("override-tools", "tools permitted up to the agentic tier")); break;
            case ConversationModeOverride.Research:
                Want(4, "override-research", "research explicitly requested"); break;
        }
        if (request.ExplicitMode is { } explicitMode && TierOf(explicitMode) >= 0)
        {
            Want(TierOf(explicitMode), "explicit-mode", $"caller requested {explicitMode}");
            cap = Math.Min(cap, Math.Max(TierOf(explicitMode), tier));
        }

        if (request.NonInteractive && request.ExplicitMode is null && tier > 2)
        {
            reasons.Add(new("non-interactive-cap", "unattended requests stay at chat tiers unless explicitly requested"));
            cap = Math.Min(cap, 2);
        }

        tier = Math.Min(tier, cap);

        tier = GateTier(tier, snapshot, reasons);

        var mode = ModeOf(tier);
        return Finalize(request, snapshot, mode, reasons, qp, cap);
    }

    private int GateTier(int tier, ConversationCapabilitySnapshot s, List<ConversationExecutionReason> reasons)
    {
        while (tier > 0)
        {
            var ok = tier switch
            {
                5 => s.SubagentsAvailable && PolicyAllows(SecurityPolicyCategory.ToolWrite, "conversation.subagents", reasons),
                4 => s.ResearchAvailable && !s.LocalOnly && s.WebSearchAllowed
                     && PolicyAllows(SecurityPolicyCategory.PublicWeb, "conversation.research", reasons),
                3 => s.AgenticEngineReady
                     && PolicyAllows(SecurityPolicyCategory.ToolRead, "conversation.tools", reasons),
                2 => s.WebSearchAllowed && !s.LocalOnly
                     && PolicyAllows(SecurityPolicyCategory.PublicWeb, "conversation.web", reasons),
                1 => s.MemoryAvailable,
                _ => true,
            };
            if (ok) return tier;

            reasons.Add(new(tier switch
            {
                5 => "subagents-unavailable",
                4 => s.LocalOnly ? "local-only" : "research-unavailable",
                3 => "agentic-unavailable",
                2 => s.LocalOnly ? "local-only" : "web-disabled",
                _ => "memory-disabled",
            }, "degraded to a cheaper mode"));
            tier--;
        }
        return 0;
    }

    private bool PolicyAllows(SecurityPolicyCategory category, string action, List<ConversationExecutionReason> reasons)
    {
        if (_security is null) return true;
        try
        {
            var d = _security.Evaluate(new SecurityPolicyRequest(category, action) { SourceModule = "Conversation" });
            if (d.Decision == SecurityPolicyDecisionKind.Deny)
            {
                reasons.Add(new("policy-deny", $"{category} denied by security policy"));
                return false;
            }
            return true;
        }
        catch { return true; }
    }

    private ConversationExecutionPlan Finalize(
        ConversationRequest request, ConversationCapabilitySnapshot snapshot,
        ConversationExecutionMode mode, List<ConversationExecutionReason> reasons, QueryPlan? qp, int cap = int.MaxValue)
    {
        if (reasons.Count == 0) reasons.Add(new("default", "no retrieval/tool signals — plain chat"));

        var fallbacks = new List<ConversationExecutionMode>();
        if (_policy.AllowEscalation && TierOf(mode) is >= 0 and var t && t < 5)
        {
            var scratch = new List<ConversationExecutionReason>();
            for (var next = t + 1; next <= Math.Min(5, Math.Min(cap, t + _policy.MaxEscalationDepth)); next++)
            {
                if (request.NonInteractive && next > 2 && request.ExplicitMode is null) break;
                if (GateTier(next, snapshot, scratch) == next) fallbacks.Add(ModeOf(next));
            }
        }

        var tier2 = TierOf(mode);
        var plan = new ConversationExecutionPlan
        {
            Mode = mode,
            FallbackModes = fallbacks,
            Sources = qp?.Selected.Select(r => r.Source.ToString()).Distinct().ToList() ?? new List<string>(),
            ModelRoute = mode switch
            {
                ConversationExecutionMode.AgenticTools => "tialla-agentic-search",
                ConversationExecutionMode.Research => "research-orchestrator",
                ConversationExecutionMode.SubagentCoordination => "subagent-coordinator",
                _ => "chat-engine",
            },
            ExpectedPermissions = tier2 switch
            {
                >= 4 => new[] { "Network", "Memory" },
                3 => new[] { "FileRead", "Network", "Memory" },
                2 => new[] { "Network" },
                _ => Array.Empty<string>(),
            },
            ResourceEstimate = tier2 >= 3 ? "heavy" : tier2 >= 2 ? "moderate" : "minimal",
            LatencyClass = tier2 >= 3 ? "slow" : tier2 >= 1 ? "normal" : "fast",
            CostClass = snapshot.LocalOnly || !snapshot.CloudAllowed ? "local-free" : "metered-cloud",
            CitationsRequired = mode == ConversationExecutionMode.Research,
            MemoryPolicy = request.Override == ConversationModeOverride.ChatOnly ? "excluded"
                : mode == ConversationExecutionMode.ChatWithMemory ? "required" : "default-context",
            StopConditions = Stops(),
            Reasons = reasons,
            Surface = request.Surface,
            ConversationId = request.ConversationId,
            CorrelationId = request.CorrelationId,
            TaskId = request.TaskId,
        };

        Publish(new ConversationPlanCreated(plan.PlanId, plan.Mode, plan.Surface, plan.Reasons.Count));
        Publish(new ConversationModeSelected(plan.PlanId, plan.Mode, plan.Reasons[0].Code));
        if (plan.Mode == ConversationExecutionMode.ClarificationRequired)
            Publish(new ConversationClarificationRequired(plan.PlanId, plan.Reasons[0].Code));
        AttachToTask(plan);
        return Remember(plan);
    }

    private string Stops() =>
        $"depth≤{_policy.MaxEscalationDepth} · steps≤{_policy.MaxExecutionSteps} · tools≤{_policy.MaxToolCalls} · time≤{_policy.MaxExecutionTime.TotalSeconds:0}s";

    public async Task<ConversationExecutionResult> ExecuteAsync(
        ConversationRequest request, ConversationExecutionPlan? plan = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        plan ??= Plan(request);
        var sw = Stopwatch.StartNew();
        var steps = new List<ConversationExecutionStep>();
        var revisions = 0;

        switch (plan.Mode)
        {
            case ConversationExecutionMode.ClarificationRequired:
                return Done(new ConversationExecutionResult
                {
                    Outcome = ConversationOutcome.ClarificationRequired,
                    FinalMode = plan.Mode,
                    Plan = plan,
                    UserExplanation = "I want to be sure I do the right thing — " +
                                      (plan.Reasons.FirstOrDefault()?.Detail ?? "could you say a bit more about what you mean?"),
                    ElapsedMs = sw.Elapsed.TotalMilliseconds,
                }, plan);
            case ConversationExecutionMode.Blocked:
                Publish(new ConversationExecutionFailed(plan.PlanId, plan.Mode, ConversationOutcome.Blocked));
                return Done(new ConversationExecutionResult
                {
                    Outcome = ConversationOutcome.Blocked,
                    FinalMode = plan.Mode,
                    Plan = plan,
                    UserExplanation = "Your current settings don't allow a safe way to do this.",
                    ElapsedMs = sw.Elapsed.TotalMilliseconds,
                }, plan);
            case ConversationExecutionMode.OfflineFallback when !_adapters.ContainsKey(ConversationExecutionMode.OfflineFallback):
                Publish(new ConversationExecutionFailed(plan.PlanId, plan.Mode, ConversationOutcome.ModelUnavailable));
                return Done(new ConversationExecutionResult
                {
                    Outcome = ConversationOutcome.ModelUnavailable,
                    FinalMode = plan.Mode,
                    Plan = plan,
                    UserExplanation = "No model is loaded right now — load one from the header and try again.",
                    ElapsedMs = sw.Elapsed.TotalMilliseconds,
                }, plan);
        }

        using var timeBound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeBound.CancelAfter(_policy.MaxExecutionTime);
        var ct = timeBound.Token;

        var current = plan;
        for (var attempt = 0; attempt <= _policy.MaxEscalationDepth; attempt++)
        {
            steps.Add(new ConversationExecutionStep(steps.Count + 1, current.Mode,
                current.Reasons.FirstOrDefault()?.Code ?? "selected"));

            ConversationAdapterResult result;
            if (!_adapters.TryGetValue(current.Mode, out var adapter))
            {
                result = new ConversationAdapterResult(false, "", ConversationAdapterFailure.ToolUnavailable)
                { Note = "no adapter registered for this mode" };
            }
            else
            {
                try
                {
                    result = await adapter.ExecuteAsync(request, current, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    Publish(new ConversationExecutionCancelled(current.PlanId, current.Mode));
                    return Done(new ConversationExecutionResult
                    {
                        Outcome = ConversationOutcome.Cancelled,
                        FinalMode = current.Mode,
                        Plan = current,
                        Steps = steps,
                        Revisions = revisions,
                        UserExplanation = "Stopped.",
                        ElapsedMs = sw.Elapsed.TotalMilliseconds,
                    }, current);
                }
                catch (OperationCanceledException)
                {
                    result = new ConversationAdapterResult(false, "", ConversationAdapterFailure.Error)
                    { Note = "time budget exceeded" };
                }
                catch (Exception ex)
                {
                    result = new ConversationAdapterResult(false, "", ConversationAdapterFailure.Error)
                    { Note = ex.GetType().Name };
                }
            }

            if (result.Success)
            {
                Publish(new ConversationExecutionCompleted(current.PlanId, current.Mode, revisions,
                    sw.Elapsed.TotalMilliseconds, current.Surface));
                return Done(new ConversationExecutionResult
                {
                    Outcome = ConversationOutcome.Completed,
                    FinalMode = current.Mode,
                    Plan = current,
                    FinalText = result.FinalText,
                    Citations = result.Citations,
                    Steps = steps,
                    Revisions = revisions,
                    ElapsedMs = sw.Elapsed.TotalMilliseconds,
                }, current);
            }

            var hardStop = result.Failure switch
            {
                ConversationAdapterFailure.PermissionDenied => ConversationOutcome.PermissionDenied,
                ConversationAdapterFailure.ApprovalRequired => ConversationOutcome.ApprovalRequired,
                ConversationAdapterFailure.ModelUnavailable => ConversationOutcome.ModelUnavailable,
                ConversationAdapterFailure.AdmissionRejected => ConversationOutcome.AdmissionRejected,
                ConversationAdapterFailure.Cancelled => ConversationOutcome.Cancelled,
                _ => (ConversationOutcome?)null,
            };
            if (hardStop is { } stop)
            {
                Publish(stop == ConversationOutcome.Cancelled
                    ? new ConversationExecutionCancelled(current.PlanId, current.Mode)
                    : new ConversationExecutionFailed(current.PlanId, current.Mode, stop));
                return Done(new ConversationExecutionResult
                {
                    Outcome = stop,
                    FinalMode = current.Mode,
                    Plan = current,
                    Steps = steps,
                    Revisions = revisions,
                    Error = result.Note,
                    UserExplanation = stop switch
                    {
                        ConversationOutcome.PermissionDenied => "That needs a permission that's currently turned off in your settings.",
                        ConversationOutcome.ApprovalRequired => "That needs your approval before it can run.",
                        ConversationOutcome.ModelUnavailable => "The model for this isn't available right now.",
                        ConversationOutcome.AdmissionRejected => "The system is too busy for this right now — try again in a moment.",
                        _ => "Stopped.",
                    },
                    ElapsedMs = sw.Elapsed.TotalMilliseconds,
                }, current);
            }

            var nextIndex = revisions;
            if (!_policy.AllowEscalation || nextIndex >= current.FallbackModes.Count || attempt == _policy.MaxEscalationDepth)
            {
                Publish(new ConversationFallbackUsed(current.PlanId, current.Mode, result.Failure.ToString().ToLowerInvariant()));
                Publish(new ConversationExecutionFailed(current.PlanId, current.Mode,
                    result.Failure == ConversationAdapterFailure.InsufficientEvidence
                        ? ConversationOutcome.InsufficientEvidence : ConversationOutcome.Failed));
                return Done(new ConversationExecutionResult
                {
                    Outcome = result.Failure == ConversationAdapterFailure.InsufficientEvidence
                        ? ConversationOutcome.InsufficientEvidence : ConversationOutcome.Failed,
                    FinalMode = current.Mode,
                    Plan = current,
                    Steps = steps,
                    Revisions = revisions,
                    Error = result.Note,
                    UserExplanation = result.Failure == ConversationAdapterFailure.InsufficientEvidence
                        ? "I couldn't find enough reliable evidence to answer confidently."
                        : "I couldn't finish that — nothing was changed.",
                    ElapsedMs = sw.Elapsed.TotalMilliseconds,
                }, current);
            }

            var nextMode = current.FallbackModes[nextIndex];
            var revised = current with
            {
                PlanId = "cv_" + Guid.NewGuid().ToString("N")[..8],
                Revision = current.Revision + 1,
                PreviousPlanId = current.PlanId,
                Mode = nextMode,
                Reasons = current.Reasons.Concat(new[]
                {
                    new ConversationExecutionReason("escalated", $"{current.Mode} could not complete ({result.Failure})"),
                }).ToList(),
            };
            revisions++;
            Publish(new ConversationEscalated(current.PlanId, current.Mode, nextMode, result.Failure.ToString().ToLowerInvariant()));
            Publish(new ConversationPlanRevised(revised.PlanId, current.PlanId, revised.Revision, revised.Mode));
            AttachToTask(revised);
            Remember(revised);
            current = revised;
        }

        Publish(new ConversationExecutionFailed(current.PlanId, current.Mode, ConversationOutcome.Failed));
        return Done(new ConversationExecutionResult
        {
            Outcome = ConversationOutcome.Failed,
            FinalMode = current.Mode,
            Plan = current,
            Steps = steps,
            Revisions = revisions,
            UserExplanation = "I couldn't finish that within the allowed budget.",
            ElapsedMs = sw.Elapsed.TotalMilliseconds,
        }, current);
    }

    public IReadOnlyList<ConversationExecutionPlan> RecentPlans(int max = 20)
    {
        lock (_gate) return _recentPlans.Take(Math.Clamp(max, 1, MaxRecentPlans)).ToList();
    }

    private ConversationCapabilitySnapshot SafeSnapshot()
    {
        try { return _snapshot() ?? ConversationCapabilitySnapshot.ChatOnlyFallback; }
        catch { return ConversationCapabilitySnapshot.ChatOnlyFallback; }
    }

    private static int TierOf(ConversationExecutionMode mode) => mode switch
    {
        ConversationExecutionMode.DirectChat => 0,
        ConversationExecutionMode.ChatWithMemory => 1,
        ConversationExecutionMode.ChatWithWebContext => 2,
        ConversationExecutionMode.AgenticTools => 3,
        ConversationExecutionMode.Research => 4,
        ConversationExecutionMode.SubagentCoordination => 5,
        _ => -1,
    };

    private static ConversationExecutionMode ModeOf(int tier) => tier switch
    {
        5 => ConversationExecutionMode.SubagentCoordination,
        4 => ConversationExecutionMode.Research,
        3 => ConversationExecutionMode.AgenticTools,
        2 => ConversationExecutionMode.ChatWithWebContext,
        1 => ConversationExecutionMode.ChatWithMemory,
        _ => ConversationExecutionMode.DirectChat,
    };

    private static bool Hit(Regex rx, string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        try { return rx.IsMatch(text); } catch (RegexMatchTimeoutException) { return false; }
    }

    private void AttachToTask(ConversationExecutionPlan plan)
    {
        if (_tasks is null || plan.TaskId is null) return;
        try
        {
            if (Guid.TryParse(plan.TaskId, out var guid))
                _tasks.AddSource(new AgentTaskId(guid),
                    new AgentTaskSource("conversation-plan", $"{plan.Mode} rev{plan.Revision} ({plan.PlanId})"));
        }
        catch {                                        }
    }

    private ConversationExecutionPlan Remember(ConversationExecutionPlan plan)
    {
        lock (_gate)
        {
            _recentPlans.Insert(0, plan);
            if (_recentPlans.Count > MaxRecentPlans) _recentPlans.RemoveAt(_recentPlans.Count - 1);
        }
        RaiseChanged();
        return plan;
    }

    private ConversationExecutionResult Done(ConversationExecutionResult result, ConversationExecutionPlan plan)
    {
        RaiseChanged();
        return result;
    }

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "Conversation" }); } catch { }
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); } catch { }
    }
}
