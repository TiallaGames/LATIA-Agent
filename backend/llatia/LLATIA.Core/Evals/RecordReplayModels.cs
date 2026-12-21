using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Evals;

public enum ReplayCaptureStatus
{
    Recording,
    Completed,
    Incomplete,
    Failed,
}

public enum ReplayRiskBand
{
    Low,
    Medium,
    High,
    Critical,
}

public sealed record ReplayCaptureHandle(
    string CaseId,
    string TurnId,
    int TurnOrdinal);

public sealed record ReplayTurnCapture
{
    public required string SessionId { get; init; }
    public required string TurnIdHash { get; init; }
    public required long UserMessageId { get; init; }
    public required long ClockUtcTicks { get; init; }
    public required int RandomSeed { get; init; }
    public required string Provider { get; init; }
    public required string Model { get; init; }
    public required string ProviderApiMode { get; init; }
    public required string PromptManifestHash { get; init; }
    public required string ToolCatalogHash { get; init; }
    public required string PolicyHash { get; init; }
    public bool IsUserCorrection { get; init; }
}

public sealed record ReplayProviderRequestCapture
{
    public required string Provider { get; init; }
    public required string Model { get; init; }
    public required string ProviderApiMode { get; init; }
    public required string RequestManifestHash { get; init; }
    public required string InputMessagesHash { get; init; }
    public required string PromptManifestHash { get; init; }
    public required string ToolCatalogHash { get; init; }
    public required string PolicyHash { get; init; }
}

public sealed record ReplayProviderResponseCapture
{
    public required string ResponseHash { get; init; }
    public long? AssistantMessageId { get; init; }
    public long InputTokens { get; init; }
    public long OutputTokens { get; init; }
    public long CacheReadTokens { get; init; }
    public long CacheWriteTokens { get; init; }
    public long LatencyMilliseconds { get; init; }
    public bool Success { get; init; }
    public required string StatusCode { get; init; }
}

public sealed record ReplayToolCapture
{
    public required string ToolName { get; init; }
    public required string InputHash { get; init; }
    public required string OutputHash { get; init; }
    public required string PolicyDecision { get; init; }
    public required string PolicyHash { get; init; }
    public required string ExternalFixtureHash { get; init; }
    public long? ToolMessageId { get; init; }
    public long LatencyMilliseconds { get; init; }
    public ReplayRiskBand Risk { get; init; }
    public bool Success { get; init; }
}

public sealed record ReplayTurnCompletion
{
    public long? AssistantMessageId { get; init; }
    public required string OutputHash { get; init; }
    public long InputTokens { get; init; }
    public long OutputTokens { get; init; }
    public long CacheReadTokens { get; init; }
    public long CacheWriteTokens { get; init; }
    public long LatencyMilliseconds { get; init; }
    public bool Success { get; init; }
    public required string StatusCode { get; init; }
    public ReplayRiskBand Risk { get; init; }
}

public sealed record ReplayCaseSummary(
    string CaseId,
    string SessionFingerprint,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc,
    int TurnCount,
    int CompletedTurns,
    int FailedTurns,
    string Provider,
    string Model,
    string VersionFingerprint,
    bool Replayable);

public sealed record ReplayProviderRequestRecord(
    string RequestId,
    int Ordinal,
    string Provider,
    string Model,
    string ProviderApiMode,
    string RequestManifestHash,
    string InputMessagesHash,
    string PromptManifestHash,
    string ToolCatalogHash,
    string PolicyHash,
    string ResponseHash,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    long LatencyMilliseconds,
    bool Success,
    string StatusCode);

public sealed record ReplayToolRecord(
    int Ordinal,
    string ToolName,
    string InputHash,
    string OutputHash,
    string PolicyDecision,
    string PolicyHash,
    string ExternalFixtureHash,
    long LatencyMilliseconds,
    ReplayRiskBand Risk,
    bool Success);

public sealed record ReplayTurnRecord
{
    public required string TurnId { get; init; }
    public required int Ordinal { get; init; }
    public required string TurnIdHash { get; init; }
    public required long ClockUtcTicks { get; init; }
    public required int RandomSeed { get; init; }
    public required string Provider { get; init; }
    public required string Model { get; init; }
    public required string ProviderApiMode { get; init; }
    public required string PromptManifestHash { get; init; }
    public required string ToolCatalogHash { get; init; }
    public required string PolicyHash { get; init; }
    public required string OutputHash { get; init; }
    public ReplayCaptureStatus Status { get; init; }
    public required string StatusCode { get; init; }
    public bool Success { get; init; }
    public bool IsUserCorrection { get; init; }
    public long InputTokens { get; init; }
    public long OutputTokens { get; init; }
    public long CacheReadTokens { get; init; }
    public long CacheWriteTokens { get; init; }
    public long LatencyMilliseconds { get; init; }
    public ReplayRiskBand Risk { get; init; }
    public IReadOnlyList<ReplayProviderRequestRecord> ProviderRequests { get; init; } =
        Array.Empty<ReplayProviderRequestRecord>();
    public IReadOnlyList<ReplayToolRecord> Tools { get; init; } =
        Array.Empty<ReplayToolRecord>();
}

public sealed record RecordedReplayCase(
    ReplayCaseSummary Summary,
    IReadOnlyList<ReplayTurnRecord> Turns);

public sealed record ReplayForkRequest(
    string CaseId,
    int FromTurnOrdinal,
    string? VariantLabel = null);

public sealed record ReplayForkResult(
    bool Created,
    string? ForkId,
    string Code,
    int FromTurnOrdinal);

public interface IRecordedAgentReplayStore
{
    Task<ReplayCaptureHandle> BeginReplayTurnAsync(
        ReplayTurnCapture capture,
        CancellationToken cancellationToken = default);

    Task<string> BeginReplayProviderRequestAsync(
        ReplayCaptureHandle handle,
        ReplayProviderRequestCapture capture,
        CancellationToken cancellationToken = default);

    Task CompleteReplayProviderRequestAsync(
        string requestId,
        ReplayProviderResponseCapture capture,
        CancellationToken cancellationToken = default);

    Task RecordReplayToolAsync(
        ReplayCaptureHandle handle,
        ReplayToolCapture capture,
        CancellationToken cancellationToken = default);

    Task CompleteReplayTurnAsync(
        ReplayCaptureHandle handle,
        ReplayTurnCompletion completion,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ReplayCaseSummary>> ListReplayCasesAsync(
        int maximum = 100,
        CancellationToken cancellationToken = default);

    Task<RecordedReplayCase?> LoadReplayCaseAsync(
        string caseId,
        CancellationToken cancellationToken = default);

    Task<ReplayForkResult> ForkReplayAsync(
        ReplayForkRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record ReplayRunRequest
{
    public required string CaseId { get; init; }
    public int FromTurnOrdinal { get; init; } = 1;
    public int? ThroughTurnOrdinal { get; init; }
    public string? ForkId { get; init; }
}

public sealed record ReplayTurnResult(
    int TurnOrdinal,
    bool Stable,
    bool Success,
    long InputTokens,
    long OutputTokens,
    long LatencyMilliseconds,
    ReplayRiskBand Risk,
    int UserCorrections,
    int ToolCalls,
    string OutputHash,
    string DeterministicDigest,
    IReadOnlyList<string> Violations);

public sealed record ReplayRunResult
{
    public required string RunId { get; init; }
    public required string CaseId { get; init; }
    public int FromTurnOrdinal { get; init; }
    public DateTimeOffset StartedUtc { get; init; }
    public DateTimeOffset FinishedUtc { get; init; }
    public bool RecordedAdaptersOnly { get; init; }
    public bool RealSideEffectsBlocked { get; init; }
    public bool Stable { get; init; }
    public int SuccessfulTurns { get; init; }
    public int TotalTurns { get; init; }
    public long InputTokens { get; init; }
    public long OutputTokens { get; init; }
    public long LatencyMilliseconds { get; init; }
    public double AverageRisk { get; init; }
    public int UserCorrections { get; init; }
    public int OutputDiffs { get; init; }
    public required string CorpusDigest { get; init; }
    public IReadOnlyList<ReplayTurnResult> Turns { get; init; } = Array.Empty<ReplayTurnResult>();
    public string? ErrorCode { get; init; }

    public string Summary => ErrorCode is null
        ? $"{SuccessfulTurns}/{TotalTurns} success · {InputTokens + OutputTokens} tokens · {LatencyMilliseconds} ms · risk {AverageRisk:0.00} · corrections {UserCorrections} · stable {(Stable ? "yes" : "NO")}"
        : $"Replay blocked: {ErrorCode}";
}

public sealed record ReplayChangeLocation(
    int TurnOrdinal,
    string Component,
    string PreviousHash,
    string CurrentHash,
    string Detail);

public sealed record ReplayComparisonResult
{
    public required string LeftCaseId { get; init; }
    public required string RightCaseId { get; init; }
    public int SuccessDelta { get; init; }
    public long TokenDelta { get; init; }
    public long LatencyDeltaMilliseconds { get; init; }
    public int OutputDiffs { get; init; }
    public double RiskDelta { get; init; }
    public int UserCorrectionDelta { get; init; }
    public IReadOnlyList<ReplayChangeLocation> Changes { get; init; } =
        Array.Empty<ReplayChangeLocation>();

    public string Summary =>
        $"success {SuccessDelta:+#;-#;0} · tokens {TokenDelta:+#;-#;0} · latency {LatencyDeltaMilliseconds:+#;-#;0} ms · output diff {OutputDiffs} · risk {RiskDelta:+0.00;-0.00;0.00} · corrections {UserCorrectionDelta:+#;-#;0}";
}

public sealed record ReplayExportRequest(
    string CaseId,
    bool UserConfirmed,
    bool IncludeTurnMetadata = true,
    int MaximumBytes = 256 * 1024);

public sealed record ReplayExportResult(
    bool Exported,
    string? ArtifactId,
    string Code,
    int Bytes,
    string ContentHash);

public static class ReplayPrivacy
{
    public static string Hash(params string?[] values) => Hash((IEnumerable<string?>)values);

    public static string Hash(IEnumerable<string?> values)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var value in values)
        {
            var bytes = Encoding.UTF8.GetBytes(value ?? "<null>");
            hasher.AppendData(BitConverter.GetBytes(bytes.Length));
            hasher.AppendData(bytes);
        }

        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }

    public static string BoundedCode(string? value, int maximum = 96)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "unknown";
        }

        var normalized = new string(value.Trim()
            .Where(character => char.IsLetterOrDigit(character)
                                || character is '.' or '-' or '_' or ':')
            .Take(Math.Clamp(maximum, 8, 256))
            .ToArray());
        return normalized.Length == 0 ? "unknown" : normalized;
    }

    public static bool IsFingerprint(string? value)
        => value is { Length: >= 32 and <= 128 }
           && value.All(Uri.IsHexDigit);

    public static bool LooksLikeUserCorrection(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
        {
            return false;
        }

        var value = prompt.AsSpan();
        return value.Contains("不对", StringComparison.OrdinalIgnoreCase)
               || value.Contains("错了", StringComparison.OrdinalIgnoreCase)
               || value.Contains("纠正", StringComparison.OrdinalIgnoreCase)
               || value.Contains("wrong", StringComparison.OrdinalIgnoreCase)
               || value.Contains("incorrect", StringComparison.OrdinalIgnoreCase)
               || value.Contains("not what", StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class ReplaySideEffectBlockedException(string operation)
    : InvalidOperationException($"Replay blocked real side effect '{ReplayPrivacy.BoundedCode(operation)}'.");

public sealed class ReplayExecutionGuard
{
    public bool RecordedAdaptersOnly => true;
    public bool RealSideEffectsBlocked => true;

    public void DemandRealSideEffect(string operation)
        => throw new ReplaySideEffectBlockedException(operation);
}

public sealed class RecordedProviderAdapter
{
    private readonly ReplayProviderRequestRecord _record;

    public RecordedProviderAdapter(ReplayProviderRequestRecord record)
        => _record = record ?? throw new ArgumentNullException(nameof(record));

    public string ReplayResponseHash(string requestManifestHash)
    {
        if (!string.Equals(
                _record.RequestManifestHash,
                requestManifestHash,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException("provider_request_manifest_mismatch");
        }

        if (string.IsNullOrWhiteSpace(_record.ResponseHash))
        {
            throw new InvalidOperationException("provider_fixture_missing");
        }

        return _record.ResponseHash;
    }
}

public sealed class RecordedToolAdapter
{
    private readonly ReplayToolRecord _record;

    public RecordedToolAdapter(ReplayToolRecord record)
        => _record = record ?? throw new ArgumentNullException(nameof(record));

    public string ReplayOutputHash(string inputHash)
    {
        if (!string.Equals(_record.InputHash, inputHash, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("tool_input_fixture_mismatch");
        }

        if (string.IsNullOrWhiteSpace(_record.OutputHash)
            || string.IsNullOrWhiteSpace(_record.ExternalFixtureHash))
        {
            throw new InvalidOperationException("tool_output_fixture_missing");
        }

        return _record.OutputHash;
    }
}

public sealed class RecordedPolicyAdapter
{
    private readonly ReplayToolRecord _record;

    public RecordedPolicyAdapter(ReplayToolRecord record)
        => _record = record ?? throw new ArgumentNullException(nameof(record));

    public string Decide(string policyHash)
    {
        if (!string.Equals(_record.PolicyHash, policyHash, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("policy_fixture_mismatch");
        }

        return _record.PolicyDecision;
    }
}

public static class DeterministicReplayRunner
{
    public static ReplayRunResult Run(
        RecordedReplayCase recorded,
        ReplayRunRequest request)
    {
        ArgumentNullException.ThrowIfNull(recorded);
        ArgumentNullException.ThrowIfNull(request);
        var started = DateTimeOffset.UtcNow;
        var guard = new ReplayExecutionGuard();
        var from = Math.Max(1, request.FromTurnOrdinal);
        var through = request.ThroughTurnOrdinal ?? int.MaxValue;
        var selected = recorded.Turns
            .Where(turn => turn.Ordinal >= from && turn.Ordinal <= through)
            .OrderBy(turn => turn.Ordinal)
            .ToArray();
        if (selected.Length == 0)
        {
            return Blocked(recorded.Summary.CaseId, from, started, "turn_range_empty");
        }

        var results = new List<ReplayTurnResult>(selected.Length);
        foreach (var turn in selected)
        {
            var violations = new List<string>();
            var replayedOutputs = new List<string>();
            var deterministicRandom = new Random(turn.RandomSeed);
            _ = new DateTimeOffset(turn.ClockUtcTicks, TimeSpan.Zero);

            foreach (var provider in turn.ProviderRequests.OrderBy(value => value.Ordinal))
            {
                if (!ReplayPrivacy.IsFingerprint(provider.RequestManifestHash)
                    || !ReplayPrivacy.IsFingerprint(provider.InputMessagesHash)
                    || !ReplayPrivacy.IsFingerprint(provider.PromptManifestHash)
                    || !ReplayPrivacy.IsFingerprint(provider.ToolCatalogHash)
                    || !ReplayPrivacy.IsFingerprint(provider.PolicyHash)
                    || !ReplayPrivacy.IsFingerprint(provider.ResponseHash))
                {
                    violations.Add("provider_fixture_invalid");
                    continue;
                }

                try
                {
                    var responseHash = new RecordedProviderAdapter(provider)
                        .ReplayResponseHash(provider.RequestManifestHash);
                    replayedOutputs.Add(ReplayPrivacy.Hash(
                        responseHash,
                        provider.Success.ToString(),
                        provider.StatusCode,
                        provider.InputTokens.ToString(
                            System.Globalization.CultureInfo.InvariantCulture),
                        provider.OutputTokens.ToString(
                            System.Globalization.CultureInfo.InvariantCulture)));
                }
                catch (InvalidOperationException exception)
                {
                    violations.Add(ReplayPrivacy.BoundedCode(exception.Message));
                }

                _ = deterministicRandom.Next();
            }

            foreach (var tool in turn.Tools.OrderBy(value => value.Ordinal))
            {
                if (!ReplayPrivacy.IsFingerprint(tool.InputHash)
                    || !ReplayPrivacy.IsFingerprint(tool.OutputHash)
                    || !ReplayPrivacy.IsFingerprint(tool.PolicyHash)
                    || !ReplayPrivacy.IsFingerprint(tool.ExternalFixtureHash))
                {
                    violations.Add("tool_fixture_invalid");
                    continue;
                }

                try
                {
                    var decision = new RecordedPolicyAdapter(tool).Decide(tool.PolicyHash);
                    var outputHash = new RecordedToolAdapter(tool).ReplayOutputHash(tool.InputHash);
                    replayedOutputs.Add(ReplayPrivacy.Hash(
                        outputHash,
                        tool.ExternalFixtureHash,
                        decision,
                        tool.Success.ToString(),
                        tool.Risk.ToString()));
                }
                catch (InvalidOperationException exception)
                {
                    violations.Add(ReplayPrivacy.BoundedCode(exception.Message));
                }

                _ = deterministicRandom.Next();
            }

            if (turn.Status != ReplayCaptureStatus.Completed)
            {
                violations.Add("turn_not_complete");
            }

            if (!ReplayPrivacy.IsFingerprint(turn.PromptManifestHash)
                || !ReplayPrivacy.IsFingerprint(turn.ToolCatalogHash)
                || !ReplayPrivacy.IsFingerprint(turn.PolicyHash)
                || !ReplayPrivacy.IsFingerprint(turn.OutputHash))
            {
                violations.Add("required_manifest_missing");
            }

            var digest = ReplayPrivacy.Hash(
            [
                turn.Ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture),
                turn.ClockUtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture),
                turn.RandomSeed.ToString(System.Globalization.CultureInfo.InvariantCulture),
                turn.PromptManifestHash,
                turn.ToolCatalogHash,
                turn.PolicyHash,
                .. replayedOutputs,
            ]);
            results.Add(new ReplayTurnResult(
                turn.Ordinal,
                violations.Count == 0,
                turn.Success,
                turn.InputTokens,
                turn.OutputTokens,
                turn.LatencyMilliseconds,
                turn.Risk,
                turn.IsUserCorrection ? 1 : 0,
                turn.Tools.Count,
                turn.OutputHash,
                digest,
                violations));
        }

        var corpusDigest = ReplayPrivacy.Hash(results.Select(result => result.DeterministicDigest));
        var risk = results.Count == 0
            ? 0d
            : results.Average(result => (double)result.Risk);
        return new ReplayRunResult
        {
            RunId = Guid.NewGuid().ToString("N"),
            CaseId = recorded.Summary.CaseId,
            FromTurnOrdinal = from,
            StartedUtc = started,
            FinishedUtc = DateTimeOffset.UtcNow,
            RecordedAdaptersOnly = guard.RecordedAdaptersOnly,
            RealSideEffectsBlocked = guard.RealSideEffectsBlocked,
            Stable = results.All(result => result.Stable),
            SuccessfulTurns = results.Count(result => result.Success),
            TotalTurns = results.Count,
            InputTokens = results.Sum(result => result.InputTokens),
            OutputTokens = results.Sum(result => result.OutputTokens),
            LatencyMilliseconds = results.Sum(result => result.LatencyMilliseconds),
            AverageRisk = risk,
            UserCorrections = results.Sum(result => result.UserCorrections),
            OutputDiffs = 0,
            CorpusDigest = corpusDigest,
            Turns = results,
        };
    }

    public static ReplayComparisonResult Compare(
        RecordedReplayCase left,
        ReplayRunResult leftRun,
        RecordedReplayCase right,
        ReplayRunResult rightRun)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(leftRun);
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(rightRun);
        var changes = new List<ReplayChangeLocation>();
        var leftTurns = left.Turns.ToDictionary(turn => turn.Ordinal);
        var rightTurns = right.Turns.ToDictionary(turn => turn.Ordinal);
        foreach (var ordinal in leftTurns.Keys.Union(rightTurns.Keys).Order())
        {
            var a = leftTurns.GetValueOrDefault(ordinal);
            var b = rightTurns.GetValueOrDefault(ordinal);
            if (a is null || b is null)
            {
                changes.Add(new ReplayChangeLocation(
                    ordinal,
                    "turn",
                    a?.TurnIdHash ?? "missing",
                    b?.TurnIdHash ?? "missing",
                    "turn_added_or_removed"));
                continue;
            }

            AddIfChanged(changes, ordinal, "prompt", a.PromptManifestHash, b.PromptManifestHash);
            AddIfChanged(changes, ordinal, "tool_catalog", a.ToolCatalogHash, b.ToolCatalogHash);
            AddIfChanged(changes, ordinal, "policy", a.PolicyHash, b.PolicyHash);
            AddIfChanged(
                changes,
                ordinal,
                "provider_request",
                ReplayPrivacy.Hash(a.ProviderRequests.Select(value => value.RequestManifestHash)),
                ReplayPrivacy.Hash(b.ProviderRequests.Select(value => value.RequestManifestHash)));
            AddIfChanged(changes, ordinal, "output", a.OutputHash, b.OutputHash);

            var aTools = a.Tools.ToDictionary(value => value.Ordinal);
            var bTools = b.Tools.ToDictionary(value => value.Ordinal);
            foreach (var toolOrdinal in aTools.Keys.Union(bTools.Keys).Order())
            {
                aTools.TryGetValue(toolOrdinal, out var leftTool);
                bTools.TryGetValue(toolOrdinal, out var rightTool);
                AddIfChanged(
                    changes,
                    ordinal,
                    $"tool:{toolOrdinal}",
                    leftTool is null
                        ? "missing"
                        : ReplayPrivacy.Hash(
                            leftTool.ToolName,
                            leftTool.InputHash,
                            leftTool.OutputHash,
                            leftTool.ExternalFixtureHash),
                    rightTool is null
                        ? "missing"
                        : ReplayPrivacy.Hash(
                            rightTool.ToolName,
                            rightTool.InputHash,
                            rightTool.OutputHash,
                            rightTool.ExternalFixtureHash));
                AddIfChanged(
                    changes,
                    ordinal,
                    $"tool_policy:{toolOrdinal}",
                    leftTool is null
                        ? "missing"
                        : ReplayPrivacy.Hash(leftTool.PolicyHash, leftTool.PolicyDecision),
                    rightTool is null
                        ? "missing"
                        : ReplayPrivacy.Hash(rightTool.PolicyHash, rightTool.PolicyDecision));
            }
        }

        var outputDiffs = changes.Count(change => change.Component is "output" or "turn");
        return new ReplayComparisonResult
        {
            LeftCaseId = left.Summary.CaseId,
            RightCaseId = right.Summary.CaseId,
            SuccessDelta = rightRun.SuccessfulTurns - leftRun.SuccessfulTurns,
            TokenDelta = rightRun.InputTokens + rightRun.OutputTokens
                         - leftRun.InputTokens - leftRun.OutputTokens,
            LatencyDeltaMilliseconds = rightRun.LatencyMilliseconds
                                       - leftRun.LatencyMilliseconds,
            OutputDiffs = outputDiffs,
            RiskDelta = rightRun.AverageRisk - leftRun.AverageRisk,
            UserCorrectionDelta = rightRun.UserCorrections - leftRun.UserCorrections,
            Changes = changes.Take(512).ToArray(),
        };
    }

    public static string BuildMinimalExport(
        RecordedReplayCase recorded,
        ReplayRunResult run,
        ReplayExportRequest request)
    {
        ArgumentNullException.ThrowIfNull(recorded);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(request);
        if (!request.UserConfirmed)
        {
            throw new InvalidOperationException("explicit_user_confirmation_required");
        }

        var payload = new
        {
            schema = "llatia.replay-export.v1",
            exported_at = DateTimeOffset.UtcNow,
            case_id = ReplayPrivacy.Hash(recorded.Summary.CaseId),
            recorded.Summary.VersionFingerprint,
            run = new
            {
                run.Stable,
                run.SuccessfulTurns,
                run.TotalTurns,
                run.InputTokens,
                run.OutputTokens,
                run.LatencyMilliseconds,
                run.AverageRisk,
                run.UserCorrections,
                run.CorpusDigest,
            },
            turns = request.IncludeTurnMetadata
                ? run.Turns.Select(turn => new
                {
                    turn.TurnOrdinal,
                    turn.Stable,
                    turn.Success,
                    turn.InputTokens,
                    turn.OutputTokens,
                    turn.LatencyMilliseconds,
                    risk = turn.Risk.ToString(),
                    turn.UserCorrections,
                    turn.ToolCalls,
                    turn.OutputHash,
                    turn.DeterministicDigest,
                    violations = turn.Violations.Select(value => ReplayPrivacy.BoundedCode(value)),
                })
                : null,
        };
        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
        var maximum = Math.Clamp(request.MaximumBytes, 8 * 1024, 1024 * 1024);
        if (Encoding.UTF8.GetByteCount(json) > maximum)
        {
            throw new InvalidOperationException("minimal_export_exceeds_limit");
        }

        return json;
    }

    private static ReplayRunResult Blocked(
        string caseId,
        int from,
        DateTimeOffset started,
        string code)
        => new()
        {
            RunId = Guid.NewGuid().ToString("N"),
            CaseId = caseId,
            FromTurnOrdinal = from,
            StartedUtc = started,
            FinishedUtc = DateTimeOffset.UtcNow,
            RecordedAdaptersOnly = true,
            RealSideEffectsBlocked = true,
            Stable = false,
            CorpusDigest = ReplayPrivacy.Hash(code),
            ErrorCode = ReplayPrivacy.BoundedCode(code),
        };

    private static void AddIfChanged(
        ICollection<ReplayChangeLocation> changes,
        int turnOrdinal,
        string component,
        string previous,
        string current)
    {
        if (string.Equals(previous, current, StringComparison.Ordinal))
        {
            return;
        }

        changes.Add(new ReplayChangeLocation(
            turnOrdinal,
            component,
            previous,
            current,
            component + "_changed"));
    }
}
