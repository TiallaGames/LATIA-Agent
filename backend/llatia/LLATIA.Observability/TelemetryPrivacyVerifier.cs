using System.Text.Json;

namespace LLATIA.Observability;

public sealed record TelemetryPrivacyVerificationResult(
    bool Passed,
    int RejectedFields,
    IReadOnlyList<string> Checks,
    string PolicyVersion);

public static class TelemetryPrivacyVerifier
{
    public const string BodyCanary = "P1-07-CANARY-BODY-DO-NOT-EXPORT";
    public const string SecretCanary = "sk-proj-" + "P107CanarySecret123456789";
    public const string PathCanary = @"C:\Users\Alice\private\notes.txt";

    private static readonly string[] StringEntryKeys =
    {
        "session.id", "turn.id", "attempt.id", "tool.id", "tool.name", "approval.id",
        "approval.kind", "provider.name", "provider.model", "component", "operation", "phase",
        "outcome", "status", "reason", "error.type", "error.hash", "error.frame", "mode",
        "transport", "backend", "profile", "source", "finish.reason", "integrity.status",
    };

    public static TelemetryPrivacyVerificationResult VerifyRedactor()
    {
        var redactor = new TelemetryRedactor();
        var fields = new List<TelemetryAttribute>();
        var rejected = 0;
        foreach (var key in StringEntryKeys)
        {
            foreach (var canary in new[] { BodyCanary, SecretCanary, PathCanary })
            {
                var sanitized = redactor.Sanitize(new Dictionary<string, object?> { [key] = canary });
                fields.AddRange(sanitized.Attributes);
                rejected += sanitized.RejectedCount;
            }
        }

        var forbiddenKeyResult = redactor.Sanitize(new Dictionary<string, object?>
        {
            ["prompt.body"] = BodyCanary,
            ["message.content"] = BodyCanary,
            ["productivity.score"] = 100,
            ["unknown.field"] = PathCanary,
            ["input.tokens"] = 42L,
        }, "session-canary");
        fields.AddRange(forbiddenKeyResult.Attributes);
        rejected += forbiddenKeyResult.RejectedCount;

        var directEntryResults = new[]
        {
            redactor.SanitizeOperation(BodyCanary), redactor.SanitizeOperation(SecretCanary),
            redactor.SanitizeOperation(PathCanary), redactor.SanitizePhase(BodyCanary),
            redactor.SanitizePhase(SecretCanary), redactor.SanitizePhase(PathCanary),
            redactor.SanitizeOutcome(BodyCanary), redactor.SanitizeOutcome(SecretCanary),
            redactor.SanitizeOutcome(PathCanary), redactor.SanitizeLogCode(BodyCanary),
            redactor.SanitizeLogCode(SecretCanary), redactor.SanitizeLogCode(PathCanary),
            redactor.SanitizeLogLevel(BodyCanary), redactor.SanitizeLogLevel(SecretCanary),
            redactor.SanitizeLogLevel(PathCanary),
        };

        var knownWireValues = new[]
        {
            redactor.SanitizeOperation("agent.turn"),
            redactor.SanitizePhase("complete"),
            redactor.SanitizeOutcome("ok"),
            redactor.SanitizeLogCode("runtime.unhandled_exception"),
            redactor.SanitizeLogLevel("critical"),
        };
        var customLabels = redactor.Sanitize(new Dictionary<string, object?>
        {
            ["provider.model"] = "custom-model",
            ["tool.name"] = "custom-tool",
            ["source"] = "custom-source",
            ["reason"] = "custom-reason",
        });
        fields.AddRange(customLabels.Attributes);

        var serialized = JsonSerializer.Serialize(new
        {
            Fields = fields,
            DirectEntryResults = directEntryResults,
            KnownWireValues = knownWireValues,
        });
        var safe = TelemetryRedactor.IsSafeSerialized(
            serialized,
            BodyCanary,
            SecretCanary,
            PathCanary);
        var knownPreserved = knownWireValues.SequenceEqual(new[]
        {
            "agent.turn", "complete", "ok", "runtime.unhandled_exception", "critical",
        });
        var labelsHashed = customLabels.Attributes.Count == 4
                           && customLabels.Attributes.All(field =>
                               field.StringValue?.StartsWith("id_", StringComparison.Ordinal) == true);
        var typedCountPreserved = fields.Any(field => field.Key == "input.tokens" && field.IntegerValue == 42);
        var personalScoreBlocked = fields.All(field => !field.Key.Contains("score", StringComparison.Ordinal));
        var checks = new List<string>
        {
            safe ? "all-string-entry-canaries-blocked" : "string-entry-canary-retained",
            knownPreserved ? "controlled-wire-values-preserved" : "controlled-wire-values-changed",
            labelsHashed ? "external-labels-hashed" : "external-label-hash-missing",
            typedCountPreserved ? "typed-count-preserved" : "typed-count-missing",
            personalScoreBlocked ? "personal-score-blocked" : "personal-score-retained",
        };

        return new TelemetryPrivacyVerificationResult(
            safe && knownPreserved && labelsHashed && typedCountPreserved && personalScoreBlocked,
            rejected,
            checks,
            TelemetrySchema.Version);
    }

    public static bool VerifySnapshot(TelemetrySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var json = JsonSerializer.Serialize(snapshot);
        return TelemetryRedactor.IsSafeSerialized(json, BodyCanary, SecretCanary, PathCanary)
               && !json.Contains("productivity.score", StringComparison.OrdinalIgnoreCase)
               && !json.Contains("message.content", StringComparison.OrdinalIgnoreCase)
               && !json.Contains("prompt.body", StringComparison.OrdinalIgnoreCase);
    }
}
