using LLATIA.Agent.Providers;

namespace LLATIA.Agent.Routing;

public sealed class LocalModelResourceScheduler
{
    private readonly object _gate = new();
    private readonly Func<LocalModelResourceSnapshot> _snapshot;
    private readonly Func<LocalRuntimeResourcePolicySnapshot>? _resourcePolicy;
    private readonly LinkedList<string> _warmModels = new();
    private TaskCompletionSource _capacity = NewCapacitySignal();
    private int _active;
    private double _reservedVramGb;

    public LocalModelResourceScheduler(
        Func<LocalModelResourceSnapshot>? snapshot = null,
        Func<LocalRuntimeResourcePolicySnapshot>? resourcePolicy = null)
    {
        _snapshot = snapshot ?? (() => new LocalModelResourceSnapshot(null, 1, 0, string.Empty, 0));
        _resourcePolicy = resourcePolicy;
    }

    public event Action? Changed;

    public bool HasDynamicResourcePolicy => _resourcePolicy is not null;
    public int ContextLimitTokens => Math.Clamp(SafeResourcePolicy().ContextLimitTokens, 1, 4_000_000);

    public IReadOnlyList<string> WarmModels
    {
        get { lock (_gate) return _warmModels.ToArray(); }
    }

    public LocalModelResourceSnapshot Snapshot()
    {
        var source = SafeSnapshot();
        lock (_gate)
        {
            return source with
            {
                TrackedVramGb = source.TrackedVramGb + _reservedVramGb,
                ActiveRequests = Math.Max(source.ActiveRequests, _active),
            };
        }
    }

    public LocalModelAdmission Preview(
        AdaptiveProviderCandidate candidate,
        AdaptiveRoutingPolicy policy,
        int requiredContextTokens = 0)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(policy);
        var source = SafeSnapshot();
        var resource = SafeResourcePolicy();
        var request = EstimateRequestVram(candidate, source);
        lock (_gate)
        {
            var isWarm = _warmModels.Contains(candidate.Id);
            var maxConcurrent = Math.Min(
                Math.Clamp(policy.MaxConcurrentLocalRequests, 1, 32),
                Math.Clamp(resource.MaxConcurrentRequests, 1, 32));
            var scoreAdjustment = -Math.Max(0, candidate.EstimatedWeightVramGb ?? request)
                                  * Math.Max(0, resource.VramRoutingPenaltyPerGb);
            if (requiredContextTokens > Math.Clamp(resource.ContextLimitTokens, 1, 4_000_000))
            {
                return new LocalModelAdmission(
                    Allowed: false,
                    request,
                    source.TrackedVramGb + _reservedVramGb + request,
                    $"{resource.Profile} resource profile allows {resource.ContextLimitTokens:N0} context tokens, "
                    + $"but this turn needs about {requiredContextTokens:N0}; no context was silently truncated",
                    isWarm,
                    ScoreAdjustment: scoreAdjustment,
                    ResourceProfile: resource.Profile);
            }
            var projected = source.TrackedVramGb + _reservedVramGb + request;
            if (_active >= maxConcurrent)
            {
                return new LocalModelAdmission(
                    Allowed: true,
                    request,
                    projected,
                    $"{resource.Profile} profile limits local inference to {maxConcurrent}; this turn will wait instead of failing",
                    isWarm,
                    WillQueue: true,
                    ScoreAdjustment: scoreAdjustment,
                    ResourceProfile: resource.Profile);
            }
            if (!UsesManagedResidentBudget(candidate, source) && source.TotalVramGb is { } total)
            {
                var usable = Math.Max(
                    0,
                    total - Math.Max(0, source.SafetyMarginGb)
                          - Math.Max(0, resource.AdditionalVramReserveGb));
                var withoutActiveReservations = source.TrackedVramGb + request;
                if (withoutActiveReservations > usable)
                {
                    return new LocalModelAdmission(
                        Allowed: false,
                        request,
                        projected,
                        $"{resource.Profile} profile projects {withoutActiveReservations:0.0} GB local VRAM "
                        + $"against a {usable:0.0} GB safe budget; select a smaller model/profile or reduce context",
                        isWarm,
                        ScoreAdjustment: scoreAdjustment,
                        ResourceProfile: resource.Profile);
                }
                if (projected > usable)
                {
                    return new LocalModelAdmission(
                        Allowed: true,
                        request,
                        projected,
                        $"{resource.Profile} profile is waiting for active VRAM reservations to drain",
                        isWarm,
                        WillQueue: true,
                        ScoreAdjustment: scoreAdjustment,
                        ResourceProfile: resource.Profile);
                }
            }
            return new LocalModelAdmission(
                Allowed: true,
                request,
                projected,
                source.TotalVramGb is null
                    ? $"{resource.Profile} profile: VRAM total is unknown; bounded concurrency is enforced"
                    : $"{resource.Profile} profile: within the local VRAM and concurrency budget; {resource.Reason}",
                isWarm,
                ScoreAdjustment: scoreAdjustment,
                ResourceProfile: resource.Profile);
        }
    }

    public async ValueTask<IAsyncDisposable> AcquireAsync(
        AdaptiveProviderCandidate candidate,
        AdaptiveRoutingPolicy policy,
        CancellationToken cancellationToken,
        int requiredContextTokens = 0)
    {
        while (true)
        {
            Task wait;
            lock (_gate)
            {
                var admission = PreviewUnsafe(candidate, policy, requiredContextTokens);
                if (admission.Allowed)
                {
                    _active++;
                    _reservedVramGb += admission.EstimatedRequestVramGb;
                    var resource = SafeResourcePolicy();
                    TouchWarmModel(
                        candidate.Id,
                        Math.Min(policy.MaxWarmLocalModels, resource.MaxWarmModels));
                    RaiseChanged();
                    return new Lease(this, admission.EstimatedRequestVramGb);
                }
                wait = _capacity.Task;
            }
            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private LocalModelAdmission PreviewUnsafe(
        AdaptiveProviderCandidate candidate,
        AdaptiveRoutingPolicy policy,
        int requiredContextTokens)
    {
        var source = SafeSnapshot();
        var resource = SafeResourcePolicy();
        var request = EstimateRequestVram(candidate, source);
        var projected = source.TrackedVramGb + _reservedVramGb + request;
        var isWarm = _warmModels.Contains(candidate.Id);
        var maxConcurrent = Math.Min(
            Math.Clamp(policy.MaxConcurrentLocalRequests, 1, 32),
            Math.Clamp(resource.MaxConcurrentRequests, 1, 32));
        if (requiredContextTokens > Math.Clamp(resource.ContextLimitTokens, 1, 4_000_000))
        {
            return new(false, request, projected, "resource context limit", isWarm,
                ResourceProfile: resource.Profile);
        }
        if (_active >= maxConcurrent)
        {
            return new(false, request, projected, "local concurrency queue is full", isWarm,
                WillQueue: true, ResourceProfile: resource.Profile);
        }
        if (!UsesManagedResidentBudget(candidate, source) && source.TotalVramGb is { } total
            && projected > Math.Max(
                0,
                total - Math.Max(0, source.SafetyMarginGb)
                      - Math.Max(0, resource.AdditionalVramReserveGb)))
        {
            return new(false, request, projected, "local VRAM budget is full", isWarm,
                WillQueue: true, ResourceProfile: resource.Profile);
        }
        return new(true, request, projected, "within budget", isWarm,
            ResourceProfile: resource.Profile);
    }

    private static bool UsesManagedResidentBudget(
        AdaptiveProviderCandidate candidate,
        LocalModelResourceSnapshot source)
        => source.ResidentManagesMemory
           && LocalLlamaRoute.IsPreset(candidate.Route.RequestedProvider)
           && !string.IsNullOrWhiteSpace(source.ResidentModel)
           && source.ResidentContextTokens >= candidate.Metadata.ContextWindow;

    private static double EstimateRequestVram(
        AdaptiveProviderCandidate candidate,
        LocalModelResourceSnapshot source)
    {
        if (LocalLlamaRoute.IsPreset(candidate.Route.RequestedProvider)
            && !string.IsNullOrWhiteSpace(source.ResidentModel)
            && source.ResidentContextTokens >= candidate.Metadata.ContextWindow)
        {
            // The resident runtime owns the context/MTP allocation and swap budget.
            return 0.125;
        }
        var kv = candidate.Metadata.ContextWindow * 0.125d / 1024d;
        var needsWeights = string.IsNullOrWhiteSpace(source.ResidentModel)
                           || !string.Equals(source.ResidentModel, candidate.Id, StringComparison.Ordinal);
        return Math.Max(0.125, kv + (needsWeights ? candidate.EstimatedWeightVramGb ?? 0 : 0));
    }

    private void TouchWarmModel(string candidateId, int maximum)
    {
        var node = _warmModels.Find(candidateId);
        if (node is not null)
        {
            _warmModels.Remove(node);
        }
        _warmModels.AddFirst(candidateId);
        var cap = Math.Clamp(maximum, 1, 8);
        while (_warmModels.Count > cap)
        {
            _warmModels.RemoveLast();
        }
    }

    private void Release(double reservedVramGb)
    {
        lock (_gate)
        {
            _active = Math.Max(0, _active - 1);
            _reservedVramGb = Math.Max(0, _reservedVramGb - reservedVramGb);
            var released = _capacity;
            _capacity = NewCapacitySignal();
            released.TrySetResult();
        }
        RaiseChanged();
    }

    private LocalModelResourceSnapshot SafeSnapshot()
    {
        try { return _snapshot(); }
        catch { return new LocalModelResourceSnapshot(null, 1, 0, string.Empty, 0); }
    }

    private LocalRuntimeResourcePolicySnapshot SafeResourcePolicy()
    {
        try { return _resourcePolicy?.Invoke() ?? LocalRuntimeResourcePolicySnapshot.Unrestricted; }
        catch { return LocalRuntimeResourcePolicySnapshot.Unrestricted; }
    }

    public void NotifyResourcePolicyChanged()
    {
        lock (_gate)
        {
            var changed = _capacity;
            _capacity = NewCapacitySignal();
            changed.TrySetResult();
        }
        RaiseChanged();
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); } catch { }
    }

    private static TaskCompletionSource NewCapacitySignal()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Lease : IAsyncDisposable
    {
        private LocalModelResourceScheduler? _owner;
        private readonly double _reservedVramGb;

        public Lease(LocalModelResourceScheduler owner, double reservedVramGb)
        {
            _owner = owner;
            _reservedVramGb = reservedVramGb;
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _owner, null)?.Release(_reservedVramGb);
            return ValueTask.CompletedTask;
        }
    }
}
