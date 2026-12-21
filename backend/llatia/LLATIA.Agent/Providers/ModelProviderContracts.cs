
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LLATIA.Agent.ContextCompiler;

namespace LLATIA.Agent.Providers;

public enum ModelProviderApiMode
{
    ChatCompletions,
    AnthropicMessages,
    CodexResponses,
}

public static class ModelProviderApiModes
{
    public static string ToWireName(this ModelProviderApiMode mode)
    {
        return mode switch
        {
            ModelProviderApiMode.ChatCompletions => "chat_completions",
            ModelProviderApiMode.AnthropicMessages => "anthropic_messages",
            ModelProviderApiMode.CodexResponses => "codex_responses",
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
        };
    }

    public static bool TryParse(string? value, out ModelProviderApiMode mode)
    {
        mode = value?.Trim().ToLowerInvariant() switch
        {
            "chat_completions" or "openai_chat" => ModelProviderApiMode.ChatCompletions,
            "anthropic_messages" => ModelProviderApiMode.AnthropicMessages,
            "codex_responses" => ModelProviderApiMode.CodexResponses,
            _ => (ModelProviderApiMode)(-1),
        };
        return Enum.IsDefined(mode);
    }
}

public sealed record ModelToolCall(
    string Id,
    string Name,
    JsonNode? Arguments);

public sealed record ModelMessage(string Role, JsonNode? Content)
{
    public IReadOnlyList<ModelToolCall> ToolCalls { get; init; }
        = Array.Empty<ModelToolCall>();

    public string? ToolCallId { get; init; }

    public string? Name { get; init; }

    public int? CacheablePrefixLength { get; init; }

    public PromptManifest? PromptManifest { get; init; }

    public string? ReasoningContent { get; init; }

    public IReadOnlyList<JsonObject> ProviderStateItems { get; init; }
        = Array.Empty<JsonObject>();

    public bool IsCompressedSummary { get; init; }

    public static ModelMessage Text(string role, string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        ArgumentNullException.ThrowIfNull(text);
        return new ModelMessage(role, JsonValue.Create(text));
    }
}

public sealed record NativeResponsesCompactionRequest(int CompactThreshold);

public sealed class ModelChatRequest
{
    public required string Model { get; init; }

    public required IReadOnlyList<ModelMessage> Messages { get; init; }

    public IReadOnlyList<JsonObject> Tools { get; init; } = Array.Empty<JsonObject>();

    public string? ToolCatalogFingerprint { get; init; }

    public int? MaxOutputTokens { get; init; }

    public double? Temperature { get; init; }

    public ReasoningConfiguration? Reasoning { get; init; }

    public bool FastMode { get; init; }

    public string? ServiceTier { get; init; }

    public bool BypassResponseCache { get; init; }

    public NativeResponsesCompactionRequest? NativeResponsesCompaction { get; init; }

    public IReadOnlyDictionary<string, JsonNode?> AdditionalParameters { get; init; }
        = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
}

public sealed record ModelUsage(
    long? InputTokens,
    long? OutputTokens,
    long? TotalTokens,
    long? CacheReadTokens = null,
    long? CacheWriteTokens = null,
    long? ReasoningTokens = null,
    UsageCostResult? Cost = null,
    long ApiCalls = 1)
{
    public long? PromptTokens => SumKnown(InputTokens, CacheReadTokens, CacheWriteTokens);

    public static ModelUsage FromInputAndOutput(long? inputTokens, long? outputTokens)
    {
        long? total = inputTokens is not null && outputTokens is not null
            ? inputTokens.Value + outputTokens.Value
            : null;
        return new ModelUsage(inputTokens, outputTokens, total);
    }

    public static ModelUsage FromInclusiveInputTotal(
        long? inputTotal,
        long? outputTokens,
        long? totalTokens,
        long? cacheReadTokens = null,
        long? cacheWriteTokens = null,
        long? reasoningTokens = null)
    {
        var cacheRead = NonNegative(cacheReadTokens);
        var cacheWrite = NonNegative(cacheWriteTokens);
        long? input = inputTotal is null
            ? null
            : Math.Max(0, inputTotal.Value - (cacheRead ?? 0) - (cacheWrite ?? 0));
        return new ModelUsage(
            input,
            NonNegative(outputTokens),
            NonNegative(totalTokens)
                ?? SumKnown(input, cacheRead, cacheWrite, NonNegative(outputTokens)),
            cacheRead,
            cacheWrite,
            NonNegative(reasoningTokens));
    }

    public static ModelUsage FromExclusiveInput(
        long? inputTokens,
        long? outputTokens,
        long? cacheReadTokens = null,
        long? cacheWriteTokens = null,
        long? reasoningTokens = null)
    {
        var input = NonNegative(inputTokens);
        var output = NonNegative(outputTokens);
        var cacheRead = NonNegative(cacheReadTokens);
        var cacheWrite = NonNegative(cacheWriteTokens);
        return new ModelUsage(
            input,
            output,
            SumKnown(input, cacheRead, cacheWrite, output),
            cacheRead,
            cacheWrite,
            NonNegative(reasoningTokens));
    }

    private static long? NonNegative(long? value)
        => value is null ? null : Math.Max(0, value.Value);

    private static long? SumKnown(params long?[] values)
    {
        if (values.All(value => value is null))
        {
            return null;
        }

        return values.Sum(value => value ?? 0);
    }
}

public abstract record ModelStreamEvent;

public sealed record TextDeltaEvent(string Text) : ModelStreamEvent;

public sealed record ReasoningDeltaEvent(string Text) : ModelStreamEvent;

public sealed record CommentaryDeltaEvent(int Index, string Text) : ModelStreamEvent;

public sealed record CommentaryCompleteEvent(int Index) : ModelStreamEvent;

public sealed record ProviderProgressEvent(string Kind) : ModelStreamEvent;

public sealed record ProviderStateItemEvent(
    int Index,
    JsonObject Item) : ModelStreamEvent;

public sealed record ToolCallDeltaEvent(
    int Index,
    string? Id = null,
    string? Name = null,
    string? ArgumentsDelta = null,
    JsonNode? InitialArguments = null,
    string? ArgumentsSnapshot = null,
    bool RequiresSuccessfulTerminal = false,
    bool ConfirmsCall = false) : ModelStreamEvent;

public sealed record UsageEvent(ModelUsage Usage) : ModelStreamEvent;

public sealed record FinishEvent(string Reason, string? Model = null) : ModelStreamEvent;

public sealed record ProviderFailureEvent(
    ModelProviderErrorKind Kind,
    string Message,
    int? StatusCode = null,
    ModelProviderLimit? Limit = null,
    DateTimeOffset? RetryAt = null,
    bool IsDefinitiveRejection = false,
    bool IsServerInjectedParameterRejection = false) : ModelStreamEvent
{
    public static ProviderFailureEvent From(ModelProviderException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return new ProviderFailureEvent(
            exception.Kind,
            exception.Message,
            exception.StatusCode,
            exception.Limit,
            exception.RetryAt,
            exception.IsDefinitiveRejection,
            exception.IsServerInjectedParameterRejection);
    }

    public ModelProviderException ToException()
        => new(
            Kind,
            Message,
            StatusCode,
            limit: Limit,
            retryAt: RetryAt,
            isDefinitiveRejection: IsDefinitiveRejection,
            isServerInjectedParameterRejection: IsServerInjectedParameterRejection);
}

public enum ModelProviderErrorKind
{
    Timeout,
    ClientError,
    ServerError,
    StreamInterrupted,
    ProtocolError,
}

public enum ModelProviderLimitKind
{
    InputContext,
    OutputTokens,
}

public sealed record ModelProviderLimit(
    ModelProviderLimitKind Kind,
    int? ContextWindow = null,
    int? AvailableOutputTokens = null,
    int? MaximumOutputTokens = null);

public sealed class ModelProviderException : Exception
{
    public ModelProviderException(
        ModelProviderErrorKind kind,
        string message,
        int? statusCode = null,
        Exception? innerException = null,
        ModelProviderLimit? limit = null,
        DateTimeOffset? retryAt = null,
        bool isDefinitiveRejection = false,
        bool isServerInjectedParameterRejection = false)
        : base(message, innerException)
    {
        Kind = kind;
        StatusCode = statusCode;
        Limit = limit;
        RetryAt = retryAt;
        IsDefinitiveRejection = isDefinitiveRejection;
        IsServerInjectedParameterRejection = isServerInjectedParameterRejection;
    }

    public ModelProviderErrorKind Kind { get; }

    public int? StatusCode { get; }

    public ModelProviderLimit? Limit { get; }

    public DateTimeOffset? RetryAt { get; }

    public bool IsDefinitiveRejection { get; }

    public bool IsServerInjectedParameterRejection { get; }
}

public interface IModelProvider
{
    ModelProviderApiMode ApiMode { get; }

    IAsyncEnumerable<ModelStreamEvent> StreamChatAsync(
        ModelChatRequest request,
        CancellationToken cancellationToken = default);
}

internal interface INativeResponsesCompactionProvider
{
    NativeResponsesCompactionRouteCapability? NativeResponsesCompactionCapability { get; }
}

internal sealed record NativeResponsesCompactionRouteCapability(string RejectionScope);

public interface IModelProviderStreamPolicy
{
    TimeSpan StaleTimeout { get; }
}

internal static partial class ProviderRetryHintReader
{
    internal static readonly TimeSpan MaximumDelay = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan MaximumRetryHorizon = TimeSpan.FromDays(31);

    public static DateTimeOffset? Read(
        HttpResponseMessage response,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(response);
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta)
        {
            return Normalize(now + delta, now);
        }

        if (retryAfter?.Date is { } date)
        {
            return Normalize(date, now);
        }

        foreach (var name in new[]
                 {
                     "retry-after-ms",
                     "x-ratelimit-reset-after-ms",
                     "x-rate-limit-reset-after-ms",
                     "x-quota-reset-ms",
                 })
        {
            if (TryReadHeader(response, name, out var milliseconds)
                && TryParseMillisecondsDelay(milliseconds, now, out var reset))
            {
                return Normalize(reset, now);
            }
        }

        foreach (var name in new[]
                 {
                     "anthropic-ratelimit-unified-reset",
                     "anthropic-ratelimit-requests-reset",
                     "x-ratelimit-reset-requests",
                     "x-ratelimit-reset",
                     "x-rate-limit-reset",
                     "x-ratelimit-reset-tokens",
                     "x-ratelimit-reset-after",
                     "x-rate-limit-reset-after",
                     "x-usage-reset",
                     "x-quota-reset",
                 })
        {
            if (TryReadHeader(response, name, out var value)
                && TryParseReset(value, now, out var reset))
            {
                return Normalize(reset, now);
            }
        }

        return null;
    }

    public static TimeSpan? GetRemainingDelay(
        DateTimeOffset? retryAt,
        DateTimeOffset? now = null)
    {
        if (retryAt is null)
        {
            return null;
        }

        var delay = retryAt.Value - (now ?? DateTimeOffset.UtcNow);
        if (delay <= TimeSpan.Zero)
        {
            return null;
        }

        return delay > MaximumDelay ? MaximumDelay : delay;
    }

    public static DateTimeOffset? ReadBody(
        string? body,
        TimeProvider? timeProvider = null)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        if (TryReadJsonReset(body, now, out var jsonReset))
        {
            return Normalize(jsonReset, now);
        }

        var quotaDelay = QuotaResetDelayRegex().Match(body);
        if (quotaDelay.Success
            && TryParseReset(
                quotaDelay.Groups["value"].Value + quotaDelay.Groups["unit"].Value,
                now,
                out var quotaReset))
        {
            return Normalize(quotaReset, now);
        }

        var resetIn = ResetInRegex().Match(body);
        if (resetIn.Success
            && TryParseHumanDuration(resetIn.Groups["duration"].Value, now, out var naturalReset))
        {
            return Normalize(naturalReset, now);
        }

        return null;
    }

    private static DateTimeOffset? Normalize(DateTimeOffset retryAt, DateTimeOffset now)
    {
        var delay = retryAt - now;
        if (delay <= TimeSpan.Zero)
        {
            return null;
        }

        return delay > MaximumRetryHorizon ? now + MaximumRetryHorizon : retryAt;
    }

    private static bool TryReadHeader(
        HttpResponseMessage response,
        string name,
        out string value)
    {
        value = string.Empty;
        if (!response.Headers.TryGetValues(name, out var values))
        {
            return false;
        }

        value = values.FirstOrDefault()?.Trim() ?? string.Empty;
        return value.Length > 0;
    }

    private static bool TryParseReset(
        string value,
        DateTimeOffset now,
        out DateTimeOffset reset)
    {
        if (DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out reset))
        {
            return reset > now;
        }

        if (double.TryParse(
                value,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var seconds)
            && seconds > 0)
        {
            if (seconds > 1_000_000_000_000)
            {
                if (seconds > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
                {
                    reset = default;
                    return false;
                }

                reset = DateTimeOffset.FromUnixTimeMilliseconds((long)seconds);
            }
            else if (seconds > 100_000_000)
            {
                if (seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
                {
                    reset = default;
                    return false;
                }

                reset = DateTimeOffset.FromUnixTimeSeconds((long)seconds);
            }
            else
            {
                reset = now + TimeSpan.FromSeconds(Math.Min(
                    seconds,
                    MaximumRetryHorizon.TotalSeconds));
            }
            return reset > now;
        }

        var compact = string.Concat(value.Where(character => !char.IsWhiteSpace(character)))
            .ToLowerInvariant();
        var matches = DurationPartRegex().Matches(compact);
        if (matches.Count == 0
            || string.Concat(matches.Select(match => match.Value)) != compact)
        {
            reset = default;
            return false;
        }

        double totalMilliseconds = 0;
        foreach (Match match in matches)
        {
            if (!double.TryParse(
                    match.Groups["value"].Value,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out var amount))
            {
                reset = default;
                return false;
            }

            totalMilliseconds += match.Groups["unit"].Value switch
            {
                "ms" => amount,
                "s" => amount * 1_000,
                "m" => amount * 60_000,
                "h" => amount * 3_600_000,
                "d" => amount * 86_400_000,
                "w" => amount * 604_800_000,
                _ => 0,
            };
        }

        if (totalMilliseconds <= 0)
        {
            reset = default;
            return false;
        }

        reset = now + TimeSpan.FromMilliseconds(
            Math.Min(totalMilliseconds, MaximumRetryHorizon.TotalMilliseconds));
        return true;
    }

    private static bool TryParseMillisecondsDelay(
        string value,
        DateTimeOffset now,
        out DateTimeOffset reset)
    {
        reset = default;
        if (!double.TryParse(
                value,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var delayMilliseconds)
            || delayMilliseconds <= 0)
        {
            return false;
        }

        reset = now + TimeSpan.FromMilliseconds(Math.Min(
            delayMilliseconds,
            MaximumRetryHorizon.TotalMilliseconds));
        return true;
    }

    private static bool TryReadJsonReset(
        string body,
        DateTimeOffset now,
        out DateTimeOffset reset)
    {
        reset = default;
        try
        {
            var root = JsonNode.Parse(body);
            if (TryFindScalar(
                    root,
                    ["reset_at", "resets_at", "retry_at", "retry_until", "resets_on", "reset_time"],
                    out var absolute)
                && TryParseReset(absolute, now, out reset))
            {
                return true;
            }

            if (TryFindScalar(
                    root,
                    ["retry_after_ms", "reset_after_ms", "retry_in_ms", "reset_in_ms"],
                    out var retryAfterMilliseconds)
                && TryParseMillisecondsDelay(retryAfterMilliseconds, now, out reset))
            {
                return true;
            }

            return TryFindScalar(
                       root,
                       [
                           "retry_after",
                           "retry_after_seconds",
                           "reset_after",
                           "reset_after_seconds",
                           "retry_in",
                           "retry_in_seconds",
                           "reset_in",
                           "reset_in_seconds",
                           "resets_in",
                           "resets_in_seconds",
                           "quotaResetDelay",
                           "quota_reset_delay",
                       ],
                       out var retryAfter)
                   && TryParseReset(retryAfter, now, out reset);
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static bool TryFindScalar(
        JsonNode? node,
        IReadOnlyList<string> names,
        out string value)
    {
        if (node is JsonObject owner)
        {
            foreach (var pair in owner)
            {
                if (names.Contains(pair.Key, StringComparer.OrdinalIgnoreCase)
                    && TryReadScalar(pair.Value, out value))
                {
                    return true;
                }

                if (TryFindScalar(pair.Value, names, out value))
                {
                    return true;
                }
            }
        }
        else if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                if (TryFindScalar(item, names, out value))
                {
                    return true;
                }
            }
        }

        value = string.Empty;
        return false;
    }

    private static bool TryReadScalar(JsonNode? node, out string value)
    {
        if (node is JsonValue scalar)
        {
            if (scalar.TryGetValue<string>(out var text))
            {
                value = text;
                return !string.IsNullOrWhiteSpace(value);
            }

            if (scalar.TryGetValue<double>(out var number))
            {
                value = number.ToString(CultureInfo.InvariantCulture);
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private static bool TryParseHumanDuration(
        string value,
        DateTimeOffset now,
        out DateTimeOffset reset)
    {
        double totalMilliseconds = 0;
        var matches = HumanDurationPartRegex().Matches(value);
        foreach (Match match in matches)
        {
            if (!double.TryParse(
                    match.Groups["value"].Value,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out var amount))
            {
                reset = default;
                return false;
            }

            var unit = match.Groups["unit"].Value.ToLowerInvariant();
            totalMilliseconds += unit switch
            {
                "ms" or "msec" or "msecs" or "millisecond" or "milliseconds" => amount,
                "s" or "sec" or "secs" or "second" or "seconds" => amount * 1_000,
                "m" or "min" or "mins" or "minute" or "minutes" => amount * 60_000,
                "h" or "hr" or "hrs" or "hour" or "hours" => amount * 3_600_000,
                "d" or "day" or "days" => amount * 86_400_000,
                "w" or "week" or "weeks" => amount * 604_800_000,
                _ => 0,
            };
        }

        if (matches.Count == 0 || totalMilliseconds <= 0)
        {
            reset = default;
            return false;
        }

        reset = now + TimeSpan.FromMilliseconds(
            Math.Min(totalMilliseconds, MaximumRetryHorizon.TotalMilliseconds));
        return true;
    }

    [GeneratedRegex(@"(?<value>\d+(?:\.\d+)?)(?<unit>ms|s|m|h|d|w)", RegexOptions.CultureInvariant)]
    private static partial Regex DurationPartRegex();

    [GeneratedRegex(@"(?:quotaResetDelay|quota_reset_delay|retry_after|reset_after)[""\s:]+(?<value>\d+(?:\.\d+)?)(?<unit>ms|s)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuotaResetDelayRegex();

    [GeneratedRegex(@"(?:resets?|available\s+again|try\s+again|retry(?:ing)?)\s+in\s+(?<duration>(?:(?:\d+(?:\.\d+)?)\s*(?:milliseconds?|msecs?|ms|weeks?|w|days?|d|hours?|hrs?|hr|h|minutes?|mins?|min|m|seconds?|secs?|sec|s)\s*)+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ResetInRegex();

    [GeneratedRegex(@"(?<value>\d+(?:\.\d+)?)\s*(?<unit>milliseconds?|msecs?|ms|weeks?|w|days?|d|hours?|hrs?|hr|h|minutes?|mins?|min|m|seconds?|secs?|sec|s)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HumanDurationPartRegex();
}

internal sealed record ProviderErrorDetails(
    string? Signal,
    DateTimeOffset? RetryAt = null);

internal static class ProviderUsageLimitSignalDetector
{
    private static readonly string[] ExplicitPatterns =
    [
        "usage_limit_reached",
        "usage_limit_exceeded",
        "usage_limit_exhausted",
        "gousagelimit",
        "usage limit",
        "usage cap",
        "quota_exceeded",
        "quota_exhausted",
        "insufficient_quota",
        "quota exceeded",
        "quota exhausted",
        "quota has been exhausted",
        "insufficient quota",
        "billing_hard_limit_reached",
        "key limit exceeded",
        "account limit exceeded",
        "5-hour limit",
        "5 hour limit",
        "5h limit",
        "seven-day limit",
        "seven day limit",
        "weekly limit",
        "monthly limit",
        "daily limit",
        "用量已达上限",
        "用量达到上限",
        "用量超出限制",
        "用量已用尽",
        "使用额度已用尽",
        "使用次数已达上限",
        "配额已用尽",
        "配额不足",
        "配额已满",
        "配额已达上限",
        "额度已用尽",
        "额度不足",
        "额度已满",
        "额度已达上限",
    ];

    public static bool IsMatch(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var text = value.ToLowerInvariant();
        if (ExplicitPatterns.Any(pattern => text.Contains(pattern, StringComparison.Ordinal)))
        {
            return true;
        }

        if (text.Contains("rate limit", StringComparison.Ordinal)
            || text.Contains("throttling", StringComparison.Ordinal)
            || text.Contains("too many requests", StringComparison.Ordinal)
            || text.Contains("servicequotaexceededexception", StringComparison.Ordinal))
        {
            return false;
        }

        var hasCapacityScope = text.Contains("usage", StringComparison.Ordinal)
                               || text.Contains("quota", StringComparison.Ordinal);
        var hasExhaustionSignal = text.Contains("reached", StringComparison.Ordinal)
                                  || text.Contains("exceeded", StringComparison.Ordinal)
                                  || text.Contains("exhausted", StringComparison.Ordinal)
                                  || text.Contains("depleted", StringComparison.Ordinal)
                                  || text.Contains("insufficient", StringComparison.Ordinal)
                                  || text.Contains("run out", StringComparison.Ordinal);
        return hasCapacityScope && hasExhaustionSignal;
    }
}

internal static class ProviderErrorSignalReader
{
    private const int MaxErrorBodyCharacters = 64 * 1024;

    public static async Task<string?> ReadAsync(
        HttpContent content,
        CancellationToken cancellationToken)
        => (await ReadDetailsAsync(content, cancellationToken).ConfigureAwait(false)).Signal;

    public static async Task<ProviderErrorDetails> ReadDetailsAsync(
        HttpContent content,
        CancellationToken cancellationToken,
        TimeProvider? timeProvider = null)
    {
        try
        {
            if (content.Headers.ContentLength is > MaxErrorBodyCharacters)
            {
                return new ProviderErrorDetails(null);
            }

            var body = await content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (body.Length > MaxErrorBodyCharacters)
            {
                return new ProviderErrorDetails(null);
            }

            var normalized = body.ToLowerInvariant();
            var retryAt = ProviderRetryHintReader.ReadBody(body, timeProvider);
            if (ProviderUsageLimitSignalDetector.IsMatch(normalized))
            {
                return new ProviderErrorDetails("usage limit reached", retryAt);
            }

            if (normalized.Contains("throttling", StringComparison.Ordinal)
                || normalized.Contains("throttlingexception", StringComparison.Ordinal)
                || normalized.Contains("rate limit", StringComparison.Ordinal)
                || normalized.Contains("too many requests", StringComparison.Ordinal)
                || normalized.Contains("too many concurrent requests", StringComparison.Ordinal)
                || normalized.Contains("servicequotaexceededexception", StringComparison.Ordinal)
                || normalized.Contains("resource_exhausted", StringComparison.Ordinal)
                || normalized.Contains("resource exhausted", StringComparison.Ordinal))
            {
                return new ProviderErrorDetails("throttling", retryAt);
            }

            if (normalized.Contains("image_too_large", StringComparison.Ordinal)
                || normalized.Contains("image too large", StringComparison.Ordinal)
                || normalized.Contains("media exceeds size limit", StringComparison.Ordinal)
                || normalized.Contains("media too large", StringComparison.Ordinal)
                || normalized.Contains("max allowed size", StringComparison.Ordinal)
                || normalized.Contains("image dimensions", StringComparison.Ordinal))
            {
                var match = System.Text.RegularExpressions.Regex.Match(
                    normalized,
                    @"max(?:imum)? allowed size[^0-9]{0,32}(\d{3,5})\s*pixels?",
                    System.Text.RegularExpressions.RegexOptions.CultureInvariant);
                return new ProviderErrorDetails(
                    match.Success
                        ? $"image_too_large: max allowed size is {match.Groups[1].Value} pixels"
                        : "image_too_large",
                    retryAt);
            }

            if (normalized.Contains("request_too_large", StringComparison.Ordinal)
                || normalized.Contains(
                    "request exceeds the maximum size",
                    StringComparison.Ordinal)
                || normalized.Contains("request entity too large", StringComparison.Ordinal)
                || normalized.Contains("payload too large", StringComparison.Ordinal))
            {
                return new ProviderErrorDetails("request_too_large", retryAt);
            }

            var limit = ProviderLimitSignalParser.Parse(normalized);
            if (limit is not null)
            {
                return new ProviderErrorDetails(
                    ProviderLimitSignalParser.ToSafeSignal(limit),
                    retryAt);
            }

            if (normalized.Contains("content policy", StringComparison.Ordinal)
                || normalized.Contains("safety filter", StringComparison.Ordinal))
            {
                return new ProviderErrorDetails("content policy blocked", retryAt);
            }

            return new ProviderErrorDetails(null, retryAt);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException
                                          or IOException
                                          or InvalidOperationException)
        {
            return new ProviderErrorDetails(null);
        }
    }

}

internal static class ProviderLimitSignalParser
{
    public static ModelProviderLimit? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var text = value.ToLowerInvariant();
        if (text.Contains("throttling", StringComparison.Ordinal)
            || text.Contains("throttlingexception", StringComparison.Ordinal)
            || text.Contains("rate limit", StringComparison.Ordinal)
            || text.Contains("too many requests", StringComparison.Ordinal)
            || text.Contains("too many concurrent requests", StringComparison.Ordinal)
            || text.Contains("servicequotaexceededexception", StringComparison.Ordinal))
        {
            return null;
        }

        var contextWindow = MatchInt(
            text,
            @"(?:maximum context length is|context_window\s*[:=]|context window\s*(?:is|of|:))\s*(\d{3,9})");
        var promptInputTokens = MatchInt(
            text,
            @"prompt contains (?:at least )?(\d{1,9})\s*input tokens");
        var requestedOutputTokens = MatchInt(
            text,
            @"requested\s+(\d{1,9})\s+output tokens");

        if (contextWindow is { } window && promptInputTokens is { } input)
        {
            var available = window - input;
            if (available <= 0)
            {
                return new ModelProviderLimit(ModelProviderLimitKind.InputContext, window);
            }

            if (requestedOutputTokens is not null)
            {
                return new ModelProviderLimit(
                    ModelProviderLimitKind.OutputTokens,
                    window,
                    AvailableOutputTokens: available);
            }
        }

        var availableOutput = MatchInt(
            text,
            @"available[_\s]+tokens\s*[:=]?\s*(\d{1,9})");
        if (availableOutput is not null
            && (MentionsOutputParameter(text) || text.Contains("in the output", StringComparison.Ordinal)))
        {
            return new ModelProviderLimit(
                ModelProviderLimitKind.OutputTokens,
                contextWindow,
                AvailableOutputTokens: availableOutput);
        }

        var rangeMaximum = MatchInt(
            text,
            @"range of max_tokens should be\s*\[\s*\d+\s*,\s*(\d{1,9})\s*\]");
        if (rangeMaximum is not null)
        {
            return new ModelProviderLimit(
                ModelProviderLimitKind.OutputTokens,
                contextWindow,
                MaximumOutputTokens: rangeMaximum);
        }

        var standardizedMaximum = MatchInt(
            text,
            @"maximum_output_tokens\s*=\s*(\d{1,9})");
        if (standardizedMaximum is not null)
        {
            return new ModelProviderLimit(
                ModelProviderLimitKind.OutputTokens,
                contextWindow,
                MaximumOutputTokens: standardizedMaximum);
        }

        var textInput = MatchInt(text, @"(\d{1,9})\s+of text input");
        var toolInput = MatchInt(text, @"(\d{1,9})\s+of tool input");
        if (contextWindow is { } splitWindow
            && textInput is { } textTokens
            && toolInput is { } toolTokens)
        {
            var available = splitWindow - textTokens - toolTokens;
            if (available > 0)
            {
                return new ModelProviderLimit(
                    ModelProviderLimitKind.OutputTokens,
                    splitWindow,
                    AvailableOutputTokens: available);
            }
        }

        var promptCharacters = MatchInt(text, @"prompt contains (\d{1,12})\s*characters");
        if (contextWindow is { } characterWindow
            && requestedOutputTokens is not null
            && promptCharacters is { } characters)
        {
            var estimatedInput = (characters + 2) / 3;
            var available = characterWindow - estimatedInput;
            return available > 0
                ? new ModelProviderLimit(
                    ModelProviderLimitKind.OutputTokens,
                    characterWindow,
                    AvailableOutputTokens: available)
                : new ModelProviderLimit(ModelProviderLimitKind.InputContext, characterWindow);
        }

        if (IsOutputCapSignal(text) && !IsExplicitInputOverflow(text))
        {
            var maximumOutput = MatchInt(
                text,
                @"(?:max_tokens|max_output_tokens|max_completion_tokens).{0,40}(?:<=|less than or equal to|maximum(?: is)?|must be)\s*(\d{1,9})");
            return new ModelProviderLimit(
                ModelProviderLimitKind.OutputTokens,
                contextWindow,
                MaximumOutputTokens: maximumOutput);
        }

        if (HasContextLimitSignal(text))
        {
            return new ModelProviderLimit(ModelProviderLimitKind.InputContext, contextWindow);
        }

        return null;
    }

    public static string ToSafeSignal(ModelProviderLimit limit)
    {
        ArgumentNullException.ThrowIfNull(limit);
        var fields = new List<string>
        {
            limit.Kind == ModelProviderLimitKind.OutputTokens
                ? "output token cap exceeded"
                : "context length exceeded",
        };
        if (limit.ContextWindow is { } contextWindow)
        {
            fields.Add($"context_window={contextWindow}");
        }

        if (limit.AvailableOutputTokens is { } availableOutput)
        {
            fields.Add($"available_tokens={availableOutput}");
        }

        if (limit.MaximumOutputTokens is { } maximumOutput)
        {
            fields.Add($"maximum_output_tokens={maximumOutput}");
        }

        return string.Join("; ", fields);
    }

    private static bool MentionsOutputParameter(string text)
        => text.Contains("max_tokens", StringComparison.Ordinal)
           || text.Contains("max_output_tokens", StringComparison.Ordinal)
           || text.Contains("max_completion_tokens", StringComparison.Ordinal)
           || text.Contains("output token cap", StringComparison.Ordinal)
           || text.Contains("output tokens", StringComparison.Ordinal);

    private static bool IsOutputCapSignal(string text)
        => MentionsOutputParameter(text)
           && (text.Contains("output token cap exceeded", StringComparison.Ordinal)
               || text.Contains("range of max_tokens should be", StringComparison.Ordinal)
               || text.Contains("available_tokens", StringComparison.Ordinal)
               || text.Contains("available tokens", StringComparison.Ordinal)
               || text.Contains("in the output", StringComparison.Ordinal)
               || text.Contains("requested", StringComparison.Ordinal)
               || text.Contains("should be", StringComparison.Ordinal)
               || text.Contains("less than or equal", StringComparison.Ordinal)
               || text.Contains("must be", StringComparison.Ordinal));

    private static bool IsExplicitInputOverflow(string text)
        => text.Contains("context length exceeded", StringComparison.Ordinal)
           || text.Contains("context_length_exceeded", StringComparison.Ordinal)
           || text.Contains("prompt is too long", StringComparison.Ordinal)
           || text.Contains("prompt too long", StringComparison.Ordinal)
           || text.Contains("input is too long", StringComparison.Ordinal)
           || text.Contains("too many tokens", StringComparison.Ordinal);

    private static bool HasContextLimitSignal(string text)
        => IsExplicitInputOverflow(text)
           || text.Contains("maximum context", StringComparison.Ordinal)
           || text.Contains("maximum allowed input length", StringComparison.Ordinal)
           || text.Contains("max context", StringComparison.Ordinal)
           || text.Contains("context window", StringComparison.Ordinal)
           || text.Contains("context_length", StringComparison.Ordinal)
           || text.Contains("context_window", StringComparison.Ordinal);

    private static int? MatchInt(string text, string pattern)
    {
        var match = System.Text.RegularExpressions.Regex.Match(
            text,
            pattern,
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        return match.Success
               && int.TryParse(
                   match.Groups[1].Value,
                   System.Globalization.NumberStyles.None,
                   System.Globalization.CultureInfo.InvariantCulture,
                   out var parsed)
               && parsed > 0
            ? parsed
            : null;
    }
}
