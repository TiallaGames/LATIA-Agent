using System.Collections.Concurrent;

namespace LLATIA.Agent.ComputerUse;

internal enum ComputerUseObservationKind
{
    WindowListing,
    Capture,
}

internal sealed record ComputerUseObservationLease(
    string Id,
    string SessionId,
    ComputerUseObservationKind Kind,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    IReadOnlySet<string> WindowIds,
    ComputerUseObservation? Observation)
{
    private int _consumed;

    public bool IsConsumed => Volatile.Read(ref _consumed) != 0;

    public bool TryConsume() => Interlocked.CompareExchange(ref _consumed, 1, 0) == 0;
}

internal sealed class ComputerUseObservationStore
{
    private readonly ConcurrentDictionary<string, ComputerUseObservationLease> _leases =
        new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;

    public ComputerUseObservationStore(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public ComputerUseObservationLease AddListing(
        string sessionId,
        IEnumerable<string> windowIds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var now = _timeProvider.GetUtcNow();
        var lease = new ComputerUseObservationLease(
            NewId(),
            sessionId,
            ComputerUseObservationKind.WindowListing,
            now,
            now + ComputerUseOptions.ObservationTtl,
            new HashSet<string>(windowIds, StringComparer.Ordinal),
            null);
        _leases[lease.Id] = lease;
        Prune(now);
        return lease;
    }

    public ComputerUseObservationLease AddCapture(
        string sessionId,
        ComputerUseObservation observation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(observation);
        var now = _timeProvider.GetUtcNow();
        var lease = new ComputerUseObservationLease(
            observation.Id,
            sessionId,
            ComputerUseObservationKind.Capture,
            now,
            now + ComputerUseOptions.ObservationTtl,
            new HashSet<string>([observation.WindowId], StringComparer.Ordinal),
            observation with { Frame = null });
        _leases[lease.Id] = lease;
        Prune(now);
        return lease;
    }

    public bool TryConsume(
        string sessionId,
        string observationId,
        string windowId,
        bool allowListing,
        out ComputerUseObservationLease? lease,
        out string error)
    {
        lease = null;
        error = string.Empty;
        var now = _timeProvider.GetUtcNow();
        Prune(now);
        if (!_leases.TryGetValue(observationId, out var found)
            || !string.Equals(found.SessionId, sessionId, StringComparison.Ordinal))
        {
            error = "The observation is missing or belongs to another session. Capture/list again.";
            return false;
        }

        if (found.ExpiresAt <= now)
        {
            _leases.TryRemove(found.Id, out _);
            error = "The observation expired. Capture/list again before acting.";
            return false;
        }

        if (!found.WindowIds.Contains(windowId))
        {
            error = "The selected window is not part of this observation.";
            return false;
        }

        if (!allowListing && found.Kind != ComputerUseObservationKind.Capture)
        {
            error = "This action requires a fresh window capture, not a window listing.";
            return false;
        }

        if (!found.TryConsume())
        {
            error = "The observation was already consumed. Capture/list again before another action.";
            return false;
        }

        lease = found;
        return true;
    }

    public void ClearSession(string sessionId)
    {
        foreach (var pair in _leases.Where(pair =>
                     string.Equals(pair.Value.SessionId, sessionId, StringComparison.Ordinal)))
        {
            _leases.TryRemove(pair.Key, out _);
        }
    }

    public void Clear() => _leases.Clear();

    private void Prune(DateTimeOffset now)
    {
        foreach (var pair in _leases.Where(pair => pair.Value.ExpiresAt <= now || pair.Value.IsConsumed))
        {
            _leases.TryRemove(pair.Key, out _);
        }
    }

    private static string NewId() => Convert.ToHexString(Guid.NewGuid().ToByteArray()).ToLowerInvariant();
}
