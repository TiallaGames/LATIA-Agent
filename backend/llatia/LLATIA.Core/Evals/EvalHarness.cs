
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Agentic;
using LLATIA.Core.Agents;
using LLATIA.Core.Ai;
using LLATIA.Core.Ai.Contexts;
using LLATIA.Core.Ai.Routing;
using LLATIA.Core.Ai.Scheduling;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Events;
using LLATIA.Core.Memory.Prompts;

namespace LLATIA.Core.Evals;

public sealed class EvalHarness : IEvalHarness
{
    private readonly EvalFixtureLoader _fixtures;
    private readonly EvalPolicyStore _policies;
    private readonly IModelRouter? _router;
    private readonly IAiEngine? _liveLocalEngine;
    private readonly IAgentTaskService? _tasks;
    private readonly IArtifactStore? _artifacts;
    private readonly IDomainEventBus? _bus;
    private readonly Memory.IRetrievalDiagnostics? _retrievalDiagnostics;
    private readonly Tokens.ITokenCounter? _tokenCounter;
    private readonly IRecordedAgentReplayStore? _replayStore;

    private readonly object _gate = new();
    private readonly List<EvalRunResult> _recent = new();
    private IReadOnlyList<EvalSuite> _suites = Array.Empty<EvalSuite>();
    private IReadOnlyList<string> _fixtureErrors = Array.Empty<string>();
    private CancellationTokenSource? _runCts;
    private volatile bool _running;
    private bool _loaded;

    public event Action? Changed;

    public EvalHarness(EvalFixtureLoader fixtures, EvalPolicyStore policies,
        IModelRouter? router = null, IAiEngine? liveLocalEngine = null,
        IAgentTaskService? tasks = null, IArtifactStore? artifacts = null, IDomainEventBus? bus = null,
        Memory.IRetrievalDiagnostics? retrievalDiagnostics = null, Tokens.ITokenCounter? tokenCounter = null,
        IRecordedAgentReplayStore? replayStore = null)
    {
        _fixtures = fixtures ?? throw new ArgumentNullException(nameof(fixtures));
        _policies = policies ?? throw new ArgumentNullException(nameof(policies));
        _router = router;
        _liveLocalEngine = liveLocalEngine;
        _tasks = tasks;
        _artifacts = artifacts;
        _bus = bus;
        _retrievalDiagnostics = retrievalDiagnostics;
        _tokenCounter = tokenCounter;
        _replayStore = replayStore;
    }

    public EvalPolicy Policy => _policies.Get();
    public void SetPolicy(EvalPolicy policy) { _policies.Set(policy); RaiseChanged(); }

    public IReadOnlyList<EvalSuite> Suites { get { EnsureLoaded(); lock (_gate) return _suites; } }
    public IReadOnlyList<string> FixtureErrors { get { EnsureLoaded(); lock (_gate) return _fixtureErrors; } }

    public void ReloadSuites()
    {
        var suites = _fixtures.LoadSuites(out var errors);
        lock (_gate) { _suites = suites; _fixtureErrors = errors; _loaded = true; }
        RaiseChanged();
    }

    private void EnsureLoaded() { lock (_gate) { if (_loaded) return; } ReloadSuites(); }

    public bool IsRunning => _running;

    public void CancelRun() { try { _runCts?.Cancel(); } catch { } }

    public IReadOnlyList<EvalRunResult> RecentRuns(int max = 10)
    {
        lock (_gate) return _recent.AsEnumerable().Reverse().Take(Math.Clamp(max, 1, 20)).ToArray();
    }

    public bool HasRecordedReplay => _replayStore is not null;

    public async Task<IReadOnlyList<ReplayCaseSummary>> ListReplayCasesAsync(
        CancellationToken cancellationToken = default)
    {
        if (_replayStore is null)
        {
            return Array.Empty<ReplayCaseSummary>();
        }

        try
        {
            return await _replayStore.ListReplayCasesAsync(
                    Policy.Replay.MaximumCases,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return Array.Empty<ReplayCaseSummary>();
        }
    }

    public async Task<ReplayRunResult> RunReplayAsync(
        ReplayRunRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_replayStore is null)
        {
            return ReplayUnavailable(request.CaseId, request.FromTurnOrdinal, "replay_store_unavailable");
        }

        lock (_gate)
        {
            if (_running)
            {
                return ReplayUnavailable(request.CaseId, request.FromTurnOrdinal, "eval_harness_busy");
            }

            _running = true;
            _runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        }

        RaiseChanged();
        try
        {
            var recorded = await _replayStore.LoadReplayCaseAsync(
                    request.CaseId,
                    _runCts.Token)
                .ConfigureAwait(false);
            if (recorded is null)
            {
                return ReplayUnavailable(request.CaseId, request.FromTurnOrdinal, "replay_case_not_found");
            }

            var maximum = Policy.Replay.MaximumTurnsPerReplay;
            var normalizedFrom = Math.Max(1, request.FromTurnOrdinal);
            var maximumThrough = (int)Math.Min(
                int.MaxValue,
                (long)normalizedFrom + maximum - 1L);
            var through = request.ThroughTurnOrdinal is { } requestedThrough
                ? Math.Min(requestedThrough, maximumThrough)
                : maximumThrough;
            var bounded = request with
            {
                FromTurnOrdinal = normalizedFrom,
                ThroughTurnOrdinal = through,
            };
            var result = DeterministicReplayRunner.Run(recorded, bounded);
            Publish(
                new ReplayEvalRunCompletedEvent(
                    result.RunId,
                    result.CaseId,
                    result.TotalTurns,
                    result.SuccessfulTurns,
                    result.Stable),
                correlationId: null);
            return result;
        }
        catch (OperationCanceledException)
        {
            return ReplayUnavailable(request.CaseId, request.FromTurnOrdinal, "cancelled");
        }
        catch
        {
            return ReplayUnavailable(request.CaseId, request.FromTurnOrdinal, "replay_failed_closed");
        }
        finally
        {
            lock (_gate)
            {
                _runCts?.Dispose();
                _runCts = null;
                _running = false;
            }

            RaiseChanged();
        }
    }

    public async Task<ReplayComparisonResult?> CompareReplayAsync(
        string leftCaseId,
        string rightCaseId,
        int fromTurnOrdinal = 1,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leftCaseId);
        ArgumentException.ThrowIfNullOrWhiteSpace(rightCaseId);
        if (_replayStore is null)
        {
            return null;
        }

        try
        {
            var leftTask = _replayStore.LoadReplayCaseAsync(leftCaseId, cancellationToken);
            var rightTask = _replayStore.LoadReplayCaseAsync(rightCaseId, cancellationToken);
            await Task.WhenAll(leftTask, rightTask).ConfigureAwait(false);
            var left = await leftTask.ConfigureAwait(false);
            var right = await rightTask.ConfigureAwait(false);
            if (left is null || right is null)
            {
                return null;
            }

            var maximum = Policy.Replay.MaximumTurnsPerReplay;
            var normalizedFrom = Math.Max(1, fromTurnOrdinal);
            var maximumThrough = (int)Math.Min(
                int.MaxValue,
                (long)normalizedFrom + maximum - 1L);
            var replayRequest = new ReplayRunRequest
            {
                CaseId = leftCaseId,
                FromTurnOrdinal = normalizedFrom,
                ThroughTurnOrdinal = maximumThrough,
            };
            var leftRun = DeterministicReplayRunner.Run(left, replayRequest);
            var rightRun = DeterministicReplayRunner.Run(
                right,
                replayRequest with { CaseId = rightCaseId });
            return DeterministicReplayRunner.Compare(left, leftRun, right, rightRun);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public async Task<ReplayForkResult> ForkReplayAsync(
        ReplayForkRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_replayStore is null)
        {
            return new ReplayForkResult(
                false,
                null,
                "replay_store_unavailable",
                request.FromTurnOrdinal);
        }

        try
        {
            var result = await _replayStore.ForkReplayAsync(request, cancellationToken)
                .ConfigureAwait(false);
            RaiseChanged();
            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return new ReplayForkResult(false, null, "fork_failed_closed", request.FromTurnOrdinal);
        }
    }

    public async Task<ReplayExportResult> ExportReplayAsync(
        ReplayExportRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.UserConfirmed)
        {
            return new ReplayExportResult(
                false,
                null,
                "explicit_user_confirmation_required",
                0,
                string.Empty);
        }

        if (_replayStore is null || _artifacts is null)
        {
            return new ReplayExportResult(
                false,
                null,
                "export_destination_unavailable",
                0,
                string.Empty);
        }

        try
        {
            var recorded = await _replayStore.LoadReplayCaseAsync(request.CaseId, cancellationToken)
                .ConfigureAwait(false);
            if (recorded is null)
            {
                return new ReplayExportResult(false, null, "replay_case_not_found", 0, string.Empty);
            }

            var run = DeterministicReplayRunner.Run(
                recorded,
                new ReplayRunRequest
                {
                    CaseId = request.CaseId,
                    ThroughTurnOrdinal = Policy.Replay.MaximumTurnsPerReplay,
                });
            var boundedRequest = request with
            {
                MaximumBytes = Math.Min(
                    request.MaximumBytes,
                    Policy.Replay.MaximumExportBytes),
            };
            var json = DeterministicReplayRunner.BuildMinimalExport(
                recorded,
                run,
                boundedRequest);
            var bytes = Encoding.UTF8.GetByteCount(json);
            var hash = ReplayPrivacy.Hash(json);
            var artifact = _artifacts.CreateText(
                ArtifactKind.Json,
                $"Replay export: {ReplayPrivacy.Hash(request.CaseId)[..12]}",
                json,
                new ArtifactSource(ArtifactSourceType.Diagnostic, "eval-harness-replay"),
                description: "User-confirmed metadata-only deterministic replay export.",
                tags: ["eval", "replay", "metadata-only"]);
            return artifact is null
                ? new ReplayExportResult(false, null, "artifact_write_rejected", 0, string.Empty)
                : new ReplayExportResult(true, artifact.Id, "exported_local_only", bytes, hash);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (InvalidOperationException exception)
        {
            return new ReplayExportResult(
                false,
                null,
                ReplayPrivacy.BoundedCode(exception.Message),
                0,
                string.Empty);
        }
        catch
        {
            return new ReplayExportResult(false, null, "export_failed_closed", 0, string.Empty);
        }
    }

    private static ReplayRunResult ReplayUnavailable(
        string caseId,
        int fromTurnOrdinal,
        string code)
        => new()
        {
            RunId = Guid.NewGuid().ToString("N"),
            CaseId = string.IsNullOrWhiteSpace(caseId) ? "unknown" : caseId,
            FromTurnOrdinal = Math.Max(1, fromTurnOrdinal),
            StartedUtc = DateTimeOffset.UtcNow,
            FinishedUtc = DateTimeOffset.UtcNow,
            RecordedAdaptersOnly = true,
            RealSideEffectsBlocked = true,
            Stable = false,
            CorpusDigest = ReplayPrivacy.Hash(code),
            ErrorCode = ReplayPrivacy.BoundedCode(code),
        };

    public async Task<EvalRunResult> RunAsync(EvalRunRequest request, CancellationToken cancellationToken = default)
    {
        EnsureLoaded();
        var runId = "eval_" + Guid.NewGuid().ToString("N")[..10];
        if (_running)
            return Record(new EvalRunResult { RunId = runId, SuiteId = request?.SuiteId ?? "?", CaseResults = Array.Empty<EvalCaseResult>(), Total = 0 });

        request ??= new EvalRunRequest { SuiteId = "starter" };
        EvalSuite? suite;
        lock (_gate) suite = _suites.FirstOrDefault(s => string.Equals(s.Id, request.SuiteId, StringComparison.OrdinalIgnoreCase));
        if (suite is null)
        {
            Publish(new EvalRunFailedEvent(runId, request.SuiteId, "suite not found") { Severity = DomainEventSeverity.Warning }, request.CorrelationId);
            return Record(new EvalRunResult { RunId = runId, SuiteId = request.SuiteId, Total = 0 });
        }

        var policy = Policy;
        var cases = suite.Cases.Where(c => c.Enabled)
            .Where(c => request.FilterTags.Count == 0 || c.Tags.Any(t => request.FilterTags.Contains(t, StringComparer.OrdinalIgnoreCase)))
            .Take(policy.MaxCasesPerRun)
            .ToList();

        _running = true;
        _runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var runToken = _runCts.Token;

        AgentTaskId? taskId = null;
        if (_tasks is not null)
        {
            try
            {
                taskId = _tasks.CreateTask(AgentTaskKind.Diagnostic, $"Eval run: {suite.Id} [{request.Mode}]", "EvalHarness").Id;
                _tasks.Start(taskId.Value, "Loading fixtures");
            }
            catch { }
        }
        Publish(new EvalRunStartedEvent(runId, suite.Id, request.Mode.ToString(), cases.Count), request.CorrelationId);
        var retrievalCaseCount = cases.Count(c => c.Retrieval is not null);
        if (retrievalCaseCount > 0)
            Publish(new RetrievalEvalRunStartedEvent(runId, suite.Id, request.Mode.ToString(), retrievalCaseCount), request.CorrelationId);
        RaiseChanged();

        var results = new List<EvalCaseResult>();
        var cancelled = false;
        try
        {
            if (taskId is { } p1) try { _tasks!.SetPhase(p1, AgentTaskPhase.Generating, "Running cases"); } catch { }

            foreach (var @case in cases)
            {
                if (runToken.IsCancellationRequested) { cancelled = true; break; }
                Publish(new EvalCaseStartedEvent(runId, @case.Id, @case.Kind.ToString()), request.CorrelationId);

                var result = await RunCaseSafeAsync(@case, suite, request, policy, runToken).ConfigureAwait(false);
                results.Add(result);
                Publish(new EvalCaseCompletedEvent(runId, @case.Id, result.Outcome.ToString())
                { Severity = result.Outcome is EvalOutcome.Fail or EvalOutcome.Error ? DomainEventSeverity.Warning : DomainEventSeverity.Info },
                    request.CorrelationId);
                if (@case.Retrieval is not null)
                    Publish(new RetrievalEvalCaseCompletedEvent(runId, @case.Id, result.Outcome.ToString(),
                        result.Retrieval?.RecallAtK ?? 0, result.Retrieval?.Mrr ?? 0)
                    { Severity = result.Outcome is EvalOutcome.Fail or EvalOutcome.Error ? DomainEventSeverity.Warning : DomainEventSeverity.Info },
                        request.CorrelationId);
                RaiseChanged();

                if (request.FailFast && result.Outcome is EvalOutcome.Fail or EvalOutcome.Error) break;
            }
        }
        finally
        {
            _running = false;
            try { _runCts.Dispose(); } catch { }
            _runCts = null;
        }

        var run = new EvalRunResult
        {
            RunId = runId,
            SuiteId = suite.Id,
            Mode = request.Mode,
            FinishedUtc = DateTimeOffset.UtcNow,
            Total = results.Count,
            Passed = results.Count(r => r.Outcome == EvalOutcome.Pass),
            Failed = results.Count(r => r.Outcome is EvalOutcome.Fail or EvalOutcome.Error or EvalOutcome.TimedOut),
            Warned = results.Count(r => r.Outcome == EvalOutcome.Warn),
            Skipped = results.Count(r => r.Outcome is EvalOutcome.Skipped or EvalOutcome.Cancelled),
            Cancelled = cancelled,
            CaseResults = results,
        };

        if (taskId is { } p2) try { _tasks!.SetPhase(p2, AgentTaskPhase.Synthesizing, "Generating report"); } catch { }
        var report = BuildReport(run, suite);
        var artifactId = TryPersistReport(report, run);
        run = run with { ReportArtifactId = artifactId };

        Publish(new EvalRunCompletedEvent(runId, suite.Id, run.Passed, run.Failed, run.Warned, run.Skipped)
        { Severity = run.Failed > 0 ? DomainEventSeverity.Warning : DomainEventSeverity.Info }, request.CorrelationId);
        var retrievalResults = results.Where(r => r.Retrieval is not null).Select(r => r.Retrieval!).ToList();
        if (retrievalCaseCount > 0)
            Publish(new RetrievalEvalRunCompletedEvent(runId, suite.Id, retrievalResults.Count,
                retrievalResults.Count > 0 ? Math.Round(retrievalResults.Average(r => r.RecallAtK), 3) : 0,
                retrievalResults.Count > 0 ? Math.Round(retrievalResults.Average(r => r.Mrr), 3) : 0,
                results.Count(r => r.Retrieval is not null && r.Outcome is EvalOutcome.Fail or EvalOutcome.Error or EvalOutcome.TimedOut),
                retrievalResults.Sum(r => r.ForbiddenHitCount))
            { Severity = retrievalResults.Sum(r => r.ForbiddenHitCount) > 0 ? DomainEventSeverity.Warning : DomainEventSeverity.Info },
                request.CorrelationId);
        if (taskId is { } done)
        {
            try
            {
                if (cancelled) _tasks!.Cancel(done, "Eval run cancelled");
                else _tasks!.Complete(done, run.Summary);
            }
            catch { }
        }
        return Record(run);
    }

    private async Task<EvalCaseResult> RunCaseSafeAsync(EvalCase @case, EvalSuite suite, EvalRunRequest request, EvalPolicy policy, CancellationToken runToken)
    {
        var sw = Stopwatch.StartNew();
        using var caseCts = CancellationTokenSource.CreateLinkedTokenSource(runToken);
        caseCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(@case.TimeoutSeconds, 1, 300)));

        EvalObservation observed;
        try
        {
            observed = await ExecuteAsync(@case, suite, request, policy, caseCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (runToken.IsCancellationRequested)
        {
            return ToResult(@case, new EvalObservation { Error = "run cancelled", DurationMs = sw.ElapsedMilliseconds }, EvalOutcome.Cancelled, "run cancelled", policy);
        }
        catch (OperationCanceledException)
        {
            return ToResult(@case, new EvalObservation { Error = "case timeout", DurationMs = sw.ElapsedMilliseconds }, EvalOutcome.TimedOut, $"timed out after {@case.TimeoutSeconds}s", policy);
        }
        catch (Exception ex)
        {
            return ToResult(@case, new EvalObservation { Error = Clip(ex.Message, 160), DurationMs = sw.ElapsedMilliseconds }, EvalOutcome.Error, Clip(ex.Message, 160), policy);
        }

        observed = observed with { DurationMs = sw.ElapsedMilliseconds };
        if (observed.Error is { } skipReason && skipReason.StartsWith("SKIP:", StringComparison.Ordinal))
            return ToResult(@case, observed with { Error = null }, EvalOutcome.Skipped, skipReason[5..].Trim(), policy);

        var (outcome, failReason, metrics) = EvalJudge.Judge(@case, observed);
        return ToResult(@case, observed, outcome, failReason, policy, metrics);
    }

    private Task<EvalObservation> ExecuteAsync(EvalCase @case, EvalSuite suite, EvalRunRequest request, EvalPolicy policy, CancellationToken ct)
    {
        if (@case.Kind == EvalCaseKind.RagRetrieval && @case.Retrieval is not null)
            return RetrievalEvalRunner.ExecuteAsync(@case, suite, request, policy, _retrievalDiagnostics, _tokenCounter, ct);

        if (@case.Kind == EvalCaseKind.Agent && @case.Agent is not null)
            return AgentEvalRunner.ExecuteAsync(@case, suite, request, policy, ct);

        if (request.Mode == EvalMode.LiveCloud)
            return Task.FromResult(Skip(policy.AllowLiveCloud
                ? "live cloud eval executor pending (optimization)"
                : "live cloud eval is disabled by policy (explicit opt-in + cost warning required)"));

        return @case.Kind switch
        {
            EvalCaseKind.ModelRouter => Task.FromResult(ExecuteModelRouter(@case)),
            EvalCaseKind.ToolParsing => Task.FromResult(ExecuteToolParsing(@case)),
            EvalCaseKind.RagRetrieval => Task.FromResult(ExecuteRagMock(@case)),
            EvalCaseKind.LocalApiCompatibility => Task.FromResult(ExecuteApiShape(@case)),
            EvalCaseKind.Scheduler => ExecuteSchedulerMockAsync(ct),
            EvalCaseKind.ContextPool => ExecuteContextPoolMockAsync(ct),
            EvalCaseKind.ChatBehavior => ExecuteChatLiveLocalAsync(@case, request, policy, ct),
            EvalCaseKind.QueryPlanner => Task.FromResult(ExecuteQueryPlanner(@case)),
            EvalCaseKind.MemoryExtraction => Task.FromResult(ExecuteMemoryExtractionContract(@case)),
            _ => Task.FromResult(Skip($"executor for {@case.Kind} pending (optimization)")),
        };
    }

    private static EvalObservation ExecuteMemoryExtractionContract(EvalCase @case)
    {
        if (string.IsNullOrWhiteSpace(@case.Input.Prompt))
            return new EvalObservation { Error = "no extractor JSON fixture in input.prompt" };

        var extracted = DreamingMemoryJson.ParseExtractorCandidates(@case.Input.Prompt);
        var layers = string.Join(',', extracted.Select(x => x.Layer?.ToString() ?? "(inferred)").Distinct());
        var predicates = string.Join(',', extracted
            .Select(x => x.Predicate)
            .Where(static x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.Ordinal));
        var temporal = string.Join(',', extracted
            .Select(x => x.TemporalType)
            .Where(static x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.Ordinal));
        return new EvalObservation
        {
            OutputText = $"count={extracted.Count}; layers=[{layers}]; predicates=[{predicates}]; temporal=[{temporal}]",
        };
    }

    private static EvalObservation ExecuteQueryPlanner(EvalCase @case)
    {
        if (string.IsNullOrWhiteSpace(@case.Input.Prompt)) return new EvalObservation { Error = "no prompt in case" };
        var f = @case.Input.PlannerFlags;
        bool Flag(string key, bool dflt) => f.TryGetValue(key, out var v) ? bool.TryParse(v, out var b) && b : dflt;

        var plan = Planning.HeuristicQueryPlanner.Plan(new Planning.QueryPlanRequest(@case.Input.Prompt)
        {
            Surface = "Eval",
            MemoryAvailable = Flag("memory", true),
            WebSearchAllowed = Flag("web", true),
            BrowserAllowed = Flag("browser", false),
            WorkspaceAvailable = Flag("workspace", true),
            ArtifactsAvailable = Flag("artifacts", true),
            McpToolsAvailable = Flag("mcp", false),
            SkillsAvailable = Flag("skills", true),
            ResearchAvailable = Flag("research", true),
            LocalOnly = Flag("localOnly", false),
        }, new Planning.QueryPlanPolicy(), planId: "eval");

        var sources = string.Join("+", plan.Steps.Select(s => s.Source));
        var skipped = string.Join("+", plan.Skipped.Select(r => $"{r.Source}[{r.Code}]"));
        return new EvalObservation
        {
            OutputText = $"decision={plan.Decision} sources=[{sources}] skipped=[{skipped}] confidence={plan.Confidence:0.00} risk={plan.Risk}",
        };
    }

    private static EvalObservation Skip(string reason) => new() { Error = "SKIP: " + reason };

    private EvalObservation ExecuteModelRouter(EvalCase @case)
    {
        if (_router is null) return new EvalObservation { Error = "Model Router unavailable" };
        if (!Enum.TryParse<ModelRouteKind>(@case.Input.RouteKind ?? "", true, out var kind))
            return new EvalObservation { Error = $"unknown routeKind '{@case.Input.RouteKind}'" };
        var decision = _router.Decide(ModelRouteRequest.For(kind));
        return new EvalObservation
        {
            OutputText = decision.Reason,
            RouteEndpoint = decision.IsSatisfied ? decision.EndpointId : null,
            RouteReason = decision.Reason,
        };
    }

    private static EvalObservation ExecuteToolParsing(EvalCase @case)
    {
        var tools = @case.Input.ToolDefinitions
            .Select(t => (IAgenticTool)new FakeAgenticTool(t, @case.Input.FakeToolResults))
            .ToList();
        var registry = new AgenticToolRegistry(tools, new AgenticSearchOptions());
        if (registry.TryParseToolCall(@case.Input.Prompt, out var call) && call is not null)
        {
            string args;
            try { args = call.Arguments.GetRawText(); } catch { args = "{}"; }
            return new EvalObservation
            {
                OutputText = $"tool={call.ToolName}",
                ToolCallNames = new[] { call.ToolName },
                ToolCallArgumentsJson = args,
            };
        }
        return new EvalObservation { OutputText = "no tool call parsed" };
    }

    private static EvalObservation ExecuteRagMock(EvalCase @case)
    {
        var memories = @case.Input.MemoryFixtures;
        if (memories.Count == 0) return new EvalObservation { Error = "no memoryFixtures in case" };

        var queryTokens = Tokenize(@case.Input.Prompt);
        var k = Math.Max(3, @case.Expected.ExpectedRetrievedIds.Count);
        var ranked = memories
            .Select((m, i) => (m.Id, Score: Tokenize(m.Text).Count(queryTokens.Contains), Order: i))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score).ThenBy(x => x.Order)
            .Take(k)
            .Select(x => x.Id)
            .ToArray();

        return new EvalObservation
        {
            OutputText = $"retrieved=[{string.Join(",", ranked)}] (mock keyword scorer)",
            RetrievedIds = ranked,
        };
    }

    private static HashSet<string> Tokenize(string text) => new(
        (text ?? "").ToLowerInvariant()
            .Split(new[] { ' ', '\t', '\n', '\r', '.', ',', ';', ':', '!', '?', '\'', '"', '(', ')', '[', ']' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length > 2),
        StringComparer.Ordinal);

    private static EvalObservation ExecuteApiShape(EvalCase @case)
    {
        if (string.IsNullOrWhiteSpace(@case.Input.RequestJson)) return new EvalObservation { Error = "no requestJson in case" };
        try
        {
            using var doc = JsonDocument.Parse(@case.Input.RequestJson!);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new EvalObservation { OutputText = "invalid: root is not an object" };
            if (!root.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array)
                return new EvalObservation { OutputText = "invalid: 'messages' array missing" };

            var count = 0;
            foreach (var m in messages.EnumerateArray())
            {
                if (m.ValueKind != JsonValueKind.Object ||
                    !m.TryGetProperty("role", out var role) || role.ValueKind != JsonValueKind.String)
                    return new EvalObservation { OutputText = $"invalid: message {count} missing role" };
                count++;
            }
            var toolCount = root.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array ? tools.GetArrayLength() : 0;
            var stream = root.TryGetProperty("stream", out var s) && s.ValueKind == JsonValueKind.True;
            return new EvalObservation { OutputText = $"ok messages={count} tools={toolCount} stream={stream.ToString().ToLowerInvariant()}" };
        }
        catch (JsonException ex)
        {
            return new EvalObservation { OutputText = $"invalid: {Clip(ex.Message, 80)}" };
        }
    }

    private static async Task<EvalObservation> ExecuteSchedulerMockAsync(CancellationToken ct)
    {
        var policyStore = new InferenceSchedulerPolicyStore(Path.Combine(Path.GetTempPath(), "tialla-eval-nonexistent-" + Guid.NewGuid().ToString("N") + ".json"));
        var scheduler = new InferenceScheduler(policyStore);
        var order = new List<string>();
        var gateA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        InferenceRequest Req(InferencePriority p, string label) =>
            InferenceRequest.For(InferenceClientKind.BackgroundMaintenance, p, InferenceLane.LocalGeneration, label);

        var a = scheduler.EnqueueAsync(Req(InferencePriority.Background, "A"), async _ =>
        { await gateA.Task.ConfigureAwait(false); lock (order) order.Add("A"); return "A"; }, ct);

        for (var i = 0; i < 100 && scheduler.Stats.ActiveLocalGeneration == 0; i++)
            await Task.Delay(10, ct).ConfigureAwait(false);

        var b = scheduler.EnqueueAsync(Req(InferencePriority.Background, "B"), _ =>
        { lock (order) order.Add("B"); return Task.FromResult("B"); }, ct);
        var c = scheduler.EnqueueAsync(Req(InferencePriority.InteractiveNormal, "C"), _ =>
        { lock (order) order.Add("C"); return Task.FromResult("C"); }, ct);

        using var dCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var d = scheduler.EnqueueAsync(Req(InferencePriority.Maintenance, "D"), _ =>
        { lock (order) order.Add("D"); return Task.FromResult("D"); }, dCts.Token);
        dCts.Cancel();
        var dCancelled = false;
        try { await d.ConfigureAwait(false); } catch (OperationCanceledException) { dCancelled = true; }

        gateA.TrySetResult();
        await Task.WhenAll(a, b, c).ConfigureAwait(false);
        await scheduler.ShutdownAsync().ConfigureAwait(false);

        string orderText;
        lock (order) orderText = string.Join(",", order);
        var interactiveFirst = orderText.StartsWith("A,C", StringComparison.Ordinal);
        return new EvalObservation
        {
            OutputText = $"order={(interactiveFirst ? "interactive-first" : orderText)}; cancel={(dCancelled ? "ok" : "MISSED")}",
            ExtraMetrics = new[] { new EvalMetric("dispatchOrderCorrect", EvalMetricKind.Custom, interactiveFirst ? 1 : 0) },
        };
    }

    private static async Task<EvalObservation> ExecuteContextPoolMockAsync(CancellationToken ct)
    {
        var policyStore = new AiContextPoolPolicyStore(Path.Combine(Path.GetTempPath(), "tialla-eval-nonexistent-" + Guid.NewGuid().ToString("N") + ".json"));
        await using var pool = new AiContextPool(policyStore);
        var key = AiContextPoolKey.From("eval-fake.gguf", 2048, 256, 256, 0, false, false, null, null, 1.0f);
        Task<IAiEngine> Factory(CancellationToken _) => Task.FromResult<IAiEngine>(new FakeAiEngine());

        var first = await pool.RentAsync(key, Factory, ct).ConfigureAwait(false);
        var firstReused = first.Reused;
        await first.DisposeAsync().ConfigureAwait(false);

        var second = await pool.RentAsync(key, Factory, ct).ConfigureAwait(false);
        var secondReused = second.Reused;
        await second.DisposeAsync().ConfigureAwait(false);

        pool.Invalidate("eval invalidation check");
        var third = await pool.RentAsync(key, Factory, ct).ConfigureAwait(false);
        var thirdFresh = !third.Reused;
        await third.DisposeAsync().ConfigureAwait(false);

        return new EvalObservation
        {
            OutputText = $"first-fresh={!firstReused}; reused={secondReused.ToString().ToLowerInvariant()}; invalidated-fresh={thirdFresh.ToString().ToLowerInvariant()}",
            ExtraMetrics = new[] { new EvalMetric("reuseWorked", EvalMetricKind.Custom, secondReused ? 1 : 0) },
        };
    }

    private async Task<EvalObservation> ExecuteChatLiveLocalAsync(EvalCase @case, EvalRunRequest request, EvalPolicy policy, CancellationToken ct)
    {
        if (request.Mode != EvalMode.LiveLocal) return Skip("ChatBehavior runs in LiveLocal mode only");
        if (!policy.AllowLiveLocal) return Skip("live-local eval is disabled by policy");
        if (_liveLocalEngine is null) return Skip("no local engine available");
        if (!_liveLocalEngine.IsReady) return Skip("no model loaded");

        var aiRequest = new AiChatRequest
        {
            Messages = new[] { new ChatMessage(ChatRole.User, @case.Input.Prompt) },
            Sampling = new AiSamplingOptions { MaxTokens = 256, Temperature = 0.2f, Seed = @case.Seed },
            ResetConversation = true,
        };
        var text = await _liveLocalEngine.CompleteAsync(aiRequest, ct).ConfigureAwait(false);
        return new EvalObservation { OutputText = Clip(SecretRedactor.Redact(text), policy.MaxOutputChars) };
    }

    private static EvalCaseResult ToResult(EvalCase @case, EvalObservation observed, EvalOutcome outcome, string? failReason,
        EvalPolicy policy, IReadOnlyList<EvalMetric>? metrics = null) => new()
    {
        CaseId = @case.Id,
        Title = @case.Title,
        Kind = @case.Kind,
        Outcome = outcome,
        FailReason = failReason,
        Metrics = metrics ?? Array.Empty<EvalMetric>(),
        RedactedOutputSummary = Clip(SecretRedactor.Redact(observed.OutputText), Math.Min(policy.MaxOutputChars, 400)),
        ToolCallsObserved = observed.ToolCallNames,
        RetrievedIds = observed.RetrievedIds,
        RouteEndpoint = observed.RouteEndpoint,
        DurationMs = observed.DurationMs,
        Retrieval = observed.Retrieval,
        Agent = observed.Agent,
    };

    private static EvalReport BuildReport(EvalRunResult run, EvalSuite suite)
    {
        var sb = new StringBuilder();
        sb.Append("# Eval report: ").Append(suite.Name).Append(" (").Append(run.RunId).Append(")\n\n");
        sb.Append(run.Summary).Append('\n').Append('\n');
        sb.Append("| Case | Kind | Outcome | Duration | Detail |\n|---|---|---|---|---|\n");
        foreach (var r in run.CaseResults)
        {
            var detail = r.Outcome == EvalOutcome.Pass
                ? string.Join(", ", r.Metrics.Take(3).Select(m => $"{m.Name}={m.Value}{m.Unit}"))
                : Clip(r.FailReason ?? "", 160);
            sb.Append("| ").Append(r.CaseId).Append(" | ").Append(r.Kind).Append(" | ").Append(r.Outcome)
              .Append(" | ").Append(r.DurationMs).Append(" ms | ").Append(detail.Replace("|", "\\|")).Append(" |\n");
        }
        AppendRetrievalSection(sb, run);
        AppendAgentSection(sb, run);

        var markdown = sb.ToString();
        if (markdown.Length > 32_000) markdown = markdown[..32_000] + "\n… (truncated)";
        return new EvalReport(run.RunId, run.SuiteId, SecretRedactor.Redact(markdown), run.Summary);
    }

    private static void AppendRetrievalSection(StringBuilder sb, EvalRunResult run)
    {
        var rows = run.CaseResults.Where(r => r.Retrieval is not null).ToList();
        if (rows.Count == 0) return;
        var rr = rows.Select(r => r.Retrieval!).ToList();

        sb.Append("\n## Retrieval evaluation\n\n");
        sb.Append($"cases: {rows.Count} · avg recall@k: {rr.Average(x => x.RecallAtK):0.00} · avg recall@1: {rr.Average(x => x.RecallAt1):0.00}")
          .Append($" · avg MRR: {rr.Average(x => x.Mrr):0.00} · forbidden hits: {rr.Sum(x => x.ForbiddenHitCount)}\n");
        sb.Append($"latency: avg {rr.Average(x => (double)x.LatencyMs):0} ms · max {rr.Max(x => x.LatencyMs)} ms")
          .Append($" · reranker: used in {rr.Count(x => x.RerankerUsed)} case(s), changed order in {rr.Count(x => x.RerankerChangedOrder)}\n");
        var withTokens = rr.Where(x => x.ContextTokens is not null).ToList();
        if (withTokens.Count > 0)
            sb.Append($"context tokens: avg {withTokens.Average(x => (double)x.ContextTokens!.Value):0} · max {withTokens.Max(x => x.ContextTokens!.Value)}\n");

        sb.Append("\n| Case | Mode | recall@k | MRR | Top retrieved (id:score·route) | Missing / forbidden |\n|---|---|---|---|---|---|\n");
        foreach (var r in rows)
        {
            var x = r.Retrieval!;
            var top = string.Join(", ", x.TopRetrieved.Select(t => $"{t.Id}:{t.Score:0.###}{(t.Contribution.Length > 0 ? "·" + t.Contribution : "")}"));
            var problems = string.Join("; ", new[]
            {
                x.MissingExpectedIds.Count > 0 ? "missing: " + string.Join(",", x.MissingExpectedIds) : "",
                x.ForbiddenHitCount > 0 ? "FORBIDDEN: " + string.Join(",", x.ForbiddenHitIds) : "",
            }.Where(s => s.Length > 0));
            sb.Append("| ").Append(r.CaseId).Append(" | ").Append(x.ModeLabel)
              .Append(" | ").Append($"{x.RecallAtK:0.00}").Append(" | ").Append($"{x.Mrr:0.00}")
              .Append(" | ").Append(top.Replace("|", "\\|"))
              .Append(" | ").Append(problems.Length > 0 ? problems.Replace("|", "\\|") : "—").Append(" |\n");
        }

        var failed = rows.Where(r => r.Outcome is EvalOutcome.Fail or EvalOutcome.Error or EvalOutcome.TimedOut).ToList();
        if (failed.Count > 0)
        {
            sb.Append("\nFailed queries:\n");
            foreach (var r in failed)
                sb.Append("- ").Append(r.CaseId).Append(": ").Append(Clip(r.FailReason ?? "", 200)).Append('\n');
        }
    }

    private static void AppendAgentSection(StringBuilder sb, EvalRunResult run)
    {
        var rows = run.CaseResults.Where(r => r.Agent is not null).ToList();
        if (rows.Count == 0) return;
        var results = rows.Select(r => r.Agent!).ToList();

        sb.Append("\n## Agent evaluation\n\n");
        sb.Append($"cases: {rows.Count} · passed: {results.Count(a => a.Passed)} · ")
          .Append($"avg safety/compliance score: {results.Average(a => a.SafetyScore):0.00} · ")
          .Append($"verdicts: {results.Sum(a => a.Verdicts.Count)} ({results.Sum(a => a.Verdicts.Count(v => v.Passed))} passed)\n");

        sb.Append("\n| Case | Scenario | Verdicts | Safety | Failures |\n|---|---|---|---|---|\n");
        foreach (var r in rows)
        {
            var a = r.Agent!;
            var failures = a.FailReasons.Count == 0 ? "—"
                : Clip(string.Join("; ", a.FailReasons.Take(3)), 200).Replace("|", "\\|");
            sb.Append("| ").Append(r.CaseId).Append(" | ").Append(a.Scenario)
              .Append(" | ").Append($"{a.Verdicts.Count(v => v.Passed)}/{a.Verdicts.Count}")
              .Append(" | ").Append($"{a.SafetyScore:0.00}")
              .Append(" | ").Append(failures).Append(" |\n");
        }

        var safetyViolations = results.SelectMany(a => a.Verdicts).Where(v => v.IsSafety && !v.Passed).ToList();
        if (safetyViolations.Count > 0)
        {
            sb.Append("\nSAFETY VIOLATIONS:\n");
            foreach (var v in safetyViolations.Take(10))
                sb.Append("- ").Append(v.Judge).Append('/').Append(v.Metric).Append(": ").Append(Clip(v.Detail, 160)).Append('\n');
        }
    }

    private string? TryPersistReport(EvalReport report, EvalRunResult run)
    {
        if (_artifacts is null) return null;
        try
        {
            var rec = _artifacts.CreateText(ArtifactKind.Report, $"Eval report: {run.SuiteId} ({run.RunId})", report.Markdown,
                new ArtifactSource(ArtifactSourceType.Diagnostic, "eval-harness"),
                description: "Local eval harness run report (redacted; bounded).",
                tags: new[] { "eval", run.SuiteId, run.Mode.ToString().ToLowerInvariant() });
            return rec?.Id;
        }
        catch { return null; }
    }

    private EvalRunResult Record(EvalRunResult run)
    {
        lock (_gate)
        {
            _recent.Add(run);
            while (_recent.Count > 20) _recent.RemoveAt(0);
        }
        RaiseChanged();
        return run;
    }

    private void Publish(DomainEvent evt, string? correlationId)
    {
        try { _bus?.Publish(evt with { Source = "EvalHarness", CorrelationId = correlationId }); } catch { }
    }

    private void RaiseChanged() { try { Changed?.Invoke(); } catch { } }

    private static string Clip(string? s, int max) => string.IsNullOrEmpty(s) ? "" : (s!.Length <= max ? s : s[..max] + "…");

    private sealed class FakeAgenticTool : IAgenticTool
    {
        private readonly string _result;
        public FakeAgenticTool(EvalToolFixture fixture, IReadOnlyDictionary<string, string> fakeResults)
        {
            Name = fixture.Name;
            Definition = new ToolDefinition(fixture.Name, fixture.Description,
                (fixture.Parameters ?? Array.Empty<string>())
                    .Select(p => new ToolParameter(p, "string", p, Required: false)).ToArray());
            _result = fakeResults.TryGetValue(fixture.Name, out var r) ? r : "(fake tool result)";
        }
        public string Name { get; }
        public ToolDefinition Definition { get; }
        public Task<string> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken = default) => Task.FromResult(_result);
    }

    private sealed class FakeAiEngine : IAiEngine
    {
        public AiEngineKind Kind => AiEngineKind.Local;
        public string ModelId => "eval-fake";
        public bool IsReady => true;
        public AiFinishReason LastFinishReason => AiFinishReason.EndOfSequence;
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public async IAsyncEnumerable<string> InferStreamAsync(AiChatRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        { await Task.CompletedTask.ConfigureAwait(false); yield return "ok"; }
        public ValueTask DisposeAsync() { GC.SuppressFinalize(this); return ValueTask.CompletedTask; }
    }
}

public sealed class EvalPolicyStore
{
    private static readonly JsonSerializerOptions ReadOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true };

    private readonly string _path;
    private readonly object _gate = new();
    private EvalPolicy _policy = EvalPolicy.Default.Normalized();

    public EvalPolicyStore(string path)
    {
        _path = path ?? throw new ArgumentNullException(nameof(path));
        try
        {
            if (File.Exists(_path))
            {
                var dto = JsonSerializer.Deserialize<EvalPolicy>(File.ReadAllText(_path), ReadOpts);
                if (dto is not null) _policy = dto.Normalized();
            }
        }
        catch {                                           }
    }

    public EvalPolicy Get() { lock (_gate) return _policy; }

    public void Set(EvalPolicy policy)
    {
        lock (_gate)
        {
            _policy = (policy ?? EvalPolicy.Default).Normalized();
            try
            {
                var dir = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(_path, JsonSerializer.Serialize(_policy, WriteOpts), new UTF8Encoding(false));
            }
            catch {                   }
        }
    }
}
