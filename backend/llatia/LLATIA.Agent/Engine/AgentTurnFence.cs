using LLATIA.Agent.State;

namespace LLATIA.Agent.Engine;

internal sealed class AgentTurnFenceRegistry
{
    private static readonly object RegistriesGate = new();
    private static readonly Dictionary<string, WeakReference<AgentTurnFenceRegistry>> Registries =
        new(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal);

    private readonly object _gate = new();
    private readonly Dictionary<string, AgentTurnLease> _active =
        new(StringComparer.Ordinal);
    private long _nextGeneration;

    private AgentTurnFenceRegistry()
    {
    }

    public static AgentTurnFenceRegistry For(SessionDb sessionDb)
    {
        ArgumentNullException.ThrowIfNull(sessionDb);
        var databasePath = Path.GetFullPath(sessionDb.DatabasePath);
        lock (RegistriesGate)
        {
            if (Registries.TryGetValue(databasePath, out var existing)
                && existing.TryGetTarget(out var registry))
            {
                return registry;
            }

            registry = new AgentTurnFenceRegistry();
            Registries[databasePath] = new WeakReference<AgentTurnFenceRegistry>(registry);
            if (Registries.Count > 256)
            {
                foreach (var stalePath in Registries
                             .Where(pair => !pair.Value.TryGetTarget(out _))
                             .Select(pair => pair.Key)
                             .ToArray())
                {
                    Registries.Remove(stalePath);
                }
            }

            return registry;
        }
    }

    public AgentTurnLease Claim(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var normalized = sessionId.Trim();
        lock (_gate)
        {
            if (_active.TryGetValue(normalized, out var active)
                && active.IsOpen)
            {
                throw new InvalidOperationException(
                    $"Session '{normalized}' already has an active turn in this process.");
            }

            var generation = unchecked(++_nextGeneration);
            if (generation <= 0)
            {
                generation = _nextGeneration = 1;
            }

            var lease = new AgentTurnLease(this, normalized, generation);
            _active[normalized] = lease;
            return lease;
        }
    }

    public bool IsCurrent(AgentTurnLease lease)
    {
        lock (_gate)
        {
            return lease.IsOpen
                   && _active.TryGetValue(lease.SessionIdUnsafe, out var active)
                   && ReferenceEquals(active, lease);
        }
    }

    public void Move(AgentTurnLease lease, string sessionId)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var normalized = sessionId.Trim();
        lock (_gate)
        {
            if (!lease.IsOpen
                || !_active.TryGetValue(lease.SessionIdUnsafe, out var current)
                || !ReferenceEquals(current, lease))
            {
                throw new AgentTurnSupersededException(
                    lease.SessionIdUnsafe,
                    lease.Generation);
            }

            if (string.Equals(lease.SessionIdUnsafe, normalized, StringComparison.Ordinal))
            {
                return;
            }

            if (_active.TryGetValue(normalized, out var target)
                && target.IsOpen
                && !ReferenceEquals(target, lease))
            {
                throw new InvalidOperationException(
                    $"Session '{normalized}' already has an active turn in this process.");
            }

            _active.Remove(lease.SessionIdUnsafe);
            lease.SessionIdUnsafe = normalized;
            _active[normalized] = lease;
        }
    }

    public void Complete(AgentTurnLease lease) => Close(lease);

    public void Invalidate(AgentTurnLease lease) => Close(lease);

    private void Close(AgentTurnLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lock (_gate)
        {
            if (_active.TryGetValue(lease.SessionIdUnsafe, out var active)
                && ReferenceEquals(active, lease))
            {
                _active.Remove(lease.SessionIdUnsafe);
            }

            lease.MarkClosed();
        }

        lease.CancelSupersededCallbacks();
    }
}

internal sealed class AgentTurnLease
{
    private readonly AgentTurnFenceRegistry _registry;
    private readonly CancellationTokenSource _superseded = new();
    private string _sessionId;
    private long _nextProviderAttempt;
    private long _currentProviderAttempt;
    private int _open = 1;

    internal AgentTurnLease(
        AgentTurnFenceRegistry registry,
        string sessionId,
        long generation)
    {
        _registry = registry;
        _sessionId = sessionId;
        Generation = generation;
    }

    public string SessionId => Volatile.Read(ref _sessionId);

    public long Generation { get; }

    public CancellationToken SupersededToken => _superseded.Token;

    public bool IsCurrent => _registry.IsCurrent(this);

    internal string SessionIdUnsafe
    {
        get => _sessionId;
        set => Volatile.Write(ref _sessionId, value);
    }

    internal bool IsOpen => Volatile.Read(ref _open) == 1;

    public void ThrowIfNotCurrent()
    {
        if (!_registry.IsCurrent(this))
        {
            throw new AgentTurnSupersededException(SessionIdUnsafe, Generation);
        }
    }

    public AgentProviderAttempt ClaimProviderAttempt()
    {
        ThrowIfNotCurrent();
        var attempt = Interlocked.Increment(ref _nextProviderAttempt);
        Volatile.Write(ref _currentProviderAttempt, attempt);
        return new AgentProviderAttempt(this, attempt);
    }

    public bool IsCurrentProviderAttempt(long attempt)
        => _registry.IsCurrent(this)
           && Volatile.Read(ref _currentProviderAttempt) == attempt;

    internal void MarkClosed() => Volatile.Write(ref _open, 0);

    internal void CancelSupersededCallbacks()
    {
        try
        {
            _superseded.Cancel();
        }
        catch (Exception exception) when (exception is ObjectDisposedException or AggregateException)
        {
        }
    }
}

internal readonly record struct AgentProviderAttempt(
    AgentTurnLease Turn,
    long Attempt)
{
    public void ThrowIfNotCurrent()
    {
        if (!Turn.IsCurrentProviderAttempt(Attempt))
        {
            throw new AgentTurnSupersededException(Turn.SessionId, Turn.Generation);
        }
    }
}

internal sealed class AgentTurnSupersededException(string sessionId, long generation)
    : OperationCanceledException(
        $"Session '{sessionId}' turn generation {generation} was superseded.");
