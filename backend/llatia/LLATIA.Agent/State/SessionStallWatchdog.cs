using System.Collections.Concurrent;

namespace LLATIA.Agent.State;

public sealed record SessionStallWarning(
    string SessionId,
    TimeSpan IdleFor,
    string LastActivityDescription);

public sealed class SessionStallWatchdog(TimeSpan? timeout = null)
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(300);
    private readonly ConcurrentDictionary<string, byte> _notified = new(StringComparer.Ordinal);
    private readonly TimeSpan _timeout = timeout ?? DefaultTimeout;

    public void Reset() => _notified.Clear();

    public SessionStallWarning? Evaluate(
        string sessionId,
        bool isRunning,
        bool hasPendingInbound,
        SessionActivitySnapshot? activity,
        DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (_timeout <= TimeSpan.Zero)
        {
            _notified.TryRemove(sessionId, out _);
            return null;
        }

        var idleSeconds = activity?.SecondsSinceActivity(now);
        var stale = isRunning
                    && hasPendingInbound
                    && idleSeconds is { } seconds
                    && seconds >= _timeout.TotalSeconds;
        if (!stale)
        {
            _notified.TryRemove(sessionId, out _);
            return null;
        }

        if (!_notified.TryAdd(sessionId, 0))
        {
            return null;
        }

        return new SessionStallWarning(
            sessionId,
            TimeSpan.FromSeconds(idleSeconds!.Value),
            activity!.Description);
    }
}
