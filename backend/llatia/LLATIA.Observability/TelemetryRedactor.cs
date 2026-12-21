using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using LLATIA.Trust;

namespace LLATIA.Observability;

public sealed record TelemetrySanitizationResult(
    IReadOnlyList<TelemetryAttribute> Attributes,
    int RejectedCount);

public sealed class TelemetryRedactor
{
    private const int MaximumAttributes = 32;
    private const int MaximumTextLength = 96;
    private readonly byte[] _identifierSalt = RandomNumberGenerator.GetBytes(32);

    private static readonly HashSet<string> AllowedKeys = new(StringComparer.Ordinal)
    {
        "session.id", "turn.id", "attempt.id", "attempt.number", "tool.id", "tool.name",
        "approval.id", "approval.kind", "provider.name", "provider.model", "component",
        "operation", "phase", "outcome", "status", "reason", "error.type", "error.hash",
        "error.frame", "mode", "transport", "backend", "profile", "source", "finish.reason",
        "input.tokens", "output.tokens", "reasoning.tokens", "cache.read_tokens",
        "cache.write_tokens", "cache.hit", "cost.usd", "api.calls", "retry.number",
        "retry.delay_ms", "queue.wait_ms", "duration.ms", "bytes", "count", "success",
        "compressed", "remote", "read_only", "integrity.status", "gc.generation",
        "gc.heap_bytes", "ui.frame_ms", "ui.queue_wait_ms", "export.enabled",
    };

    private static readonly HashSet<string> IdentifierKeys = new(StringComparer.Ordinal)
    {
        "session.id", "turn.id", "attempt.id", "tool.id", "approval.id",
    };

    private static readonly HashSet<string> HashedLabelKeys = new(StringComparer.Ordinal)
    {
        "tool.name", "provider.name", "provider.model", "backend", "profile", "source", "reason",
    };

    private static readonly HashSet<string> IntegerKeys = new(StringComparer.Ordinal)
    {
        "attempt.number", "input.tokens", "output.tokens", "reasoning.tokens",
        "cache.read_tokens", "cache.write_tokens", "api.calls", "retry.number",
        "retry.delay_ms", "queue.wait_ms", "bytes", "count", "gc.generation", "gc.heap_bytes",
    };

    private static readonly HashSet<string> NumberKeys = new(StringComparer.Ordinal)
    {
        "cost.usd", "duration.ms", "ui.frame_ms", "ui.queue_wait_ms",
    };

    private static readonly HashSet<string> BooleanKeys = new(StringComparer.Ordinal)
    {
        "cache.hit", "success", "compressed", "remote", "read_only", "export.enabled",
    };

    private static readonly HashSet<string> KnownOperations = new(StringComparer.Ordinal)
    {
        "agent.turn", "agent.session", "provider.response", "provider.usage", "provider.cache",
        "context.compress", "provider.attempt", "provider.retry", "tool.execute",
        "database.integrity", "database.write", "sandbox.receipt", "ui.submit_prompt",
        "remote.prompt_submit", "approval.request",
    };

    private static readonly HashSet<string> KnownPhases = new(StringComparer.Ordinal)
    {
        "start", "complete", "active", "recorded", "result", "scheduled", "pending",
    };

    private static readonly HashSet<string> KnownOutcomes = new(StringComparer.Ordinal)
    {
        "running", "ok", "incomplete", "error", "superseded", "interrupted", "compressed",
        "skipped", "cancelled", "canceled", "timeout", "timed_out", "timedout", "waiting",
        "resolved", "expired", "unavailable", "failed", "once", "session", "always", "deny",
        "denied", "allowed", "allow",
    };

    private static readonly HashSet<string> KnownLogCodes = new(StringComparer.Ordinal)
    {
        "runtime.unhandled_exception", "runtime.unobserved_task_exception",
    };

    private static readonly HashSet<string> KnownLevels = new(StringComparer.Ordinal)
    {
        "trace", "debug", "information", "warning", "error", "critical",
    };

    private static readonly HashSet<string> KnownExceptionTypes = new(StringComparer.Ordinal)
    {
        "exception", "systemexception", "applicationexception", "aggregateexception",
        "invalidoperationexception", "argumentexception", "argumentnullexception",
        "argumentoutofrangeexception", "operationcanceledexception", "taskcanceledexception",
        "timeoutexception", "ioexception", "invaliddataexception", "filenotfoundexception",
        "directorynotfoundexception", "endofstreamexception", "unauthorizedaccessexception",
        "objectdisposedexception", "notimplementedexception", "notsupportedexception",
        "formatexception", "jsonexception", "httprequestexception", "socketexception",
        "sqliteexception", "cryptographicexception", "securityexception", "externalexception",
        "comexception", "win32exception", "typeinitializationexception",
        "reflectiontypeloadexception", "nullreferenceexception", "keynotfoundexception",
        "outofmemoryexception", "stackoverflowexception", "accessviolationexception",
    };

    private static readonly Dictionary<string, HashSet<string>> ControlledAttributeValues =
        new(StringComparer.Ordinal)
        {
            ["approval.kind"] = new(StringComparer.Ordinal) { "tool", "execution_capability" },
            ["component"] = new(StringComparer.Ordinal)
            {
                "desktop", "database", "agent", "provider", "tool", "sandbox", "remote", "ui", "runtime",
            },
            ["mode"] = new(StringComparer.Ordinal) { "forced", "pressure", "remote", "local" },
            ["transport"] = new(StringComparer.Ordinal) { "websocket", "in_process" },
            ["integrity.status"] = new(StringComparer.Ordinal) { "ok", "failed" },
            ["finish.reason"] = new(StringComparer.Ordinal)
            {
                "stop", "length", "tool_calls", "content_filter", "error", "cancelled", "canceled",
            },
        };

    private static readonly string[] ForbiddenKeyFragments =
    {
        "body", "content", "prompt", "message", "text", "secret", "credential",
        "password", "payload", "stack", "path", "url", "user", "productivity", "score",
    };

    public TelemetrySanitizationResult Sanitize(
        IEnumerable<KeyValuePair<string, object?>>? attributes,
        string? sessionId = null)
    {
        var safe = new List<TelemetryAttribute>(MaximumAttributes);
        var rejected = 0;

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            safe.Add(StringAttribute("session.id", HashField("session.id", sessionId)));
        }

        if (attributes is null)
        {
            return new TelemetrySanitizationResult(safe, rejected);
        }

        foreach (var pair in attributes)
        {
            if (safe.Count >= MaximumAttributes)
            {
                rejected++;
                continue;
            }

            var key = pair.Key?.Trim().ToLowerInvariant() ?? string.Empty;
            if (!AllowedKeys.Contains(key)
                || ForbiddenKeyFragments.Any(fragment => key.Contains(fragment, StringComparison.Ordinal)))
            {
                rejected++;
                continue;
            }

            if (pair.Value is null)
            {
                continue;
            }

            if (TryAddTypedValue(key, pair.Value, safe))
            {
                continue;
            }

            if (pair.Value is string text)
            {
                AddPolicyString(key, text, safe, ref rejected);
                continue;
            }

            if (pair.Value is Enum value)
            {
                AddPolicyString(key, value.ToString(), safe, ref rejected);
                continue;
            }

            rejected++;
        }

        return new TelemetrySanitizationResult(safe, rejected);
    }

    public string SanitizeOperation(string? value) => ControlledOrHash("operation", value, KnownOperations);

    public string SanitizePhase(string? value) => ControlledOrHash("phase", value, KnownPhases);

    public string SanitizeOutcome(string? value) => ControlledOrHash("outcome", value, KnownOutcomes);

    public string SanitizeLogCode(string? value) => ControlledOrHash("log.code", value, KnownLogCodes);

    public string SanitizeLogLevel(string? value)
    {
        var normalized = Normalize(value);
        if (normalized == "warn")
        {
            normalized = "warning";
        }
        return KnownLevels.Contains(normalized) ? normalized : "information";
    }

    public IReadOnlyList<TelemetryAttribute> SafeException(Exception exception, string component)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var frame = new StackTrace(exception, false).GetFrames()?
            .Select(item => item.GetMethod())
            .Where(method => method?.DeclaringType?.Assembly.GetName().Name?.StartsWith("LLATIA", StringComparison.Ordinal) == true)
            .Select(method => method!.DeclaringType!.Name + "." + method.Name)
            .FirstOrDefault();
        var fingerprintMaterial = exception.GetType().FullName + "|" + exception.StackTrace;
        return Sanitize(new Dictionary<string, object?>
        {
            ["component"] = component,
            ["error.type"] = exception.GetType().Name,
            ["error.hash"] = HashPublic(fingerprintMaterial),
            ["error.frame"] = frame,
        }).Attributes;
    }

    public string HashIdentifier(string value) => HashField("identifier", value);

    public static string HashPublic(string? value)
        => "sha256:" + Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(value ?? string.Empty))).ToLowerInvariant();

    public static bool IsSafeSerialized(string text, params string[] forbiddenCanaries)
    {
        if (string.IsNullOrEmpty(text))
        {
            return true;
        }

        return !SecretRedactor.ContainsSecretShape(text)
               && !ContainsPathShape(text)
               && !forbiddenCanaries.Any(canary => !string.IsNullOrEmpty(canary)
                                                    && text.Contains(canary, StringComparison.OrdinalIgnoreCase));
    }

    private bool TryAddTypedValue(string key, object value, ICollection<TelemetryAttribute> target)
    {
        if (BooleanKeys.Contains(key) && value is bool boolean)
        {
            target.Add(new TelemetryAttribute(
                key,
                TelemetryWire.ValueKind(TelemetryValueKind.Boolean),
                BooleanValue: boolean));
            return true;
        }

        if (IntegerKeys.Contains(key))
        {
            if (value is byte or sbyte or short or ushort or int or uint or long)
            {
                target.Add(new TelemetryAttribute(
                    key,
                    TelemetryWire.ValueKind(TelemetryValueKind.Integer),
                    IntegerValue: Convert.ToInt64(value, CultureInfo.InvariantCulture)));
                return true;
            }
            if (value is ulong unsigned && unsigned <= long.MaxValue)
            {
                target.Add(new TelemetryAttribute(
                    key,
                    TelemetryWire.ValueKind(TelemetryValueKind.Integer),
                    IntegerValue: (long)unsigned));
                return true;
            }
        }

        if (NumberKeys.Contains(key) && value is float or double or decimal)
        {
            var number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            if (double.IsFinite(number))
            {
                target.Add(new TelemetryAttribute(
                    key,
                    TelemetryWire.ValueKind(TelemetryValueKind.Number),
                    NumberValue: number));
                return true;
            }
        }

        return false;
    }

    private void AddPolicyString(
        string key,
        string value,
        ICollection<TelemetryAttribute> target,
        ref int rejected)
    {
        var normalized = Normalize(value);
        if (normalized.Length == 0)
        {
            return;
        }

        if (IntegerKeys.Contains(key) || NumberKeys.Contains(key) || BooleanKeys.Contains(key))
        {
            rejected++;
            return;
        }

        string safe;
        if (IdentifierKeys.Contains(key) || HashedLabelKeys.Contains(key))
        {
            safe = HashField(key, value);
        }
        else if (key == "operation")
        {
            safe = SanitizeOperation(value);
        }
        else if (key == "phase")
        {
            safe = SanitizePhase(value);
        }
        else if (key is "outcome" or "status")
        {
            safe = SanitizeOutcome(value);
        }
        else if (key == "error.type")
        {
            safe = KnownExceptionTypes.Contains(normalized) && !ContainsSensitiveShape(value)
                ? normalized
                : PublicHashPattern.IsMatch(normalized) ? normalized : HashPublic("type|" + value);
        }
        else if (key == "error.frame")
        {
            safe = PublicHashPattern.IsMatch(normalized)
                ? normalized
                : HashPublic("frame|" + value);
        }
        else if (key == "error.hash")
        {
            safe = PublicHashPattern.IsMatch(normalized)
                ? normalized
                : HashPublic(value);
        }
        else if (ControlledAttributeValues.TryGetValue(key, out var controlled))
        {
            safe = controlled.Contains(normalized) && !ContainsSensitiveShape(value)
                ? normalized
                : HashField(key, value);
        }
        else if (key == "component" && KnownOperations.Contains(normalized))
        {
            safe = normalized;
        }
        else
        {
            safe = HashField(key, value);
        }

        target.Add(StringAttribute(key, safe));
    }

    private string ControlledOrHash(string field, string? value, IReadOnlySet<string> controlled)
    {
        var normalized = Normalize(value);
        if (normalized.Length == 0)
        {
            return "unknown";
        }
        return controlled.Contains(normalized) && !ContainsSensitiveShape(value!)
            ? normalized
            : HashField(field, value!);
    }

    private string HashField(string field, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(field + "\0" + value);
        var combined = new byte[_identifierSalt.Length + bytes.Length];
        Buffer.BlockCopy(_identifierSalt, 0, combined, 0, _identifierSalt.Length);
        Buffer.BlockCopy(bytes, 0, combined, _identifierSalt.Length, bytes.Length);
        return "id_" + Convert.ToHexString(SHA256.HashData(combined))[..16].ToLowerInvariant();
    }

    private static string Normalize(string? value)
    {
        var normalized = value?.Trim().ToLowerInvariant() ?? string.Empty;
        return normalized.Length <= MaximumTextLength ? normalized : normalized[..MaximumTextLength];
    }

    private static bool ContainsSensitiveShape(string value)
        => ContainsPathShape(value) || SecretRedactor.ContainsSecretShape(value);

    private static bool ContainsPathShape(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var normalized = value.Trim();
        return normalized.Contains("..", StringComparison.Ordinal)
               || normalized.Contains("file:", StringComparison.OrdinalIgnoreCase)
               || DrivePathPattern.IsMatch(normalized)
               || HomePathPattern.IsMatch(normalized)
               || RelativePathPattern.IsMatch(normalized)
               || EncodedSeparatorPattern.IsMatch(normalized);
    }

    private static TelemetryAttribute StringAttribute(string key, string value)
        => new(key, TelemetryWire.ValueKind(TelemetryValueKind.String), StringValue: value);

    private static readonly Regex PublicHashPattern = new(
        "^sha256:[a-f0-9]{64}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex DrivePathPattern = new(
        "(?:^|[\\s\"'])(?:[a-z]:[\\\\/]|\\\\\\\\)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HomePathPattern = new(
        "(?:^|[\\s\"'])(?:~[\\\\/]+|/(?:home|users|var|tmp|etc|private)/)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RelativePathPattern = new(
        "(?:^|[\\s\"'])(?:[a-z0-9_.-]+[\\\\/]+){1,}[a-z0-9_.-]+(?:$|[\\s\"'])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex EncodedSeparatorPattern = new(
        "%2f|%5c",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);
}
