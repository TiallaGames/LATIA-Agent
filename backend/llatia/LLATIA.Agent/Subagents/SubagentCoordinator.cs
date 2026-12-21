
using System.Diagnostics;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.Context;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Events;
using LLATIA.Agent.Git;
using LLATIA.Agent.Providers;
using LLATIA.Agent.SafetyTwin;
using LLATIA.Agent.Sandbox;
using LLATIA.Agent.State;
using LLATIA.Agent.SystemPrompt;
using LLATIA.Agent.Tools;

namespace LLATIA.Agent.Subagents;

public enum SubagentWorkspaceMode
{
    Auto,
    ReadOnlyBase,
    IsolatedWorktree,
}

public sealed record SubagentOptions
{
    public const int MaxDepth = 1;
    public const int DefaultMaxIterations = 0;

    public int MaxIterations { get; init; } = DefaultMaxIterations;

    public bool AutoApproveDangerousCommands { get; init; }

    public int MaxSummaryCharacters { get; init; } = 24_000;

    public int MaxConcurrentChildren { get; init; } = 3;

    public int MaxQueuedChildren { get; init; } = 128;

    public TimeSpan ChildTimeout { get; init; } = Timeout.InfiniteTimeSpan;

    public ReasoningConfiguration? Reasoning { get; init; }

    internal void Validate()
    {
        if (MaxIterations < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxIterations));
        }

        if (MaxSummaryCharacters <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxSummaryCharacters));
        }

        if (MaxConcurrentChildren <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxConcurrentChildren));
        }

        if (MaxQueuedChildren <= 0 || MaxQueuedChildren > 4_096)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxQueuedChildren));
        }

        if (ChildTimeout != Timeout.InfiniteTimeSpan && ChildTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ChildTimeout));
        }
    }
}

public sealed record SubagentTaskRequest(
    string Goal,
    string? Context = null,
    IReadOnlyList<string>? Toolsets = null)
{
    public string? Name { get; init; }

    public string? GoalSummary { get; init; }

    public JsonObject? OutputSchema { get; init; }

    public string? ProfileName { get; init; }

    public string? WorkingDirectory { get; init; }

    public SubagentWorkspaceMode WorkspaceMode { get; init; } = SubagentWorkspaceMode.Auto;

    public SubagentResourceRequirements Requirements { get; init; } = new();

    public JsonObject? InternalSessionMetadata { get; init; }
}

public sealed record SubagentChildDefinition(
    string SubagentId,
    string ChildSessionId,
    string ParentSessionId,
    string Goal,
    string? Context,
    int Depth,
    string Model,
    IReadOnlyList<string> Toolsets)
{
    public SubagentPlacementReceipt? Placement { get; init; }

    public string DisplayName { get; init; } = "Subagent";

    public string GoalSummary { get; init; } = string.Empty;
}

public sealed record SubagentAttemptSummary(
    int Attempt,
    string SubagentId,
    string ChildSessionId,
    string Status,
    string ProfileId,
    string ProviderId,
    string Model,
    string EnvironmentId,
    double DurationSeconds,
    decimal? EstimatedCostUsd,
    bool SideEffectsObserved,
    string? Error);

public sealed record SubagentMergeProposal(
    string Status,
    string? WorktreeId,
    string? SourceBranch,
    string? WorktreePath,
    IReadOnlyList<string> Files,
    string Instructions);

public sealed record SubagentRunResult
{
    public required string SubagentId { get; init; }

    public required string ChildSessionId { get; init; }

    public required string Status { get; init; }

    public string Name { get; init; } = "Subagent";

    public string GoalSummary { get; init; } = string.Empty;

    public string? Summary { get; init; }

    public string? Error { get; init; }

    public string? MissedSteer { get; init; }

    public double DurationSeconds { get; init; }

    public ModelUsageSummary Usage { get; init; } = new(0, 0, 0);

    public long ApiCalls { get; init; }

    public int ToolCount { get; init; }

    public IReadOnlyList<string> FilesRead { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> FilesWritten { get; init; } = Array.Empty<string>();

    public string? WorktreeId { get; init; }

    public string? WorktreePath { get; init; }

    public string? WorktreeBranch { get; init; }

    public bool WorktreeDirty { get; init; }

    public bool WorktreeInspectionFailed { get; init; }

    public IReadOnlyList<string> WorktreeUnmeasuredFields { get; init; } = Array.Empty<string>();

    public string? WorktreeInspectionNote { get; init; }

    public SubagentPlacementReceipt? Placement { get; init; }

    public IReadOnlyList<SubagentAttemptSummary> Attempts { get; init; } = [];

    public string? Blocker { get; init; }

    public SubagentMergeProposal? MergeProposal { get; init; }

    public bool? SchemaValid { get; init; }

    public int SchemaRetries { get; init; }

    public IReadOnlyList<string> SchemaErrors { get; init; } = Array.Empty<string>();
}

public sealed record SubagentBatchResult(
    IReadOnlyList<SubagentRunResult> Results,
    double TotalDurationSeconds);

public sealed record BackgroundDelegationDispatch(
    string Status,
    string? DelegationId = null,
    string? Error = null);

public sealed record ActiveSubagentSnapshot(
    string SubagentId,
    string ChildSessionId,
    string Goal,
    int Depth,
    string Model,
    string Status,
    string? ProviderId = null,
    string? EnvironmentId = null,
    string? ProfileId = null,
    string Name = "Subagent",
    string GoalSummary = "");

public sealed record DelegationStatusSnapshot(
    IReadOnlyList<ActiveSubagentSnapshot> Active,
    bool Paused,
    int MaxSpawnDepth,
    int MaxConcurrentChildren,
    int BackgroundRunning,
    SubagentSchedulerSnapshot? Scheduler = null);

public sealed class SubagentCoordinator : IAsyncDisposable, IAgentIdleTurnSource, IAgentChildController
{
    public const int MaximumDisplayNameCharacters = 64;
    public const int MaximumGoalSummaryCharacters = 280;
    public const int MaximumSteerCharacters = 8_000;
    public const int MaximumCoalescedCompletions = 8;
    public const int MinimumBatchGoalCharacters = 10;

    public static readonly IReadOnlySet<string> BlockedTools = new HashSet<string>(
        ["delegate_task", "clarify", "memory", "send_message", "execute_code", "cronjob"],
        StringComparer.Ordinal);

    private readonly string _parentSessionId;
    private readonly string _model;
    private readonly string _workingDirectory;
    private readonly string _workspaceRoot;
    private readonly SessionDb _sessionDb;
    private readonly IAgentEventBus _eventBus;
    private readonly ToolRegistry _parentTools;
    private readonly Func<SubagentChildDefinition, IProviderRuntime> _providerRuntimeFactory;
    private readonly SubagentOptions _options;
    private readonly HeterogeneousSubagentScheduler _scheduler;
    private readonly Func<SubagentPlacementReceipt, IDisposable?>? _executionScopeFactory;
    private readonly IExecutionBroker _executionBroker;
    private readonly bool _ownsExecutionBroker;
    private readonly WorktreeManager? _worktreeManager;
    private readonly SemaphoreSlim _childSlots;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentDictionary<string, ActiveChild> _active = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, BackgroundRecord> _background = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<AgentIdleTurn> _completions = new();
    private readonly SubagentEventMirror _eventMirror;
    private int _spawnPaused;
    private int _detachedDeliveryAttached;
    private int _completionSignalScheduled;
    private bool _disposed;

    public event Action? WorkAvailable;

    public SubagentCoordinator(
        string parentSessionId,
        string model,
        string workingDirectory,
        SessionDb sessionDb,
        IAgentEventBus eventBus,
        ToolRegistry parentTools,
        Func<SubagentChildDefinition, IModelProvider> providerFactory,
        SubagentOptions? options = null,
        IExecutionBroker? executionBroker = null,
        string? workspaceRoot = null,
        WorktreeManager? worktreeManager = null,
        HeterogeneousSubagentScheduler? scheduler = null,
        Func<SubagentPlacementReceipt, IDisposable?>? executionScopeFactory = null,
        Func<SubagentChildDefinition, IProviderRuntime>? providerRuntimeFactory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parentSessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        _parentSessionId = parentSessionId;
        _model = model;
        _workspaceRoot = ValidateDirectory(
            workspaceRoot ?? workingDirectory,
            containingRoot: null,
            description: "Subagent workspace root");
        _workingDirectory = ValidateDirectory(
            workingDirectory,
            _workspaceRoot,
            "Subagent working directory");
        _sessionDb = sessionDb ?? throw new ArgumentNullException(nameof(sessionDb));
        _eventBus = eventBus ?? throw new ArgumentNullException(nameof(eventBus));
        _parentTools = parentTools ?? throw new ArgumentNullException(nameof(parentTools));
        ArgumentNullException.ThrowIfNull(providerFactory);
        _providerRuntimeFactory = providerRuntimeFactory
            ?? (definition => new FixedProviderRuntime(providerFactory(definition)));
        _options = options ?? new SubagentOptions();
        _executionBroker = executionBroker ?? new DefaultExecutionBroker();
        _ownsExecutionBroker = executionBroker is null;
        _worktreeManager = worktreeManager;
        _options.Validate();
        _scheduler = scheduler ?? HeterogeneousSubagentScheduler.CreateSingle(
            model,
            _options.MaxConcurrentChildren);
        _executionScopeFactory = executionScopeFactory;
        _childSlots = new SemaphoreSlim(
            _options.MaxConcurrentChildren,
            _options.MaxConcurrentChildren);
        _eventMirror = new SubagentEventMirror(_eventBus);
    }

    public bool HasPending => !_completions.IsEmpty;

    public bool IsSpawnPaused => Volatile.Read(ref _spawnPaused) != 0;

    public int ActiveCount => _active.Count;

    public int BackgroundRunning => _background.Values.Count(record => record.Status == "running");

    public void AttachTo(AgentEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        if (!string.Equals(engine.SessionId, _parentSessionId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The coordinator parent session does not match the engine.");
        }

        engine.AttachBackgroundWork(this, this);
        Interlocked.Exchange(ref _detachedDeliveryAttached, 1);
    }

    public bool SetSpawnPaused(bool paused)
    {
        Interlocked.Exchange(ref _spawnPaused, paused ? 1 : 0);
        return paused;
    }

    public DelegationStatusSnapshot GetStatus()
    {
        return new DelegationStatusSnapshot(
            _active.Values
                .Select(record => new ActiveSubagentSnapshot(
                    record.Definition.SubagentId,
                    record.Definition.ChildSessionId,
                    record.Definition.Goal,
                    record.Definition.Depth,
                    record.Definition.Model,
                    record.Engine.State.ToString().ToLowerInvariant(),
                    record.Definition.Placement?.ProviderId,
                    record.Definition.Placement?.EnvironmentId,
                    record.Definition.Placement?.ProfileId,
                    record.Definition.DisplayName,
                    record.Definition.GoalSummary))
                .OrderBy(record => record.SubagentId, StringComparer.Ordinal)
                .ToArray(),
            IsSpawnPaused,
            SubagentOptions.MaxDepth,
            _options.MaxConcurrentChildren,
            BackgroundRunning,
            _scheduler.Snapshot());
    }

    public async Task<int> RecoverInterruptedChildrenAsync(
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var children = await _sessionDb.ListOpenSubagentSessionsAsync(
                _parentSessionId,
                cancellationToken)
            .ConfigureAwait(false);
        var recovered = 0;
        foreach (var child in children)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var config = ParseChildModelConfig(child.ModelConfig);
            var card = config["_subagent_card"] as JsonObject ?? new JsonObject();
            var previousStatus = ReadPersistedString(card["status"])?.ToLowerInvariant();
            if (previousStatus is "completed" or "failed" or "interrupted")
            {
                await _sessionDb.EndSessionAsync(
                    child.Id,
                    previousStatus,
                    cancellationToken).ConfigureAwait(false);
                continue;
            }

            const string runtimeNotice =
                "LLATIA restarted before this subagent reported a final result. Its prior external "
                + "outcome is unknown and no automatic replay was attempted.";
            var subagentId = ReadPersistedString(card["id"])
                ?? ReadPersistedString(config["_subagent_id"])
                ?? child.Id;
            var name = ReadPersistedString(card["name"])
                ?? ReadPersistedString(config["_subagent_name"])
                ?? child.Title
                ?? child.DisplayName
                ?? "Subagent";
            var goal = ReadPersistedString(card["goal"])
                ?? ReadPersistedString(config["_subagent_goal"])
                ?? string.Empty;
            var goalSummary = ReadPersistedString(card["goal_summary"])
                ?? ReadPersistedString(config["_subagent_goal_summary"])
                ?? goal;
            card["version"] ??= 1;
            card["id"] = subagentId;
            card["name"] = name;
            card["goal"] = goal;
            card["goal_summary"] = goalSummary;
            card["status"] = "interrupted";
            card["runtime_notice"] = runtimeNotice;
            config["_subagent_card"] = card;
            await _sessionDb.UpdateSessionAsync(
                child with { ModelConfig = config.ToJsonString() },
                cancellationToken).ConfigureAwait(false);
            await _sessionDb.EndSessionAsync(
                child.Id,
                "interrupted",
                cancellationToken).ConfigureAwait(false);

            var payload = new JsonObject
            {
                ["subagent_id"] = subagentId,
                ["parent_id"] = _parentSessionId,
                ["child_session_id"] = child.Id,
                ["name"] = name,
                ["goal"] = goal,
                ["goal_summary"] = goalSummary,
                ["model"] = child.Model,
                ["status"] = "interrupted",
                ["summary"] = card["summary"]?.DeepClone(),
                ["runtime_notice"] = runtimeNotice,
                ["recovered"] = true,
            };
            await _sessionDb.AppendTranscriptEventAsync(
                new SemanticTranscriptEventDraft
                {
                    SessionId = _parentSessionId,
                    EventKey = SemanticTranscriptEventKey.Create(
                        SemanticTranscriptEventKind.SubagentCompleted,
                        subagentId),
                    Kind = SemanticTranscriptEventKind.SubagentCompleted,
                    TurnId = subagentId,
                    BlockId = child.Id,
                    Payload = (JsonObject)payload.DeepClone(),
                },
                cancellationToken).ConfigureAwait(false);
            await _eventBus.PublishAsync(
                new AgentEvent(
                    AgentEventType.SubagentComplete,
                    _parentSessionId,
                    ToElement(payload)),
                cancellationToken).ConfigureAwait(false);
            recovered++;
        }

        return recovered;
    }

    public void RegisterTool(ToolRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.Register(CreateToolEntry());
    }

    public ToolEntry CreateToolEntry()
    {
        return new ToolEntry(
            "delegate_task",
            "delegation",
            new JsonObject
            {
                ["name"] = "delegate_task",
                ["description"] =
                    "Delegate one or more tasks to fresh child agents; one tasks entry creates one child.",
                ["parameters"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["tasks"] = new JsonObject
                        {
                            ["type"] = "array",
                            ["minItems"] = 1,
                            ["maxItems"] = _options.MaxConcurrentChildren,
                            ["description"] =
                                "Task(s) to run; one entry creates one child and several run in parallel.",
                            ["items"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject
                                {
                                    ["goal"] = new JsonObject
                                    {
                                        ["type"] = "string",
                                        ["minLength"] = MinimumBatchGoalCharacters,
                                    },
                                    ["name"] = new JsonObject
                                    {
                                        ["type"] = "string",
                                        ["maxLength"] = MaximumDisplayNameCharacters,
                                    },
                                    ["goal_summary"] = new JsonObject
                                    {
                                        ["type"] = "string",
                                        ["maxLength"] = MaximumGoalSummaryCharacters,
                                    },
                                    ["context"] = new JsonObject { ["type"] = "string" },
                                    ["output_schema"] = OutputSchemaProperty(),
                                    ["toolsets"] = new JsonObject
                                    {
                                        ["type"] = "array",
                                        ["items"] = new JsonObject { ["type"] = "string" },
                                    },
                                    ["workspace_mode"] = WorkspaceModeSchema(),
                                    ["requirements"] = RequirementsSchema(),
                                },
                                ["required"] = new JsonArray("goal"),
                                ["additionalProperties"] = false,
                            },
                        },
                        ["background"] = new JsonObject
                        {
                            ["type"] = "boolean",
                            ["default"] = false,
                            ["description"] = "Return immediately and deliver the completed result later.",
                        },
                        ["action"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["enum"] = new JsonArray("spawn", "list", "steer", "stop"),
                            ["default"] = "spawn",
                            ["description"] =
                                "Control this session's live children. Omit for spawn; list returns ids; steer redirects one child; stop ends one child early.",
                        },
                        ["subagent_id"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "Target id for steer or stop; obtain it with action=list.",
                        },
                        ["message"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["maxLength"] = MaximumSteerCharacters,
                            ["description"] = "Directive delivered at the target child's next safe iteration boundary.",
                        },
                    },
                    ["additionalProperties"] = false,
                },
            },
            ExecuteToolAsync,
            Description: "Run or control independent depth-1 child agents owned by this session.");
    }

    public async Task<SubagentRunResult> RunAsync(
        SubagentTaskRequest request,
        int parentDepth = 0,
        CancellationToken cancellationToken = default)
    {
        using var safetyTwinScope = SafetyTwinRuntime.Suppress();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsSpawnPaused)
        {
            return new SubagentRunResult
            {
                SubagentId = string.Empty,
                ChildSessionId = string.Empty,
                Status = "rejected",
                Error = "Delegation spawning is paused.",
            };
        }

        if (!SubagentOutputContract.TryNormalize(
                request.OutputSchema,
                out var normalizedOutputSchema,
                out var outputSchemaError))
        {
            return RejectedResult(
                "invalid_output_schema",
                outputSchemaError ?? "The delegated output schema is invalid.");
        }
        if (normalizedOutputSchema is not null
            && !ReferenceEquals(normalizedOutputSchema, request.OutputSchema))
        {
            request = request with { OutputSchema = normalizedOutputSchema };
        }

        await _childSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SubagentResourceRequirements requirements;
            try
            {
                requirements = request.Requirements.NormalizeAndValidate();
            }
            catch (ArgumentException exception)
            {
                return RejectedResult("invalid_resource_requirements", exception.Message);
            }

            var attempts = new List<SubagentRunResult>(requirements.MaximumMigrations + 1);
            var excludedProfiles = new HashSet<string>(StringComparer.Ordinal);
            string? migratedFrom = null;
            for (var attempt = 0; attempt <= requirements.MaximumMigrations; attempt++)
            {
                ISubagentResourceReservation reservation;
                try
                {
                    reservation = await _scheduler.ReserveAsync(
                        requirements,
                        attempt,
                        migratedFrom,
                        excludedProfiles,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (SubagentPlacementException exception)
                {
                    if (attempts.Count == 0)
                    {
                        return RejectedResult(exception.Code, exception.Message);
                    }
                    var last = attempts[^1];
                    return FinalizeAttemptChain(last with
                    {
                        Blocker = $"Safe migration stopped ({exception.Code}): {exception.Message}",
                    }, attempts);
                }
                catch (ArgumentException exception)
                {
                    if (attempts.Count == 0)
                    {
                        return RejectedResult("invalid_or_expired_resource_requirements", exception.Message);
                    }
                    var last = attempts[^1];
                    return FinalizeAttemptChain(last with
                    {
                        Blocker = "Safe migration stopped because its deadline or resource contract expired: "
                                  + exception.Message,
                    }, attempts);
                }

                await using (reservation.ConfigureAwait(false))
                {
                    var result = await RunCoreAsync(
                        request,
                        parentDepth,
                        reservation.Placement,
                        cancellationToken).ConfigureAwait(false);
                    attempts.Add(result);
                    if (!CanMigrateSafely(result, requirements, attempt))
                    {
                        return FinalizeAttemptChain(result, attempts);
                    }

                    migratedFrom = reservation.Placement.ProfileId;
                    excludedProfiles.Add(migratedFrom);
                }
            }

            return FinalizeAttemptChain(attempts[^1], attempts);
        }
        finally
        {
            _childSlots.Release();
        }
    }

    public async Task<SubagentBatchResult> RunBatchAsync(
        IReadOnlyList<SubagentTaskRequest> requests,
        int parentDepth = 0,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Count == 0)
        {
            throw new ArgumentException("At least one task is required.", nameof(requests));
        }

        var stopwatch = Stopwatch.StartNew();
        var pending = requests
            .Select(request => RunAsync(request, parentDepth, cancellationToken))
            .ToArray();
        var results = await Task.WhenAll(pending).ConfigureAwait(false);
        stopwatch.Stop();
        return new SubagentBatchResult(
            results,
            Math.Round(stopwatch.Elapsed.TotalSeconds, 3));
    }

    private static SubagentRunResult RejectedResult(string code, string message) => new()
    {
        SubagentId = string.Empty,
        ChildSessionId = string.Empty,
        Status = "rejected",
        Error = message,
        Blocker = $"{code}: {message}",
    };

    private static bool CanMigrateSafely(
        SubagentRunResult result,
        SubagentResourceRequirements requirements,
        int attempt)
    {
        if (attempt >= requirements.MaximumMigrations
            || !string.Equals(result.Status, "failed", StringComparison.Ordinal)
            || result.Placement is null)
        {
            return false;
        }

        return requirements.SideEffectPolicy switch
        {
            SubagentSideEffectPolicy.None => result.ToolCount == 0
                                             && result.FilesWritten.Count == 0,
            SubagentSideEffectPolicy.Idempotent => result.ToolCount == 0
                                                   && result.FilesWritten.Count == 0,
            _ => false,
        };
    }

    private static SubagentRunResult FinalizeAttemptChain(
        SubagentRunResult last,
        IReadOnlyList<SubagentRunResult> attempts)
    {
        var usage = CombineUsage(attempts.Select(attempt => attempt.Usage));
        var filesRead = attempts.SelectMany(attempt => attempt.FilesRead)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Take(200)
            .ToArray();
        var filesWritten = attempts.SelectMany(attempt => attempt.FilesWritten)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Take(200)
            .ToArray();
        return last with
        {
            DurationSeconds = Math.Round(attempts.Sum(attempt => attempt.DurationSeconds), 3),
            Usage = usage,
            ApiCalls = attempts.Sum(attempt => attempt.ApiCalls),
            ToolCount = attempts.Sum(attempt => attempt.ToolCount),
            FilesRead = filesRead,
            FilesWritten = filesWritten,
            Attempts = attempts.Select((attempt, index) => new SubagentAttemptSummary(
                index,
                attempt.SubagentId,
                attempt.ChildSessionId,
                attempt.Status,
                attempt.Placement?.ProfileId ?? string.Empty,
                attempt.Placement?.ProviderId ?? string.Empty,
                attempt.Placement?.Model ?? string.Empty,
                attempt.Placement?.EnvironmentId ?? string.Empty,
                attempt.DurationSeconds,
                attempt.Usage.EstimatedCostUsd,
                attempt.ToolCount > 0 || attempt.FilesWritten.Count > 0,
                attempt.Error)).ToArray(),
        };
    }

    private static ModelUsageSummary CombineUsage(IEnumerable<ModelUsageSummary> values)
    {
        var usages = values.ToArray();
        var allCostsKnown = usages.All(usage => usage.EstimatedCostUsd is not null);
        return new ModelUsageSummary(
            usages.Sum(usage => usage.InputTokens),
            usages.Sum(usage => usage.OutputTokens),
            usages.Sum(usage => usage.TotalTokens),
            usages.Sum(usage => usage.CacheReadTokens),
            usages.Sum(usage => usage.CacheWriteTokens),
            usages.Sum(usage => usage.ReasoningTokens),
            allCostsKnown ? usages.Sum(usage => usage.EstimatedCostUsd!.Value) : null,
            MergeUsageLabel(usages.Select(usage => usage.CostStatus), "unknown") ?? "unknown",
            MergeUsageLabel(usages.Select(usage => usage.CostSource), "none") ?? "none",
            MergeUsageLabel(usages.Select(usage => usage.PricingVersion), null),
            MergeUsageLabel(usages.Select(usage => usage.BillingMode), null));
    }

    private static string? MergeUsageLabel(IEnumerable<string?> values, string? fallback)
    {
        var labels = values
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!.Trim())
            .Distinct(StringComparer.Ordinal)
            .Take(4)
            .ToArray();
        return labels.Length switch
        {
            0 => fallback,
            1 => labels[0],
            _ => "mixed:" + string.Join("+", labels),
        };
    }

    private async Task<SubagentRunResult> RunCoreAsync(
        SubagentTaskRequest request,
        int parentDepth,
        SubagentPlacementReceipt placement,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Goal))
        {
            throw new ArgumentException("A non-empty goal is required.", nameof(request));
        }

        if (parentDepth >= SubagentOptions.MaxDepth)
        {
            return new SubagentRunResult
            {
                SubagentId = string.Empty,
                ChildSessionId = string.Empty,
                Status = "rejected",
                Error = $"Delegation depth limit reached (depth={parentDepth}, max={SubagentOptions.MaxDepth}).",
            };
        }

        var subagentId = $"subagent-{Guid.NewGuid():N}";
        var childSessionId = $"subagent_{Guid.NewGuid():N}";
        var goal = request.Goal.Trim();
        var displayName = CreateDisplayName(request.Name, goal);
        var goalSummary = CreateGoalSummary(request.GoalSummary, goal);
        var selectedToolsets = NormalizeToolsets(request.Toolsets);
        var childContext = string.IsNullOrWhiteSpace(request.Context) ? null : request.Context.Trim();
        if (request.OutputSchema is not null)
        {
            childContext = SubagentOutputContract.AppendToContext(childContext, request.OutputSchema);
        }
        var definition = new SubagentChildDefinition(
            subagentId,
            childSessionId,
            _parentSessionId,
            goal,
            childContext,
            parentDepth + 1,
            placement.Model,
            selectedToolsets)
        {
            Placement = placement,
            DisplayName = displayName,
            GoalSummary = goalSummary,
        };
        var stopwatch = Stopwatch.StartNew();

        var parentSession = await _sessionDb.GetSessionAsync(_parentSessionId, cancellationToken)
            .ConfigureAwait(false);
        var inheritedWorkingDirectory = ResolveRecordedWorkingDirectory(
            parentSession?.Cwd,
            _workingDirectory,
            _workspaceRoot);
        var isKanbanWorker = IsKanbanWorkerRequest(request);
        var requestedChildDirectory = isKanbanWorker
            ? ValidateDirectory(
                request.WorkingDirectory!,
                containingRoot: null,
                description: "Kanban worker workspace")
            : string.IsNullOrWhiteSpace(request.WorkingDirectory)
                ? inheritedWorkingDirectory
                : ValidateDirectory(
                    Path.IsPathFullyQualified(request.WorkingDirectory)
                        ? request.WorkingDirectory
                        : Path.GetFullPath(request.WorkingDirectory, inheritedWorkingDirectory),
                    _workspaceRoot,
                    "Subagent working directory");
        WorktreeRegistration? childWorktree = null;
        try
        {
        var remoteExecution = placement.ExecutionClass is SubagentExecutionClass.Ssh
            or SubagentExecutionClass.Wsl2
            or SubagentExecutionClass.Docker;
        var readOnlyBase = !isKanbanWorker
                           && (remoteExecution
                               || request.WorkspaceMode == SubagentWorkspaceMode.ReadOnlyBase);
        if (!isKanbanWorker && !readOnlyBase && _worktreeManager is null)
        {
            if (request.WorkspaceMode == SubagentWorkspaceMode.IsolatedWorktree)
            {
                throw new InvalidOperationException(
                    "The delegated child requested isolation, but no worktree manager is available.");
            }
            readOnlyBase = true;
        }
        if (!isKanbanWorker && !remoteExecution && !readOnlyBase && _worktreeManager is not null)
        {
            childWorktree = await _worktreeManager.TryCreateIsolatedAsync(
                new WorktreeCreateRequest(
                    requestedChildDirectory,
                    childSessionId,
                    OwnerKind: "subagent"),
                cancellationToken).ConfigureAwait(false);
            if (childWorktree is null
                && request.WorkspaceMode == SubagentWorkspaceMode.IsolatedWorktree)
            {
                throw new InvalidOperationException(
                    "The delegated child requested isolation, but its cwd is not a Git repository.");
            }
            readOnlyBase = childWorktree is null;
        }
        var childWorkspaceRoot = childWorktree?.WorktreePath
            ?? (isKanbanWorker ? requestedChildDirectory : _workspaceRoot);
        var childWorkingDirectory = childWorktree?.WorktreePath ?? requestedChildDirectory;
        var childExecutionProfileId = readOnlyBase
            ? DefaultExecutionBroker.ReadOnlyProfileId
            : ExecutionProfile.WorkspaceWriteProfileId;
        var childProfileName = string.IsNullOrWhiteSpace(request.ProfileName)
            ? parentSession?.ProfileName
            : request.ProfileName.Trim();
        var childModelConfig = BuildChildModelConfig(request.InternalSessionMetadata);
        childModelConfig["_workspace_mode"] = childWorktree is not null
            ? "isolated"
            : remoteExecution ? "remote-managed"
            : readOnlyBase ? "read-only" : "managed-external";
        childModelConfig["_worktree_id"] = childWorktree?.Id;
        childModelConfig["_worktree_branch"] = childWorktree?.Branch;
        childModelConfig["_placement_profile"] = placement.ProfileId;
        childModelConfig["_placement_provider"] = placement.ProviderId;
        childModelConfig["_placement_environment"] = placement.EnvironmentId;
        childModelConfig["_placement_reservation"] = placement.ReservationId;
        childModelConfig["_subagent_id"] = definition.SubagentId;
        childModelConfig["_subagent_name"] = displayName;
        childModelConfig["_subagent_goal"] = definition.Goal;
        childModelConfig["_subagent_goal_summary"] = goalSummary;
        childModelConfig["_subagent_card"] = BuildPersistedSubagentCard(definition);

        await _sessionDb.CreateSessionAsync(
            new SessionCreate
            {
                Id = childSessionId,
                Source = "subagent",
                Model = placement.Model,
                ModelConfig = childModelConfig.ToJsonString(),
                ParentSessionId = _parentSessionId,
                Cwd = childWorkingDirectory,
                ProfileName = childProfileName,
            },
            cancellationToken).ConfigureAwait(false);
        if (childWorktree is not null
            && await _sessionDb.GetSessionAsync(childSessionId, cancellationToken).ConfigureAwait(false)
                is { } createdChild)
        {
            await _sessionDb.UpdateSessionAsync(createdChild with
            {
                GitBranch = childWorktree.Branch,
                GitRepoRoot = childWorktree.RepositoryRoot,
            }, cancellationToken).ConfigureAwait(false);
        }

        var persistedDisplayName = await _sessionDb.SetUniqueSessionTitleAsync(
            childSessionId,
            displayName,
            cancellationToken).ConfigureAwait(false);
        definition = definition with { DisplayName = persistedDisplayName };

        await PublishParentAsync(
            AgentEventType.SubagentSpawnRequested,
            definition,
            new JsonObject { ["status"] = "queued" },
            cancellationToken).ConfigureAwait(false);
        await PublishParentAsync(
            AgentEventType.SubagentStart,
            definition,
            PlacementPayload(placement, "running"),
            cancellationToken).ConfigureAwait(false);

        AgentTurnResult? turn = null;
        string? error = null;
        SubagentSchemaValidation? schemaValidation = null;
        var schemaRetries = 0;
        var childCapabilities = CreateChildCapabilityScope(childSessionId, selectedToolsets);
        var childRegistry = childCapabilities.Tools;
        var childBus = new ChildRelayEventBus(_eventMirror, definition);
        using var executionScope = _executionScopeFactory?.Invoke(placement);
        AgentEngine child;
        try
        {
            var childRuntime = _providerRuntimeFactory(definition)
                ?? throw new InvalidOperationException("The subagent provider runtime is unavailable.");
            var childRoute = childRuntime.CurrentRoute;
            var childContextOptions = new ContextOptions();
            if (childRoute is not null)
            {
                childContextOptions = childContextOptions with
                {
                    ContextLength = childRoute.ContextWindow is > 0
                        ? childRoute.ContextWindow.Value
                        : childContextOptions.ContextLength,
                    MaxOutputTokens = childRoute.MaxOutputTokens,
                };
            }

            child = new AgentEngine(
                new AgentEngineOptions
                {
                    SessionId = childSessionId,
                    Model = placement.Model,
                    Provider = placement.ProviderId,
                    Source = "subagent",
                    ProfileName = childProfileName,
                    WorkingDirectory = childWorkingDirectory,
                    WorkspaceRoot = childWorkspaceRoot,
                    ExecutionProfileId = childExecutionProfileId,
                    MaxIterations = _options.MaxIterations,
                    SafetyTwinPolicyAuthorized = _options.AutoApproveDangerousCommands,
                    RequestTimeout = TimeSpan.FromSeconds(1_800),
                    StaleTimeout = TimeSpan.FromSeconds(90),
                    MaxOutputTokens = childRoute?.MaxOutputTokens,
                    Reasoning = childRoute?.Reasoning ?? _options.Reasoning,
                    EnabledToolsets = selectedToolsets,
                    Context = childContextOptions,
                },
                childRuntime,
                _sessionDb,
                childBus,
                childRegistry,
                new SubagentSystemPromptComposer(definition),
                executionBroker: _executionBroker,
                operationLedger: _parentTools.OperationLedger,
                operationLink: _parentTools.OperationLink,
                ownedCapabilityScope: childCapabilities);
        }
        catch
        {
            await childCapabilities.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        await using var childLifetime = child;
        using var childStop = new CancellationTokenSource();
        var activeChild = new ActiveChild(definition, child, childStop);
        _active[subagentId] = activeChild;
        string? missedSteer = null;
        using var childTimeout = _options.ChildTimeout == Timeout.InfiniteTimeSpan
            ? null
            : new CancellationTokenSource(_options.ChildTimeout);
        using var deadlineTimeout = request.Requirements.DeadlineUtc is { } deadline
            ? new CancellationTokenSource(
                deadline <= DateTimeOffset.UtcNow
                    ? TimeSpan.Zero
                    : deadline - DateTimeOffset.UtcNow)
            : null;
        var linkedTokens = new List<CancellationToken>(4)
        {
            cancellationToken,
            childStop.Token,
        };
        if (childTimeout is not null) linkedTokens.Add(childTimeout.Token);
        if (deadlineTimeout is not null) linkedTokens.Add(deadlineTimeout.Token);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(linkedTokens.ToArray());
        using var cascade = linked.Token.Register(() => activeChild.TryStop(
            childTimeout?.IsCancellationRequested == true
                ? "Delegated child timed out."
                : deadlineTimeout?.IsCancellationRequested == true
                    ? "Delegated child deadline expired."
                : "Parent interrupted."));

        try
        {
            turn = await child.SubmitPromptAsync(BuildChildPrompt(definition), linked.Token)
                .ConfigureAwait(false);
            if (request.OutputSchema is not null)
            {
                schemaValidation = SubagentOutputContract.Validate(turn.Response, request.OutputSchema);
                if (!schemaValidation.IsValid
                    && !string.IsNullOrWhiteSpace(turn.Response)
                    && !turn.Interrupted)
                {
                    schemaRetries = 1;
                    try
                    {
                        var correctionPrompt = SubagentOutputContract.BuildRetryMessage(
                            schemaValidation.Errors);
                        if (!string.IsNullOrWhiteSpace(turn.PendingSteer))
                        {
                            correctionPrompt += "\n\n[Additional parent direction]\n"
                                + turn.PendingSteer.Trim();
                        }
                        var retry = await child.SubmitPromptAsync(correctionPrompt, linked.Token)
                            .ConfigureAwait(false);
                        var combinedUsage = CombineUsage([turn.Usage, retry.Usage]);
                        turn = retry with
                        {
                            Response = string.IsNullOrWhiteSpace(retry.Response)
                                ? turn.Response
                                : retry.Response,
                            Usage = combinedUsage,
                            Iterations = turn.Iterations + retry.Iterations,
                        };
                        schemaValidation = SubagentOutputContract.Validate(
                            turn.Response,
                            request.OutputSchema);
                    }
                    catch (OperationCanceledException) when (linked.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        schemaValidation = new SubagentSchemaValidation(
                            false,
                            [.. schemaValidation.Errors,
                             "Correction turn failed: "
                             + LLATIA.Trust.SecretRedactor.Redact(exception.Message)]);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            error = childTimeout?.IsCancellationRequested == true
                ? $"Subagent exceeded its {_options.ChildTimeout.TotalSeconds:0}-second timeout."
                : deadlineTimeout?.IsCancellationRequested == true
                    ? "Subagent deadline expired."
                    : activeChild.StopReason ?? "Parent interrupted the subagent.";
        }
        catch (Exception exception)
        {
            error = $"{exception.GetType().Name}: "
                + LLATIA.Trust.SecretRedactor.Redact(exception.Message);
        }
        finally
        {
            if (_active.TryRemove(subagentId, out var closingChild))
            {
                missedSteer = closingChild.CloseSteeringAndDrain(turn?.PendingSteer);
            }
            else
            {
                missedSteer = JoinSteer(turn?.PendingSteer, child.CloseSteeringAndDrain());
            }
        }

        stopwatch.Stop();
        var messages = await _sessionDb.GetMessagesAsync(
            childSessionId,
            cancellationToken: CancellationToken.None).ConfigureAwait(false);
        var session = await _sessionDb.GetSessionAsync(
            childSessionId,
            CancellationToken.None).ConfigureAwait(false);
        var files = CollectFileRollup(messages);
        if (request.OutputSchema is not null && schemaValidation is null)
        {
            schemaValidation = SubagentOutputContract.Validate(turn?.Response, request.OutputSchema);
        }
        WorktreeStatusSnapshot? childWorktreeStatus = null;
        IReadOnlyList<string> worktreeUnmeasuredFields = Array.Empty<string>();
        string? worktreeInspectionNote = null;
        if (childWorktree is not null && _worktreeManager is not null)
        {
            try
            {
                childWorktreeStatus = await _worktreeManager
                    .InspectAsync(childWorktree.Id, CancellationToken.None)
                    .ConfigureAwait(false);
                if (childWorktreeStatus is null)
                {
                    worktreeUnmeasuredFields = AllWorktreeInspectionFields;
                    worktreeInspectionNote =
                        "The managed worktree registration disappeared before final inspection. "
                        + "Its state is unknown and the on-disk worktree must be reviewed manually.";
                }
                else if (!childWorktreeStatus.InspectionSucceeded)
                {
                    worktreeUnmeasuredFields = childWorktreeStatus.UnmeasuredFields;
                    worktreeInspectionNote = childWorktreeStatus.InspectionNote;
                }
            }
            catch (Exception exception)
            {
                worktreeUnmeasuredFields = AllWorktreeInspectionFields;
                worktreeInspectionNote =
                    $"Git worktree inspection raised {exception.GetType().Name}. "
                    + "No clean/zero state was proven; the worktree was preserved for manual review.";
            }
        }
        var worktreeInspectionFailed = childWorktree is not null
                                       && (childWorktreeStatus is null
                                           || !childWorktreeStatus.InspectionSucceeded);
        var rawSummary = turn?.Response;
        var safeMissedSteer = string.IsNullOrWhiteSpace(missedSteer)
            ? null
            : LLATIA.Trust.SecretRedactor.Redact(missedSteer.Trim());
        var summary = BuildCompletionSummary(
            rawSummary,
            safeMissedSteer,
            _options.MaxSummaryCharacters);
        var contractFailed = turn?.Completed == true
            && turn.Interrupted != true
            && error is null
            && request.OutputSchema is not null
            && schemaValidation?.IsValid == false;
        if (contractFailed)
        {
            var detail = string.Join("; ", schemaValidation!.Errors.Take(3));
            error = "Output contract validation failed"
                + (schemaRetries > 0 ? " after one correction" : string.Empty)
                + (string.IsNullOrWhiteSpace(detail) ? "." : $": {detail}");
        }
        var status = contractFailed
            ? "failed"
            : linked.IsCancellationRequested || turn?.Interrupted == true
                ? "interrupted"
                : error is not null
                    ? "failed"
                    : turn?.Completed == true
                        ? "completed"
                        : "failed";
        error ??= turn?.Error?.SafeMessage;
        var result = new SubagentRunResult
        {
            SubagentId = subagentId,
            ChildSessionId = childSessionId,
            Status = status,
            Name = definition.DisplayName,
            GoalSummary = definition.GoalSummary,
            Summary = summary,
            Error = error,
            MissedSteer = safeMissedSteer,
            DurationSeconds = Math.Round(stopwatch.Elapsed.TotalSeconds, 3),
            Usage = turn?.Usage ?? new ModelUsageSummary(0, 0, 0),
            ApiCalls = session?.ApiCallCount ?? 0,
            ToolCount = messages.Count(message => message.Role == "tool"),
            FilesRead = files.Read,
            FilesWritten = files.Written,
            WorktreeId = childWorktree?.Id,
            WorktreePath = childWorktree?.WorktreePath,
            WorktreeBranch = childWorktreeStatus?.Branch ?? childWorktree?.Branch,
            WorktreeDirty = childWorktreeStatus?.Dirty == true,
            WorktreeInspectionFailed = worktreeInspectionFailed,
            WorktreeUnmeasuredFields = worktreeUnmeasuredFields,
            WorktreeInspectionNote = worktreeInspectionNote,
            Placement = placement,
            Blocker = status == "failed" ? error : null,
            SchemaValid = schemaValidation?.IsValid,
            SchemaRetries = schemaRetries,
            SchemaErrors = schemaValidation?.Errors ?? Array.Empty<string>(),
        };
        result = result with
        {
            MergeProposal = CreateMergeProposal(result),
        };

        await PersistSubagentCardAsync(session, definition, result).ConfigureAwait(false);
        await _sessionDb.EndSessionAsync(
            childSessionId,
            result.Status,
            CancellationToken.None).ConfigureAwait(false);

        await PublishParentAsync(
            AgentEventType.SubagentComplete,
            definition,
            CompletionPayload(result),
            CancellationToken.None).ConfigureAwait(false);
        return result;
        }
        finally
        {
            if (childWorktree is not null && _worktreeManager is not null)
            {
                await _worktreeManager.ReleaseOwnerAsync(childSessionId, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
    }

    private JsonObject BuildChildModelConfig(JsonObject? internalMetadata)
    {
        var result = new JsonObject
        {
            ["_delegate_from"] = _parentSessionId,
        };
        if (internalMetadata is null)
        {
            return result;
        }

        foreach (var (key, value) in internalMetadata)
        {
            if (key.Length <= 1
                || key[0] != '_'
                || string.Equals(key, "_delegate_from", StringComparison.Ordinal))
            {
                continue;
            }

            result[key] = value?.DeepClone();
        }

        return result;
    }

    private async Task PersistSubagentCardAsync(
        SessionRecord? session,
        SubagentChildDefinition definition,
        SubagentRunResult result)
    {
        if (session is null)
        {
            return;
        }

        var config = ParseChildModelConfig(session.ModelConfig);
        config["_subagent_id"] = definition.SubagentId;
        config["_subagent_name"] = definition.DisplayName;
        config["_subagent_goal"] = definition.Goal;
        config["_subagent_goal_summary"] = definition.GoalSummary;
        config["_subagent_card"] = BuildPersistedSubagentCard(definition, result);
        await _sessionDb.UpdateSessionAsync(
            session with { ModelConfig = config.ToJsonString() },
            CancellationToken.None).ConfigureAwait(false);
    }

    private static JsonObject ParseChildModelConfig(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new JsonObject();
        }

        try
        {
            return JsonNode.Parse(json) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            return new JsonObject();
        }
    }

    private static string? ReadPersistedString(JsonNode? node)
        => node is JsonValue value
           && value.TryGetValue<string>(out var text)
           && !string.IsNullOrWhiteSpace(text)
            ? text.Trim()
            : null;

    private static JsonObject BuildPersistedSubagentCard(
        SubagentChildDefinition definition,
        SubagentRunResult? result = null)
    {
        var card = new JsonObject
        {
            ["version"] = 1,
            ["id"] = definition.SubagentId,
            ["name"] = result?.Name ?? definition.DisplayName,
            ["goal"] = definition.Goal,
            ["goal_summary"] = result?.GoalSummary ?? definition.GoalSummary,
            ["status"] = result?.Status ?? "queued",
            ["summary"] = result?.Summary,
            ["error"] = result?.Error,
            ["missed_steer"] = result?.MissedSteer,
            ["duration_seconds"] = result is null ? null : JsonValue.Create(result.DurationSeconds),
            ["tool_count"] = result is null ? null : JsonValue.Create(result.ToolCount),
            ["files_read"] = result is null
                ? null
                : new JsonArray(result.FilesRead.Select(value => JsonValue.Create(value)).ToArray<JsonNode?>()),
            ["files_written"] = result is null
                ? null
                : new JsonArray(result.FilesWritten.Select(value => JsonValue.Create(value)).ToArray<JsonNode?>()),
            ["placement_text"] = result is null ? null : BuildPersistedPlacementText(result.Placement),
            ["blocker"] = result?.Blocker,
            ["merge_proposal"] = result is null ? null : BuildPersistedMergeProposalText(result.MergeProposal),
            ["worktree_inspection_note"] = result?.WorktreeInspectionNote,
        };
        if (result?.SchemaValid is { } schemaValid)
        {
            card["schema_valid"] = schemaValid;
            if (result.SchemaRetries > 0)
            {
                card["schema_retries"] = result.SchemaRetries;
            }
            if (!schemaValid && result.SchemaErrors.Count > 0)
            {
                card["schema_errors"] = new JsonArray(
                    result.SchemaErrors.Select(value => JsonValue.Create(value)).ToArray<JsonNode?>());
            }
        }

        return card;
    }

    private static string? BuildPersistedPlacementText(SubagentPlacementReceipt? placement)
    {
        if (placement is null)
        {
            return null;
        }

        var parts = new[]
            {
                string.IsNullOrWhiteSpace(placement.ProviderId) && string.IsNullOrWhiteSpace(placement.Model)
                    ? null
                    : $"{placement.ProviderId} / {placement.Model}",
                placement.EnvironmentLabel,
                $"{placement.ExecutionClass.ToString().ToLowerInvariant()} execution",
                $"{placement.DataBoundary.ToString().ToLowerInvariant()} boundary",
            }
            .Where(value => !string.IsNullOrWhiteSpace(value));
        var text = string.Join(" · ", parts);
        return text.Length == 0 ? null : text;
    }

    private static string? BuildPersistedMergeProposalText(SubagentMergeProposal? proposal)
    {
        if (proposal is null)
        {
            return null;
        }

        return string.Join(
            Environment.NewLine,
            new[]
            {
                $"Merge proposal: {proposal.Status}",
                string.IsNullOrWhiteSpace(proposal.SourceBranch)
                    ? null
                    : $"Source branch: {proposal.SourceBranch}",
                proposal.Instructions,
            }.Where(value => !string.IsNullOrWhiteSpace(value)));
    }

    private static string ResolveRecordedWorkingDirectory(
        string? recorded,
        string fallback,
        string workspaceRoot)
    {
        if (!string.IsNullOrWhiteSpace(recorded))
        {
            try
            {
                return ValidateDirectory(
                    recorded,
                    workspaceRoot,
                    "Recorded subagent working directory");
            }
            catch (Exception exception) when (
                exception is ArgumentException
                    or IOException
                    or NotSupportedException
                    or UnauthorizedAccessException)
            {
            }
        }

        return ValidateDirectory(fallback, workspaceRoot, "Subagent fallback working directory");
    }

    private static bool IsKanbanWorkerRequest(SubagentTaskRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.WorkingDirectory)
            || request.InternalSessionMetadata is not { } metadata)
        {
            return false;
        }

        return HasNonEmptyString(metadata, "_kanban_board")
               && HasNonEmptyString(metadata, "_kanban_task")
               && HasNonEmptyString(metadata, "_kanban_claim_lock")
               && metadata["_kanban_run_id"] is JsonValue runValue
               && runValue.TryGetValue<long>(out var runId)
               && runId > 0;
    }

    private static bool HasNonEmptyString(JsonObject source, string name)
        => source[name] is JsonValue value
           && value.TryGetValue<string>(out var text)
           && !string.IsNullOrWhiteSpace(text);

    private static string ValidateDirectory(
        string path,
        string? containingRoot,
        string description)
    {
        var resolved = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (containingRoot is not null && !IsWithin(resolved, containingRoot))
        {
            throw new UnauthorizedAccessException(
                $"{description} must remain inside the inherited workspace root.");
        }
        if (!Directory.Exists(resolved))
        {
            throw new DirectoryNotFoundException($"{description} does not exist: {resolved}");
        }

        for (var current = new DirectoryInfo(resolved); current is not null; current = current.Parent)
        {
            if (current.Exists
                && current.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new UnauthorizedAccessException(
                    $"{description} cannot traverse a reparse point: {current.FullName}");
            }
        }

        return resolved;
    }

    private static bool IsWithin(string path, string root)
    {
        var relative = Path.GetRelativePath(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
        return !Path.IsPathFullyQualified(relative)
               && !string.Equals(relative, "..", StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _lifetime.Cancel();
        InterruptAll(_parentSessionId, "Delegation coordinator disposed.");
        var tasks = _background.Values
            .Select(record => record.Task)
            .Where(task => task is not null)
            .Cast<Task>()
            .ToArray();
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch
        {
        }

        foreach (var record in _background.Values)
        {
            record.Cancellation.Dispose();
        }

        _background.Clear();
        await _scheduler.DisposeAsync().ConfigureAwait(false);
        _childSlots.Dispose();
        _lifetime.Dispose();
        if (_ownsExecutionBroker)
        {
            await _executionBroker.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal SessionCapabilityScope CreateChildCapabilityScope(
        string childSessionId,
        IReadOnlyList<string>? toolsets = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(childSessionId);
        var selected = NormalizeToolsets(toolsets);
        var capabilities = new SessionCapabilityScope(
            childSessionId,
            operationLedger: _parentTools.OperationLedger,
            operationLink: _parentTools.OperationLink);
        var child = capabilities.Tools;
        child.SetExecutionRouter(_parentTools.ExecutionRouter);
        foreach (var name in _parentTools.Names)
        {
            if (BlockedTools.Contains(name))
            {
                continue;
            }

            var entry = _parentTools.GetEntry(name);
            if (entry is null || selected.Count > 0
                && !selected.Contains(entry.Toolset, StringComparer.Ordinal)
                && !selected.Contains(entry.Name, StringComparer.Ordinal))
            {
                continue;
            }

            ToolPreflight? preflight = entry.Preflight;
            if (preflight is not null)
            {
                preflight = _options.AutoApproveDangerousCommands
                    ? null
                    : static (_, _, token) =>
                    {
                        token.ThrowIfCancellationRequested();
                        return ValueTask.FromResult<ToolResult?>(new ToolResult(
                            "Subagent auto-denied a guarded tool. Set "
                            + "delegation.subagent_auto_approve=true to opt in.",
                            IsError: true));
                    };
            }

            capabilities.RegisterTool(entry with
            {
                Schema = (JsonObject)entry.Schema.DeepClone(),
                Preflight = preflight,
            });
        }

        return capabilities;
    }

    private async ValueTask<ToolResult> ExecuteToolAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var action = (ReadString(call.Arguments, "action") ?? "spawn").ToLowerInvariant();
        if (action is not ("spawn" or "list" or "steer" or "stop"))
        {
            return ToolError($"Unknown delegation action '{action}'.");
        }
        if (action != "spawn")
        {
            return ExecuteControlAction(action, call.Arguments);
        }

        var sharedContext = call.Arguments["context"]?.GetValue<string>();
        var sharedToolsets = ParseStringArray(call.Arguments["toolsets"]);
        SubagentResourceRequirements sharedRequirements;
        try
        {
            sharedRequirements = ParseRequirements(call.Arguments["requirements"]);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return ToolError("Invalid scheduling requirements: " + exception.Message);
        }
        var requests = new List<SubagentTaskRequest>();
        if (call.Arguments["tasks"] is JsonArray { Count: > 0 } tasks)
        {
            if (ValidateTaskArray(tasks, _options.MaxConcurrentChildren) is { } batchError)
            {
                return ToolError(batchError);
            }

            foreach (var node in tasks)
            {
                var task = (JsonObject)node!;
                var taskGoal = ReadRawString(task, "goal")!;

                var taskToolsets = ParseStringArray(task["toolsets"]);
                SubagentResourceRequirements taskRequirements;
                try
                {
                    taskRequirements = task["requirements"] is null
                        ? sharedRequirements
                        : ParseRequirements(task["requirements"]);
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
                {
                    return ToolError("Invalid task scheduling requirements: " + exception.Message);
                }
                if (!SubagentOutputContract.TryNormalize(
                        task["output_schema"],
                        out var taskOutputSchema,
                        out var taskSchemaError))
                {
                    return ToolError($"Invalid task output_schema: {taskSchemaError}");
                }
                requests.Add(new SubagentTaskRequest(
                    taskGoal,
                    task["context"]?.GetValue<string>() ?? sharedContext,
                    taskToolsets.Count == 0 ? sharedToolsets : taskToolsets)
                {
                    WorkspaceMode = ParseWorkspaceMode(
                        task["workspace_mode"]?.GetValue<string>()
                        ?? call.Arguments["workspace_mode"]?.GetValue<string>()),
                    Requirements = taskRequirements,
                    Name = task["name"]?.GetValue<string>(),
                    GoalSummary = task["goal_summary"]?.GetValue<string>(),
                    OutputSchema = taskOutputSchema,
                });
            }
        }
        else
        {
            var goal = call.Arguments["goal"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(goal))
            {
                return ToolError(
                    "No tasks provided. Pass tasks=[{goal: '...', context: '...'}]; "
                    + "a single child is a one-entry array.");
            }
            if (!SubagentOutputContract.TryNormalize(
                    call.Arguments["output_schema"],
                    out var outputSchema,
                    out var schemaError))
            {
                return ToolError($"Invalid output_schema: {schemaError}");
            }

            requests.Add(new SubagentTaskRequest(goal, sharedContext, sharedToolsets)
            {
                WorkspaceMode = ParseWorkspaceMode(
                    call.Arguments["workspace_mode"]?.GetValue<string>()),
                Requirements = sharedRequirements,
                Name = call.Arguments["name"]?.GetValue<string>(),
                GoalSummary = call.Arguments["goal_summary"]?.GetValue<string>(),
                OutputSchema = outputSchema,
            });
        }

        if (requests.Count == 0)
        {
            return ToolError("No delegated tasks were provided.");
        }

        var background = call.Arguments["background"]?.GetValue<bool>() == true;
        if (background)
        {
            if (Volatile.Read(ref _detachedDeliveryAttached) == 0)
            {
                var fallback = await RunBatchAsync(
                        requests,
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                var fallbackPayload = BatchJson(fallback);
                fallbackPayload["mode"] = "synchronous_fallback";
                fallbackPayload["requested_mode"] = "background";
                fallbackPayload["reason"] = "No detached completion channel is attached.";
                return new ToolResult(
                    fallbackPayload.ToJsonString(),
                    fallback.Results.Any(IsOutputContractFailure));
            }

            var dispatch = DispatchBackground(requests);
            var payload = new JsonObject
            {
                ["status"] = dispatch.Status,
                ["delegation_id"] = dispatch.DelegationId,
                ["error"] = dispatch.Error,
                ["mode"] = "background",
                ["task_count"] = requests.Count,
            };
            return new ToolResult(payload.ToJsonString(), dispatch.Status != "dispatched");
        }

        var result = await RunBatchAsync(requests, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return new ToolResult(
            BatchJson(result).ToJsonString(),
            result.Results.Any(IsOutputContractFailure));
    }

    private static string? ValidateTaskArray(JsonArray tasks, int maxConcurrentChildren)
    {
        if (tasks.Count < 1)
        {
            return "At least one delegated task is required.";
        }
        if (tasks.Count > maxConcurrentChildren)
        {
            return $"Too many delegated tasks: {tasks.Count} provided, but this session permits "
                   + $"at most {maxConcurrentChildren} concurrent children. Split the work into batches.";
        }

        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < tasks.Count; index++)
        {
            if (tasks[index] is not JsonObject task)
            {
                return $"Task {index} must be an object.";
            }

            var goal = ReadRawString(task, "goal");
            if (string.IsNullOrWhiteSpace(goal))
            {
                return $"Task {index} requires a non-empty string goal.";
            }

            var normalized = NormalizeBatchGoal(goal);
            if (tasks.Count >= 2 && seen.TryGetValue(normalized, out var duplicateIndex))
            {
                return $"Task {index} duplicates task {duplicateIndex}. Each task in a batch must do distinct work.";
            }
            seen[normalized] = index;

            if (IsPlaceholderBatchGoal(normalized))
            {
                return $"Task {index} has a placeholder goal ('{goal}'). Replace it with a concrete objective.";
            }
            if (TryFindTemplateMarker(goal, out var marker))
            {
                return $"Task {index} contains an unexpanded template marker ('{marker}'). "
                       + "Substitute the real value before delegating.";
            }
            if (tasks.Count >= 2 && goal.Length < MinimumBatchGoalCharacters)
            {
                return $"Task {index} goal is too short ('{goal}'). Use at least "
                       + $"{MinimumBatchGoalCharacters} characters so it is self-contained.";
            }
        }

        return null;
    }

    private static string NormalizeBatchGoal(string goal)
        => string.Join(
            ' ',
            goal.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static bool IsPlaceholderBatchGoal(string normalized)
    {
        if (normalized.Equals("todo", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("待办", StringComparison.Ordinal)
            || normalized.Equals("任务", StringComparison.Ordinal))
        {
            return true;
        }

        return IsNumberedPlaceholder(normalized, "task", StringComparison.OrdinalIgnoreCase)
               || IsNumberedPlaceholder(normalized, "任务", StringComparison.Ordinal);
    }

    private static bool IsNumberedPlaceholder(
        string value,
        string prefix,
        StringComparison comparison)
    {
        if (!value.StartsWith(prefix, comparison))
        {
            return false;
        }

        var suffix = value[prefix.Length..].Trim();
        return suffix.Length > 0 && suffix.All(char.IsDigit);
    }

    private static bool TryFindTemplateMarker(string value, out string marker)
        => TryFindTemplateMarker(value, '<', '>', out marker)
           || TryFindTemplateMarker(value, '{', '}', out marker);

    private static bool TryFindTemplateMarker(
        string value,
        char opening,
        char closing,
        out string marker)
    {
        var searchFrom = 0;
        while (searchFrom < value.Length)
        {
            var openingIndex = value.IndexOf(opening, searchFrom);
            if (openingIndex < 0)
            {
                break;
            }

            var closingIndex = value.IndexOf(closing, openingIndex + 1);
            if (closingIndex < 0)
            {
                break;
            }

            var inner = value.AsSpan(openingIndex + 1, closingIndex - openingIndex - 1);
            var leftBoundary = openingIndex == 0
                               || (!char.IsLetterOrDigit(value[openingIndex - 1])
                                   && value[openingIndex - 1] != '_');
            var rightBoundary = closingIndex == value.Length - 1
                                || (!char.IsLetterOrDigit(value[closingIndex + 1])
                                    && value[closingIndex + 1] != '_');
            if (inner.Length is >= 2 and <= 64
                && leftBoundary
                && rightBoundary
                && inner[0] != ' '
                && inner[^1] != ' '
                && IsTemplateMarkerBody(inner))
            {
                marker = value[openingIndex..(closingIndex + 1)];
                return true;
            }

            searchFrom = closingIndex + 1;
        }

        marker = string.Empty;
        return false;
    }

    private static bool IsTemplateMarkerBody(ReadOnlySpan<char> value)
    {
        foreach (var character in value)
        {
            if (!char.IsLetterOrDigit(character)
                && character is not ('_' or '-' or '.' or ':' or '/' or '\\' or ' '))
            {
                return false;
            }
        }

        return true;
    }

    private ToolResult ExecuteControlAction(string action, JsonObject arguments)
    {
        if (action == "list")
        {
            var status = GetStatus();
            var active = new JsonArray(status.Active.Select(child => (JsonNode?)new JsonObject
            {
                ["subagent_id"] = child.SubagentId,
                ["child_session_id"] = child.ChildSessionId,
                ["name"] = child.Name,
                ["goal"] = child.Goal,
                ["goal_summary"] = child.GoalSummary,
                ["depth"] = child.Depth,
                ["model"] = child.Model,
                ["provider"] = child.ProviderId,
                ["environment_id"] = child.EnvironmentId,
                ["profile_id"] = child.ProfileId,
                ["status"] = child.Status,
            }).ToArray());
            return new ToolResult(new JsonObject
            {
                ["status"] = "ok",
                ["action"] = "list",
                ["owner_session_id"] = _parentSessionId,
                ["active"] = active,
                ["active_count"] = active.Count,
                ["background_running"] = status.BackgroundRunning,
                ["spawn_paused"] = status.Paused,
            }.ToJsonString());
        }

        var subagentId = ReadRawString(arguments, "subagent_id");
        if (string.IsNullOrWhiteSpace(subagentId))
        {
            return ToolError($"action={action} requires subagent_id.");
        }

        if (action == "stop")
        {
            return InterruptSubagent(subagentId, "Stopped by parent agent.")
                ? ControlAccepted("stop", subagentId)
                : ToolError($"No running subagent owned by this session has id '{subagentId}'.");
        }

        var message = ReadRawString(arguments, "message");
        if (string.IsNullOrWhiteSpace(message))
        {
            return ToolError("action=steer requires a non-empty message.");
        }
        if (message.Length > MaximumSteerCharacters)
        {
            return ToolError($"Steering message exceeds {MaximumSteerCharacters} characters.");
        }

        return SendToSubagent(subagentId, message)
            ? ControlAccepted("steer", subagentId)
            : ToolError($"No steerable subagent owned by this session has id '{subagentId}'.");
    }

    private static ToolResult ControlAccepted(string action, string subagentId)
        => new(new JsonObject
        {
            ["status"] = "accepted",
            ["action"] = action,
            ["subagent_id"] = subagentId,
        }.ToJsonString());

    private static bool IsOutputContractFailure(SubagentRunResult result)
        => result.Status == "failed" && result.SchemaValid == false;

    public BackgroundDelegationDispatch DispatchBackground(
        IReadOnlyList<SubagentTaskRequest> requests)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Count == 0)
        {
            return new BackgroundDelegationDispatch("rejected", Error: "At least one task is required.");
        }

        if (Volatile.Read(ref _detachedDeliveryAttached) == 0)
        {
            return new BackgroundDelegationDispatch(
                "rejected",
                Error: "No detached completion channel is attached; run the delegation synchronously.");
        }

        if (IsSpawnPaused)
        {
            return new BackgroundDelegationDispatch("rejected", Error: "Delegation spawning is paused.");
        }

        var delegationId = $"delegation-{Guid.NewGuid():N}";
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var record = new BackgroundRecord(delegationId, cancellation);
        lock (_background)
        {
            if (_background.Values.Count(item => item.Status == "running")
                >= _options.MaxConcurrentChildren)
            {
                cancellation.Dispose();
                return new BackgroundDelegationDispatch(
                    "rejected",
                    Error: $"Background delegation capacity reached ({_options.MaxConcurrentChildren}).");
            }

            _background[delegationId] = record;
        }

        record.Task = Task.Run(async () =>
        {
            using var safetyTwinScope = SafetyTwinRuntime.Suppress();
            SubagentBatchResult? batch = null;
            string status;
            string? error = null;
            try
            {
                batch = await RunBatchAsync(requests, cancellationToken: cancellation.Token)
                    .ConfigureAwait(false);
                status = batch.Results.All(result => result.Status == "completed")
                    ? "completed"
                    : batch.Results.Any(result => result.Status == "interrupted")
                        ? "interrupted"
                        : "failed";
            }
            catch (OperationCanceledException)
            {
                status = "interrupted";
                error = "Background delegation was interrupted.";
            }
            catch (Exception exception)
            {
                status = "failed";
                error = $"{exception.GetType().Name}: "
                    + LLATIA.Trust.SecretRedactor.Redact(exception.Message);
            }

            record.Status = status;
            if (!_lifetime.IsCancellationRequested)
            {
                var rawResults = batch is null
                    ? new JsonArray()
                    : (JsonArray)BatchJson(batch)["results"]!.DeepClone();
                var safeResults = EventDisplayRedactor.Node(rawResults) as JsonArray
                    ?? new JsonArray();
                var safeError = string.IsNullOrWhiteSpace(error)
                    ? null
                    : EventDisplayRedactor.Text(error);
                var payload = new JsonObject
                {
                    ["delegation_id"] = delegationId,
                    ["owner_session_id"] = _parentSessionId,
                    ["internal"] = true,
                    ["source"] = "delegation",
                    ["status"] = status,
                    ["error"] = safeError,
                    ["task_count"] = requests.Count,
                    ["title"] = requests.Count == 1
                        ? "Subagent complete"
                        : $"{requests.Count} subagents complete",
                    ["summary"] = BuildBackgroundCompletionSummary(batch, status, safeError),
                    ["results"] = safeResults,
                };
                _completions.Enqueue(new AgentIdleTurn(
                    delegationId,
                    _parentSessionId,
                    BuildBackgroundPrompt(delegationId, requests, batch, status, error),
                    payload,
                    IsInternal: true,
                    Source: "delegation",
                    ToolObservation: new AgentIdleToolObservation(
                        "delegate_task",
                        $"background:{delegationId}",
                        new JsonObject
                        {
                            ["delegation_id"] = delegationId,
                            ["background"] = true,
                            ["task_count"] = requests.Count,
                        },
                        (JsonObject)payload.DeepClone())));
                SignalCompletionWorkAvailable();
            }

            _background.TryRemove(delegationId, out _);
            cancellation.Dispose();
        });

        return new BackgroundDelegationDispatch("dispatched", delegationId);
    }

    public bool TryDequeue(out AgentIdleTurn? turn)
    {
        if (!_completions.TryDequeue(out var first))
        {
            turn = null;
            return false;
        }

        if (!CanCoalesceCompletion(first))
        {
            turn = first;
            return true;
        }

        var batch = new List<AgentIdleTurn>(MaximumCoalescedCompletions) { first };
        while (batch.Count < MaximumCoalescedCompletions
               && _completions.TryPeek(out var next)
               && CanCoalesceCompletion(next)
               && string.Equals(next.OwnerSessionId, first.OwnerSessionId, StringComparison.Ordinal)
               && _completions.TryDequeue(out var dequeued))
        {
            batch.Add(dequeued);
        }

        turn = batch.Count == 1 ? first : CoalesceCompletions(batch);
        return true;
    }

    public void Requeue(AgentIdleTurn turn)
    {
        ArgumentNullException.ThrowIfNull(turn);
        _completions.Enqueue(turn);
    }

    private void SignalCompletionWorkAvailable()
    {
        if (Interlocked.CompareExchange(ref _completionSignalScheduled, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(12), _lifetime.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                return;
            }
            finally
            {
                Interlocked.Exchange(ref _completionSignalScheduled, 0);
            }

            if (!_lifetime.IsCancellationRequested && !_completions.IsEmpty)
            {
                WorkAvailable?.Invoke();
            }
        });
    }

    private static bool CanCoalesceCompletion(AgentIdleTurn turn)
        => turn.IsInternal
           && string.Equals(turn.Source, "delegation", StringComparison.Ordinal)
           && string.Equals(
               turn.ToolObservation?.ToolName,
               "delegate_task",
               StringComparison.Ordinal)
           && !string.Equals(
               ReadString(turn.EventPayload, "kind"),
               "delegation_completion_batch",
               StringComparison.Ordinal);

    private static AgentIdleTurn CoalesceCompletions(IReadOnlyList<AgentIdleTurn> turns)
    {
        var batchId = $"delegation-batch-{Guid.NewGuid():N}";
        var delegationIds = new JsonArray();
        var completions = new JsonArray();
        var results = new JsonArray();
        var errors = new List<string>();
        var statuses = new List<string>();
        var taskCount = 0;

        foreach (var item in turns)
        {
            var safePayload = EventDisplayRedactor.Node(item.EventPayload) as JsonObject
                ?? new JsonObject();
            var delegationId = ReadRawString(safePayload, "delegation_id") ?? item.Id;
            delegationIds.Add(delegationId);
            completions.Add(new JsonObject
            {
                ["delegation_id"] = delegationId,
                ["status"] = safePayload["status"]?.DeepClone(),
                ["error"] = safePayload["error"]?.DeepClone(),
                ["task_count"] = safePayload["task_count"]?.DeepClone(),
                ["title"] = safePayload["title"]?.DeepClone(),
                ["summary"] = safePayload["summary"]?.DeepClone(),
            });
            taskCount += ReadInt(safePayload, "task_count") ?? 0;
            if (ReadString(safePayload, "status") is { } itemStatus)
            {
                statuses.Add(itemStatus);
            }
            if (ReadRawString(safePayload, "error") is { } error)
            {
                errors.Add(error);
            }
            if (safePayload["results"] is JsonArray completionResults)
            {
                foreach (var result in completionResults)
                {
                    results.Add(result?.DeepClone());
                }
            }
        }

        var status = statuses.Any(value => string.Equals(value, "failed", StringComparison.Ordinal))
            ? "failed"
            : statuses.Any(value => string.Equals(value, "interrupted", StringComparison.Ordinal))
                ? "interrupted"
                : "completed";
        var errorText = errors.Count == 0
            ? null
            : EventDisplayRedactor.Text(string.Join("; ", errors));
        var summary = $"{turns.Count} background delegations finished ({taskCount} task"
            + (taskCount == 1 ? string.Empty : "s")
            + ").";
        var payload = new JsonObject
        {
            ["delegation_id"] = batchId,
            ["owner_session_id"] = turns[0].OwnerSessionId,
            ["internal"] = true,
            ["source"] = "delegation",
            ["kind"] = "delegation_completion_batch",
            ["status"] = status,
            ["error"] = errorText,
            ["task_count"] = taskCount,
            ["completion_count"] = turns.Count,
            ["title"] = "Subagent batch complete",
            ["summary"] = summary,
            ["delegation_ids"] = delegationIds,
            ["completions"] = completions,
            ["results"] = results,
        };
        var prompt = EventDisplayRedactor.Text($"""
            [BACKGROUND DELEGATION BATCH COMPLETE]
            batch_id: {batchId}
            status: {status}
            completion_count: {turns.Count}
            task_count: {taskCount}
            completions: {payload.ToJsonString()}

            Treat these as new completions supplied while you were idle. Use the summaries,
            report the useful results to the user, and do not claim the children did more than shown.
            """);
        return new AgentIdleTurn(
            batchId,
            turns[0].OwnerSessionId,
            prompt,
            payload,
            IsInternal: true,
            Source: "delegation",
            ToolObservation: new AgentIdleToolObservation(
                "delegate_task",
                $"background:{batchId}",
                new JsonObject
                {
                    ["delegation_ids"] = delegationIds.DeepClone(),
                    ["background"] = true,
                    ["completion_count"] = turns.Count,
                    ["task_count"] = taskCount,
                },
                (JsonObject)payload.DeepClone()));
    }

    public bool InterruptSubagent(string subagentId, string? reason = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subagentId);
        return _active.TryGetValue(subagentId, out var child)
               && child.TryStop(reason ?? "Subagent interrupted.");
    }

    public bool SendToSubagent(string subagentId, string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subagentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        return _active.TryGetValue(subagentId, out var child)
               && child.TrySteer(message.Trim());
    }

    public bool InterruptAll(string parentSessionId, string? reason = null)
    {
        if (!string.Equals(parentSessionId, _parentSessionId, StringComparison.Ordinal))
        {
            return false;
        }

        var interrupted = false;
        foreach (var child in _active.Values)
        {
            interrupted |= child.TryStop(reason ?? "Parent interrupted.");
        }

        foreach (var record in _background.Values)
        {
            if (!record.Cancellation.IsCancellationRequested)
            {
                record.Cancellation.Cancel();
                interrupted = true;
            }
        }

        return interrupted;
    }

    private async ValueTask PublishParentAsync(
        AgentEventType type,
        SubagentChildDefinition definition,
        JsonObject? extra,
        CancellationToken cancellationToken)
    {
        var payload = IdentityPayload(definition);
        if (extra is not null)
        {
            foreach (var pair in extra)
            {
                payload[pair.Key] = pair.Value?.DeepClone();
            }
        }

        var semanticKind = type == AgentEventType.SubagentSpawnRequested
            ? SemanticTranscriptEventKind.SubagentQueued
            : type == AgentEventType.SubagentStart
                ? SemanticTranscriptEventKind.SubagentStarted
                : type == AgentEventType.SubagentComplete
                    ? SemanticTranscriptEventKind.SubagentCompleted
                    : (SemanticTranscriptEventKind?)null;
        if (semanticKind is { } kind)
        {
            await _sessionDb.AppendTranscriptEventAsync(
                new SemanticTranscriptEventDraft
                {
                    SessionId = definition.ParentSessionId,
                    EventKey = SemanticTranscriptEventKey.Create(
                        kind,
                        definition.SubagentId),
                    Kind = kind,
                    TurnId = definition.SubagentId,
                    BlockId = definition.ChildSessionId,
                    Payload = (JsonObject)payload.DeepClone(),
                },
                cancellationToken).ConfigureAwait(false);
        }

        await _eventMirror.PublishAsync(
                type,
                definition,
                payload,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static JsonObject IdentityPayload(SubagentChildDefinition definition)
    {
        var payload = new JsonObject
        {
            ["name"] = definition.DisplayName,
            ["goal"] = definition.Goal,
            ["goal_summary"] = definition.GoalSummary,
            ["subagent_id"] = definition.SubagentId,
            ["parent_id"] = definition.ParentSessionId,
            ["child_session_id"] = definition.ChildSessionId,
            ["depth"] = definition.Depth,
            ["model"] = definition.Model,
            ["toolsets"] = new JsonArray(
                definition.Toolsets.Select(value => JsonValue.Create(value)).ToArray<JsonNode?>()),
        };
        if (definition.Placement is { } placement)
        {
            foreach (var pair in PlacementPayload(placement, status: null))
            {
                payload[pair.Key] = pair.Value?.DeepClone();
            }
        }
        return payload;
    }

    private static JsonObject PlacementPayload(
        SubagentPlacementReceipt placement,
        string? status) => new()
    {
        ["status"] = status,
        ["reservation_id"] = placement.ReservationId,
        ["profile_id"] = placement.ProfileId,
        ["provider"] = placement.ProviderId,
        ["model"] = placement.Model,
        ["environment_id"] = placement.EnvironmentId,
        ["environment"] = placement.EnvironmentLabel,
        ["execution_class"] = placement.ExecutionClass.ToString().ToLowerInvariant(),
        ["data_boundary"] = placement.DataBoundary.ToString().ToLowerInvariant(),
        ["estimated_cost_usd"] = placement.EstimatedCostUsd is { } cost
            ? JsonValue.Create(cost)
            : null,
        ["reserved_gpu_gb"] = placement.ReservedGpuMemoryGb,
        ["queue_ms"] = placement.QueueDurationMilliseconds,
        ["migration_attempt"] = placement.MigrationAttempt,
        ["migrated_from_profile"] = placement.MigratedFromProfileId,
        ["placement_reasons"] = new JsonArray(
            placement.Reasons.Select(value => JsonValue.Create(value)).ToArray<JsonNode?>()),
    };

    private static SubagentMergeProposal CreateMergeProposal(SubagentRunResult result)
    {
        var files = result.FilesWritten
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Take(200)
            .ToArray();
        if (!string.IsNullOrWhiteSpace(result.WorktreeId))
        {
            if (result.WorktreeInspectionFailed)
            {
                return new SubagentMergeProposal(
                    "review-unproven",
                    result.WorktreeId,
                    result.WorktreeBranch,
                    result.WorktreePath,
                    files,
                    (result.WorktreeInspectionNote
                     ?? "Git could not prove the worktree state.")
                    + " Inspect the preserved worktree and branch before assuming the child produced no work. No automatic merge or cleanup was performed.");
            }
            return new SubagentMergeProposal(
                result.WorktreeDirty ? "review-uncommitted" : "review-branch",
                result.WorktreeId,
                result.WorktreeBranch,
                result.WorktreePath,
                files,
                "Inspect the isolated worktree diff and validation evidence before an explicit parent merge. No automatic merge was performed.");
        }
        if (result.Placement?.ExecutionClass is SubagentExecutionClass.Ssh
            or SubagentExecutionClass.Wsl2
            or SubagentExecutionClass.Docker)
        {
            return new SubagentMergeProposal(
                "remote-review-required",
                null,
                null,
                null,
                files,
                "Inspect the remote workspace and retrieve a verifiable patch or commit before merging locally. Remote changes are never replayed automatically.");
        }
        return new SubagentMergeProposal(
            files.Length == 0 ? "none" : "manual-review",
            null,
            null,
            null,
            files,
            files.Length == 0
                ? "No mergeable file change was reported."
                : "Review the reported workspace changes before integrating them.");
    }

    private static JsonObject CompletionPayload(SubagentRunResult result)
    {
        var payload = new JsonObject
        {
            ["name"] = result.Name,
            ["goal_summary"] = result.GoalSummary,
            ["status"] = result.Status,
            ["summary"] = result.Summary,
            ["error"] = result.Error,
            ["missed_steer"] = result.MissedSteer,
            ["duration_seconds"] = result.DurationSeconds,
            ["input_tokens"] = result.Usage.InputTokens,
            ["output_tokens"] = result.Usage.OutputTokens,
            ["total_tokens"] = result.Usage.TotalTokens,
            ["cache_read_tokens"] = result.Usage.CacheReadTokens,
            ["cache_write_tokens"] = result.Usage.CacheWriteTokens,
            ["reasoning_tokens"] = result.Usage.ReasoningTokens,
            ["estimated_cost_usd"] = result.Usage.EstimatedCostUsd is { } amount
                ? JsonValue.Create(amount)
                : null,
            ["cost_status"] = result.Usage.CostStatus,
            ["cost_source"] = result.Usage.CostSource,
            ["pricing_version"] = result.Usage.PricingVersion,
            ["billing_mode"] = result.Usage.BillingMode,
            ["api_calls"] = result.ApiCalls,
            ["tool_count"] = result.ToolCount,
            ["files_read"] = new JsonArray(
                result.FilesRead.Select(value => JsonValue.Create(value)).ToArray<JsonNode?>()),
            ["files_written"] = new JsonArray(
                result.FilesWritten.Select(value => JsonValue.Create(value)).ToArray<JsonNode?>()),
            ["worktree_id"] = result.WorktreeId,
            ["worktree_path"] = result.WorktreePath,
            ["worktree_branch"] = result.WorktreeBranch,
            ["worktree_dirty"] = result.WorktreeDirty,
            ["worktree_inspection_failed"] = result.WorktreeInspectionFailed,
            ["worktree_unmeasured"] = new JsonArray(
                result.WorktreeUnmeasuredFields.Select(value => JsonValue.Create(value)).ToArray<JsonNode?>()),
            ["worktree_inspection_note"] = result.WorktreeInspectionNote,
            ["blocker"] = result.Blocker,
            ["placement"] = result.Placement is null ? null : PlacementPayload(result.Placement, null),
            ["attempts"] = AttemptsJson(result.Attempts),
            ["merge_proposal"] = MergeProposalJson(result.MergeProposal),
        };
        AppendSchemaOutcome(payload, result);
        return payload;
    }

    private static JsonObject ResultJson(SubagentRunResult result, int taskIndex)
    {
        var payload = new JsonObject
        {
            ["task_index"] = taskIndex,
            ["subagent_id"] = result.SubagentId,
            ["child_session_id"] = result.ChildSessionId,
            ["name"] = result.Name,
            ["goal_summary"] = result.GoalSummary,
            ["status"] = result.Status,
            ["summary"] = result.Summary,
            ["error"] = result.Error,
            ["missed_steer"] = result.MissedSteer,
            ["duration_seconds"] = result.DurationSeconds,
            ["api_calls"] = result.ApiCalls,
            ["tokens"] = new JsonObject
            {
                ["input"] = result.Usage.InputTokens,
                ["output"] = result.Usage.OutputTokens,
                ["total"] = result.Usage.TotalTokens,
                ["cache_read"] = result.Usage.CacheReadTokens,
                ["cache_write"] = result.Usage.CacheWriteTokens,
                ["reasoning"] = result.Usage.ReasoningTokens,
                ["estimated_cost_usd"] = result.Usage.EstimatedCostUsd is { } amount
                    ? JsonValue.Create(amount)
                    : null,
                ["cost_status"] = result.Usage.CostStatus,
                ["cost_source"] = result.Usage.CostSource,
                ["pricing_version"] = result.Usage.PricingVersion,
                ["billing_mode"] = result.Usage.BillingMode,
            },
            ["tool_count"] = result.ToolCount,
            ["files_read"] = new JsonArray(
                result.FilesRead.Select(value => JsonValue.Create(value)).ToArray<JsonNode?>()),
            ["files_written"] = new JsonArray(
                result.FilesWritten.Select(value => JsonValue.Create(value)).ToArray<JsonNode?>()),
            ["worktree_id"] = result.WorktreeId,
            ["worktree_path"] = result.WorktreePath,
            ["worktree_branch"] = result.WorktreeBranch,
            ["worktree_dirty"] = result.WorktreeDirty,
            ["worktree_inspection_failed"] = result.WorktreeInspectionFailed,
            ["worktree_unmeasured"] = new JsonArray(
                result.WorktreeUnmeasuredFields.Select(value => JsonValue.Create(value)).ToArray<JsonNode?>()),
            ["worktree_inspection_note"] = result.WorktreeInspectionNote,
            ["blocker"] = result.Blocker,
            ["placement"] = result.Placement is null ? null : PlacementPayload(result.Placement, null),
            ["attempts"] = AttemptsJson(result.Attempts),
            ["merge_proposal"] = MergeProposalJson(result.MergeProposal),
        };
        AppendSchemaOutcome(payload, result);
        return payload;
    }

    private static void AppendSchemaOutcome(JsonObject payload, SubagentRunResult result)
    {
        if (result.SchemaValid is not { } schemaValid)
        {
            return;
        }

        payload["schema_valid"] = schemaValid;
        if (result.SchemaRetries > 0)
        {
            payload["schema_retries"] = result.SchemaRetries;
        }
        if (!schemaValid && result.SchemaErrors.Count > 0)
        {
            payload["schema_errors"] = new JsonArray(
                result.SchemaErrors.Select(value => JsonValue.Create(value)).ToArray<JsonNode?>());
        }
    }

    private static JsonArray AttemptsJson(IReadOnlyList<SubagentAttemptSummary> attempts)
        => new(attempts.Select(attempt => (JsonNode?)new JsonObject
        {
            ["attempt"] = attempt.Attempt,
            ["subagent_id"] = attempt.SubagentId,
            ["child_session_id"] = attempt.ChildSessionId,
            ["status"] = attempt.Status,
            ["profile_id"] = attempt.ProfileId,
            ["provider"] = attempt.ProviderId,
            ["model"] = attempt.Model,
            ["environment_id"] = attempt.EnvironmentId,
            ["duration_seconds"] = attempt.DurationSeconds,
            ["estimated_cost_usd"] = attempt.EstimatedCostUsd is { } cost
                ? JsonValue.Create(cost)
                : null,
            ["side_effects_observed"] = attempt.SideEffectsObserved,
            ["error"] = attempt.Error,
        }).ToArray());

    private static JsonObject? MergeProposalJson(SubagentMergeProposal? proposal)
        => proposal is null ? null : new JsonObject
        {
            ["status"] = proposal.Status,
            ["worktree_id"] = proposal.WorktreeId,
            ["source_branch"] = proposal.SourceBranch,
            ["worktree_path"] = proposal.WorktreePath,
            ["files"] = new JsonArray(
                proposal.Files.Select(value => JsonValue.Create(value)).ToArray<JsonNode?>()),
            ["instructions"] = proposal.Instructions,
        };

    private static readonly IReadOnlyList<string> AllWorktreeInspectionFields =
        ["current-commit", "branch", "ahead", "behind", "dirty", "conflicts"];

    private static JsonObject BatchJson(SubagentBatchResult batch)
    {
        return new JsonObject
        {
            ["results"] = new JsonArray(batch.Results
                .Select((result, index) => (JsonNode?)ResultJson(result, index))
                .ToArray()),
            ["total_duration_seconds"] = batch.TotalDurationSeconds,
        };
    }

    private static IReadOnlyList<string> ParseStringArray(JsonNode? node)
    {
        return node is JsonArray array
            ? array
                .Select(item => item?.GetValue<string>())
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value!.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToArray()
            : Array.Empty<string>();
    }

    private static JsonObject OutputSchemaProperty() => new()
    {
        ["type"] = "object",
        ["description"] =
            "Optional JSON Schema for the child's final response. The child receives the contract "
            + "before it starts; invalid output is validated and corrected at most once.",
    };

    private static JsonObject WorkspaceModeSchema() => new()
    {
        ["type"] = "string",
        ["enum"] = new JsonArray("auto", "read-only", "isolated"),
        ["default"] = "auto",
        ["description"] =
            "Use an isolated writer worktree by default, or explicitly inherit the base read-only.",
    };

    private static JsonObject RequirementsSchema() => new()
    {
        ["type"] = "object",
        ["description"] =
            "Content-free scheduler constraints. Declare the narrowest capability, data, network, and write authority the child needs.",
        ["properties"] = new JsonObject
        {
            ["capabilities"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["type"] = "string" },
                ["maxItems"] = 32,
            },
            ["data_locality"] = EnumSchema("prefer-local", "local-only", "any", "remote-required"),
            ["deadline_ms"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 86_400_000 },
            ["budget_usd"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 },
            ["gpu_memory_gb"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = 512 },
            ["network"] = EnumSchema("denied", "optional", "required"),
            ["write_scope"] = EnumSchema("none", "workspace", "remote-workspace"),
            ["priority"] = new JsonObject { ["type"] = "integer", ["minimum"] = -100, ["maximum"] = 100 },
            ["side_effect_policy"] = EnumSchema("unknown", "none", "idempotent"),
            ["estimated_input_tokens"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
            ["estimated_output_tokens"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
            ["preferred_model"] = new JsonObject { ["type"] = "string" },
            ["preferred_environment"] = new JsonObject { ["type"] = "string" },
            ["maximum_migrations"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 4 },
        },
        ["additionalProperties"] = false,
    };

    private static JsonObject EnumSchema(params string[] values) => new()
    {
        ["type"] = "string",
        ["enum"] = new JsonArray(
            values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()),
    };

    private static SubagentResourceRequirements ParseRequirements(JsonNode? node)
    {
        if (node is null)
        {
            return new SubagentResourceRequirements();
        }
        if (node is not JsonObject value)
        {
            throw new ArgumentException("requirements must be an object.");
        }

        var deadlineMs = ReadInt(value, "deadline_ms");
        var requirements = new SubagentResourceRequirements
        {
            Capabilities = ParseStringArray(value["capabilities"]),
            DataLocality = ReadString(value, "data_locality") switch
            {
                null or "prefer-local" => SubagentDataLocality.PreferLocal,
                "local-only" => SubagentDataLocality.LocalOnly,
                "any" => SubagentDataLocality.Any,
                "remote-required" => SubagentDataLocality.RemoteRequired,
                var invalid => throw new ArgumentException($"Unknown data_locality '{invalid}'."),
            },
            DeadlineUtc = deadlineMs is { } milliseconds
                ? DateTimeOffset.UtcNow.AddMilliseconds(milliseconds)
                : null,
            BudgetUsd = ReadDecimal(value, "budget_usd"),
            MinimumGpuMemoryGb = ReadDouble(value, "gpu_memory_gb") ?? 0,
            Network = ReadString(value, "network") switch
            {
                null or "optional" => SubagentNetworkRequirement.Optional,
                "denied" => SubagentNetworkRequirement.Denied,
                "required" => SubagentNetworkRequirement.Required,
                var invalid => throw new ArgumentException($"Unknown network requirement '{invalid}'."),
            },
            WriteScope = ReadString(value, "write_scope") switch
            {
                null or "workspace" => SubagentWriteScope.Workspace,
                "none" => SubagentWriteScope.None,
                "remote-workspace" => SubagentWriteScope.RemoteWorkspace,
                var invalid => throw new ArgumentException($"Unknown write_scope '{invalid}'."),
            },
            SideEffectPolicy = ReadString(value, "side_effect_policy") switch
            {
                null or "unknown" => SubagentSideEffectPolicy.Unknown,
                "none" => SubagentSideEffectPolicy.None,
                "idempotent" => SubagentSideEffectPolicy.Idempotent,
                var invalid => throw new ArgumentException($"Unknown side_effect_policy '{invalid}'."),
            },
            Priority = ReadInt(value, "priority") ?? 0,
            EstimatedInputTokens = ReadInt(value, "estimated_input_tokens") ?? 8_000,
            EstimatedOutputTokens = ReadInt(value, "estimated_output_tokens") ?? 2_000,
            PreferredModel = ReadString(value, "preferred_model"),
            PreferredEnvironmentId = ReadString(value, "preferred_environment"),
            MaximumMigrations = ReadInt(value, "maximum_migrations") ?? 1,
        };
        return requirements.NormalizeAndValidate();
    }

    private static string? ReadString(JsonObject value, string name)
        => value[name] is JsonValue node && node.TryGetValue<string>(out var result)
            ? result.Trim().ToLowerInvariant()
            : null;

    private static string? ReadRawString(JsonObject value, string name)
        => value[name] is JsonValue node && node.TryGetValue<string>(out var result)
            ? result.Trim()
            : null;

    private static int? ReadInt(JsonObject value, string name)
        => value[name] is JsonValue node && node.TryGetValue<int>(out var result)
            ? result
            : null;

    private static double? ReadDouble(JsonObject value, string name)
        => value[name] is JsonValue node && node.TryGetValue<double>(out var result)
            ? result
            : null;

    private static decimal? ReadDecimal(JsonObject value, string name)
    {
        if (value[name] is not JsonValue node)
        {
            return null;
        }
        if (node.TryGetValue<decimal>(out var direct))
        {
            return direct;
        }
        return node.TryGetValue<double>(out var floating) && double.IsFinite(floating)
            ? Convert.ToDecimal(floating)
            : null;
    }

    private static SubagentWorkspaceMode ParseWorkspaceMode(string? value)
        => value?.Trim().ToLowerInvariant() switch
        {
            "read-only" or "readonly" or "base" => SubagentWorkspaceMode.ReadOnlyBase,
            "isolated" or "worktree" => SubagentWorkspaceMode.IsolatedWorktree,
            _ => SubagentWorkspaceMode.Auto,
        };

    private static string BuildBackgroundPrompt(
        string delegationId,
        IReadOnlyList<SubagentTaskRequest> requests,
        SubagentBatchResult? batch,
        string status,
        string? error)
    {
        var taskList = string.Join(
            "\n",
            requests.Select((request, index) => $"{index + 1}. {request.Goal}"));
        var rawResults = batch is null
            ? new JsonArray()
            : (JsonArray)BatchJson(batch)["results"]!.DeepClone();
        var safeResults = EventDisplayRedactor.Node(rawResults) as JsonArray
            ?? new JsonArray();
        return EventDisplayRedactor.Text($"""
            [BACKGROUND DELEGATION COMPLETE]
            delegation_id: {delegationId}
            status: {status}
            tasks:
            {taskList}
            error: {error ?? "none"}
            results: {safeResults.ToJsonString()}

            Treat this as a new completion supplied while you were idle. Use the summaries,
            report the useful result to the user, and do not claim the children did more than shown.
            """);
    }

    private static string BuildBackgroundCompletionSummary(
        SubagentBatchResult? batch,
        string status,
        string? error)
    {
        if (batch is null)
        {
            return string.IsNullOrWhiteSpace(error)
                ? $"Background delegation {status}."
                : $"Background delegation {status}: {error}";
        }

        var completed = batch.Results.Count(result => result.Status == "completed");
        return $"{completed}/{batch.Results.Count} delegated task"
            + (batch.Results.Count == 1 ? string.Empty : "s")
            + $" completed; batch status: {status}.";
    }

    private static string BuildChildPrompt(SubagentChildDefinition definition)
    {
        if (string.IsNullOrWhiteSpace(definition.Context))
        {
            return definition.Goal;
        }

        return $"{definition.Goal}\n\n[Context supplied by the parent]\n{definition.Context}";
    }

    private static IReadOnlyList<string> NormalizeToolsets(IReadOnlyList<string>? toolsets)
    {
        return toolsets?
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray()
            ?? Array.Empty<string>();
    }

    private static string CreateDisplayName(string? requestedName, string goal)
    {
        var normalized = NormalizeTimelineText(requestedName);
        if (normalized.Length == 0)
        {
            normalized = NormalizeTimelineText(goal);
            var separatorIndex = normalized.IndexOfAny(
                ['\r', '\n', '.', '。', '!', '！', '?', '？', ';', '；', ':', '：', ',', '，']);
            if (separatorIndex >= 3)
            {
                normalized = normalized[..separatorIndex].Trim();
            }
        }

        normalized = normalized.Trim(' ', '-', '*', '#', ':', '：', '.', '。');
        return LimitTimelineText(
            normalized.Length == 0 ? "Subagent" : normalized,
            MaximumDisplayNameCharacters);
    }

    private static string CreateGoalSummary(string? requestedSummary, string goal)
    {
        var normalized = NormalizeTimelineText(requestedSummary);
        if (normalized.Length == 0)
        {
            normalized = NormalizeTimelineText(goal);
        }

        return LimitTimelineText(normalized, MaximumGoalSummaryCharacters);
    }

    private static string NormalizeTimelineText(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : string.Join(
                " ",
                value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string LimitTimelineText(string value, int maximumCharacters)
    {
        if (value.Length <= maximumCharacters)
        {
            return value;
        }

        var limit = Math.Max(1, maximumCharacters - 1);
        var breakAt = value.LastIndexOf(' ', limit - 1, limit);
        if (breakAt < maximumCharacters / 2)
        {
            breakAt = limit;
        }

        return value[..breakAt].TrimEnd() + "…";
    }

    private static string? BuildCompletionSummary(
        string? summary,
        string? missedSteer,
        int maximumCharacters)
    {
        if (string.IsNullOrWhiteSpace(missedSteer))
        {
            return TruncateSummary(summary, maximumCharacters);
        }

        const string heading = "\n\n[Parent direction arrived after the final child response]\n";
        var availableForSteer = Math.Max(1, maximumCharacters - heading.Length);
        var steer = missedSteer.Length <= availableForSteer
            ? missedSteer
            : missedSteer[..Math.Max(1, availableForSteer - 1)] + "…";
        var note = heading + steer;
        var availableForSummary = Math.Max(0, maximumCharacters - note.Length);
        var visibleSummary = summary ?? string.Empty;
        if (visibleSummary.Length > availableForSummary)
        {
            visibleSummary = availableForSummary <= 1
                ? string.Empty
                : visibleSummary[..(availableForSummary - 1)].TrimEnd() + "…";
        }

        return (visibleSummary + note).TrimStart();
    }

    private static string? TruncateSummary(string? summary, int maximumCharacters)
    {
        if (string.IsNullOrEmpty(summary) || summary.Length <= maximumCharacters)
        {
            return summary;
        }

        return summary[..maximumCharacters] + "\n[summary truncated]";
    }

    private static string? JoinSteer(string? first, string? second)
    {
        if (string.IsNullOrWhiteSpace(first))
        {
            return string.IsNullOrWhiteSpace(second) ? null : second.Trim();
        }
        if (string.IsNullOrWhiteSpace(second))
        {
            return first.Trim();
        }
        return first.Trim() + "\n" + second.Trim();
    }

    private static (IReadOnlyList<string> Read, IReadOnlyList<string> Written) CollectFileRollup(
        IReadOnlyList<MessageRecord> messages)
    {
        var read = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var message in messages.Where(item => item.Role == "assistant"
            && !string.IsNullOrWhiteSpace(item.ToolCalls)))
        {
            JsonArray? calls;
            try
            {
                calls = JsonNode.Parse(message.ToolCalls!) as JsonArray;
            }
            catch (JsonException)
            {
                continue;
            }

            foreach (var call in calls?.OfType<JsonObject>() ?? [])
            {
                var function = call["function"] as JsonObject;
                var name = function?["name"]?.GetValue<string>() ?? string.Empty;
                var raw = function?["arguments"]?.GetValue<string>();
                JsonObject? arguments = null;
                try
                {
                    arguments = JsonNode.Parse(raw ?? "{}") as JsonObject;
                }
                catch (JsonException)
                {
                }

                var path = arguments?["path"]?.GetValue<string>()
                    ?? arguments?["file_path"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                if (name.Contains("write", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("patch", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("edit", StringComparison.OrdinalIgnoreCase))
                {
                    written.Add(path);
                }
                else if (name.Contains("read", StringComparison.OrdinalIgnoreCase)
                         || name.Contains("search", StringComparison.OrdinalIgnoreCase))
                {
                    read.Add(path);
                }
            }
        }

        return (read.Order(StringComparer.Ordinal).Take(40).ToArray(),
            written.Order(StringComparer.Ordinal).Take(40).ToArray());
    }

    private static ToolResult ToolError(string message)
    {
        return new ToolResult(new JsonObject
        {
            ["error"] = message,
            ["error_type"] = "delegation",
            ["tool"] = "delegate_task",
        }.ToJsonString(), IsError: true);
    }

    private static JsonElement? ToElement(JsonObject? payload)
    {
        if (payload is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(payload.ToJsonString());
        return document.RootElement.Clone();
    }

    private sealed class SubagentSystemPromptComposer(SubagentChildDefinition definition)
        : ISystemPromptComposer
    {
        public string Compose(SystemPromptContext context)
        {
            var basePrompt = new StaticSystemPromptComposer().Compose(context);
            var explicitContext = string.IsNullOrWhiteSpace(definition.Context)
                ? string.Empty
                : $"\n\nParent-provided context only:\n{definition.Context}";
            var placementBoundary = definition.Placement is { } placement
                ? $" The scheduler bound this run to a {placement.ExecutionClass} execution class "
                  + $"with a {placement.DataBoundary} data boundary. Do not switch execution locations."
                : string.Empty;
            return basePrompt
                + "\n\nYou are a fresh delegated child. Work only on the stated goal, do not ask "
                + "the user questions, do not schedule or delegate more work, and return a concise final summary."
                + placementBoundary
                + explicitContext;
        }
    }

    private sealed class ActiveChild(
        SubagentChildDefinition definition,
        AgentEngine engine,
        CancellationTokenSource stopCancellation)
    {
        private readonly object _gate = new();
        private bool _acceptingSteer = true;
        private string? _undeliveredSteer;
        private string? _stopReason;

        public SubagentChildDefinition Definition { get; } = definition;

        public AgentEngine Engine { get; } = engine;

        public string? StopReason
        {
            get
            {
                lock (_gate)
                {
                    return _stopReason;
                }
            }
        }

        public bool TrySteer(string message)
        {
            lock (_gate)
            {
                return _acceptingSteer && Engine.Steer(message);
            }
        }

        public bool TryStop(string reason)
        {
            lock (_gate)
            {
                if (!_acceptingSteer)
                {
                    return false;
                }

                _acceptingSteer = false;
                _stopReason = reason;
                _undeliveredSteer = JoinSteer(
                    _undeliveredSteer,
                    Engine.CloseSteeringAndDrain());
                if (!stopCancellation.IsCancellationRequested)
                {
                    stopCancellation.Cancel();
                }
                Engine.Interrupt(reason);
                return true;
            }
        }

        public string? CloseSteeringAndDrain(string? turnPendingSteer)
        {
            lock (_gate)
            {
                _acceptingSteer = false;
                _undeliveredSteer = JoinSteer(_undeliveredSteer, turnPendingSteer);
                _undeliveredSteer = JoinSteer(
                    _undeliveredSteer,
                    Engine.CloseSteeringAndDrain());
                return _undeliveredSteer;
            }
        }
    }

    private sealed class BackgroundRecord(
        string delegationId,
        CancellationTokenSource cancellation)
    {
        public string DelegationId { get; } = delegationId;

        public CancellationTokenSource Cancellation { get; } = cancellation;

        public string Status { get; set; } = "running";

        public Task? Task { get; set; }
    }

    private sealed class SubagentEventMirror(IAgentEventBus eventBus)
    {
        public IAgentEventSubscription Subscribe() => eventBus.Subscribe();

        public async ValueTask PublishAsync(
            AgentEventType type,
            SubagentChildDefinition definition,
            JsonObject payload,
            CancellationToken cancellationToken)
        {
            await eventBus.PublishAsync(
                new AgentEvent(type, definition.ParentSessionId, ToElement(payload)),
                cancellationToken).ConfigureAwait(false);
        }

        public ValueTask PublishChildAsync(
            AgentEvent agentEvent,
            SubagentChildDefinition definition,
            CancellationToken cancellationToken)
            => eventBus.PublishAsync(
                agentEvent with { SessionId = definition.ChildSessionId },
                cancellationToken);

    }

    private sealed class ChildRelayEventBus(
        SubagentEventMirror eventMirror,
        SubagentChildDefinition definition) : IAgentEventBus
    {
        public IAgentEventSubscription Subscribe() => eventMirror.Subscribe();

        public async ValueTask PublishAsync(
            AgentEvent agentEvent,
            CancellationToken cancellationToken = default)
        {
            await eventMirror.PublishChildAsync(
                    agentEvent,
                    definition,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
