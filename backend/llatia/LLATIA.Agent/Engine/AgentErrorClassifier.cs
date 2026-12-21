
using LLATIA.Agent.Providers;
using System.Net.Sockets;

namespace LLATIA.Agent.Engine;

public enum AgentFailureReason
{
    Auth,
    Billing,
    RateLimit,
    Overloaded,
    ServerError,
    Timeout,
    ConnectionUnavailable,
    ContextOverflow,
    OutputLimit,
    PayloadTooLarge,
    ImageCorrupt,
    ImageUnsupported,
    ImageTooLarge,
    ModelNotFound,
    ContentPolicyBlocked,
    FormatError,
    StreamInterrupted,
    ProtocolError,
    Unknown,
    UsageLimit,
}

public sealed record ClassifiedAgentError(
    AgentFailureReason Reason,
    int? StatusCode,
    bool Retryable,
    bool ShouldRotateCredential,
    bool ShouldFallback,
    bool ShouldCompress,
    string SafeMessage,
    DateTimeOffset? RetryAt = null);

public static class AgentErrorClassifier
{
    private static readonly string[] ContextPatterns =
    [
        "context length",
        "context_length",
        "maximum context",
        "max context",
        "too many tokens",
        "prompt is too long",
        "maximum allowed input length",
    ];

    private static readonly string[] RateLimitPatterns =
    [
        "rate limit",
        "too many requests",
        "too many concurrent requests",
        "throttling",
        "throttlingexception",
        "servicequotaexceededexception",
    ];

    private static readonly string[] PayloadTooLargePatterns =
    [
        "request_too_large",
        "request too large",
        "request entity too large",
        "request exceeds the maximum size",
        "payload too large",
    ];

    private static readonly string[] ImageTooLargePatterns =
    [
        "image too large",
        "image_too_large",
        "image exceeds",
        "media exceeds size limit",
        "media too large",
        "maximum image",
        "max allowed size",
        "image dimensions",
    ];

    private static readonly string[] ImageCorruptPatterns =
    [
        "failed to decode image",
        "invalid png image",
        "invalid jpeg image",
        "base64 string of provided image cannot be decoded",
        "downloaded response does not contain a valid jpg, png, webp, or ico image",
        "image data you provided does not represent a valid image",
    ];

    private static readonly string[] ImageUnsupportedPatterns =
    [
        "only 'text' content type is supported",
        "only text content type is supported",
        "image_url is not supported",
        "image content is not supported",
        "multimodal content is not supported",
        "multimodal input is not supported",
        "vision input is not supported",
        "does not support images",
        "does not support image input",
        "does not support multimodal",
        "does not support vision",
        "model does not support image",
        "no endpoints found that support image input",
        "unknown variant `image_url`, expected `text`",
        "unknown variant image_url, expected text",
    ];

    private static readonly string[] OverloadPatterns =
    [
        "overloaded",
        "at capacity",
        "over capacity",
    ];

    private static readonly string[] ConnectionUnavailablePatterns =
    [
        "connection refused",
        "econnrefused",
        "no route to host",
        "network is unreachable",
        "network unreachable",
        "name or service not known",
        "temporary failure in name resolution",
        "nodename nor servname provided",
        "getaddrinfo failed",
        "getaddrinfo enotfound",
        "eai_again",
        "fetch failed",
        "failed to fetch",
        "upstream connect error",
    ];

    private static readonly string[] ContentPolicyPatterns =
    [
        "content policy",
        "safety filter",
        "blocked by policy",
    ];

    public static ClassifiedAgentError Classify(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var result = ClassifyCore(exception);
        return exception is ModelProviderException { RetryAt: { } retryAt }
            ? result with { RetryAt = retryAt }
            : result;
    }

    public static ClassifiedAgentError Classify(Exception exception, string? model)
    {
        var result = Classify(exception);
        if (ReasoningStreamTimeoutPolicy.ResolveFloor(model) is null
            || result.Reason is not (AgentFailureReason.Timeout or AgentFailureReason.StreamInterrupted))
        {
            return result;
        }

        return result with
        {
            Reason = AgentFailureReason.Timeout,
            SafeMessage = "Reasoning model response timed out. Lower reasoning effort or choose a faster model.",
        };
    }

    private static ClassifiedAgentError ClassifyCore(Exception exception)
    {

        if (exception is AgentStaleStreamException)
        {
            return Result(AgentFailureReason.Timeout, null, retryable: true);
        }

        if (exception is TimeoutException)
        {
            return Result(AgentFailureReason.Timeout, null, retryable: true);
        }

        if (exception is ModelProviderException providerException)
        {
            var text = providerException.Message.ToLowerInvariant();
            if (ProviderUsageLimitSignalDetector.IsMatch(text)
                || providerException.StatusCode == 403
                && providerException.RetryAt is { } retryAt
                && retryAt > DateTimeOffset.UtcNow)
            {
                return Result(
                    AgentFailureReason.UsageLimit,
                    providerException.StatusCode,
                    retryable: false,
                    shouldRotate: true,
                    shouldFallback: true);
            }

            if (providerException.IsServerInjectedParameterRejection)
            {
                return Result(
                    AgentFailureReason.ServerError,
                    providerException.StatusCode,
                    retryable: true);
            }

            if (providerException.StatusCode is 401 or 402 or 403 or 429)
            {
                return ClassifyStatus(providerException.StatusCode.Value, text);
            }

            if (RateLimitPatterns.Any(text.Contains))
            {
                return Result(
                    AgentFailureReason.RateLimit,
                    providerException.StatusCode,
                    retryable: true,
                    shouldRotate: true,
                    shouldFallback: true);
            }

            if (providerException.Limit is { } limit)
            {
                return limit.Kind switch
                {
                    ModelProviderLimitKind.OutputTokens => Result(
                        AgentFailureReason.OutputLimit,
                        providerException.StatusCode,
                        retryable: true),
                    ModelProviderLimitKind.InputContext => Result(
                        AgentFailureReason.ContextOverflow,
                        providerException.StatusCode,
                        retryable: true,
                        shouldCompress: true),
                    _ => throw new ArgumentOutOfRangeException(nameof(limit.Kind), limit.Kind, null),
                };
            }

            if (ImageCorruptPatterns.Any(text.Contains))
            {
                return Result(
                    AgentFailureReason.ImageCorrupt,
                    providerException.StatusCode,
                    retryable: true);
            }

            if ((providerException.StatusCode is null
                 || providerException.StatusCode is >= 400 and < 500)
                && ImageUnsupportedPatterns.Any(text.Contains))
            {
                return Result(
                    AgentFailureReason.ImageUnsupported,
                    providerException.StatusCode,
                    retryable: true);
            }

            if (PayloadTooLargePatterns.Any(text.Contains))
            {
                return Result(
                    AgentFailureReason.PayloadTooLarge,
                    providerException.StatusCode,
                    retryable: true,
                    shouldCompress: true);
            }

            if (ImageTooLargePatterns.Any(text.Contains))
            {
                return Result(
                    AgentFailureReason.ImageTooLarge,
                    providerException.StatusCode,
                    retryable: true);
            }

            if (ContentPolicyPatterns.Any(text.Contains))
            {
                return Result(
                    AgentFailureReason.ContentPolicyBlocked,
                    providerException.StatusCode,
                    retryable: false,
                    shouldFallback: true);
            }

            if (providerException.StatusCode is null
                && IsConnectionUnavailable(providerException))
            {
                return Result(
                    AgentFailureReason.ConnectionUnavailable,
                    null,
                    retryable: true,
                    shouldFallback: true);
            }

            if (providerException.StatusCode is { } statusCode)
            {
                return ClassifyStatus(statusCode, text);
            }

            return providerException.Kind switch
            {
                ModelProviderErrorKind.Timeout => Result(
                    AgentFailureReason.Timeout, null, retryable: true),
                ModelProviderErrorKind.ServerError => Result(
                    AgentFailureReason.ServerError, null, retryable: true),
                ModelProviderErrorKind.StreamInterrupted => Result(
                    AgentFailureReason.StreamInterrupted, null, retryable: true),
                ModelProviderErrorKind.ProtocolError => Result(
                    AgentFailureReason.ProtocolError, null, retryable: true),
                ModelProviderErrorKind.ClientError => Result(
                    AgentFailureReason.FormatError, null, retryable: false, shouldFallback: true),
                _ => Result(AgentFailureReason.Unknown, null, retryable: true),
            };
        }

        if (IsConnectionUnavailable(exception))
        {
            return Result(
                AgentFailureReason.ConnectionUnavailable,
                null,
                retryable: true,
                shouldFallback: true);
        }

        if (exception is HttpRequestException)
        {
            return Result(AgentFailureReason.StreamInterrupted, null, retryable: true);
        }

        return Result(AgentFailureReason.Unknown, null, retryable: true);
    }

    private static ClassifiedAgentError ClassifyStatus(int statusCode, string text)
    {
        if (ProviderUsageLimitSignalDetector.IsMatch(text))
        {
            return Result(
                AgentFailureReason.UsageLimit,
                statusCode,
                retryable: false,
                shouldRotate: true,
                shouldFallback: true);
        }

        if (statusCode == 401)
        {
            return Result(
                AgentFailureReason.Auth,
                statusCode,
                retryable: false,
                shouldRotate: true,
                shouldFallback: true);
        }

        if (statusCode == 403)
        {
            var billing = text.Contains("spending limit", StringComparison.Ordinal)
                || text.Contains("billing", StringComparison.Ordinal)
                || text.Contains("credits", StringComparison.Ordinal);
            return Result(
                billing ? AgentFailureReason.Billing : AgentFailureReason.Auth,
                statusCode,
                retryable: false,
                shouldRotate: billing,
                shouldFallback: true);
        }

        if (statusCode == 402)
        {
            return Result(
                AgentFailureReason.Billing,
                statusCode,
                retryable: false,
                shouldRotate: true,
                shouldFallback: true);
        }

        if (statusCode == 404)
        {
            return Result(
                AgentFailureReason.ModelNotFound,
                statusCode,
                retryable: false,
                shouldFallback: true);
        }

        if (statusCode == 408)
        {
            return Result(AgentFailureReason.Timeout, statusCode, retryable: true);
        }

        if (statusCode == 413)
        {
            return Result(
                AgentFailureReason.PayloadTooLarge,
                statusCode,
                retryable: true,
                shouldCompress: true);
        }

        if (statusCode == 429)
        {
            if (OverloadPatterns.Any(text.Contains))
            {
                return Result(AgentFailureReason.Overloaded, statusCode, retryable: true);
            }

            return Result(
                AgentFailureReason.RateLimit,
                statusCode,
                retryable: true,
                shouldRotate: true,
                shouldFallback: true);
        }

        if (statusCode == 400)
        {
            if (ContextPatterns.Any(text.Contains))
            {
                return Result(
                    AgentFailureReason.ContextOverflow,
                    statusCode,
                    retryable: true,
                    shouldCompress: true);
            }

            return Result(
                AgentFailureReason.FormatError,
                statusCode,
                retryable: false,
                shouldFallback: true);
        }

        if (statusCode is 500 or 502)
        {
            if (ContextPatterns.Any(text.Contains))
            {
                return Result(
                    AgentFailureReason.ContextOverflow,
                    statusCode,
                    retryable: true,
                    shouldCompress: true);
            }

            return Result(AgentFailureReason.ServerError, statusCode, retryable: true);
        }

        if (statusCode is 503 or 529)
        {
            return Result(AgentFailureReason.Overloaded, statusCode, retryable: true);
        }

        if (statusCode is >= 400 and < 500)
        {
            return Result(
                AgentFailureReason.FormatError,
                statusCode,
                retryable: false,
                shouldFallback: true);
        }

        if (statusCode is >= 500 and < 600)
        {
            return Result(AgentFailureReason.ServerError, statusCode, retryable: true);
        }

        return Result(AgentFailureReason.Unknown, statusCode, retryable: true);
    }

    private static ClassifiedAgentError Result(
        AgentFailureReason reason,
        int? statusCode,
        bool retryable,
        bool shouldRotate = false,
        bool shouldFallback = false,
        bool shouldCompress = false)
    {
        return new ClassifiedAgentError(
            reason,
            statusCode,
            retryable,
            shouldRotate,
            shouldFallback,
            shouldCompress,
            SafeMessage(reason));
    }

    private static string SafeMessage(AgentFailureReason reason)
    {
        return reason switch
        {
            AgentFailureReason.Auth => "Provider authentication failed.",
            AgentFailureReason.Billing => "Provider billing or quota is exhausted.",
            AgentFailureReason.UsageLimit => "Provider usage limit reached; wait for its quota window to reset.",
            AgentFailureReason.RateLimit => "Provider rate limit reached.",
            AgentFailureReason.Overloaded => "Provider is temporarily overloaded.",
            AgentFailureReason.ServerError => "Provider returned a server error.",
            AgentFailureReason.Timeout => "Provider response timed out.",
            AgentFailureReason.ConnectionUnavailable => "Provider connection could not be established.",
            AgentFailureReason.ContextOverflow => "Model context length was exceeded.",
            AgentFailureReason.OutputLimit => "Requested output exceeded the model output limit.",
            AgentFailureReason.PayloadTooLarge => "Provider request payload was too large.",
            AgentFailureReason.ImageCorrupt => "Provider could not decode an attached image.",
            AgentFailureReason.ImageUnsupported => "Provider does not support attached images.",
            AgentFailureReason.ImageTooLarge => "An attached image exceeded the provider limit; LLATIA will try a smaller copy.",
            AgentFailureReason.ModelNotFound => "Requested model was not found.",
            AgentFailureReason.ContentPolicyBlocked => "Provider content policy blocked the request.",
            AgentFailureReason.FormatError => "Provider rejected the request format.",
            AgentFailureReason.StreamInterrupted => "Provider stream was interrupted.",
            AgentFailureReason.ProtocolError => "Provider returned an invalid stream.",
            _ => "Provider request failed.",
        };
    }

    private static bool IsConnectionUnavailable(Exception exception)
    {
        var pending = new Stack<Exception>();
        var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        pending.Push(exception);
        while (pending.TryPop(out var current) && visited.Count < 32)
        {
            if (!visited.Add(current))
            {
                continue;
            }

            if (current is HttpRequestException
                {
                    StatusCode: null,
                    HttpRequestError: HttpRequestError.NameResolutionError
                        or HttpRequestError.ConnectionError,
                })
            {
                return true;
            }

            if (current is SocketException socket
                && socket.SocketErrorCode is SocketError.ConnectionRefused
                    or SocketError.HostNotFound
                    or SocketError.TryAgain
                    or SocketError.NoRecovery
                    or SocketError.NetworkDown
                    or SocketError.NetworkUnreachable
                    or SocketError.HostUnreachable
                    or SocketError.AddressNotAvailable)
            {
                return true;
            }

            if (ConnectionUnavailablePatterns.Any(pattern =>
                    current.Message.Contains(pattern, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    pending.Push(inner);
                }
            }
            else if (current.InnerException is not null)
            {
                pending.Push(current.InnerException);
            }
        }

        return false;
    }
}

public sealed class AgentStaleStreamException : TimeoutException
{
    public AgentStaleStreamException()
        : base("The provider stream became stale.")
    {
    }
}
