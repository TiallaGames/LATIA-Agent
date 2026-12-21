
using System.Text.Json.Nodes;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Recovery;
using LLATIA.Agent.Toolsets;

namespace LLATIA.Agent.Tools;

public delegate ValueTask<ToolResult> ToolHandler(
    ToolCall call,
    ToolExecutionContext context,
    CancellationToken cancellationToken);

public delegate ValueTask<ToolResult?> ToolPreflight(
    ToolCall call,
    ToolExecutionContext context,
    CancellationToken cancellationToken);

public delegate ValueTask ToolPreflightRelease(
    ToolCall call,
    ToolExecutionContext context);

public interface IToolExecutionRouter
{
    bool ShouldRoute(string toolName);

    ValueTask<ToolResult> ExecuteAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken);
}

public sealed record ToolEntry(
    string Name,
    string Toolset,
    JsonObject Schema,
    ToolHandler Handler,
    Func<ToolAvailabilityContext, bool>? Check = null,
    bool IsAsync = true,
    IReadOnlyList<string>? RequiresEnvironment = null,
    string? Description = null,
    string? Emoji = null,
    int? MaxResultSizeCharacters = null,
    ToolPreflight? Preflight = null,
    ToolParallelismKind Parallelism = ToolParallelismKind.Sequential,
    string? ParallelScopeArgument = null,
    ToolPreflightRelease? PreflightRelease = null);

public sealed class ToolRegistry :
    IToolDispatcher,
    IToolPreflightDispatcher,
    IToolParallelismDispatcher,
    IToolCatalogVersionProvider
{
    public static readonly TimeSpan AvailabilityCacheTtl = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan AvailabilityFailureGrace = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private readonly object _availabilityGate = new();
    private readonly Dictionary<string, ToolEntry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RegistrationFrame> _registrationFrames =
        new(StringComparer.Ordinal);
    private readonly Dictionary<AvailabilityCacheKey, AvailabilityCacheEntry> _availabilityCache = [];
    private readonly Dictionary<AvailabilityCacheKey, DateTimeOffset> _lastAvailable = [];
    private readonly TimeProvider _timeProvider;
    private readonly IOperationLedger? _operationLedger;
    private readonly Func<OperationRecord, string?, CancellationToken, Task>? _operationLink;
    private readonly Dictionary<PreparationKey, DateTimeOffset> _prepared = [];
    private IToolExecutionRouter? _executionRouter;
    private int _generation;

    public ToolRegistry(
        TimeProvider? timeProvider = null,
        IOperationLedger? operationLedger = null,
        Func<OperationRecord, string?, CancellationToken, Task>? operationLink = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _operationLedger = operationLedger;
        _operationLink = operationLink;
    }

    internal IOperationLedger? OperationLedger => _operationLedger;

    internal Func<OperationRecord, string?, CancellationToken, Task>? OperationLink => _operationLink;

    internal IToolExecutionRouter? ExecutionRouter => Volatile.Read(ref _executionRouter);

    public int Generation
    {
        get
        {
            lock (_gate)
            {
                return _generation;
            }
        }
    }

    public bool TryGetCatalogVersion(out long version)
    {
        var availabilityBucket = _timeProvider.GetUtcNow().UtcDateTime.Ticks
                                 / AvailabilityCacheTtl.Ticks;
        version = unchecked(((long)Generation << 32) ^ availabilityBucket);
        return true;
    }

    public IReadOnlyList<string> Names
    {
        get
        {
            lock (_gate)
            {
                return _entries.Keys.Order(StringComparer.Ordinal).ToArray();
            }
        }
    }

    public IReadOnlyList<JsonObject> Schemas =>
        GetSchemas(Names, ToolAvailabilityContext.ProcessEnvironment);

    public void SetExecutionRouter(IToolExecutionRouter? router)
    {
        Volatile.Write(ref _executionRouter, router);
        lock (_gate)
        {
            _generation++;
        }
        InvalidateAvailabilityCache();
    }

    public void Register(ToolEntry entry, bool allowOverride = false)
        => RegisterCore(entry, allowOverride, scoped: false);

    public IAsyncDisposable RegisterScoped(ToolEntry entry, bool allowOverride = false)
        => RegisterCore(entry, allowOverride, scoped: true)
           ?? throw new InvalidOperationException("A scoped registration did not create a lease.");

    private ToolRegistrationLease? RegisterCore(
        ToolEntry entry,
        bool allowOverride,
        bool scoped)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ValidateEntry(entry);
        var snapshot = Clone(entry);
        RegistrationFrame frame;

        lock (_gate)
        {
            if (_entries.TryGetValue(snapshot.Name, out var existing)
                && !string.Equals(existing.Toolset, snapshot.Toolset, StringComparison.Ordinal)
                && !allowOverride)
            {
                throw new InvalidOperationException(
                    $"Tool '{snapshot.Name}' from toolset '{snapshot.Toolset}' would shadow " +
                    $"toolset '{existing.Toolset}'. Explicit override is required.");
            }

            _registrationFrames.TryGetValue(snapshot.Name, out var previous);
            frame = new RegistrationFrame(snapshot, scoped ? previous : null);
            _entries[snapshot.Name] = snapshot;
            _registrationFrames[snapshot.Name] = frame;
            _generation++;
        }

        InvalidateAvailabilityCache();
        return scoped ? new ToolRegistrationLease(this, snapshot.Name, frame) : null;
    }

    public bool Deregister(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        bool removed;
        lock (_gate)
        {
            removed = _entries.Remove(name);
            if (removed)
            {
                _registrationFrames.Remove(name);
                _generation++;
            }
        }

        if (removed)
        {
            InvalidateAvailabilityCache();
        }

        return removed;
    }

    private void ReleaseScopedRegistration(string name, RegistrationFrame frame)
    {
        var changed = false;
        lock (_gate)
        {
            frame.Active = false;
            if (!_registrationFrames.TryGetValue(name, out var current)
                || !ReferenceEquals(current, frame))
            {
                return;
            }

            var replacement = frame.Previous;
            while (replacement is { Active: false })
            {
                replacement = replacement.Previous;
            }

            if (replacement is null)
            {
                _entries.Remove(name);
                _registrationFrames.Remove(name);
            }
            else
            {
                _entries[name] = replacement.Entry;
                _registrationFrames[name] = replacement;
            }

            _generation++;
            changed = true;
        }

        if (changed)
        {
            InvalidateAvailabilityCache();
        }
    }

    public ToolEntry? GetEntry(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (_gate)
        {
            return _entries.TryGetValue(name, out var entry) ? Clone(entry) : null;
        }
    }

    public IReadOnlyList<string> GetToolNamesForToolset(string toolset)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolset);
        lock (_gate)
        {
            return _entries.Values
                .Where(entry => string.Equals(entry.Toolset, toolset, StringComparison.Ordinal))
                .Select(entry => entry.Name)
                .Order(StringComparer.Ordinal)
                .ToArray();
        }
    }

    public IReadOnlyList<JsonObject> GetSchemas(
        IEnumerable<string> toolNames,
        ToolAvailabilityContext? availability = null)
    {
        ArgumentNullException.ThrowIfNull(toolNames);
        availability ??= ToolAvailabilityContext.ProcessEnvironment;
        var entries = SnapshotEntries();
        var checks = new Dictionary<Func<ToolAvailabilityContext, bool>, bool>();
        var result = new List<JsonObject>();

        foreach (var name in toolNames
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal))
        {
            if (!entries.TryGetValue(name, out var entry)
                || !(Volatile.Read(ref _executionRouter)?.ShouldRoute(name) == true)
                   && !IsAvailable(entry, availability, checks))
            {
                continue;
            }

            result.Add(WrapSchema(entry));
        }

        return result;
    }

    public IToolDispatcher CreateDispatcher(
        ToolsetCatalog catalog,
        IEnumerable<string>? enabledToolsets = null,
        IEnumerable<string>? disabledToolsets = null,
        ToolAvailabilityContext? availability = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        availability ??= ToolAvailabilityContext.ProcessEnvironment;

        var enabled = enabledToolsets?.ToArray();
        var disabled = disabledToolsets?.ToArray() ?? Array.Empty<string>();
        var enabledNames = new HashSet<string>(
            catalog.ResolveTools(enabled),
            StringComparer.Ordinal);
        var enabledToolsetNames = new HashSet<string>(
            catalog.ResolveIncludedToolsetNames(enabled),
            StringComparer.Ordinal);
        var disabledNames = new HashSet<string>(
            catalog.ResolveTools(disabled),
            StringComparer.Ordinal);
        var disabledToolsetNames = new HashSet<string>(
            catalog.ResolveIncludedToolsetNames(disabled),
            StringComparer.Ordinal);
        var selection = new ToolSelectionPolicy(
            IncludeAll: enabled is null || enabled.Any(IsAllToolset),
            ExcludeAll: disabled.Any(IsAllToolset),
            enabledNames,
            enabledToolsetNames,
            disabledNames,
            disabledToolsetNames);

        return new ScopedToolDispatcher(this, selection, availability);
    }

    private static bool IsAllToolset(string name) => name is "all" or "*";

    public ValueTask<ToolResult> ExecuteAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        return ExecuteSelectedAsync(
            call,
            context,
            allowedNames: null,
            ToolAvailabilityContext.ProcessEnvironment,
            cancellationToken);
    }

    public ValueTask<ToolResult?> PrepareAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        return PrepareSelectedAsync(
            call,
            context,
            allowedNames: null,
            ToolAvailabilityContext.ProcessEnvironment,
            cancellationToken);
    }

    public ValueTask ReleaseAsync(
        ToolCall call,
        ToolExecutionContext context)
    {
        return ReleaseSelectedAsync(call, context);
    }

    public ToolParallelismDecision GetParallelism(
        ToolCall call,
        ToolExecutionContext context)
    {
        return GetSelectedParallelism(
            call,
            context,
            allowedNames: null,
            ToolAvailabilityContext.ProcessEnvironment);
    }

    public void InvalidateAvailabilityCache()
    {
        lock (_availabilityGate)
        {
            _availabilityCache.Clear();
            _lastAvailable.Clear();
        }
    }

    private async ValueTask<ToolResult> ExecuteSelectedAsync(
        ToolCall call,
        ToolExecutionContext context,
        IReadOnlySet<string>? allowedNames,
        ToolAvailabilityContext availability,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        OperationRecord? operation = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (allowedNames is not null && !allowedNames.Contains(call.Name))
            {
                return ToolError("tool_not_enabled", $"Tool '{call.Name}' is not enabled.", call.Name);
            }

            ToolEntry? entry;
            lock (_gate)
            {
                entry = _entries.TryGetValue(call.Name, out var found) ? found : null;
            }

            if (entry is null)
            {
                return ToolError("unknown_tool", $"Unknown tool: {call.Name}", call.Name);
            }

            var router = Volatile.Read(ref _executionRouter);
            var routed = router?.ShouldRoute(call.Name) == true;
            if (!routed && !IsAvailable(entry, availability))
            {
                return ToolError("tool_unavailable", $"Tool '{call.Name}' is unavailable.", call.Name);
            }

            if (entry.Preflight is not null)
            {
                var key = PreparationKey.For(call, context);
                var wasPrepared = false;
                lock (_gate)
                {
                    PrunePreparedUnsafe();
                    wasPrepared = _prepared.Remove(key);
                }

                if (!wasPrepared)
                {
                    var rejected = await entry.Preflight(call, context, cancellationToken);
                    if (rejected is not null)
                    {
                        return rejected;
                    }
                }
            }

            if (entry.Preflight is not null && _operationLedger is not null)
            {
                operation = await _operationLedger.PrepareAsync(new OperationPrepareRequest
                {
                    Kind = "tool-" + call.Name,
                    IdempotencyKey = context.TurnId is { Length: > 0 } turnId
                        ? $"tool:{context.SessionId}:{turnId}:{call.Id}:{context.Iteration}"
                        : $"tool:{context.SessionId}:{call.Id}:{context.Iteration}",
                    SessionId = context.SessionId,
                    TurnId = context.TurnId ?? call.Id,
                    RetryPolicy = OperationRetryPolicy.ReconcileThenRetry,
                    SafetyRequirements = OperationSafetyRequirement.Approval
                                         | OperationSafetyRequirement.NetworkPolicy
                                         | OperationSafetyRequirement.Sandbox
                                         | OperationSafetyRequirement.Permission
                                         | OperationSafetyRequirement.IdempotentTarget,
                }, cancellationToken).ConfigureAwait(false);
                if (_operationLink is not null)
                {
                    await _operationLink(operation, context.SessionId, cancellationToken)
                        .ConfigureAwait(false);
                }
                if (operation.State != OperationState.Prepared)
                {
                    return ToolError(
                        "operation_reconciliation_required",
                        "A prior attempt for this tool call requires reconciliation; automatic replay is blocked.",
                        call.Name);
                }
                operation = await _operationLedger.MarkStartedAsync(operation.Id, cancellationToken)
                    .ConfigureAwait(false);
            }

            var result = routed
                ? await router!.ExecuteAsync(call, context, cancellationToken)
                : await entry.Handler(call, context, cancellationToken);
            if (_operationLedger is not null && operation is not null)
            {
                if (result.IsError)
                {
                    operation = await _operationLedger.MarkUnknownAsync(
                        operation.Id,
                        "tool-error-result",
                        CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    operation = await _operationLedger.MarkSideEffectCommittedAsync(
                        operation.Id,
                        "tool-result",
                        cancellationToken: CancellationToken.None).ConfigureAwait(false);
                    _ = await _operationLedger.CompleteAsync(
                        operation.Id,
                        "tool-finalized",
                        CancellationToken.None).ConfigureAwait(false);
                }
            }
            if (result.Content is null)
            {
                return ToolError(
                    "tool_result_contract",
                    "Tool handler returned a null result.",
                    call.Name);
            }

            return entry.MaxResultSizeCharacters is { } maximumCharacters
                ? ToolResultContentLimiter.Apply(result, maximumCharacters)
                : result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await MarkUnknownBestEffortAsync(operation, "tool-cancelled").ConfigureAwait(false);
            throw;
        }
        catch (Exception exception)
        {
            await MarkUnknownBestEffortAsync(
                operation,
                "tool-" + exception.GetType().Name).ConfigureAwait(false);
            return ToolError(
                "tool_execution",
                $"Tool execution failed: {exception.GetType().Name}: " +
                SanitizeError(exception.Message),
                call.Name);
        }
        finally
        {
            await ReleaseSelectedAsync(call, context).ConfigureAwait(false);
        }
    }

    private async Task MarkUnknownBestEffortAsync(OperationRecord? operation, string code)
    {
        if (_operationLedger is null || operation is null)
        {
            return;
        }
        try
        {
            _ = operation.State == OperationState.Prepared
                ? await _operationLedger.FailAsync(
                    operation.Id,
                    code,
                    definitelyNotStarted: true,
                    CancellationToken.None).ConfigureAwait(false)
                : await _operationLedger.MarkUnknownAsync(
                    operation.Id,
                    code,
                    CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async ValueTask<ToolResult?> PrepareSelectedAsync(
        ToolCall call,
        ToolExecutionContext context,
        IReadOnlySet<string>? allowedNames,
        ToolAvailabilityContext availability,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        if (allowedNames is not null && !allowedNames.Contains(call.Name))
        {
            return ToolError("tool_not_enabled", $"Tool '{call.Name}' is not enabled.", call.Name);
        }

        ToolEntry? entry;
        lock (_gate)
        {
            entry = _entries.TryGetValue(call.Name, out var found) ? found : null;
        }

        if (entry is null)
        {
            return ToolError("unknown_tool", $"Unknown tool: {call.Name}", call.Name);
        }

        var routed = Volatile.Read(ref _executionRouter)?.ShouldRoute(call.Name) == true;
        if (!routed && !IsAvailable(entry, availability))
        {
            return ToolError("tool_unavailable", $"Tool '{call.Name}' is unavailable.", call.Name);
        }

        if (entry.Preflight is null)
        {
            return null;
        }

        try
        {
            var rejected = await entry.Preflight(call, context, cancellationToken);
            if (rejected is null)
            {
                lock (_gate)
                {
                    PrunePreparedUnsafe();
                    _prepared[PreparationKey.For(call, context)] =
                        _timeProvider.GetUtcNow();
                }
            }
            else
            {
                await ReleaseSelectedAsync(call, context).ConfigureAwait(false);
            }

            return rejected;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await ReleaseSelectedAsync(call, context).ConfigureAwait(false);
            throw;
        }
        catch (Exception exception)
        {
            await ReleaseSelectedAsync(call, context).ConfigureAwait(false);
            return ToolError(
                "tool_preflight",
                $"Tool preflight failed: {exception.GetType().Name}: " +
                SanitizeError(exception.Message),
                call.Name);
        }
    }

    private async ValueTask ReleaseSelectedAsync(
        ToolCall call,
        ToolExecutionContext context)
    {
        ToolPreflightRelease? release;
        lock (_gate)
        {
            _prepared.Remove(PreparationKey.For(call, context));
            release = _entries.TryGetValue(call.Name, out var entry)
                ? entry.PreflightRelease
                : null;
        }

        if (release is null)
        {
            return;
        }

        try
        {
            await release(call, context).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private ToolParallelismDecision GetSelectedParallelism(
        ToolCall call,
        ToolExecutionContext context,
        IReadOnlySet<string>? allowedNames,
        ToolAvailabilityContext availability)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        if (allowedNames is not null && !allowedNames.Contains(call.Name))
        {
            return ToolParallelismDecision.Sequential;
        }

        ToolEntry? entry;
        lock (_gate)
        {
            entry = _entries.TryGetValue(call.Name, out var found) ? found : null;
        }

        if (entry is null || !IsAvailable(entry, availability))
        {
            return ToolParallelismDecision.Sequential;
        }

        if (entry.Parallelism == ToolParallelismKind.ParallelSafe)
        {
            return ToolParallelismDecision.Concurrent;
        }

        if (entry.Parallelism != ToolParallelismKind.PathScoped
            || string.IsNullOrWhiteSpace(entry.ParallelScopeArgument)
            || call.Arguments[entry.ParallelScopeArgument] is not JsonValue scopeNode
            || !scopeNode.TryGetValue<string>(out var scope)
            || string.IsNullOrWhiteSpace(scope))
        {
            return ToolParallelismDecision.Sequential;
        }

        return ToolParallelismDecision.ForPath(scope);
    }

    private void PrunePreparedUnsafe()
    {
        var cutoff = _timeProvider.GetUtcNow() - TimeSpan.FromMinutes(1);
        foreach (var key in _prepared
            .Where(pair => pair.Value < cutoff)
            .Select(pair => pair.Key)
            .ToArray())
        {
            _prepared.Remove(key);
        }
    }

    private bool IsAvailable(
        ToolEntry entry,
        ToolAvailabilityContext availability,
        IDictionary<Func<ToolAvailabilityContext, bool>, bool>? perPass = null)
    {
        if (entry.Check is null)
        {
            return true;
        }

        if (perPass is not null && perPass.TryGetValue(entry.Check, out var passResult))
        {
            return passResult;
        }

        var key = new AvailabilityCacheKey(entry.Check, availability);
        var now = _timeProvider.GetUtcNow();
        lock (_availabilityGate)
        {
            if (_availabilityCache.TryGetValue(key, out var cached)
                && now - cached.CheckedAt < AvailabilityCacheTtl)
            {
                perPass?[entry.Check] = cached.Value;
                return cached.Value;
            }
        }

        bool value;
        try
        {
            value = entry.Check(availability);
        }
        catch
        {
            value = false;
        }

        lock (_availabilityGate)
        {
            if (value)
            {
                _lastAvailable[key] = now;
                _availabilityCache[key] = new AvailabilityCacheEntry(now, true);
            }
            else if (_lastAvailable.TryGetValue(key, out var lastAvailable)
                && now - lastAvailable < AvailabilityFailureGrace)
            {
                value = true;
            }
            else
            {
                _availabilityCache[key] = new AvailabilityCacheEntry(now, false);
            }
        }

        perPass?[entry.Check] = value;
        return value;
    }

    private Dictionary<string, ToolEntry> SnapshotEntries()
    {
        lock (_gate)
        {
            return _entries.ToDictionary(
                pair => pair.Key,
                pair => Clone(pair.Value),
                StringComparer.Ordinal);
        }
    }

    private static JsonObject WrapSchema(ToolEntry entry)
    {
        var function = (JsonObject)entry.Schema.DeepClone();
        function["name"] = entry.Name;
        if (function["description"] is null && !string.IsNullOrWhiteSpace(entry.Description))
        {
            function["description"] = entry.Description;
        }

        return new JsonObject
        {
            ["type"] = "function",
            ["function"] = function,
        };
    }

    private static ToolEntry Clone(ToolEntry entry)
    {
        return entry with
        {
            Schema = (JsonObject)entry.Schema.DeepClone(),
            RequiresEnvironment = entry.RequiresEnvironment?.ToArray(),
        };
    }

    private sealed class RegistrationFrame(
        ToolEntry entry,
        RegistrationFrame? previous)
    {
        public ToolEntry Entry { get; } = entry;

        public RegistrationFrame? Previous { get; } = previous;

        public bool Active { get; set; } = true;
    }

    private sealed class ToolRegistrationLease(
        ToolRegistry registry,
        string name,
        RegistrationFrame frame) : IAsyncDisposable
    {
        private ToolRegistry? _registry = registry;

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _registry, null)?.ReleaseScopedRegistration(name, frame);
            return ValueTask.CompletedTask;
        }
    }

    private static void ValidateEntry(ToolEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Name))
        {
            throw new ArgumentException("A tool name is required.", nameof(entry));
        }

        if (string.IsNullOrWhiteSpace(entry.Toolset))
        {
            throw new ArgumentException("A toolset name is required.", nameof(entry));
        }

        ArgumentNullException.ThrowIfNull(entry.Schema);
        ArgumentNullException.ThrowIfNull(entry.Handler);

        if (entry.Schema["parameters"] is not JsonObject parameters)
        {
            throw new ArgumentException(
                $"Tool '{entry.Name}' schema must contain an object 'parameters' member.",
                nameof(entry));
        }

        if (parameters["type"] is JsonValue type
            && type.TryGetValue<string>(out var typeName)
            && !string.Equals(typeName, "object", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Tool '{entry.Name}' parameters.type must be 'object'.",
                nameof(entry));
        }

        if (entry.Parallelism == ToolParallelismKind.PathScoped
            && string.IsNullOrWhiteSpace(entry.ParallelScopeArgument))
        {
            throw new ArgumentException(
                $"Tool '{entry.Name}' must declare its parallel scope argument.",
                nameof(entry));
        }

        if (entry.MaxResultSizeCharacters is <= 0)
        {
            throw new ArgumentException(
                $"Tool '{entry.Name}' must declare a positive result-size limit.",
                nameof(entry));
        }
    }

    private static ToolResult ToolError(string errorType, string message, string tool)
    {
        var payload = new JsonObject
        {
            ["error"] = LLATIA.Trust.SecretRedactor.Redact(message),
            ["error_type"] = errorType,
            ["tool"] = tool,
        };
        return new ToolResult(payload.ToJsonString(), IsError: true);
    }

    private static string SanitizeError(string message)
    {
        var sanitized = LLATIA.Trust.SecretRedactor.Redact(message)
            .Replace("<tool_response>", "[tool_response]", StringComparison.OrdinalIgnoreCase)
            .Replace("</tool_response>", "[/tool_response]", StringComparison.OrdinalIgnoreCase)
            .Replace("<![CDATA[", "[CDATA[", StringComparison.OrdinalIgnoreCase)
            .Replace("]]>", "]]", StringComparison.Ordinal)
            .Replace("```", "'''", StringComparison.Ordinal);
        return sanitized.Length <= 500 ? sanitized : sanitized[..500];
    }

    private sealed class ScopedToolDispatcher :
        IToolDispatcher,
        IToolPreflightDispatcher,
        IToolParallelismDispatcher,
        IToolCatalogVersionProvider
    {
        private readonly ToolRegistry _registry;
        private readonly ToolSelectionPolicy _selection;
        private readonly ToolAvailabilityContext _availability;

        public ScopedToolDispatcher(
            ToolRegistry registry,
            ToolSelectionPolicy selection,
            ToolAvailabilityContext availability)
        {
            _registry = registry;
            _selection = selection;
            _availability = availability;
        }

        public IReadOnlyList<JsonObject> Schemas
        {
            get
            {
                var allowedNames = ResolveAllowedNames();
                IEnumerable<string> selectedNames = allowedNames is null
                    ? _registry.Names
                    : allowedNames;
                return _registry.GetSchemas(
                    selectedNames,
                    _availability);
            }
        }

        public bool TryGetCatalogVersion(out long version)
            => _registry.TryGetCatalogVersion(out version);

        public ValueTask<ToolResult> ExecuteAsync(
            ToolCall call,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            return _registry.ExecuteSelectedAsync(
                call,
                context,
                ResolveAllowedNames(),
                _availability,
                cancellationToken);
        }

        public ValueTask<ToolResult?> PrepareAsync(
            ToolCall call,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            return _registry.PrepareSelectedAsync(
                call,
                context,
                ResolveAllowedNames(),
                _availability,
                cancellationToken);
        }

        public ValueTask ReleaseAsync(
            ToolCall call,
            ToolExecutionContext context)
        {
            return _registry.ReleaseSelectedAsync(call, context);
        }

        public ToolParallelismDecision GetParallelism(
            ToolCall call,
            ToolExecutionContext context)
        {
            return _registry.GetSelectedParallelism(
                call,
                context,
                ResolveAllowedNames(),
                _availability);
        }

        private IReadOnlySet<string>? ResolveAllowedNames()
        {
            if (_selection.IsUnrestricted)
            {
                return null;
            }

            return _registry.SnapshotEntries().Values
                .Where(_selection.Allows)
                .Select(entry => entry.Name)
                .ToHashSet(StringComparer.Ordinal);
        }
    }

    private sealed record ToolSelectionPolicy(
        bool IncludeAll,
        bool ExcludeAll,
        IReadOnlySet<string> EnabledNames,
        IReadOnlySet<string> EnabledToolsetNames,
        IReadOnlySet<string> DisabledNames,
        IReadOnlySet<string> DisabledToolsetNames)
    {
        public bool IsUnrestricted =>
            IncludeAll
            && !ExcludeAll
            && DisabledNames.Count == 0
            && DisabledToolsetNames.Count == 0;

        public bool Allows(ToolEntry entry)
        {
            if (ExcludeAll
                || DisabledNames.Contains(entry.Name)
                || DisabledToolsetNames.Contains(entry.Toolset))
            {
                return false;
            }

            return IncludeAll
                   || EnabledNames.Contains(entry.Name)
                   || EnabledToolsetNames.Contains(entry.Toolset);
        }
    }

    private readonly record struct PreparationKey(
        string SessionId,
        string ToolCallId,
        string ToolName,
        string RawArguments,
        int Iteration,
        string? TurnId)
    {
        public static PreparationKey For(ToolCall call, ToolExecutionContext context) =>
            new(
                context.SessionId,
                call.Id,
                call.Name,
                call.RawArguments,
                context.Iteration,
                context.TurnId);
    }

    private readonly record struct AvailabilityCacheKey(
        Func<ToolAvailabilityContext, bool> Check,
        ToolAvailabilityContext Context);

    private readonly record struct AvailabilityCacheEntry(DateTimeOffset CheckedAt, bool Value);
}
