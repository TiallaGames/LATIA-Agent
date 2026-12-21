
using System.Text.Json.Nodes;
using LLATIA.Agent.Sandbox;
using LLATIA.Trust;

namespace LLATIA.Agent.Engine;

public sealed record ToolCall(
    string Id,
    string Name,
    JsonObject Arguments,
    string RawArguments);

public sealed record ToolExecutionContext(
    string SessionId,
    string WorkingDirectory,
    int Iteration,
    bool IsCron = false,
    string ExecutionProfileId = ExecutionProfile.WorkspaceWriteProfileId,
    ExecutionCapability ExecutionCapabilities = ExecutionCapability.WorkspaceWriteDefault,
    string? WorkspaceRoot = null,
    bool SafetyTwinPolicyAuthorized = false,
    bool RequireExplicitMutationApproval = false,
    string? TurnId = null)
{
    public string SandboxRoot => string.IsNullOrWhiteSpace(WorkspaceRoot)
        ? WorkingDirectory
        : WorkspaceRoot;

    public bool HasExecutionCapability(ExecutionCapability capability) =>
        (ExecutionCapabilities & capability) == capability;
}

public sealed record ToolOutputRiskMetadata(
    string Risk,
    IReadOnlyList<string> Findings,
    bool Redacted = false);

public sealed record ToolContentTrustEnvelope(
    TrustLineage Lineage,
    string DataClassification,
    IReadOnlyList<string> TaintLabels,
    IReadOnlyList<string> ScannerFindings);

public sealed record ToolResult(
    string Content,
    bool IsError = false,
    JsonObject? EventPayload = null,
    ToolOutputRiskMetadata? OutputRisk = null,
    ToolContentTrustEnvelope? TrustEnvelope = null,
    string? ArtifactContent = null);

public interface IToolCatalogVersionProvider
{
    bool TryGetCatalogVersion(out long version);
}

public enum ToolSchemaTaskClass
{
    Standard,
    Compact,
    ToolHeavy,
}

public sealed record ToolSchemaBudgetContext(
    string TaskText,
    string Model,
    int ContextLength);

public interface IAdaptiveToolSchemaDispatcher
{
    void ConfigureSchemaBudget(ToolSchemaBudgetContext context);
}

public sealed record ToolCatalogSnapshotMetadata(
    long Version,
    string Fingerprint,
    int TotalSchemaTokens,
    int VisibleSchemaTokens,
    int BudgetTokens,
    ToolSchemaTaskClass TaskClass,
    bool ProgressiveDisclosureActive);

public interface IToolCatalogSnapshotProvider
{
    ToolCatalogSnapshotMetadata GetCatalogSnapshotMetadata();
}

internal static class ToolResultContentLimiter
{
    public static ToolResult Apply(ToolResult result, int maximumCharacters)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.Content.Length <= maximumCharacters
            ? result
            : result with
            {
                Content = Limit(result.Content, maximumCharacters),
                ArtifactContent = result.ArtifactContent ?? result.Content,
            };
    }

    public static string Limit(string content, int maximumCharacters)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (maximumCharacters <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumCharacters));
        }

        if (content.Length <= maximumCharacters)
        {
            return content;
        }

        if (TryLimitJsonObject(content, maximumCharacters, out var structured))
        {
            return structured;
        }

        string? best = null;
        var low = 0;
        var high = Math.Min(content.Length, maximumCharacters);
        while (low <= high)
        {
            var previewCharacters = low + ((high - low) / 2);
            var candidate = BuildEnvelope(content, previewCharacters);
            if (candidate.Length <= maximumCharacters)
            {
                best = candidate;
                low = previewCharacters + 1;
            }
            else
            {
                high = previewCharacters - 1;
            }
        }

        if (best is not null)
        {
            return best;
        }

        return "0";
    }

    private static bool TryLimitJsonObject(
        string content,
        int maximumCharacters,
        out string bounded)
    {
        bounded = string.Empty;
        JsonObject? payload;
        try
        {
            payload = JsonNode.Parse(content) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }

        if (payload is null)
        {
            return false;
        }

        payload["_result_truncated"] = true;
        payload["_original_result_characters"] = content.Length;
        for (var attempt = 0; attempt < 256; attempt++)
        {
            var candidate = payload.ToJsonString();
            if (candidate.Length <= maximumCharacters)
            {
                bounded = candidate;
                return true;
            }

            var location = FindLargestString(payload);
            if (location is null || location.Value.Length == 0)
            {
                return false;
            }

            if (TryShrinkStringToFit(
                    payload,
                    location,
                    maximumCharacters,
                    out candidate))
            {
                bounded = candidate;
                return true;
            }

            location.Set(string.Empty);
        }

        return false;
    }

    private static bool TryShrinkStringToFit(
        JsonObject payload,
        JsonStringLocation location,
        int maximumCharacters,
        out string bounded)
    {
        bounded = string.Empty;
        string? best = null;
        var low = 0;
        var high = Math.Max(0, location.Value.Length - 1);
        while (low <= high)
        {
            var retainedCharacters = low + ((high - low) / 2);
            location.Set(BuildStringPreview(location.Value, retainedCharacters));
            var candidate = payload.ToJsonString();
            if (candidate.Length <= maximumCharacters)
            {
                best = candidate;
                low = retainedCharacters + 1;
            }
            else
            {
                high = retainedCharacters - 1;
            }
        }

        if (best is null)
        {
            return false;
        }

        bounded = best;
        return true;
    }

    private static JsonStringLocation? FindLargestString(JsonNode node)
    {
        JsonStringLocation? largest = null;
        Visit(node);
        return largest;

        void Visit(JsonNode? current)
        {
            switch (current)
            {
                case JsonObject jsonObject:
                    foreach (var property in jsonObject)
                    {
                        if (TryReadString(property.Value, out var value))
                        {
                            Consider(new JsonStringLocation(
                                jsonObject,
                                property.Key,
                                null,
                                -1,
                                value));
                        }
                        else
                        {
                            Visit(property.Value);
                        }
                    }

                    break;

                case JsonArray jsonArray:
                    for (var index = 0; index < jsonArray.Count; index++)
                    {
                        if (TryReadString(jsonArray[index], out var value))
                        {
                            Consider(new JsonStringLocation(
                                null,
                                null,
                                jsonArray,
                                index,
                                value));
                        }
                        else
                        {
                            Visit(jsonArray[index]);
                        }
                    }

                    break;
            }
        }

        void Consider(JsonStringLocation candidate)
        {
            if (largest is null || candidate.Value.Length > largest.Value.Length)
            {
                largest = candidate;
            }
        }
    }

    private static bool TryReadString(JsonNode? node, out string value)
    {
        if (node is JsonValue jsonValue
            && jsonValue.TryGetValue<string>(out var text)
            && text is not null)
        {
            value = text;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static string BuildStringPreview(string content, int previewCharacters)
    {
        const string marker = "\n[… tool result field truncated …]\n";
        var headCharacters = Math.Min(
            content.Length,
            (int)Math.Ceiling(previewCharacters * 0.6));
        var tailCharacters = Math.Min(
            content.Length - headCharacters,
            previewCharacters - headCharacters);
        return content[..headCharacters]
               + marker
               + (tailCharacters == 0 ? string.Empty : content[^tailCharacters..]);
    }

    private static string BuildEnvelope(string content, int previewCharacters)
    {
        var headCharacters = Math.Min(
            content.Length,
            (int)Math.Ceiling(previewCharacters * 0.6));
        var tailCharacters = Math.Min(
            content.Length - headCharacters,
            previewCharacters - headCharacters);
        var payload = new JsonObject
        {
            ["_truncated"] = true,
            ["_original_characters"] = content.Length,
            ["_content_head"] = content[..headCharacters],
            ["_content_tail"] = tailCharacters == 0
                ? string.Empty
                : content[^tailCharacters..],
        };
        return payload.ToJsonString();
    }

    private sealed record JsonStringLocation(
        JsonObject? ObjectParent,
        string? PropertyName,
        JsonArray? ArrayParent,
        int ArrayIndex,
        string Value)
    {
        public void Set(string value)
        {
            if (ObjectParent is not null)
            {
                ObjectParent[PropertyName!] = value;
                return;
            }

            ArrayParent![ArrayIndex] = value;
        }
    }
}

public interface IToolDispatcher
{
    IReadOnlyList<JsonObject> Schemas { get; }

    ValueTask<ToolResult> ExecuteAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default);
}

public interface IToolPreflightDispatcher
{
    ValueTask<ToolResult?> PrepareAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default);

    ValueTask ReleaseAsync(
        ToolCall call,
        ToolExecutionContext context);
}

public enum ToolParallelismKind
{
    Sequential = 0,
    ParallelSafe = 1,
    PathScoped = 2,
}

public sealed record ToolParallelismDecision(
    ToolParallelismKind Kind,
    string? Scope = null)
{
    public static ToolParallelismDecision Sequential { get; } =
        new(ToolParallelismKind.Sequential);

    public static ToolParallelismDecision Concurrent { get; } =
        new(ToolParallelismKind.ParallelSafe);

    public static ToolParallelismDecision ForPath(string path)
        => new(ToolParallelismKind.PathScoped, path);
}

public interface IToolParallelismDispatcher
{
    ToolParallelismDecision GetParallelism(
        ToolCall call,
        ToolExecutionContext context);
}

public sealed class EmptyToolDispatcher : IToolDispatcher
{
    public static EmptyToolDispatcher Instance { get; } = new();

    private EmptyToolDispatcher()
    {
    }

    public IReadOnlyList<JsonObject> Schemas { get; } = Array.Empty<JsonObject>();

    public ValueTask<ToolResult> ExecuteAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(
            new ToolResult($"Tool '{call.Name}' is not registered.", IsError: true));
    }
}
