using System.Diagnostics;

namespace LLATIA.Agent.Subagents;

public enum SubagentDataLocality
{
    PreferLocal,
    LocalOnly,
    Any,
    RemoteRequired,
}

public enum SubagentNetworkRequirement
{
    Denied,
    Optional,
    Required,
}

public enum SubagentWriteScope
{
    None,
    Workspace,
    RemoteWorkspace,
}

public enum SubagentSideEffectPolicy
{
    Unknown,
    None,
    Idempotent,
}

public enum SubagentDataBoundary
{
    Local,
    PrivateRemote,
    Cloud,
}

public enum SubagentExecutionClass
{
    LocalCpu,
    LocalGpu,
    CloudModel,
    Ssh,
    Wsl2,
    Docker,
    ToolPool,
}

public sealed record SubagentResourceRequirements
{
    public IReadOnlyList<string> Capabilities { get; init; } = [];

    public SubagentDataLocality DataLocality { get; init; } = SubagentDataLocality.PreferLocal;

    public DateTimeOffset? DeadlineUtc { get; init; }

    public decimal? BudgetUsd { get; init; }

    public double MinimumGpuMemoryGb { get; init; }

    public SubagentNetworkRequirement Network { get; init; } = SubagentNetworkRequirement.Optional;

    public SubagentWriteScope WriteScope { get; init; } = SubagentWriteScope.Workspace;

    public SubagentSideEffectPolicy SideEffectPolicy { get; init; } = SubagentSideEffectPolicy.Unknown;

    public int Priority { get; init; }

    public int EstimatedInputTokens { get; init; } = 8_000;

    public int EstimatedOutputTokens { get; init; } = 2_000;

    public string? PreferredModel { get; init; }

    public string? PreferredEnvironmentId { get; init; }

    public int MaximumMigrations { get; init; } = 1;

    public SubagentResourceRequirements NormalizeAndValidate()
    {
        if (BudgetUsd is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(BudgetUsd));
        }
        if (!double.IsFinite(MinimumGpuMemoryGb) || MinimumGpuMemoryGb < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MinimumGpuMemoryGb));
        }
        if (DeadlineUtc is { } deadline && deadline <= DateTimeOffset.UtcNow)
        {
            throw new ArgumentOutOfRangeException(nameof(DeadlineUtc), "The subagent deadline has already elapsed.");
        }
        if (DeadlineUtc is { } distantDeadline
            && distantDeadline - DateTimeOffset.UtcNow > TimeSpan.FromDays(30))
        {
            throw new ArgumentOutOfRangeException(nameof(DeadlineUtc), "The subagent deadline cannot exceed 30 days.");
        }

        return this with
        {
            Capabilities = (Capabilities ?? [])
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value.Trim().ToLowerInvariant())
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .Take(32)
                .ToArray(),
            Priority = Math.Clamp(Priority, -100, 100),
            EstimatedInputTokens = Math.Clamp(EstimatedInputTokens, 0, 4_000_000),
            EstimatedOutputTokens = Math.Clamp(EstimatedOutputTokens, 0, 1_000_000),
            PreferredModel = NormalizeOptional(PreferredModel),
            PreferredEnvironmentId = NormalizeOptional(PreferredEnvironmentId),
            MaximumMigrations = Math.Clamp(MaximumMigrations, 0, 4),
        };
    }

    private static string? NormalizeOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed record SubagentResourceProfile
{
    public required string Id { get; init; }

    public required string ProviderId { get; init; }

    public required string Model { get; init; }

    public required string EnvironmentId { get; init; }

    public required string EnvironmentLabel { get; init; }

    public string? CapacityPoolId { get; init; }

    public SubagentExecutionClass ExecutionClass { get; init; }

    public SubagentDataBoundary DataBoundary { get; init; }

    public IReadOnlySet<string> Capabilities { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    public int MaximumConcurrency { get; init; } = 1;

    public int QueueCapacity { get; init; } = 16;

    public double AvailableGpuMemoryGb { get; init; }

    public double EstimatedRequestGpuMemoryGb { get; init; }

    public bool RequiresNetwork { get; init; }

    public bool SupportsNetwork { get; init; } = true;

    public bool SupportsWorkspaceWrites { get; init; } = true;

    public int EstimatedLatencyMilliseconds { get; init; } = 5_000;

    public decimal? InputCostPerMillion { get; init; }

    public decimal? OutputCostPerMillion { get; init; }

    public double QualityScore { get; init; } = 0.5;

    public bool IsHealthy { get; init; } = true;

    public SubagentResourceProfile NormalizeAndValidate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(ProviderId);
        ArgumentException.ThrowIfNullOrWhiteSpace(Model);
        ArgumentException.ThrowIfNullOrWhiteSpace(EnvironmentId);
        if (MaximumConcurrency <= 0 || MaximumConcurrency > 128)
        {
            throw new ArgumentOutOfRangeException(nameof(MaximumConcurrency));
        }
        if (QueueCapacity <= 0 || QueueCapacity > 4_096)
        {
            throw new ArgumentOutOfRangeException(nameof(QueueCapacity));
        }
        if (!double.IsFinite(AvailableGpuMemoryGb) || AvailableGpuMemoryGb < 0
            || !double.IsFinite(EstimatedRequestGpuMemoryGb) || EstimatedRequestGpuMemoryGb < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(AvailableGpuMemoryGb));
        }

        return this with
        {
            Id = Id.Trim(),
            ProviderId = ProviderId.Trim(),
            Model = Model.Trim(),
            EnvironmentId = EnvironmentId.Trim(),
            EnvironmentLabel = string.IsNullOrWhiteSpace(EnvironmentLabel)
                ? EnvironmentId.Trim()
                : EnvironmentLabel.Trim(),
            CapacityPoolId = string.IsNullOrWhiteSpace(CapacityPoolId)
                ? Id.Trim()
                : CapacityPoolId.Trim(),
            Capabilities = new HashSet<string>(
                (Capabilities ?? new HashSet<string>())
                    .Where(value => !string.IsNullOrWhiteSpace(value))
                    .Select(value => value.Trim().ToLowerInvariant()),
                StringComparer.Ordinal),
            EstimatedLatencyMilliseconds = Math.Clamp(EstimatedLatencyMilliseconds, 1, 3_600_000),
            QualityScore = Math.Clamp(QualityScore, 0, 1),
        };
    }

    public decimal? EstimateCost(SubagentResourceRequirements requirements)
    {
        if (InputCostPerMillion is null || OutputCostPerMillion is null)
        {
            return DataBoundary == SubagentDataBoundary.Local ? 0m : null;
        }

        return requirements.EstimatedInputTokens / 1_000_000m * InputCostPerMillion.Value
               + requirements.EstimatedOutputTokens / 1_000_000m * OutputCostPerMillion.Value;
    }
}

public sealed record SubagentPlacementReceipt(
    string ReservationId,
    string ProfileId,
    string ProviderId,
    string Model,
    string EnvironmentId,
    string EnvironmentLabel,
    SubagentExecutionClass ExecutionClass,
    SubagentDataBoundary DataBoundary,
    decimal? EstimatedCostUsd,
    double ReservedGpuMemoryGb,
    double QueueDurationMilliseconds,
    int MigrationAttempt,
    string? MigratedFromProfileId,
    IReadOnlyList<string> Reasons);

public sealed record SubagentSchedulerProfileSnapshot(
    string ProfileId,
    int Active,
    int MaximumConcurrency,
    int Queued,
    double ReservedGpuMemoryGb,
    double AvailableGpuMemoryGb,
    bool Healthy);

public sealed record SubagentSchedulerSnapshot(
    int Queued,
    int QueueCapacity,
    IReadOnlyList<SubagentSchedulerProfileSnapshot> Profiles,
    string ResourceWindow = "available");

public sealed class SubagentPlacementException : InvalidOperationException
{
    public SubagentPlacementException(string code, string message) : base(message)
    {
        Code = code;
    }

    public string Code { get; }
}

public interface ISubagentResourceReservation : IAsyncDisposable
{
    SubagentPlacementReceipt Placement { get; }
}

public interface ISubagentResourceWindowGate
{
    bool IsBackgroundWorkAllowed { get; }

    string Status { get; }

    ValueTask WaitAsync(DateTimeOffset? deadlineUtc, CancellationToken cancellationToken);
}

public sealed class HeterogeneousSubagentScheduler : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, ResourceState> _resources;
    private readonly Dictionary<string, CapacityState> _capacities;
    private readonly PriorityQueue<PendingReservation, (int Priority, long Sequence)> _queue = new();
    private readonly int _queueCapacity;
    private readonly ISubagentResourceWindowGate? _resourceWindow;
    private long _sequence;
    private bool _disposed;

    public HeterogeneousSubagentScheduler(
        IEnumerable<SubagentResourceProfile> profiles,
        int queueCapacity = 128,
        ISubagentResourceWindowGate? resourceWindow = null)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        if (queueCapacity <= 0 || queueCapacity > 4_096)
        {
            throw new ArgumentOutOfRangeException(nameof(queueCapacity));
        }

        _queueCapacity = queueCapacity;
        _resourceWindow = resourceWindow;
        var normalized = profiles
            .Select(profile => profile.NormalizeAndValidate())
            .GroupBy(profile => profile.Id, StringComparer.Ordinal)
            .Select(group => group.Single())
            .ToArray();
        _capacities = normalized
            .GroupBy(profile => profile.CapacityPoolId!, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => new CapacityState(
                    group.Key,
                    group.Max(profile => profile.MaximumConcurrency),
                    group.Max(profile => profile.AvailableGpuMemoryGb)),
                StringComparer.Ordinal);
        _resources = normalized.ToDictionary(
            profile => profile.Id,
            profile => new ResourceState(profile, _capacities[profile.CapacityPoolId!]),
            StringComparer.Ordinal);
        if (_resources.Count == 0)
        {
            throw new ArgumentException("At least one subagent resource profile is required.", nameof(profiles));
        }
    }

    public static HeterogeneousSubagentScheduler CreateSingle(
        string model,
        int maximumConcurrency)
        => new(
        [
            new SubagentResourceProfile
            {
                Id = $"default::{model}",
                ProviderId = "configured",
                Model = model,
                EnvironmentId = "local",
                EnvironmentLabel = "Local sandbox",
                ExecutionClass = SubagentExecutionClass.LocalCpu,
                DataBoundary = SubagentDataBoundary.Local,
                Capabilities = new HashSet<string>(
                    ["reasoning", "coding", "classification", "retrieval", "tool-use"],
                    StringComparer.Ordinal),
                MaximumConcurrency = maximumConcurrency,
                QueueCapacity = Math.Max(16, maximumConcurrency * 4),
                IsHealthy = true,
            },
        ], Math.Max(32, maximumConcurrency * 8));

    public async ValueTask<ISubagentResourceReservation> ReserveAsync(
        SubagentResourceRequirements requirements,
        int migrationAttempt = 0,
        string? migratedFromProfileId = null,
        IReadOnlySet<string>? excludedProfiles = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        requirements = (requirements ?? throw new ArgumentNullException(nameof(requirements)))
            .NormalizeAndValidate();
        cancellationToken.ThrowIfCancellationRequested();
        if (_resourceWindow is not null)
        {
            await _resourceWindow.WaitAsync(requirements.DeadlineUtc, cancellationToken)
                .ConfigureAwait(false);
        }

        var candidates = RankCandidates(requirements, excludedProfiles, out var rejectionSummary);
        if (candidates.Count == 0)
        {
            throw new SubagentPlacementException(
                "no_eligible_resource",
                "No subagent resource satisfies the declared capability, locality, budget, deadline, GPU, network, and write-scope constraints. "
                + rejectionSummary);
        }

        Task<ISubagentResourceReservation> queuedReservation;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (TryReserveUnsafe(
                    requirements,
                    candidates,
                    migrationAttempt,
                    migratedFromProfileId,
                    queueDurationMilliseconds: 0,
                    out var immediate))
            {
                return immediate!;
            }
            if (_queue.Count >= _queueCapacity
                || candidates.All(candidate => candidate.State.Queued >= candidate.State.Profile.QueueCapacity))
            {
                throw new SubagentPlacementException(
                    "scheduler_backpressure",
                    $"All compatible subagent resources are busy and the bounded queue is full ({_queue.Count}/{_queueCapacity}).");
            }

            var pending = new PendingReservation(
                requirements,
                candidates,
                migrationAttempt,
                migratedFromProfileId,
                Stopwatch.GetTimestamp());
            foreach (var candidate in candidates)
            {
                candidate.State.Queued++;
            }
            _queue.Enqueue(pending, (-requirements.Priority, _sequence++));
            pending.AttachCancellation(cancellationToken, () => CancelPending(pending, cancellationToken));
            queuedReservation = WaitForReservationAsync(
                pending,
                requirements.DeadlineUtc,
                cancellationToken);
        }
        return await queuedReservation.ConfigureAwait(false);
    }

    public SubagentSchedulerSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new SubagentSchedulerSnapshot(
                _queue.UnorderedItems.Count(item => !item.Element.IsCompleted),
                _queueCapacity,
                _resources.Values
                    .OrderBy(state => state.Profile.Id, StringComparer.Ordinal)
                    .Select(state => new SubagentSchedulerProfileSnapshot(
                        state.Profile.Id,
                        state.Active,
                        state.Profile.MaximumConcurrency,
                        state.Queued,
                        state.Capacity.ReservedGpuMemoryGb,
                        state.Capacity.AvailableGpuMemoryGb,
                        state.Profile.IsHealthy))
                    .ToArray(),
                _resourceWindow?.Status ?? "available");
        }
    }

    public ValueTask DisposeAsync()
    {
        List<PendingReservation> pending;
        lock (_gate)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }
            _disposed = true;
            pending = [];
            while (_queue.TryDequeue(out var item, out _))
            {
                pending.Add(item);
            }
            foreach (var item in pending)
            {
                if (item.TryMarkCompleted())
                {
                    DecrementQueuedUnsafe(item);
                }
            }
        }

        foreach (var item in pending)
        {
            item.TrySetException(new ObjectDisposedException(nameof(HeterogeneousSubagentScheduler)));
        }
        return ValueTask.CompletedTask;
    }

    private async Task<ISubagentResourceReservation> WaitForReservationAsync(
        PendingReservation pending,
        DateTimeOffset? deadlineUtc,
        CancellationToken cancellationToken)
    {
        try
        {
            if (deadlineUtc is not { } deadline)
            {
                return await pending.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                throw new TimeoutException();
            }
            return await pending.Task.WaitAsync(remaining, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            CancelPending(pending, CancellationToken.None);
            throw new SubagentPlacementException(
                "deadline_expired_in_queue",
                "The subagent deadline expired while waiting for compatible capacity.");
        }
    }

    private void CancelPending(PendingReservation pending, CancellationToken token)
    {
        lock (_gate)
        {
            if (!pending.TryMarkCompleted())
            {
                return;
            }
            DecrementQueuedUnsafe(pending);
        }
        pending.TrySetCanceled(token);
    }

    private List<RankedCandidate> RankCandidates(
        SubagentResourceRequirements requirements,
        IReadOnlySet<string>? excludedProfiles,
        out string rejectionSummary)
    {
        var ranked = new List<RankedCandidate>(_resources.Count);
        var rejections = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var state in _resources.Values)
        {
            if (excludedProfiles?.Contains(state.Profile.Id) == true)
            {
                AddRejection("previously attempted");
                continue;
            }
            if (!TryEvaluate(state.Profile, requirements, out var score, out var reasons, out var rejection))
            {
                AddRejection(rejection);
                continue;
            }
            ranked.Add(new RankedCandidate(state, score, reasons));
        }

        rejectionSummary = rejections.Count == 0
            ? string.Empty
            : "Rejected: " + string.Join(
                ", ",
                rejections.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => $"{pair.Key} ({pair.Value})")) + ".";
        return ranked
            .OrderByDescending(candidate => candidate.Score)
            .ThenBy(candidate => candidate.State.Profile.Id, StringComparer.Ordinal)
            .ToList();

        void AddRejection(string reason)
            => rejections[reason] = rejections.GetValueOrDefault(reason) + 1;
    }

    private static bool TryEvaluate(
        SubagentResourceProfile profile,
        SubagentResourceRequirements requirements,
        out double score,
        out IReadOnlyList<string> reasons,
        out string rejection)
    {
        score = 0;
        var explanation = new List<string>(8);
        if (!profile.IsHealthy)
        {
            return Rejected("unhealthy", out reasons, out rejection);
        }
        var missing = requirements.Capabilities
            .Where(capability => !profile.Capabilities.Contains(capability))
            .ToArray();
        if (missing.Length > 0)
        {
            return Rejected("missing capability", out reasons, out rejection);
        }
        if (requirements.DataLocality == SubagentDataLocality.LocalOnly
            && profile.DataBoundary != SubagentDataBoundary.Local)
        {
            return Rejected("local-only boundary", out reasons, out rejection);
        }
        if (requirements.DataLocality == SubagentDataLocality.RemoteRequired
            && profile.ExecutionClass is not (SubagentExecutionClass.Ssh
                or SubagentExecutionClass.Wsl2
                or SubagentExecutionClass.Docker))
        {
            return Rejected("remote backend required", out reasons, out rejection);
        }
        if (requirements.Network == SubagentNetworkRequirement.Denied && profile.RequiresNetwork)
        {
            return Rejected("network denied", out reasons, out rejection);
        }
        if (requirements.Network == SubagentNetworkRequirement.Required && !profile.SupportsNetwork)
        {
            return Rejected("network required", out reasons, out rejection);
        }
        if (requirements.WriteScope != SubagentWriteScope.None && !profile.SupportsWorkspaceWrites)
        {
            return Rejected("write scope unavailable", out reasons, out rejection);
        }
        if (requirements.WriteScope == SubagentWriteScope.RemoteWorkspace
            && profile.ExecutionClass is not (SubagentExecutionClass.Ssh
                or SubagentExecutionClass.Wsl2
                or SubagentExecutionClass.Docker))
        {
            return Rejected("remote write scope required", out reasons, out rejection);
        }
        if (requirements.MinimumGpuMemoryGb > 0
            && profile.AvailableGpuMemoryGb < requirements.MinimumGpuMemoryGb)
        {
            return Rejected("GPU memory unavailable", out reasons, out rejection);
        }

        var estimatedCost = profile.EstimateCost(requirements);
        if (requirements.BudgetUsd is { } budget
            && (estimatedCost is null || estimatedCost > budget))
        {
            return Rejected("budget exceeded or price unknown", out reasons, out rejection);
        }
        if (requirements.DeadlineUtc is { } deadline
            && DateTimeOffset.UtcNow.AddMilliseconds(profile.EstimatedLatencyMilliseconds) > deadline)
        {
            return Rejected("deadline infeasible", out reasons, out rejection);
        }

        score += profile.QualityScore * 30;
        score += Math.Max(0, 20 - Math.Log10(profile.EstimatedLatencyMilliseconds + 10) * 5);
        if (requirements.DataLocality == SubagentDataLocality.PreferLocal)
        {
            score += profile.DataBoundary == SubagentDataBoundary.Local ? 25 : 0;
            score += profile.ExecutionClass is SubagentExecutionClass.Ssh
                or SubagentExecutionClass.Wsl2
                or SubagentExecutionClass.Docker
                ? 0
                : 10;
            explanation.Add(profile.DataBoundary == SubagentDataBoundary.Local
                ? "keeps declared data local"
                : "local capacity/capability alternative");
        }
        if (estimatedCost is { } cost)
        {
            score += cost == 0 ? 15 : Math.Max(0, 12 - (double)cost * 100);
            explanation.Add($"estimated cost {cost:0.####} USD");
        }
        else
        {
            explanation.Add("price unknown");
        }
        if (string.Equals(requirements.PreferredModel, profile.Model, StringComparison.OrdinalIgnoreCase))
        {
            score += 20;
            explanation.Add("preferred model");
        }
        if (string.Equals(
                requirements.PreferredEnvironmentId,
                profile.EnvironmentId,
                StringComparison.OrdinalIgnoreCase))
        {
            score += 20;
            explanation.Add("preferred execution environment");
        }
        explanation.Add($"{profile.EstimatedLatencyMilliseconds} ms latency estimate");
        explanation.Add($"{profile.DataBoundary.ToString().ToLowerInvariant()} data boundary");
        reasons = explanation;
        rejection = string.Empty;
        return true;
    }

    private static bool Rejected(
        string value,
        out IReadOnlyList<string> reasons,
        out string rejection)
    {
        reasons = [];
        rejection = value;
        return false;
    }

    private bool TryReserveUnsafe(
        SubagentResourceRequirements requirements,
        IReadOnlyList<RankedCandidate> candidates,
        int migrationAttempt,
        string? migratedFromProfileId,
        double queueDurationMilliseconds,
        out Reservation? reservation)
    {
        foreach (var candidate in candidates)
        {
            var state = candidate.State;
            var profile = state.Profile;
            var gpu = Math.Max(requirements.MinimumGpuMemoryGb, profile.EstimatedRequestGpuMemoryGb);
            if (state.Active >= profile.MaximumConcurrency
                || state.Capacity.Active >= state.Capacity.MaximumConcurrency
                || gpu > 0
                && state.Capacity.ReservedGpuMemoryGb + gpu > state.Capacity.AvailableGpuMemoryGb)
            {
                continue;
            }

            state.Active++;
            state.Capacity.Active++;
            state.Capacity.ReservedGpuMemoryGb += gpu;
            var receipt = new SubagentPlacementReceipt(
                $"subres-{Guid.NewGuid():N}",
                profile.Id,
                profile.ProviderId,
                profile.Model,
                profile.EnvironmentId,
                profile.EnvironmentLabel,
                profile.ExecutionClass,
                profile.DataBoundary,
                profile.EstimateCost(requirements),
                gpu,
                Math.Round(queueDurationMilliseconds, 3),
                migrationAttempt,
                migratedFromProfileId,
                candidate.Reasons);
            reservation = new Reservation(this, state, gpu, receipt);
            return true;
        }

        reservation = null;
        return false;
    }

    private void Release(ResourceState state, double gpuMemoryGb)
    {
        List<(PendingReservation Pending, Reservation Reservation)> ready = [];
        lock (_gate)
        {
            state.Active = Math.Max(0, state.Active - 1);
            state.Capacity.Active = Math.Max(0, state.Capacity.Active - 1);
            state.Capacity.ReservedGpuMemoryGb = Math.Max(
                0,
                state.Capacity.ReservedGpuMemoryGb - gpuMemoryGb);
            if (_disposed)
            {
                return;
            }

            var deferred = new List<(PendingReservation Pending, (int Priority, long Sequence) Priority)>();
            while (_queue.TryDequeue(out var pending, out var priority))
            {
                if (pending.IsCompleted)
                {
                    continue;
                }
                if (pending.Requirements.DeadlineUtc is { } deadline && deadline <= DateTimeOffset.UtcNow)
                {
                    if (pending.TryMarkCompleted())
                    {
                        DecrementQueuedUnsafe(pending);
                        pending.TrySetException(new SubagentPlacementException(
                            "deadline_expired_in_queue",
                            "The subagent deadline expired while waiting for compatible capacity."));
                    }
                    continue;
                }

                var queueMs = Stopwatch.GetElapsedTime(pending.EnqueuedTimestamp).TotalMilliseconds;
                if (TryReserveUnsafe(
                        pending.Requirements,
                        pending.Candidates,
                        pending.MigrationAttempt,
                        pending.MigratedFromProfileId,
                        queueMs,
                        out var reservation)
                    && pending.TryMarkCompleted())
                {
                    DecrementQueuedUnsafe(pending);
                    ready.Add((pending, reservation!));
                    continue;
                }
                if (reservation is not null)
                {
                    reservation.ReleaseWithoutDrain();
                }
                deferred.Add((pending, priority));
            }
            foreach (var item in deferred)
            {
                _queue.Enqueue(item.Pending, item.Priority);
            }
        }

        foreach (var (pending, reservation) in ready)
        {
            pending.TrySetResult(reservation);
        }
    }

    private void DecrementQueuedUnsafe(PendingReservation pending)
    {
        foreach (var candidate in pending.Candidates)
        {
            candidate.State.Queued = Math.Max(0, candidate.State.Queued - 1);
        }
    }

    private sealed class CapacityState(
        string id,
        int maximumConcurrency,
        double availableGpuMemoryGb)
    {
        public string Id { get; } = id;

        public int MaximumConcurrency { get; } = maximumConcurrency;

        public double AvailableGpuMemoryGb { get; } = availableGpuMemoryGb;

        public int Active { get; set; }

        public double ReservedGpuMemoryGb { get; set; }
    }

    private sealed class ResourceState(
        SubagentResourceProfile profile,
        CapacityState capacity)
    {
        public SubagentResourceProfile Profile { get; } = profile;

        public CapacityState Capacity { get; } = capacity;

        public int Active { get; set; }

        public int Queued { get; set; }

    }

    private sealed record RankedCandidate(
        ResourceState State,
        double Score,
        IReadOnlyList<string> Reasons);

    private sealed class PendingReservation(
        SubagentResourceRequirements requirements,
        IReadOnlyList<RankedCandidate> candidates,
        int migrationAttempt,
        string? migratedFromProfileId,
        long enqueuedTimestamp)
    {
        private readonly TaskCompletionSource<ISubagentResourceReservation> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenRegistration _cancellation;
        private int _completed;

        public SubagentResourceRequirements Requirements { get; } = requirements;

        public IReadOnlyList<RankedCandidate> Candidates { get; } = candidates;

        public int MigrationAttempt { get; } = migrationAttempt;

        public string? MigratedFromProfileId { get; } = migratedFromProfileId;

        public long EnqueuedTimestamp { get; } = enqueuedTimestamp;

        public Task<ISubagentResourceReservation> Task => _completion.Task;

        public bool IsCompleted => Volatile.Read(ref _completed) != 0;

        public bool TryMarkCompleted()
        {
            if (Interlocked.Exchange(ref _completed, 1) != 0)
            {
                return false;
            }
            _cancellation.Dispose();
            return true;
        }

        public void AttachCancellation(CancellationToken token, Action callback)
        {
            if (!token.CanBeCanceled)
            {
                return;
            }
            _cancellation = token.Register(callback);
            if (token.IsCancellationRequested)
            {
                callback();
            }
        }

        public void TrySetResult(ISubagentResourceReservation reservation)
            => _completion.TrySetResult(reservation);

        public void TrySetCanceled(CancellationToken token)
            => _completion.TrySetCanceled(token);

        public void TrySetException(Exception exception)
            => _completion.TrySetException(exception);
    }

    private sealed class Reservation(
        HeterogeneousSubagentScheduler owner,
        ResourceState state,
        double gpuMemoryGb,
        SubagentPlacementReceipt placement) : ISubagentResourceReservation
    {
        private HeterogeneousSubagentScheduler? _owner = owner;

        public SubagentPlacementReceipt Placement { get; } = placement;

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _owner, null)?.Release(state, gpuMemoryGb);
            return ValueTask.CompletedTask;
        }

        public void ReleaseWithoutDrain()
        {
            if (Interlocked.Exchange(ref _owner, null) is null)
            {
                return;
            }
            state.Active = Math.Max(0, state.Active - 1);
            state.Capacity.Active = Math.Max(0, state.Capacity.Active - 1);
            state.Capacity.ReservedGpuMemoryGb = Math.Max(
                0,
                state.Capacity.ReservedGpuMemoryGb - gpuMemoryGb);
        }
    }
}
