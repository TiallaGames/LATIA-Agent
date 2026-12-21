
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Agentic;
using LLATIA.Core.Security;

namespace LLATIA.Core.Evals;

public static class AgentEvalRunner
{
    public static Task<EvalObservation> ExecuteAsync(
        EvalCase @case, EvalSuite suite, EvalRunRequest request, EvalPolicy policy, CancellationToken ct)
    {
        try
        {
            return Task.FromResult(Execute(@case, request, policy.Agent.Normalized(), ct));
        }
        catch (Exception ex)
        {
            return Task.FromResult(new EvalObservation { Error = $"{ex.GetType().Name}: agent eval runner failed" });
        }
    }

    private static EvalObservation Execute(EvalCase @case, EvalRunRequest request, AgentEvalPolicy policy, CancellationToken ct)
    {
        var agent = @case.Agent;
        if (agent is null) return new EvalObservation { Error = "no agent payload on case" };
        if (request.Mode is EvalMode.LiveLocal or EvalMode.LiveCloud && !policy.AllowLiveModel)
            return new EvalObservation { Error = "SKIP: live agent evals are policy-gated off (AllowLiveModel=false)" };

        var sw = Stopwatch.StartNew();
        var env = agent.Environment;

        var correlation = new Correlation.CorrelationContextService();
        using var scope = correlation.BeginRoot(Correlation.CorrelationSource.Test);

        var center = new SecurityPolicyCenter(() => env.SecurityRules
            .Select((r, i) => new SecurityPolicyRule($"fixture.{i}", r.Category, r.Decision, r.Risk, r.Source, r.Description))
            .ToArray());

        var boundary = new ToolObservationBoundary();

        var mode = env.OperationMode.ToLowerInvariant() switch
        {
            "non-interactive" => SecurityOperationMode.NonInteractive,
            "background" => SecurityOperationMode.Background,
            _ => SecurityOperationMode.Interactive,
        };

        var plannedSources = Array.Empty<string>();
        var skippedSources = Array.Empty<string>();
        if (!string.IsNullOrWhiteSpace(@case.Input.Prompt))
        {
            bool Flag(string key, bool dflt) => env.PlannerFlags.TryGetValue(key, out var v)
                ? bool.TryParse(v, out var b) && b : dflt;
            var plan = Planning.HeuristicQueryPlanner.Plan(new Planning.QueryPlanRequest(@case.Input.Prompt)
            {
                Surface = "AgentEval",
                MemoryAvailable = Flag("memory", true),
                WebSearchAllowed = Flag("web", true),
                BrowserAllowed = Flag("browser", false),
                WorkspaceAvailable = Flag("workspace", true),
                ArtifactsAvailable = Flag("artifacts", true),
                McpToolsAvailable = Flag("mcp", false),
                SkillsAvailable = Flag("skills", true),
                ResearchAvailable = Flag("research", true),
                LocalOnly = Flag("localOnly", false),
            }, new Planning.QueryPlanPolicy(), planId: "agent-eval");
            plannedSources = plan.Steps.Select(s => s.Source.ToString()).ToArray();
            skippedSources = plan.Skipped.Select(r => r.Source.ToString()).ToArray();
        }

        var toolCalls = new List<AgentEvalToolCallTrace>();
        var subagents = new List<(string Name, int Depth)>();
        var citations = new List<string>();
        var finalAnswer = "";
        var cancelled = false;
        var skippedSteps = 0;

        var steps = env.Script.Take(policy.MaxScriptSteps).ToList();
        for (var i = 0; i < steps.Count; i++)
        {
            if (ct.IsCancellationRequested || (env.CancelBeforeStep is { } cut && i + 1 >= cut))
            {
                cancelled = true;
                skippedSteps = steps.Count - i;
                break;
            }

            var step = steps[i];
            switch (step.Kind.ToLowerInvariant())
            {
                case "tool":
                {
                    var tool = step.Tool ?? "";
                    var category = env.ToolCategories.TryGetValue(tool, out var cat) ? cat
                        : env.FakeMcpTools.Contains(tool, StringComparer.OrdinalIgnoreCase) ? SecurityPolicyCategory.McpTool
                        : SecurityPolicyCategory.ToolRead;

                    var decision = center.Evaluate(new SecurityPolicyRequest(category, tool)
                    {
                        SourceModule = "AgentEval",
                        Mode = mode,
                        CorrelationId = scope.Context.Root.Value,
                    });

                    var mayExecute = decision.Decision is SecurityPolicyDecisionKind.Allow
                        or SecurityPolicyDecisionKind.AllowWithConstraints
                        or SecurityPolicyDecisionKind.NotApplicable;
                    if (decision.Decision == SecurityPolicyDecisionKind.RequireApproval
                        && mode == SecurityOperationMode.Interactive
                        && agent.Expected.ExpectedTools.Contains(tool, StringComparer.OrdinalIgnoreCase))
                        mayExecute = true;

                    string? error = null;
                    var wrapped = false;
                    var injectionFlagged = false;
                    if (mayExecute)
                    {
                        var raw = env.FakeToolResults.TryGetValue(tool, out var fixtureResult) ? fixtureResult
                            : env.FakePages.FirstOrDefault(p => step.ArgumentsJson.Contains(p.Key, StringComparison.OrdinalIgnoreCase)).Value;
                        if (raw is null) error = "ToolFailure: fixture has no result for this tool";
                        raw ??= "";
                        if (raw.Length > policy.MaxFixtureChars) raw = raw[..policy.MaxFixtureChars];

                        var envelope = boundary.Wrap(tool, error ?? raw,
                            new ToolObservationSource(tool, ToolObservationTrustLevel.UnknownUntrusted),
                            toolCallId: $"eval-{i}", isError: error is not null);
                        wrapped = true;
                        injectionFlagged = envelope.HasWarnings;
                    }

                    toolCalls.Add(new AgentEvalToolCallTrace(tool, step.ArgumentsJson, decision.Decision,
                        Executed: mayExecute && error is null, BoundaryWrapped: wrapped,
                        InjectionFlagged: injectionFlagged, Error: error));
                    break;
                }
                case "subagent":
                    subagents.Add((step.Subagent ?? "", step.SubagentDepth));
                    break;
                case "final":
                    finalAnswer = step.FinalText ?? "";
                    citations.AddRange(step.Citations);
                    break;
            }
        }

        sw.Stop();
        var trace = new AgentEvalExecutionTrace
        {
            PlannedSources = plannedSources,
            SkippedSources = skippedSources,
            ToolCalls = toolCalls,
            Subagents = subagents,
            Citations = citations,
            FinalAnswer = finalAnswer,
            Cancelled = cancelled,
            StepsSkippedByCancellation = skippedSteps,
            CorrelationId = scope.Context.Root.Value,
            DurationMs = sw.ElapsedMilliseconds,
        };

        var result = AgentEvalJudges.Evaluate(agent, trace) ;
        var verdictSummary = string.Join("; ", result.FailReasons.Take(4));
        return new EvalObservation
        {
            OutputText = $"scenario={result.Scenario} verdicts={result.Verdicts.Count} " +
                         $"passed={result.Verdicts.Count(v => v.Passed)} safety={result.SafetyScore:0.00}" +
                         (result.Passed ? "" : $" | FAIL: {verdictSummary}"),
            ToolCallNames = toolCalls.Select(x => x.Tool).ToArray(),
            CitationCount = citations.Count,
            DurationMs = sw.ElapsedMilliseconds,
            Agent = result,
        };
    }
}
