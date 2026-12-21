
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Events;

namespace LLATIA.Core.Ai.Contexts;

public sealed class AiContextPool : IAiContextPool
{
    private sealed class IdleEntry
    {
        public required IAiEngine Engine { get; init; }
        public required int Generation { get; init; }
        public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
        public DateTimeOffset PooledUtc { get; init; } = DateTimeOffset.UtcNow;
        public AiContextHealth Health { get; init; } = AiContextHealth.Healthy;
    }

    private sealed class ActiveInfo
    {
        public required AiContextPoolKey Key { get; init; }
        public required int Generation { get; init; }
        public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
    }

    private readonly AiContextPoolPolicyStore _policies;
    private readonly IDomainEventBus? _bus;

    private readonly object _gate = new();
    private readonly Dictionary<AiContextPoolKey, List<IdleEntry>> _idle = new();
    private readonly Dictionary<string, ActiveInfo> _active = new(StringComparer.Ordinal);
    private int _generation;
    private volatile bool _disposed;

    private long _created, _reused, _evicted, _resetFailures, _invalidations, _leaseCount, _totalWaitMs;

    public event Action? Changed;

    public AiContextPool(AiContextPoolPolicyStore policies, IDomainEventBus? bus = null)
    {
        _policies = policies ?? throw new ArgumentNullException(nameof(policies));
        _bus = bus;

        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            while (!_disposed && await timer.WaitForNextTickAsync().ConfigureAwait(false))
            {
                SweepLockedSafe();
            }
        });
    }

    public AiContextPoolPolicy Policy => _policies.Get();
    public void SetPolicy(AiContextPoolPolicy policy) { _policies.Set(policy); SweepLockedSafe(); RaiseChanged(); }

    public async Task<AiContextLease> RentAsync(AiContextPoolKey key, Func<CancellationToken, Task<IAiEngine>> factory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(factory);
        var policy = Policy;

        if (!policy.Enabled || _disposed)
        {
            var fresh = await factory(cancellationToken).ConfigureAwait(false);
            return new AiContextLease(AiContextLeaseId.New(), key, fresh, reused: false,
                @return: async (lease, _) => { await SafeDisposeAsync(lease.Engine).ConfigureAwait(false); });
        }

        var sw = Stopwatch.StartNew();
        var leaseId = AiContextLeaseId.New();

        IAiEngine? engine = null;
        bool reused = false;
        lock (_gate)
        {
            Sweep(policy);
            if (_idle.TryGetValue(key, out var list))
            {
                var entry = list.LastOrDefault(e => e.Generation == _generation && e.Health == AiContextHealth.Healthy);
                if (entry is not null && entry.Engine.IsReady)
                {
                    list.Remove(entry);
                    engine = entry.Engine;
                    reused = true;
                    _active[leaseId.Value] = new ActiveInfo { Key = key, Generation = entry.Generation, CreatedUtc = entry.CreatedUtc };
                }
            }
        }
        Publish(new AiContextBorrowRequestedEvent(key.Display, PoolHit: reused));

        if (engine is null)
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(policy.BorrowWaitTimeoutSeconds);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool reservedSlot = false;
                lock (_gate)
                {
                    var activeForKey = _active.Values.Count(a => a.Key.Equals(key));
                    if (_active.Count < policy.MaxTotalActive && activeForKey < policy.MaxActivePerKey)
                    {
                        _active[leaseId.Value] = new ActiveInfo { Key = key, Generation = _generation };
                        reservedSlot = true;
                    }
                }
                if (reservedSlot) break;
                if (DateTimeOffset.UtcNow >= deadline)
                    throw new InvalidOperationException(
                        $"Context pool at capacity for [{key.Display}] (active limit {policy.MaxTotalActive}); borrow wait timed out.");
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                engine = await factory(cancellationToken).ConfigureAwait(false);
                if (engine is null) throw new InvalidOperationException("Context factory returned no engine.");
                Interlocked.Increment(ref _created);
            }
            catch (Exception ex)
            {
                lock (_gate) _active.Remove(leaseId.Value);
                RaiseChanged();
                if (ex is OperationCanceledException) throw;
                throw new InvalidOperationException($"Context creation failed for [{key.Display}]: {Clip(ex.Message, 120)}", ex);
            }
        }
        else
        {
            Interlocked.Increment(ref _reused);
        }

        sw.Stop();
        Interlocked.Increment(ref _leaseCount);
        Interlocked.Add(ref _totalWaitMs, sw.ElapsedMilliseconds);
        Publish(new AiContextLeaseCreatedEvent(leaseId.Value, key.Display, reused, sw.ElapsedMilliseconds));
        RaiseChanged();

        return new AiContextLease(leaseId, key, engine, reused, ReturnAsync);
    }

    private async ValueTask ReturnAsync(AiContextLease lease, bool healthy)
    {
        var policy = Policy;
        ActiveInfo? info;
        lock (_gate)
        {
            _active.TryGetValue(lease.Id.Value, out info);
            _active.Remove(lease.Id.Value);
        }

        var stale = info is null || info.Generation != _generation;
        var overAge = info is not null && (DateTimeOffset.UtcNow - info.CreatedUtc).TotalSeconds > policy.MaxContextAgeSeconds;

        var reset = !healthy ? AiContextResetResult.Failed("lease marked faulted by borrower")
            : !lease.Engine.IsReady ? AiContextResetResult.Failed("engine not ready after run")
            : stale ? AiContextResetResult.Failed("pool generation changed (model/LoRA/options)")
            : overAge ? AiContextResetResult.Failed("context exceeded max age")
            : AiContextResetResult.Success;

        var pooled = false;
        if (reset.Ok && policy.Enabled && !_disposed)
        {
            lock (_gate)
            {
                var list = _idle.TryGetValue(lease.Key, out var l) ? l : _idle[lease.Key] = new List<IdleEntry>();
                var idleTotal = _idle.Values.Sum(x => x.Count);
                if (list.Count < policy.MaxIdlePerKey && idleTotal < policy.MaxTotalIdle)
                {
                    list.Add(new IdleEntry
                    {
                        Engine = lease.Engine,
                        Generation = info!.Generation,
                        CreatedUtc = info.CreatedUtc,
                        PooledUtc = DateTimeOffset.UtcNow,
                    });
                    pooled = true;
                }
            }
        }

        if (!pooled)
        {
            if (!reset.Ok)
            {
                Interlocked.Increment(ref _resetFailures);
                Publish(new AiContextResetFailedEvent(lease.Id.Value, lease.Key.Display, reset.Detail)
                { Severity = DomainEventSeverity.Warning });
                Interlocked.Increment(ref _evicted);
                Publish(new AiContextEvictedEvent(lease.Key.Display, reset.Detail));
            }
            await SafeDisposeAsync(lease.Engine).ConfigureAwait(false);
        }

        Publish(new AiContextLeaseReturnedEvent(lease.Id.Value, lease.Key.Display, pooled));
        RaiseChanged();
    }

    public void Invalidate(string reason)
    {
        List<IAiEngine> toDispose;
        lock (_gate)
        {
            _generation++;
            toDispose = _idle.Values.SelectMany(l => l.Select(e => e.Engine)).ToList();
            _idle.Clear();
        }
        Interlocked.Increment(ref _invalidations);
        Interlocked.Add(ref _evicted, toDispose.Count);
        foreach (var e in toDispose) _ = SafeDisposeAsync(e);
        Publish(new AiContextPoolInvalidatedEvent(Clip(reason, 120), toDispose.Count));
        RaiseChanged();
    }

    public AiContextPoolStats Stats
    {
        get
        {
            lock (_gate)
            {
                var perKey = _idle
                    .Select(kv => (kv.Key, Idle: kv.Value.Count, Active: _active.Values.Count(a => a.Key.Equals(kv.Key))))
                    .Concat(_active.Values.GroupBy(a => a.Key).Where(g => !_idle.ContainsKey(g.Key))
                        .Select(g => (g.Key, Idle: 0, Active: g.Count())))
                    .Select(t => $"{t.Key.Display} · active {t.Active} · idle {t.Idle}")
                    .ToArray();
                var leases = Interlocked.Read(ref _leaseCount);
                return new AiContextPoolStats
                {
                    ActiveTotal = _active.Count,
                    IdleTotal = _idle.Values.Sum(l => l.Count),
                    CreatedCount = Interlocked.Read(ref _created),
                    ReusedCount = Interlocked.Read(ref _reused),
                    EvictedCount = Interlocked.Read(ref _evicted),
                    ResetFailureCount = Interlocked.Read(ref _resetFailures),
                    InvalidationCount = Interlocked.Read(ref _invalidations),
                    AverageBorrowWaitMs = leases == 0 ? 0 : (double)Interlocked.Read(ref _totalWaitMs) / leases,
                    PerKey = perKey,
                };
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        List<IAiEngine> toDispose;
        lock (_gate)
        {
            toDispose = _idle.Values.SelectMany(l => l.Select(e => e.Engine)).ToList();
            _idle.Clear();
        }
        foreach (var e in toDispose) await SafeDisposeAsync(e).ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    private void Sweep(AiContextPoolPolicy policy)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, list) in _idle.ToList())
        {
            var expired = list.Where(e =>
                (now - e.PooledUtc).TotalSeconds > policy.IdleDisposeSeconds ||
                (now - e.CreatedUtc).TotalSeconds > policy.MaxContextAgeSeconds ||
                e.Generation != _generation).ToList();
            foreach (var e in expired)
            {
                list.Remove(e);
                Interlocked.Increment(ref _evicted);
                _ = SafeDisposeAsync(e.Engine);
                Publish(new AiContextEvictedEvent(key.Display, "idle/age sweep"));
            }
            if (list.Count == 0) _idle.Remove(key);
        }
    }

    private void SweepLockedSafe() { lock (_gate) { try { Sweep(Policy); } catch { } } }

    private static async ValueTask SafeDisposeAsync(IAiEngine? engine)
    {
        if (engine is null) return;
        try { await engine.DisposeAsync().ConfigureAwait(false); } catch { }
    }

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "ContextPool" }); } catch { }
    }

    private void RaiseChanged() { try { Changed?.Invoke(); } catch { } }

    private static string Clip(string? s, int max) => string.IsNullOrEmpty(s) ? "" : (s!.Length <= max ? s : s[..max] + "…");
}
