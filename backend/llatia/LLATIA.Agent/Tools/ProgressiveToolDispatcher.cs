
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LLATIA.Agent.Context;
using LLATIA.Agent.Engine;
using LLATIA.Agent.SafetyTwin;

namespace LLATIA.Agent.Tools;

public enum ProgressiveToolSearchMode
{
    Auto,
    On,
    Off,
}

public sealed record ProgressiveToolSearchOptions
{
    public ProgressiveToolSearchMode Mode { get; init; } = ProgressiveToolSearchMode.Auto;

    public double ThresholdPercent { get; init; } = 10;

    public int ContextLength { get; init; } = 200_000;

    public int DefaultLimit { get; init; } = 5;

    public int MaximumLimit { get; init; } = 20;

    public int MaximumQueries { get; init; } = 10;

    public int MaximumDescribeNames { get; init; } = 10;

    public int MinimumSchemaBudgetTokens { get; init; } = 1_536;

    public int MaximumSchemaBudgetTokens { get; init; } = 32_000;

    internal void Validate()
    {
        if (ThresholdPercent is < 0 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(ThresholdPercent));
        }

        if (ContextLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(ContextLength));
        }

        if (DefaultLimit < 1 || MaximumLimit < DefaultLimit || MaximumLimit > 50)
        {
            throw new ArgumentOutOfRangeException(nameof(DefaultLimit));
        }

        if (MaximumQueries is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(MaximumQueries));
        }
        if (MaximumDescribeNames is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(MaximumDescribeNames));
        }

        if (MinimumSchemaBudgetTokens < 256
            || MaximumSchemaBudgetTokens < MinimumSchemaBudgetTokens)
        {
            throw new ArgumentOutOfRangeException(nameof(MinimumSchemaBudgetTokens));
        }
    }
}

public sealed partial class ProgressiveToolDispatcher :
    IToolDispatcher,
    IToolPreflightDispatcher,
    IToolParallelismDispatcher,
    ISafetyTwinDispatcher,
    IToolCatalogVersionProvider,
    IAdaptiveToolSchemaDispatcher,
    IToolCatalogSnapshotProvider
{
    public const string SearchToolName = "tool_search";
    public const string DescribeToolName = "tool_describe";
    public const string CallToolName = "tool_call";

    private static readonly IReadOnlySet<string> BridgeNames = new HashSet<string>(
        [SearchToolName, DescribeToolName, CallToolName],
        StringComparer.Ordinal);
    private static readonly IReadOnlySet<string> AlwaysVisibleToolNames = new HashSet<string>(
        ["clarify", "ask_user"],
        StringComparer.Ordinal);

    private readonly IToolDispatcher _inner;
    private readonly ProgressiveToolSearchOptions _options;
    private readonly Func<string, bool> _isDeferrable;
    private readonly object _catalogGate = new();
    private CatalogSnapshot? _cachedCatalog;
    private BudgetProfile _budgetProfile;
    private long _profileRevision;

    public ProgressiveToolDispatcher(
        IToolDispatcher inner,
        ProgressiveToolSearchOptions? options = null,
        Func<string, bool>? isDeferrable = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _options = options ?? new ProgressiveToolSearchOptions();
        _options.Validate();
        _isDeferrable = isDeferrable ?? (static name =>
            !AlwaysVisibleToolNames.Contains(name) && !BridgeNames.Contains(name));
        _budgetProfile = BudgetProfile.Create(
            string.Empty,
            string.Empty,
            _options.ContextLength,
            _options);
    }

    public IReadOnlyList<JsonObject> Schemas => Assemble().VisibleSchemas;

    public bool HasSafetyTwin =>
        _inner is ISafetyTwinDispatcher { HasSafetyTwin: true };

    public void ConfigureSchemaBudget(ToolSchemaBudgetContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var profile = BudgetProfile.Create(
            context.TaskText,
            context.Model,
            context.ContextLength,
            _options);
        lock (_catalogGate)
        {
            if (profile == _budgetProfile)
            {
                return;
            }

            _budgetProfile = profile;
            _profileRevision++;
            _cachedCatalog = null;
        }
    }

    public ToolCatalogSnapshotMetadata GetCatalogSnapshotMetadata()
        => Assemble().Metadata;

    public bool TryGetCatalogVersion(out long version)
    {
        version = Assemble().Metadata.Version;
        return true;
    }

    public ValueTask<ToolResult> ExecuteAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        return call.Name switch
        {
            SearchToolName => SearchAsync(call, cancellationToken),
            DescribeToolName => DescribeAsync(call, cancellationToken),
            CallToolName => CallDeferredAsync(call, context, cancellationToken),
            _ => _inner.ExecuteAsync(call, context, cancellationToken),
        };
    }

    public ValueTask<ToolResult?> PrepareAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        if (BridgeNames.Contains(call.Name))
        {
            if (call.Name != CallToolName)
            {
                return ValueTask.FromResult<ToolResult?>(null);
            }
        }
        else
        {
            return _inner is IToolPreflightDispatcher preflight
                ? preflight.PrepareAsync(call, context, cancellationToken)
                : ValueTask.FromResult<ToolResult?>(null);
        }

        var parsed = ResolveDeferredCall(call);
        if (parsed.Error is not null)
        {
            return ValueTask.FromResult<ToolResult?>(parsed.Error);
        }

        return _inner is IToolPreflightDispatcher innerPreflight
            ? innerPreflight.PrepareAsync(parsed.Call!, context, cancellationToken)
            : ValueTask.FromResult<ToolResult?>(null);
    }

    public ValueTask ReleaseAsync(
        ToolCall call,
        ToolExecutionContext context)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        if (_inner is not IToolPreflightDispatcher preflight)
        {
            return ValueTask.CompletedTask;
        }

        if (BridgeNames.Contains(call.Name) && call.Name != CallToolName)
        {
            return ValueTask.CompletedTask;
        }

        if (call.Name != CallToolName)
        {
            return preflight.ReleaseAsync(call, context);
        }

        var deferred = ResolveDeferredCallForRelease(call);
        return deferred is null
            ? ValueTask.CompletedTask
            : preflight.ReleaseAsync(deferred, context);
    }

    public ToolParallelismDecision GetParallelism(
        ToolCall call,
        ToolExecutionContext context)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        if (call.Name is SearchToolName or DescribeToolName)
        {
            return ToolParallelismDecision.Concurrent;
        }

        if (call.Name == CallToolName)
        {
            var parsed = ResolveDeferredCall(call);
            return parsed.Error is null && _inner is IToolParallelismDispatcher innerParallelism
                ? innerParallelism.GetParallelism(parsed.Call!, context)
                : ToolParallelismDecision.Sequential;
        }

        return _inner is IToolParallelismDispatcher parallelism
            ? parallelism.GetParallelism(call, context)
            : ToolParallelismDecision.Sequential;
    }

    private ValueTask<ToolResult> SearchAsync(
        ToolCall call,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var legacySingleQuery = call.Arguments["queries"] is null;
        var queries = StringArray(call.Arguments, "queries", "query");
        if (queries.Count == 0)
        {
            return ValueTask.FromResult(Error(
                "invalid_arguments",
                "tool_search requires queries with at least one non-empty string."));
        }
        if (queries.Count > _options.MaximumQueries)
        {
            return ValueTask.FromResult(Error(
                "too_many_queries",
                $"tool_search received {queries.Count} queries; the maximum is {_options.MaximumQueries}."));
        }

        var snapshot = Assemble();
        if (!snapshot.Active)
        {
            return ValueTask.FromResult(Error(
                "tool_search_inactive",
                "Progressive tool search is not active for the current catalog."));
        }

        var requestedLimit = Integer(call.Arguments, "limit") ?? _options.DefaultLimit;
        var limit = Math.Clamp(requestedLimit, 1, _options.MaximumLimit);
        var results = new JsonArray();
        var sharedTools = new JsonObject();
        JsonArray? legacyMatches = null;
        var availableSources = snapshot.Deferred.Values
            .Select(entry => entry.Source)
            .Where(source => !string.IsNullOrWhiteSpace(source))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(source => source, StringComparer.Ordinal)
            .Take(50)
            .Select(source => (JsonNode)source)
            .ToArray();
        foreach (var query in queries)
        {
            var queryTokens = Tokens(query);
            var matches = snapshot.Deferred.Values
                .Select(entry => new { Entry = entry, Score = Score(entry, query, queryTokens) })
                .Where(item => item.Score > 0)
                .OrderByDescending(item => item.Score)
                .ThenBy(item => item.Entry.Name, StringComparer.Ordinal)
                .Take(limit)
                .Select(item => item.Entry)
                .ToArray();
            var group = new JsonObject
            {
                ["query"] = query,
                ["matches"] = new JsonArray(matches.Select(match => (JsonNode)match.Name).ToArray()),
            };
            if (matches.Length == 0 && availableSources.Length > 0)
            {
                group["available_sources"] = new JsonArray(
                    availableSources.Select(source => source.DeepClone()).ToArray());
                group["hint"] = "No lexical match was found. Retry with a source/service name plus a concrete action before concluding the capability is unavailable.";
            }
            results.Add(group);

            if (legacySingleQuery && legacyMatches is null)
            {
                legacyMatches = new JsonArray(matches.Select(match => (JsonNode)new JsonObject
                {
                    ["name"] = match.Name,
                    ["description"] = match.Description.Length <= 400
                        ? match.Description
                        : match.Description[..400],
                    ["source"] = match.Source,
                }).ToArray());
            }

            foreach (var match in matches)
            {
                sharedTools[match.Name] ??= SearchMetadata(match);
            }
        }

        var payload = new JsonObject
        {
            ["queries"] = new JsonArray(queries.Select(query => (JsonNode)query).ToArray()),
            ["limit_per_query"] = limit,
            ["results"] = results,
            ["tools"] = sharedTools,
            ["deferred_count"] = snapshot.Deferred.Count,
        };
        if (legacySingleQuery)
        {
            payload["query"] = queries[0];
            payload["matches"] = legacyMatches ?? new JsonArray();
        }
        return ValueTask.FromResult(Json(payload));
    }

    private ValueTask<ToolResult> DescribeAsync(
        ToolCall call,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var legacySingleName = call.Arguments["names"] is null;
        var names = StringArray(call.Arguments, "names", "name");
        if (names.Count == 0)
        {
            return ValueTask.FromResult(Error(
                "invalid_arguments",
                "tool_describe requires names with at least one exact tool name."));
        }
        if (names.Count > _options.MaximumDescribeNames)
        {
            return ValueTask.FromResult(Error(
                "too_many_names",
                $"tool_describe received {names.Count} names; the maximum is {_options.MaximumDescribeNames}."));
        }

        var snapshot = Assemble();
        if (!snapshot.Active)
        {
            return ValueTask.FromResult(Error(
                "tool_search_inactive",
                "Progressive tool search is not active for the current catalog."));
        }

        if (legacySingleName)
        {
            var name = names[0];
            return snapshot.Deferred.TryGetValue(name, out var legacyEntry)
                ? ValueTask.FromResult(Json(new JsonObject
                {
                    ["name"] = legacyEntry.Name,
                    ["source"] = legacyEntry.Source,
                    ["schema"] = legacyEntry.Schema.DeepClone(),
                }))
                : ValueTask.FromResult(Error(
                    "unknown_deferred_tool",
                    $"'{SafeName(name)}' is not a deferred tool in the current catalog."));
        }

        var tools = new JsonObject();
        var notFound = new JsonArray();
        var errors = new JsonObject();
        foreach (var name in names)
        {
            if (snapshot.Deferred.TryGetValue(name, out var entry))
            {
                tools[name] = new JsonObject
                {
                    ["source"] = entry.Source,
                    ["schema"] = entry.Schema.DeepClone(),
                };
            }
            else if (BridgeNames.Contains(name)
                     || snapshot.VisibleSchemas.Any(schema => string.Equals(
                         SchemaName(schema),
                         name,
                         StringComparison.Ordinal)))
            {
                errors[name] = $"'{SafeName(name)}' is already visible; call it directly.";
            }
            else
            {
                notFound.Add(name);
            }
        }

        var payload = new JsonObject { ["tools"] = tools };
        if (notFound.Count > 0)
        {
            payload["not_found"] = notFound;
            payload["hint"] = "Names in not_found are not available in the current catalog. Re-run tool_search to refresh or check spelling.";
        }
        if (errors.Count > 0)
        {
            payload["errors"] = errors;
        }
        return ValueTask.FromResult(Json(payload));
    }

    private async ValueTask<ToolResult> CallDeferredAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var parsed = ResolveDeferredCall(call);
        if (parsed.Error is not null)
        {
            return parsed.Error;
        }

        try
        {
            var result = await _inner.ExecuteAsync(
                parsed.Call!,
                context,
                cancellationToken).ConfigureAwait(false);
            var payload = result.EventPayload is null
                ? new JsonObject()
                : (JsonObject)result.EventPayload.DeepClone();
            payload["deferred_tool"] = parsed.Call!.Name;
            return result with { EventPayload = payload };
        }
        finally
        {
            if (_inner is IToolPreflightDispatcher preflight)
            {
                await preflight.ReleaseAsync(parsed.Call!, context).ConfigureAwait(false);
            }
        }
    }

    private DeferredCallResolution ResolveDeferredCall(ToolCall outer)
    {
        var name = String(outer.Arguments, "name")?.Trim();
        if (string.IsNullOrWhiteSpace(name) || BridgeNames.Contains(name))
        {
            return DeferredCallResolution.Fail(Error(
                "invalid_arguments",
                "tool_call requires a non-bridge deferred tool name."));
        }

        if (outer.Arguments["arguments"] is not JsonObject arguments)
        {
            return DeferredCallResolution.Fail(Error(
                "invalid_arguments",
                "tool_call arguments must be a JSON object."));
        }

        var snapshot = Assemble();
        if (!snapshot.Active || !snapshot.Deferred.ContainsKey(name))
        {
            return DeferredCallResolution.Fail(Error(
                "unknown_deferred_tool",
                $"'{SafeName(name)}' is not callable through progressive tool search."));
        }

        var clonedArguments = (JsonObject)arguments.DeepClone();
        return DeferredCallResolution.Success(new ToolCall(
            outer.Id,
            name,
            clonedArguments,
            clonedArguments.ToJsonString()));
    }

    private static ToolCall? ResolveDeferredCallForRelease(ToolCall outer)
    {
        var name = String(outer.Arguments, "name")?.Trim();
        if (string.IsNullOrWhiteSpace(name)
            || BridgeNames.Contains(name)
            || outer.Arguments["arguments"] is not JsonObject arguments)
        {
            return null;
        }

        var clonedArguments = (JsonObject)arguments.DeepClone();
        return new ToolCall(
            outer.Id,
            name,
            clonedArguments,
            clonedArguments.ToJsonString());
    }

    private CatalogSnapshot Assemble()
    {
        lock (_catalogGate)
        {
            long sourceVersion = 0;
            var hasSourceVersion = _inner is IToolCatalogVersionProvider versioned
                                   && versioned.TryGetCatalogVersion(out sourceVersion);
            if (hasSourceVersion
                && _cachedCatalog is { } versionedCache
                && versionedCache.SourceVersion == sourceVersion
                && versionedCache.ProfileRevision == _profileRevision)
            {
                return versionedCache;
            }

            var sourceSchemas = _inner.Schemas;
            var serialized = sourceSchemas
                .Select(schema => new SerializedSchema(
                    SchemaName(schema),
                    schema.ToJsonString()))
                .OrderBy(item => item.Name, StringComparer.Ordinal)
                .ThenBy(item => item.Json, StringComparer.Ordinal)
                .ToArray();
            var sourceFingerprint = PromptComponentFingerprint.Compute(
                serialized.Select(item => item.Json));
            if (!hasSourceVersion
                && _cachedCatalog is { } fingerprintCache
                && fingerprintCache.ProfileRevision == _profileRevision
                && string.Equals(
                    fingerprintCache.SourceFingerprint,
                    sourceFingerprint,
                    StringComparison.Ordinal))
            {
                return fingerprintCache;
            }

            var schemas = sourceSchemas
                .Select(schema => (JsonObject)schema.DeepClone())
                .ToArray();
            var tokensByName = serialized
                .GroupBy(item => item.Name, StringComparer.Ordinal)
                .ToDictionary(
                    group => group.Key,
                    group => group.Sum(item => EstimateTokens(item.Json)),
                    StringComparer.Ordinal);
            var totalSchemaTokens = serialized.Sum(item => EstimateTokens(item.Json));
            var deferred = schemas
                .Select(schema => ToCatalogEntry(
                    schema,
                    tokensByName.GetValueOrDefault(SchemaName(schema))))
                .Where(entry => entry is not null && _isDeferrable(entry.Name))
                .Select(entry => entry!)
                .ToDictionary(entry => entry.Name, StringComparer.Ordinal);
            var hasExistingBridge = schemas.Any(schema => BridgeNames.Contains(SchemaName(schema)));
            var active = deferred.Count > 0
                         && !hasExistingBridge
                         && (_options.Mode == ProgressiveToolSearchMode.On
                             || _options.Mode == ProgressiveToolSearchMode.Auto
                             && totalSchemaTokens > _budgetProfile.BudgetTokens);
            IReadOnlyList<JsonObject> visible;
            if (!active)
            {
                visible = schemas;
                deferred = new Dictionary<string, CatalogEntry>(StringComparer.Ordinal);
            }
            else
            {
                visible = schemas
                    .Where(schema => !deferred.ContainsKey(SchemaName(schema)))
                    .Concat(BridgeSchemas(deferred.Count))
                    .OrderBy(SchemaName, StringComparer.Ordinal)
                    .ToArray();
            }

            var visibleTokens = visible.Sum(schema => EstimateTokens(schema.ToJsonString()));
            var effectiveFingerprint = PromptComponentFingerprint.Compute(
            [
                sourceFingerprint,
                _budgetProfile.BudgetTokens.ToString(CultureInfo.InvariantCulture),
                _budgetProfile.TaskClass.ToString(),
                active.ToString(CultureInfo.InvariantCulture),
            ]);
            var metadata = new ToolCatalogSnapshotMetadata(
                FingerprintVersion(effectiveFingerprint),
                effectiveFingerprint,
                totalSchemaTokens,
                visibleTokens,
                _budgetProfile.BudgetTokens,
                _budgetProfile.TaskClass,
                active);
            var snapshot = new CatalogSnapshot(
                active,
                visible,
                deferred,
                metadata,
                hasSourceVersion ? sourceVersion : null,
                sourceFingerprint,
                _profileRevision);
            _cachedCatalog = snapshot;
            return snapshot;
        }
    }

    private static CatalogEntry? ToCatalogEntry(JsonObject schema, int estimatedTokens)
    {
        var function = schema["function"] as JsonObject ?? schema;
        var name = function["name"]?.GetValue<string>()?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var description = function["description"]?.GetValue<string>()?.Trim()
                          ?? string.Empty;
        var parameters = function["parameters"] as JsonObject;
        var parameterNames = parameters?["properties"] is JsonObject properties
            ? string.Join(' ', properties.Select(pair => pair.Key))
            : string.Empty;
        var source = SourceLabel(name);
        var searchName = name.StartsWith("mcp__", StringComparison.Ordinal)
            ? name["mcp__".Length..]
            : name;
        var searchText = $"{searchName.Replace('_', ' ')} {source} {description} {parameterNames}";
        return new CatalogEntry(
            name,
            description,
            source,
            schema,
            searchText,
            Tokens(searchText),
            estimatedTokens);
    }

    private static int EstimateTokens(string json)
        => (int)Math.Ceiling(json.Length / 4d);

    private static string SourceLabel(string name)
    {
        if (!name.StartsWith("mcp__", StringComparison.Ordinal))
        {
            return "plugin";
        }

        var remainder = name["mcp__".Length..];
        var separator = remainder.IndexOf("__", StringComparison.Ordinal);
        return separator > 0
            ? "mcp:" + remainder[..separator]
            : "mcp";
    }

    private static JsonObject SearchMetadata(CatalogEntry entry)
    {
        var description = entry.Description.Length <= 400
            ? entry.Description
            : entry.Description[..400];
        var function = entry.Schema["function"] as JsonObject ?? entry.Schema;
        var parameters = function["parameters"] as JsonObject;
        var required = parameters?["required"] is JsonArray requiredValues
            ? requiredValues
                .OfType<JsonValue>()
                .Select(value => value.TryGetValue<string>(out var name) ? name : null)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name!.Length <= 64 ? name : name[..64])
                .Take(32)
                .Select(name => (JsonNode)name)
                .ToArray()
            : [];
        return new JsonObject
        {
            ["source"] = entry.Source,
            ["description"] = description,
            ["required"] = new JsonArray(required),
        };
    }

    private static long FingerprintVersion(string fingerprint)
        => unchecked((long)Convert.ToUInt64(fingerprint[..16], 16));

    private static double Score(
        CatalogEntry entry,
        string rawQuery,
        IReadOnlySet<string> queryTokens)
    {
        var normalizedQuery = rawQuery.Trim().ToLowerInvariant();
        var normalizedName = entry.Name.ToLowerInvariant();
        var score = string.Equals(normalizedName, normalizedQuery, StringComparison.Ordinal)
            ? 100d
            : normalizedName.Contains(normalizedQuery, StringComparison.Ordinal)
                ? 30d
                : 0d;
        foreach (var token in queryTokens)
        {
            if (entry.Tokens.Contains(token))
            {
                score += normalizedName.Contains(token, StringComparison.Ordinal) ? 8 : 3;
            }
            else if (entry.SearchText.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                score += 1;
            }
        }

        return score;
    }

    private static IReadOnlySet<string> Tokens(string text) => TokenRegex()
        .Matches(text.ToLowerInvariant())
        .Select(match => match.Value)
        .Where(value => value.Length > 1)
        .SelectMany(value =>
        {
            var stem = EnglishStem(value);
            return string.Equals(value, stem, StringComparison.Ordinal)
                ? [value]
                : new[] { value, stem };
        })
        .ToHashSet(StringComparer.Ordinal);

    private static string EnglishStem(string value)
    {
        if (value.Length <= 3 || value.Any(character => character > 0x7F || !char.IsLetter(character)))
        {
            return value;
        }
        if (value.Length > 4 && value.EndsWith("ies", StringComparison.Ordinal))
        {
            return value[..^3] + "y";
        }
        if (value.Length > 5
            && (value.EndsWith("ches", StringComparison.Ordinal)
                || value.EndsWith("shes", StringComparison.Ordinal)
                || value.EndsWith("sses", StringComparison.Ordinal)
                || value.EndsWith("xes", StringComparison.Ordinal)
                || value.EndsWith("zes", StringComparison.Ordinal)))
        {
            return value[..^2];
        }
        if (value.Length > 5 && value.EndsWith("ing", StringComparison.Ordinal))
        {
            return value[..^3];
        }
        if (value.Length > 4 && value.EndsWith("ed", StringComparison.Ordinal))
        {
            return value[..^2];
        }
        if (value.Length > 3
            && value.EndsWith('s')
            && !value.EndsWith("ss", StringComparison.Ordinal)
            && !value.EndsWith("us", StringComparison.Ordinal))
        {
            return value[..^1];
        }
        return value;
    }

    private IReadOnlyList<JsonObject> BridgeSchemas(int count) =>
    [
        Schema(
            SearchToolName,
            $"Search {count} additional MCP/plugin tools loaded on demand. Send one query per capability; limit applies per query. Follow with tool_describe, then tool_call.",
            new JsonObject
            {
                ["queries"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "string" },
                    ["minItems"] = 1,
                    ["maxItems"] = _options.MaximumQueries,
                },
                ["limit"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = _options.MaximumLimit },
            },
            ["queries"]),
        Schema(
            DescribeToolName,
            "Load complete JSON schemas for exact tool names returned by tool_search.",
            new JsonObject
            {
                ["names"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "string" },
                    ["minItems"] = 1,
                    ["maxItems"] = _options.MaximumDescribeNames,
                },
            },
            ["names"]),
        Schema(
            CallToolName,
            "Invoke a deferred tool. The original tool approval, policy, and result limits still apply.",
            new JsonObject
            {
                ["name"] = new JsonObject { ["type"] = "string" },
                ["arguments"] = new JsonObject { ["type"] = "object" },
            },
            ["name", "arguments"]),
    ];

    private static JsonObject Schema(
        string name,
        string description,
        JsonObject properties,
        IReadOnlyList<string> required) => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["required"] = new JsonArray(required.Select(value => (JsonNode)value).ToArray()),
                ["additionalProperties"] = false,
            },
        },
    };

    private static string SchemaName(JsonObject schema) =>
        (schema["function"] as JsonObject)?["name"]?.GetValue<string>()
        ?? schema["name"]?.GetValue<string>()
        ?? string.Empty;

    private static string? String(JsonObject values, string name) =>
        values[name] is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;

    private static IReadOnlyList<string> StringArray(
        JsonObject values,
        string arrayName,
        string legacyName)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (values[arrayName] is JsonArray array)
        {
            foreach (var node in array)
            {
                if (node is JsonValue value
                    && value.TryGetValue<string>(out var text)
                    && !string.IsNullOrWhiteSpace(text))
                {
                    text = text.Trim();
                    if (seen.Add(text))
                    {
                        result.Add(text);
                    }
                }
            }
        }
        else if (values[arrayName] is JsonValue single
                 && single.TryGetValue<string>(out var arrayText)
                 && !string.IsNullOrWhiteSpace(arrayText))
        {
            arrayText = arrayText.Trim();
            seen.Add(arrayText);
            result.Add(arrayText);
        }

        if (result.Count == 0
            && String(values, legacyName)?.Trim() is { Length: > 0 } legacy
            && seen.Add(legacy))
        {
            result.Add(legacy);
        }
        return result;
    }

    private static int? Integer(JsonObject values, string name)
    {
        if (values[name] is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<int>(out var number))
        {
            return number;
        }

        return value.TryGetValue<string>(out var text)
               && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out number)
            ? number
            : null;
    }

    private static string SafeName(string value) => value.Length <= 120
        ? value.Replace('\r', ' ').Replace('\n', ' ')
        : value[..120].Replace('\r', ' ').Replace('\n', ' ');

    private static ToolResult Json(JsonObject payload) => new(payload.ToJsonString());

    private static ToolResult Error(string code, string message) => new(
        new JsonObject
        {
            ["success"] = false,
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message,
            },
        }.ToJsonString(),
        IsError: true);

    [GeneratedRegex("[\\p{L}\\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex TokenRegex();

    private sealed record CatalogEntry(
        string Name,
        string Description,
        string Source,
        JsonObject Schema,
        string SearchText,
        IReadOnlySet<string> Tokens,
        int EstimatedTokens);

    private sealed record CatalogSnapshot(
        bool Active,
        IReadOnlyList<JsonObject> VisibleSchemas,
        IReadOnlyDictionary<string, CatalogEntry> Deferred,
        ToolCatalogSnapshotMetadata Metadata,
        long? SourceVersion,
        string SourceFingerprint,
        long ProfileRevision);

    private sealed record SerializedSchema(string Name, string Json);

    private sealed record BudgetProfile(
        int BudgetTokens,
        ToolSchemaTaskClass TaskClass,
        bool CompactModel)
    {
        private static readonly string[] ToolHeavyMarkers =
        [
            "mcp", "plugin", "connector", "integration", "tool", "api",
            "插件", "连接器", "集成", "工具",
        ];

        private static readonly string[] CompactModelMarkers =
        [
            "local", "mini", "small", "nano", "tiny", "3b", "7b", "8b",
        ];

        public static BudgetProfile Create(
            string taskText,
            string model,
            int contextLength,
            ProgressiveToolSearchOptions options)
        {
            var taskClass = string.IsNullOrWhiteSpace(taskText)
                ? ToolSchemaTaskClass.Standard
                : ContainsAny(taskText, ToolHeavyMarkers)
                    ? ToolSchemaTaskClass.ToolHeavy
                    : taskText.Length <= 240 && taskText.Count(character => character == '\n') <= 2
                        ? ToolSchemaTaskClass.Compact
                        : ToolSchemaTaskClass.Standard;
            var compactModel = ContainsAny(model, CompactModelMarkers);
            var effectiveContext = contextLength > 0 ? contextLength : options.ContextLength;
            var rawBudget = effectiveContext > 0
                ? effectiveContext * (options.ThresholdPercent / 100d)
                : 20_000d;
            rawBudget *= taskClass switch
            {
                ToolSchemaTaskClass.Compact => 0.72d,
                ToolSchemaTaskClass.ToolHeavy => 1.35d,
                _ => 1d,
            };
            if (compactModel)
            {
                rawBudget *= 0.75d;
            }

            return new BudgetProfile(
                Math.Clamp(
                    (int)Math.Ceiling(rawBudget),
                    options.MinimumSchemaBudgetTokens,
                    options.MaximumSchemaBudgetTokens),
                taskClass,
                compactModel);
        }

        private static bool ContainsAny(string value, IEnumerable<string> markers)
            => markers.Any(marker => value.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    private sealed record DeferredCallResolution(ToolCall? Call, ToolResult? Error)
    {
        public static DeferredCallResolution Success(ToolCall call) => new(call, null);

        public static DeferredCallResolution Fail(ToolResult error) => new(null, error);
    }
}
