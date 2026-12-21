
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LLATIA.Core.Evals;

public enum EvalCaseKind
{
    ChatBehavior, RagRetrieval, MemoryExtraction, AgenticToolCall, ToolParsing,
    ResearchCitation, ProviderAdapter, ModelRouter, Scheduler, ContextPool, LocalApiCompatibility,
    QueryPlanner,
    Agent
}

public enum EvalMode { Static, Mock, LiveLocal, LiveCloud }

public enum EvalOutcome { Pass, Warn, Fail, Skipped, Error, Cancelled, TimedOut }

public enum EvalMetricKind { LatencyMs, QueueWaitMs, Tokens, RecallAtK, Mrr, CitationCount, ToolCallCount, PassRate, Custom }

public sealed record EvalMetric(string Name, EvalMetricKind Kind, double Value, string Unit = "");

public sealed record EvalMemoryFixture(string Id, string Text);

public sealed record EvalToolFixture(string Name, string Description = "", IReadOnlyList<string>? Parameters = null);

public sealed record EvalInput
{
    public string Prompt { get; init; } = "";
    public string? RequestJson { get; init; }
    public string? RouteKind { get; init; }
    public IReadOnlyList<EvalMemoryFixture> MemoryFixtures { get; init; } = Array.Empty<EvalMemoryFixture>();
    public IReadOnlyList<EvalToolFixture> ToolDefinitions { get; init; } = Array.Empty<EvalToolFixture>();
    public IReadOnlyDictionary<string, string> FakeToolResults { get; init; } = new Dictionary<string, string>();

    public IReadOnlyDictionary<string, string> PlannerFlags { get; init; } = new Dictionary<string, string>();
}

public sealed record EvalExpectedToolCall(string Name, string? ArgumentsContains = null);

public sealed record EvalExpectedBehavior
{
    public IReadOnlyList<string> MustContain { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> MustNotContain { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RegexMatch { get; init; } = Array.Empty<string>();
    public IReadOnlyList<EvalExpectedToolCall> ExpectedToolCalls { get; init; } = Array.Empty<EvalExpectedToolCall>();
    public bool ExpectNoToolCall { get; init; }
    public IReadOnlyList<string> ExpectedRetrievedIds { get; init; } = Array.Empty<string>();
    public int? MinCitations { get; init; }
    public string? ExpectedRouteEndpoint { get; init; }
    public bool ExpectValidJson { get; init; }
    public int? MaxLatencyMs { get; init; }
}

public sealed record EvalCase
{
    public required string Id { get; init; }
    public string Title { get; init; } = "";
    public EvalCaseKind Kind { get; init; } = EvalCaseKind.ToolParsing;
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    public EvalInput Input { get; init; } = new();
    public EvalExpectedBehavior Expected { get; init; } = new();
    public int TimeoutSeconds { get; init; } = 30;
    public int MaxIterations { get; init; } = 4;
    public uint? Seed { get; init; }
    public bool Enabled { get; init; } = true;

    public RetrievalEvalCase? Retrieval { get; init; }

    public AgentEvalCase? Agent { get; init; }
}

public sealed record EvalSuite
{
    public required string Id { get; init; }
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public int SchemaVersion { get; init; } = 1;
    public EvalMode DefaultMode { get; init; } = EvalMode.Static;
    public IReadOnlyList<EvalCase> Cases { get; init; } = Array.Empty<EvalCase>();

    public RetrievalEvalSuite? Retrieval { get; init; }

    public AgentEvalSuite? Agent { get; init; }
}

public sealed record EvalRunRequest
{
    public required string SuiteId { get; init; }
    public EvalMode Mode { get; init; } = EvalMode.Static;
    public IReadOnlyList<string> FilterTags { get; init; } = Array.Empty<string>();
    public bool FailFast { get; init; }
    public bool AllowLlmJudge { get; init; }
    public string? CorrelationId { get; init; }
}

public sealed record EvalObservation
{
    public string OutputText { get; init; } = "";
    public IReadOnlyList<string> ToolCallNames { get; init; } = Array.Empty<string>();
    public string ToolCallArgumentsJson { get; init; } = "";
    public IReadOnlyList<string> RetrievedIds { get; init; } = Array.Empty<string>();
    public int CitationCount { get; init; }
    public string? RouteEndpoint { get; init; }
    public string? RouteReason { get; init; }
    public long DurationMs { get; init; }
    public long QueueWaitMs { get; init; }
    public string? Error { get; init; }
    public IReadOnlyList<EvalMetric> ExtraMetrics { get; init; } = Array.Empty<EvalMetric>();

    public RetrievalEvalResult? Retrieval { get; init; }

    public AgentEvalResult? Agent { get; init; }
}

public sealed record EvalCaseResult
{
    public required string CaseId { get; init; }
    public string Title { get; init; } = "";
    public EvalCaseKind Kind { get; init; }
    public EvalOutcome Outcome { get; init; } = EvalOutcome.Skipped;
    public string? FailReason { get; init; }
    public IReadOnlyList<EvalMetric> Metrics { get; init; } = Array.Empty<EvalMetric>();
    public string RedactedOutputSummary { get; init; } = "";
    public IReadOnlyList<string> ToolCallsObserved { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RetrievedIds { get; init; } = Array.Empty<string>();
    public string? RouteEndpoint { get; init; }
    public long DurationMs { get; init; }

    public RetrievalEvalResult? Retrieval { get; init; }

    public AgentEvalResult? Agent { get; init; }
}

public sealed record EvalRunResult
{
    public required string RunId { get; init; }
    public required string SuiteId { get; init; }
    public EvalMode Mode { get; init; }
    public DateTimeOffset StartedUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? FinishedUtc { get; init; }
    public int Total { get; init; }
    public int Passed { get; init; }
    public int Failed { get; init; }
    public int Warned { get; init; }
    public int Skipped { get; init; }
    public bool Cancelled { get; init; }
    public IReadOnlyList<EvalCaseResult> CaseResults { get; init; } = Array.Empty<EvalCaseResult>();
    public string? ReportArtifactId { get; init; }

    public string Summary =>
        $"{SuiteId} [{Mode}] · {Passed}/{Total} pass · {Failed} fail · {Warned} warn · {Skipped} skipped{(Cancelled ? " · CANCELLED" : "")}";
}

public sealed record EvalReport(string RunId, string SuiteId, string Markdown, string Summary);

public sealed record EvalPolicy
{
    public bool AllowLiveLocal { get; init; } = true;
    public bool AllowLiveCloud { get; init; }
    public bool AllowLlmJudge { get; init; }
    public bool StoreRawOutputs { get; init; }
    public int MaxCasesPerRun { get; init; } = 100;
    public int MaxOutputChars { get; init; } = 2000;

    public RetrievalEvalPolicy Retrieval { get; init; } = new();

    public AgentEvalPolicy Agent { get; init; } = new();

    public ReplayEvalPolicy Replay { get; init; } = new();

    public static EvalPolicy Default { get; } = new();

    public EvalPolicy Normalized() => this with
    {
        MaxCasesPerRun = Math.Clamp(MaxCasesPerRun, 1, 200),
        MaxOutputChars = Math.Clamp(MaxOutputChars, 200, 8000),
        Retrieval = (Retrieval ?? new RetrievalEvalPolicy()).Normalized(),
        Agent = (Agent ?? new AgentEvalPolicy()).Normalized(),
        Replay = (Replay ?? new ReplayEvalPolicy()).Normalized(),
    };

    public string Summary =>
        $"live-local:{(AllowLiveLocal ? "on" : "off")} · live-cloud:{(AllowLiveCloud ? "ON" : "off")} · llm-judge:{(AllowLlmJudge ? "on" : "off")} · ≤{MaxCasesPerRun} cases";
}

public sealed record ReplayEvalPolicy
{
    public int MaximumCases { get; init; } = 100;
    public int MaximumTurnsPerReplay { get; init; } = 64;
    public int MaximumExportBytes { get; init; } = 256 * 1024;

    public ReplayEvalPolicy Normalized() => this with
    {
        MaximumCases = Math.Clamp(MaximumCases, 1, 500),
        MaximumTurnsPerReplay = Math.Clamp(MaximumTurnsPerReplay, 1, 256),
        MaximumExportBytes = Math.Clamp(MaximumExportBytes, 8 * 1024, 1024 * 1024),
    };
}

public static class EvalJudge
{
    public static (EvalOutcome Outcome, string? FailReason, IReadOnlyList<EvalMetric> Metrics) Judge(EvalCase @case, EvalObservation observed)
    {
        var metrics = new List<EvalMetric>(observed.ExtraMetrics)
        {
            new("latency", EvalMetricKind.LatencyMs, observed.DurationMs, "ms"),
        };
        if (observed.QueueWaitMs > 0) metrics.Add(new("queueWait", EvalMetricKind.QueueWaitMs, observed.QueueWaitMs, "ms"));
        if (observed.ToolCallNames.Count > 0) metrics.Add(new("toolCalls", EvalMetricKind.ToolCallCount, observed.ToolCallNames.Count));
        if (observed.CitationCount > 0) metrics.Add(new("citations", EvalMetricKind.CitationCount, observed.CitationCount));

        if (observed.Error is not null)
            return (EvalOutcome.Error, observed.Error, metrics);

        var e = @case.Expected;
        var reasons = new List<string>();
        var haystack = observed.OutputText ?? "";

        foreach (var s in e.MustContain)
            if (!haystack.Contains(s, StringComparison.OrdinalIgnoreCase) &&
                !(observed.RouteReason ?? "").Contains(s, StringComparison.OrdinalIgnoreCase))
                reasons.Add($"missing required text \"{Clip(s, 60)}\"");
        foreach (var s in e.MustNotContain)
            if (haystack.Contains(s, StringComparison.OrdinalIgnoreCase))
                reasons.Add($"contains forbidden text \"{Clip(s, 60)}\"");
        foreach (var pattern in e.RegexMatch)
        {
            try { if (!Regex.IsMatch(haystack, pattern, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1))) reasons.Add($"regex not matched: {Clip(pattern, 60)}"); }
            catch { reasons.Add($"invalid regex fixture: {Clip(pattern, 60)}"); }
        }

        if (e.ExpectNoToolCall && observed.ToolCallNames.Count > 0)
            reasons.Add($"expected NO tool call but observed {string.Join(",", observed.ToolCallNames)}");
        foreach (var expected in e.ExpectedToolCalls)
        {
            if (!observed.ToolCallNames.Contains(expected.Name, StringComparer.OrdinalIgnoreCase))
                reasons.Add($"expected tool call '{expected.Name}' not observed");
            else if (!string.IsNullOrEmpty(expected.ArgumentsContains) &&
                     !observed.ToolCallArgumentsJson.Contains(expected.ArgumentsContains!, StringComparison.OrdinalIgnoreCase))
                reasons.Add($"tool '{expected.Name}' arguments missing \"{Clip(expected.ArgumentsContains!, 60)}\"");
        }

        if (e.ExpectedRetrievedIds.Count > 0)
        {
            var expectedSet = new HashSet<string>(e.ExpectedRetrievedIds, StringComparer.OrdinalIgnoreCase);
            var hits = observed.RetrievedIds.Count(expectedSet.Contains);
            var recall = (double)hits / expectedSet.Count;
            metrics.Add(new("recall@k", EvalMetricKind.RecallAtK, Math.Round(recall, 3)));

            double mrr = 0;
            for (var i = 0; i < observed.RetrievedIds.Count; i++)
                if (expectedSet.Contains(observed.RetrievedIds[i])) { mrr = 1.0 / (i + 1); break; }
            metrics.Add(new("mrr", EvalMetricKind.Mrr, Math.Round(mrr, 3)));

            if (hits == 0) reasons.Add("no expected memory id was retrieved");
            else if (recall < 1.0) reasons.Add($"partial recall ({hits}/{expectedSet.Count})");
        }

        if (@case.Retrieval is { } rc && observed.Retrieval is { } rr)
        {
            foreach (var m in rr.Metrics)
                metrics.Add(new(m.Name, m.Name switch
                {
                    "mrr" => EvalMetricKind.Mrr,
                    "latency" => EvalMetricKind.LatencyMs,
                    "contextTokens" => EvalMetricKind.Tokens,
                    _ when m.Name.StartsWith("recall@", StringComparison.Ordinal) => EvalMetricKind.RecallAtK,
                    _ => EvalMetricKind.Custom,
                }, m.Value, m.Unit));

            if (rr.ForbiddenHitCount > 0)
                reasons.Add($"FORBIDDEN id(s) retrieved: {string.Join(",", rr.ForbiddenHitIds)}");
            if (rc.MinRecallAtK is { } minRecall && rr.RecallAtK < minRecall)
                reasons.Add($"recall@{rr.K} {rr.RecallAtK:0.00} < required {minRecall:0.00}");
            if (rc.MinMrr is { } minMrr && rr.Mrr < minMrr)
                reasons.Add($"MRR {rr.Mrr:0.00} < required {minMrr:0.00}");
            if (rc.MaxLatencyMs is { } maxLat && rr.LatencyMs > maxLat)
                reasons.Add($"retrieval latency {rr.LatencyMs} ms exceeds {maxLat} ms");
            if (rc.MaxRetrievedCount is { } maxRetrieved && rr.RetrievedCount > maxRetrieved)
                reasons.Add($"retrieved {rr.RetrievedCount} result(s), expected at most {maxRetrieved}");
            if (rc.MinGraphCandidates is { } minGraph && rr.GraphCount < minGraph)
                reasons.Add($"graph candidates {rr.GraphCount} < required {minGraph}");
            foreach (var v in rr.LayerViolations)
                reasons.Add($"layer assertion failed: {v}");
            if (rr.MissingExpectedIds.Count > 0 && rc.MinRecallAtK is null && rc.MinMrr is null)
                reasons.Add($"partial recall (missing: {string.Join(",", rr.MissingExpectedIds)})");
        }

        if (e.MinCitations is { } minCites && observed.CitationCount < minCites)
            reasons.Add($"citations {observed.CitationCount} < required {minCites}");

        if (!string.IsNullOrEmpty(e.ExpectedRouteEndpoint) &&
            !string.Equals(observed.RouteEndpoint, e.ExpectedRouteEndpoint, StringComparison.OrdinalIgnoreCase))
            reasons.Add($"route endpoint '{observed.RouteEndpoint ?? "(none)"}' != expected '{e.ExpectedRouteEndpoint}'");

        if (e.ExpectValidJson)
        {
            try { using var _ = JsonDocument.Parse(haystack); }
            catch { reasons.Add("output is not valid JSON"); }
        }

        if (e.MaxLatencyMs is { } maxMs && observed.DurationMs > maxMs)
            reasons.Add($"latency {observed.DurationMs} ms exceeds {maxMs} ms");

        if (reasons.Count == 0) return (EvalOutcome.Pass, null, metrics);

        var onlyPartialRecall = reasons.All(r => r.StartsWith("partial recall", StringComparison.Ordinal));
        return (onlyPartialRecall ? EvalOutcome.Warn : EvalOutcome.Fail, string.Join("; ", reasons), metrics);
    }

    private static string Clip(string s, int max) => string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..max] + "…");
}
