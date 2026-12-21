
using System.Collections;
using System.Text.Json.Nodes;
using LLATIA.Agent.Config;
using LLATIA.Agent.Memory;
using LLATIA.Agent.Providers;
using LLATIA.Agent.State;
using LLATIA.Agent.SystemPrompt;

namespace LLATIA.Agent.Context;

public enum ContextCompressionMode
{
    Auto,

    Local,
}

public enum ContextTailMode
{
    Lean,

    Legacy,
}

public sealed record ContextOptions
{
    public const double DefaultThresholdPercent = 0.50;
    public const double SmallContextThresholdFloor = 0.75;
    public const int SmallContextWindowLimit = 512_000;
    public const int MinimumContextLength = 64_000;
    public const int MinimumCompressionModelContextLength = 16_384;
    public const double MinimumWindowTriggerRatio = 0.85;
    public const int DefaultCodexResponsesCompactThreshold = 200_000;
    public const int NativeCompactionSafetyMargin = 8_192;

    public static IReadOnlyList<string> DefaultCodexResponsesNativeCompactionModels { get; }
        = Array.AsReadOnly(["gpt-5.6*", "gpt-5.3-codex*"]);

    public bool Enabled { get; init; } = true;

    public ContextCompressionMode CompressionMode { get; init; }
        = ContextCompressionMode.Auto;

    public bool CheckpointRequired { get; init; }

    public int CodexResponsesCompactThreshold { get; init; }
        = DefaultCodexResponsesCompactThreshold;

    public IReadOnlyList<string> CodexResponsesNativeCompactionModels { get; init; }
        = DefaultCodexResponsesNativeCompactionModels;

    public int ContextLength { get; init; } = ModelMetadataCatalog.DefaultFallbackContext;

    public int? MaxOutputTokens { get; init; }

    public double ThresholdPercent { get; init; } = DefaultThresholdPercent;

    public int? ThresholdTokensCap { get; init; }

    public double SummaryTargetRatio { get; init; } = 0.20;

    public ContextTailMode TailMode { get; init; } = ContextTailMode.Lean;

    public int ProtectFirstN { get; init; } = 3;

    public int ProtectLastN { get; init; } = 20;

    public bool CompressionInPlace { get; init; } = true;

    public bool CodexGpt55Autoraise { get; init; } = true;

    public int ProactivePruneTokens { get; init; }

    public int ProactivePruneMinResultCharacters { get; init; } = 8_000;

    public int ProactivePruneMinReclaimTokens { get; init; } = 4_096;

    public TimeSpan LockLease { get; init; } = TimeSpan.FromSeconds(300);

    public TimeSpan? LockRefreshInterval { get; init; }

    public TimeSpan CompressionProgressTimeout { get; init; } = TimeSpan.FromSeconds(120);

    public TimeSpan CompressionTotalCeiling { get; init; } = TimeSpan.FromSeconds(600);

    public TimeSpan CompressionFailureCooldown { get; init; } = TimeSpan.FromSeconds(300);

    public static ContextOptions FromConfiguration(
        AgentConfigSnapshot configuration,
        int contextLength = ModelMetadataCatalog.DefaultFallbackContext,
        int? maxOutputTokens = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return new ContextOptions
        {
            Enabled = ReadBool(configuration, "compression.enabled", true),
            CompressionMode = ReadCompressionMode(configuration),
            CheckpointRequired = ReadBool(
                configuration,
                "compression.checkpoint_required",
                false),
            CodexResponsesCompactThreshold = ReadInt(
                configuration,
                "compression.codex_responses_compact_threshold",
                DefaultCodexResponsesCompactThreshold),
            CodexResponsesNativeCompactionModels = ReadStringList(
                configuration,
                "compression.codex_responses_native_compaction_models",
                DefaultCodexResponsesNativeCompactionModels),
            ContextLength = ReadInt(
                configuration,
                "model_context_length",
                ReadInt(configuration, "model.context_length", contextLength)),
            MaxOutputTokens = maxOutputTokens,
            ThresholdPercent = ReadDouble(
                configuration,
                "compression.threshold",
                DefaultThresholdPercent),
            ThresholdTokensCap = ReadOptionalPositiveInt(
                configuration,
                "compression.threshold_tokens"),
            SummaryTargetRatio = Math.Clamp(
                ReadDouble(configuration, "compression.target_ratio", 0.20),
                0.10,
                0.80),
            TailMode = ReadTailMode(configuration),
            ProtectFirstN = ReadNonNegativeInt(configuration, "compression.protect_first_n", 3),
            ProtectLastN = ReadNonNegativeInt(configuration, "compression.protect_last_n", 20),
            CompressionInPlace = ReadBool(configuration, "compression.in_place", true),
            CodexGpt55Autoraise = ReadBool(
                configuration,
                "compression.codex_gpt55_autoraise",
                true),
            ProactivePruneTokens = ReadNonNegativeInt(
                configuration,
                "compression.proactive_prune_tokens",
                0),
            ProactivePruneMinResultCharacters = Math.Max(
                200,
                ReadNonNegativeInt(
                    configuration,
                    "compression.proactive_prune_min_result_chars",
                    8_000)),
            ProactivePruneMinReclaimTokens = ReadNonNegativeInt(
                configuration,
                "compression.proactive_prune_min_reclaim_tokens",
                4_096),
            CompressionProgressTimeout = TimeSpan.FromSeconds(ReadPositiveDouble(
                configuration,
                "compression.context_timeout_seconds",
                120)),
            CompressionTotalCeiling = TimeSpan.FromSeconds(ReadPositiveDouble(
                configuration,
                "compression.context_total_ceiling_seconds",
                600)),
            CompressionFailureCooldown = TimeSpan.FromSeconds(ReadPositiveDouble(
                configuration,
                "compression.failure_cooldown_seconds",
                300)),
        }.Validate();
    }

    public ContextOptions Validate()
    {
        if (ContextLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(ContextLength));
        }

        if (!Enum.IsDefined(typeof(ContextCompressionMode), CompressionMode))
        {
            throw new ArgumentOutOfRangeException(nameof(CompressionMode));
        }

        if (CodexResponsesCompactThreshold <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(CodexResponsesCompactThreshold));
        }

        if (CodexResponsesNativeCompactionModels is null
            || CodexResponsesNativeCompactionModels.Any(pattern =>
                !IsValidNativeCompactionModelPattern(pattern)))
        {
            throw new ArgumentException(
                "Native Responses compaction model patterns must be exact ids or prefix patterns ending in '*'.",
                nameof(CodexResponsesNativeCompactionModels));
        }

        if (ThresholdPercent is <= 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(ThresholdPercent));
        }

        if (ThresholdTokensCap is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(ThresholdTokensCap));
        }

        if (SummaryTargetRatio is < 0.10 or > 0.80)
        {
            throw new ArgumentOutOfRangeException(nameof(SummaryTargetRatio));
        }

        if (!Enum.IsDefined(typeof(ContextTailMode), TailMode))
        {
            throw new ArgumentOutOfRangeException(nameof(TailMode));
        }

        if (ProtectFirstN < 0 || ProtectLastN < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(ProtectFirstN));
        }

        if (ProactivePruneTokens < 0
            || ProactivePruneMinResultCharacters < 200
            || ProactivePruneMinReclaimTokens < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(ProactivePruneTokens));
        }

        if (CompressionProgressTimeout <= TimeSpan.Zero
            || CompressionTotalCeiling < CompressionProgressTimeout
            || CompressionFailureCooldown <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(CompressionProgressTimeout));
        }

        if (LockLease <= TimeSpan.Zero
            || LockRefreshInterval is { } refresh && refresh <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(LockLease));
        }

        return this;
    }

    public double GetEffectiveThresholdPercent(string model, string? provider = null)
        => GetEffectiveThresholdPercent(ContextLength, model, provider);

    public double GetEffectiveThresholdPercent(
        int contextLength,
        string model,
        string? provider = null)
    {
        if (contextLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(contextLength));
        }

        var threshold = ThresholdPercent;
        var normalizedModel = model.Trim().ToLowerInvariant();
        var normalizedProvider = provider?.Trim().ToLowerInvariant() ?? string.Empty;
        if (normalizedModel.Contains("trinity-large-preview", StringComparison.Ordinal)
            || normalizedModel.Contains("trinity-large-thinking", StringComparison.Ordinal))
        {
            threshold = Math.Max(threshold, 0.75);
        }

        var codexRoute = normalizedProvider is "openai-codex" or "codex";
        if (codexRoute
            && CodexGpt55Autoraise
            && (normalizedModel.Contains("gpt-5.4", StringComparison.Ordinal)
                || normalizedModel.Contains("gpt-5.5", StringComparison.Ordinal)
                || normalizedModel.Contains("gpt-5.6", StringComparison.Ordinal)))
        {
            threshold = Math.Max(threshold, 0.85);
        }
        else if (codexRoute
                 && normalizedModel.Contains("gpt-5.3-codex-spark", StringComparison.Ordinal))
        {
            threshold = Math.Max(threshold, 0.70);
        }

        return contextLength < SmallContextWindowLimit
            ? Math.Max(threshold, SmallContextThresholdFloor)
            : threshold;
    }

    public int GetThresholdTokens(string model, string? provider = null)
        => GetThresholdTokens(ContextLength, model, provider);

    public int GetThresholdTokens(
        int contextLength,
        string model,
        string? provider = null)
    {
        if (contextLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(contextLength));
        }

        var effectiveWindow = contextLength - Math.Max(0, MaxOutputTokens ?? 0);
        if (effectiveWindow <= 0)
        {
            effectiveWindow = contextLength;
        }

        var percentage = (int)(effectiveWindow * GetEffectiveThresholdPercent(
            contextLength,
            model,
            provider));
        var floored = Math.Max(percentage, MinimumContextLength);
        var threshold = ThresholdTokensCap is { } cap
            ? Math.Min(floored, Math.Min(cap, contextLength))
            : floored;
        if (threshold >= effectiveWindow)
        {
            return Math.Max(1, Math.Min((int)(effectiveWindow * MinimumWindowTriggerRatio), effectiveWindow - 1));
        }

        return Math.Max(1, threshold);
    }

    public int ResolveCodexResponsesCompactThreshold(int localTriggerTokens)
    {
        if (localTriggerTokens <= 0)
        {
            return CodexResponsesCompactThreshold;
        }

        var upperBound = localTriggerTokens > NativeCompactionSafetyMargin
            ? localTriggerTokens - NativeCompactionSafetyMargin
            : Math.Max(1_024, (int)(localTriggerTokens * 0.8));
        return Math.Max(1_024, Math.Min(CodexResponsesCompactThreshold, upperBound));
    }

    public bool AllowsCodexResponsesNativeCompaction(string? model)
    {
        var normalizedModel = model?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedModel))
        {
            return false;
        }

        foreach (var rawPattern in CodexResponsesNativeCompactionModels)
        {
            var pattern = rawPattern.Trim();
            if (pattern.EndsWith('*'))
            {
                if (normalizedModel.StartsWith(
                        pattern[..^1],
                        StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else if (string.Equals(
                         normalizedModel,
                         pattern,
                         StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static ContextCompressionMode ReadCompressionMode(
        AgentConfigSnapshot configuration)
    {
        if (configuration.Resolve("compression.mode") is string value)
        {
            return value.Trim().ToLowerInvariant() switch
            {
                "local" => ContextCompressionMode.Local,
                "auto" => ContextCompressionMode.Auto,
                _ => ContextCompressionMode.Auto,
            };
        }

        return ContextCompressionMode.Auto;
    }

    private static ContextTailMode ReadTailMode(AgentConfigSnapshot configuration)
    {
        if (configuration.Resolve("compression.tail_mode") is string value)
        {
            return value.Trim().ToLowerInvariant() switch
            {
                "legacy" => ContextTailMode.Legacy,
                "lean" => ContextTailMode.Lean,
                _ => ContextTailMode.Lean,
            };
        }

        return ContextTailMode.Lean;
    }

    private static bool ReadBool(AgentConfigSnapshot configuration, string key, bool fallback)
        => configuration.Resolve(key) switch
        {
            bool value => value,
            string value when bool.TryParse(value, out var parsed) => parsed,
            _ => fallback,
        };

    private static int ReadInt(AgentConfigSnapshot configuration, string key, int fallback)
        => configuration.Resolve(key) switch
        {
            int value when value > 0 => value,
            long value when value is > 0 and <= int.MaxValue => (int)value,
            string value when int.TryParse(value, out var parsed) && parsed > 0 => parsed,
            _ => fallback,
        };

    private static int ReadNonNegativeInt(
        AgentConfigSnapshot configuration,
        string key,
        int fallback)
        => configuration.Resolve(key) switch
        {
            int value when value >= 0 => value,
            long value when value is >= 0 and <= int.MaxValue => (int)value,
            string value when int.TryParse(value, out var parsed) && parsed >= 0 => parsed,
            _ => fallback,
        };

    private static int? ReadOptionalPositiveInt(
        AgentConfigSnapshot configuration,
        string key)
        => configuration.Resolve(key) switch
        {
            int value when value > 0 => value,
            long value when value is > 0 and <= int.MaxValue => (int)value,
            string value when int.TryParse(value, out var parsed) && parsed > 0 => parsed,
            _ => null,
        };

    private static double ReadDouble(AgentConfigSnapshot configuration, string key, double fallback)
        => configuration.Resolve(key) switch
        {
            double value => value,
            float value => value,
            decimal value => (double)value,
            string value when double.TryParse(
                value,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsed) => parsed,
            _ => fallback,
        };

    private static IReadOnlyList<string> ReadStringList(
        AgentConfigSnapshot configuration,
        string key,
        IReadOnlyList<string> fallback)
    {
        var raw = configuration.Resolve(key);
        if (raw is null)
        {
            return fallback;
        }

        IEnumerable<string> values = raw switch
        {
            string text => text.Split(
                [',', ';'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            IEnumerable sequence => sequence.Cast<object?>()
                .OfType<string>(),
            _ => fallback,
        };
        return values
            .Select(value => value.Trim())
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    internal static bool IsValidNativeCompactionModelPattern(string? pattern)
    {
        var value = pattern?.Trim();
        if (string.IsNullOrWhiteSpace(value)
            || value.Length > 128
            || value == "*"
            || value.Any(char.IsWhiteSpace))
        {
            return false;
        }

        var wildcard = value.IndexOf('*');
        return wildcard < 0 || wildcard == value.Length - 1;
    }

    private static double ReadPositiveDouble(
        AgentConfigSnapshot configuration,
        string key,
        double fallback)
    {
        var value = ReadDouble(configuration, key, fallback);
        return value > 0 && double.IsFinite(value) ? value : fallback;
    }
}

public sealed record ContextUsage(
    int ContextUsed,
    int ContextMax,
    int ThresholdTokens,
    int ContextPercent,
    int CompressionCount,
    bool IsMeasured);

public sealed record ContextUsageAnchorSnapshot(
    string SessionId,
    int MessageCount,
    long LastMessageId,
    string? LastMessageRole,
    string SystemPromptFingerprint,
    string ToolCatalogFingerprint,
    string Provider,
    string Model);

public sealed record ContextBreakdownCategory(
    string Id,
    string Label,
    int Tokens,
    string Color);

public sealed record ContextBreakdown(
    IReadOnlyList<ContextBreakdownCategory> Categories,
    int ContextMax,
    int ContextPercent,
    int ContextUsed,
    int EstimatedTotal,
    string Model);

public sealed record ContextMessage(
    string Role,
    string? Content,
    string? ToolCallId = null,
    string? ToolCalls = null,
    string? ToolName = null,
    string? EffectDisposition = null,
    string? FinishReason = null,
    string? Reasoning = null,
    bool IsCompressedSummary = false,
    string? CodexReasoningItems = null,
    string? CodexMessageItems = null,
    string? ReasoningContent = null,
    string? ReasoningDetails = null,
    string? ApiContent = null)
{
    public static ContextMessage FromRecord(MessageRecord record)
        => new(
            record.Role,
            record.Content,
            record.ToolCallId,
            record.ToolCalls,
            record.ToolName,
            record.EffectDisposition,
            record.FinishReason,
            record.Reasoning,
            ContextMetadata.IsCompressedSummary(record.CodexMessageItems),
            record.CodexReasoningItems,
            record.CodexMessageItems,
            record.ReasoningContent,
            record.ReasoningDetails,
            record.ApiContent);

    public MessageDraft ToDraft(string sessionId)
        => new()
        {
            SessionId = sessionId,
            Role = Role,
            Content = Content,
            ToolCallId = ToolCallId,
            ToolCalls = ToolCalls,
            ToolName = ToolName,
            EffectDisposition = EffectDisposition,
            FinishReason = FinishReason,
            Reasoning = Reasoning,
            ReasoningContent = ReasoningContent,
            ReasoningDetails = ReasoningDetails,
            CodexReasoningItems = CodexReasoningItems,
            CodexMessageItems = IsCompressedSummary
                ? ContextMetadata.CompressedSummaryJson
                : CodexMessageItems,
            ApiContent = ApiContent,
        };
}

public sealed record ContextCompressionResult(
    bool Compressed,
    bool InPlace,
    bool LockContended,
    string PreviousSessionId,
    string SessionId,
    IReadOnlyList<ContextMessage> Messages,
    int PrunedToolResults = 0,
    bool TimedOut = false,
    bool CooldownActive = false,
    bool SummaryEmptyContentFailure = false)
{
    public static ContextCompressionResult NoChange(
        string sessionId,
        bool lockContended = false,
        bool timedOut = false,
        bool cooldownActive = false,
        bool summaryEmptyContentFailure = false)
        => new(
            false,
            false,
            lockContended,
            sessionId,
            sessionId,
            Array.Empty<ContextMessage>(),
            TimedOut: timedOut,
            CooldownActive: cooldownActive,
            SummaryEmptyContentFailure: summaryEmptyContentFailure);
}

public sealed record ContextToolPruneResult(
    bool Pruned,
    int PrunedToolResults,
    int ReclaimedTokens)
{
    public static ContextToolPruneResult NoChange { get; } = new(false, 0, 0);
}

public interface IContextEngine
{
    int ThresholdTokens { get; }

    int ContextLength { get; }

    bool CompressionEnabled => true;

    bool TryLearnContextLength(int contextLength);

    bool TryApplyRuntimeLimits(
        int contextLength,
        int? maxOutputTokens,
        string model,
        string provider)
        => TryLearnContextLength(contextLength);

    void UpdateToolCatalogEstimate(
        string? fingerprint,
        IReadOnlyList<JsonObject> tools)
    {
    }

    bool ShouldCompress(
        IReadOnlyList<MessageRecord> messages,
        string systemPrompt,
        IReadOnlyList<JsonObject> tools);

    bool ShouldCompressUsingWireEstimate(
        IReadOnlyList<MessageRecord> messages,
        string systemPrompt,
        IReadOnlyList<JsonObject> tools,
        int wireInputTokens)
        => ShouldCompress(messages, systemPrompt, tools);

    bool ShouldProactivelyPrune(
        IReadOnlyList<MessageRecord> messages,
        string systemPrompt,
        IReadOnlyList<JsonObject> tools)
        => false;

    Task<ContextToolPruneResult> PruneToolResultsAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
        => Task.FromResult(ContextToolPruneResult.NoChange);

    Task<ContextCompressionResult> CompressAsync(
        string sessionId,
        string systemPrompt,
        string? focusTopic = null,
        bool force = false,
        Func<CancellationToken, ValueTask>? onStarted = null,
        CancellationToken cancellationToken = default,
        string? providerContext = null);

    void UpdateFromResponse(ModelUsage usage);

    Task UpdateFromResponseAsync(
        ModelUsage usage,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        UpdateFromResponse(usage);
        return Task.CompletedTask;
    }

    void CaptureUsageAnchor(
        ModelUsage usage,
        ContextUsageAnchorSnapshot snapshot)
    {
    }

    void InvalidateUsageAnchor()
    {
    }

    void AllowFollowupCompression()
    {
    }

    Task<bool> IsCompressionFailureCooldownActiveAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
        => Task.FromResult(false);

    Task RecordCompressionFailureAsync(
        string sessionId,
        string error,
        CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    Task ClearCompressionFailureAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    ContextUsage GetUsage();

    ContextBreakdown GetContextBreakdown(
        SystemPromptParts prompt,
        MemoryTurnSnapshot memory,
        IReadOnlyList<JsonObject> tools,
        IReadOnlyList<MessageRecord> messages,
        string model);
}

public static class ContextMetadata
{
    public const string CompressedSummaryMetadataKey = "_compressed_summary";
    public const string CompressedSummaryJson = "{\"_compressed_summary\":true}";

    public static bool IsCompressedSummary(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            return JsonNode.Parse(json) is JsonObject objectValue
                && objectValue[CompressedSummaryMetadataKey] is JsonValue flag
                && flag.TryGetValue<bool>(out var compressed) && compressed;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }
}
