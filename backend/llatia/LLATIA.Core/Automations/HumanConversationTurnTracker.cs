namespace LLATIA.Core.Automations;

public readonly record struct HumanConversationSubmitTicket(long Id, string SessionId);

public enum HumanConversationTurnMatch
{
    Unmatched,
    Human,
    Duplicate,
}

public sealed class HumanConversationActivityEventArgs : EventArgs
{
    public HumanConversationActivityEventArgs(HumanConversationSubmitTicket ticket)
    {
        Ticket = ticket;
    }

    public HumanConversationSubmitTicket Ticket { get; }

    public string SessionId => Ticket.SessionId;
}

public sealed class HumanConversationTurnTracker
{
    private static readonly TimeSpan DefaultPendingLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan DefaultActiveLifetime = TimeSpan.FromDays(1);

    private readonly object _sync = new();
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _pendingLifetime;
    private readonly TimeSpan _activeLifetime;
    private readonly Dictionary<string, SessionState> _sessions =
        new(StringComparer.Ordinal);
    private long _nextTicketId;
    private long _nextAnonymousTurnId;

    public HumanConversationTurnTracker()
        : this(TimeProvider.System)
    {
    }

    public HumanConversationTurnTracker(
        TimeProvider timeProvider,
        TimeSpan? pendingLifetime = null,
        TimeSpan? activeLifetime = null)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _pendingLifetime = pendingLifetime ?? DefaultPendingLifetime;
        _activeLifetime = activeLifetime ?? DefaultActiveLifetime;
        if (_pendingLifetime <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(pendingLifetime));
        if (_activeLifetime <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(activeLifetime));
    }

    public event EventHandler<HumanConversationActivityEventArgs>? HumanActivityRecorded;

    public bool IsBusy
    {
        get
        {
            lock (_sync)
            {
                PurgeExpiredLocked(_timeProvider.GetUtcNow());
                return _sessions.Values.Any(state =>
                    state.PendingSubmits.Count > 0 || state.ActiveTurns.Count > 0);
            }
        }
    }

    public HumanConversationSubmitTicket MarkHumanSubmit(string sessionId)
    {
        sessionId = NormalizeSessionId(sessionId);
        HumanConversationSubmitTicket ticket;
        lock (_sync)
        {
            var now = _timeProvider.GetUtcNow();
            PurgeExpiredLocked(now);
            var state = GetOrCreateSessionLocked(sessionId);
            ticket = new HumanConversationSubmitTicket(++_nextTicketId, sessionId);
            var active = state.ActiveTurns.LastOrDefault();
            if (active is null)
            {
                state.PendingSubmits.Add(new PendingSubmit(ticket.Id, now.Add(_pendingLifetime)));
            }
            else if (!active.IsHuman)
            {
                active.PromotionTicketIds.Add(ticket.Id);
            }
        }

        PublishHumanActivity(ticket);
        return ticket;
    }

    public void Cancel(HumanConversationSubmitTicket ticket)
    {
        if (ticket.Id <= 0 || string.IsNullOrWhiteSpace(ticket.SessionId))
            return;

        lock (_sync)
        {
            var now = _timeProvider.GetUtcNow();
            PurgeExpiredLocked(now);
            if (!_sessions.TryGetValue(ticket.SessionId, out var state))
                return;

            state.PendingSubmits.RemoveAll(pending => pending.TicketId == ticket.Id);
            foreach (var active in state.ActiveTurns)
                active.PromotionTicketIds.Remove(ticket.Id);
            RemoveSessionIfEmptyLocked(ticket.SessionId, state);
        }
    }

    public HumanConversationTurnMatch MatchStart(string? sessionId, string? turnId = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return HumanConversationTurnMatch.Unmatched;

        var normalizedSessionId = sessionId.Trim();
        lock (_sync)
        {
            var now = _timeProvider.GetUtcNow();
            PurgeExpiredLocked(now);
            var state = GetOrCreateSessionLocked(normalizedSessionId);
            var normalizedTurnId = NormalizeTurnId(turnId);
            if (normalizedTurnId is not null
                && state.ActiveTurns.Any(active =>
                    string.Equals(active.TurnId, normalizedTurnId, StringComparison.Ordinal)))
            {
                return HumanConversationTurnMatch.Duplicate;
            }

            var pending = state.PendingSubmits.FirstOrDefault();
            var isHuman = pending is not null;
            if (pending is not null)
                state.PendingSubmits.RemoveAt(0);
            state.ActiveTurns.Add(new ActiveTurn(
                normalizedTurnId ?? $"anonymous:{++_nextAnonymousTurnId}",
                isHuman,
                now.Add(_activeLifetime)));
            return isHuman
                ? HumanConversationTurnMatch.Human
                : HumanConversationTurnMatch.Unmatched;
        }
    }

    public HumanConversationTurnMatch MatchComplete(string? sessionId, string? turnId = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return HumanConversationTurnMatch.Unmatched;

        var normalizedSessionId = sessionId.Trim();
        lock (_sync)
        {
            var now = _timeProvider.GetUtcNow();
            PurgeExpiredLocked(now);
            if (!_sessions.TryGetValue(normalizedSessionId, out var state)
                || state.ActiveTurns.Count == 0)
            {
                return HumanConversationTurnMatch.Unmatched;
            }

            var normalizedTurnId = NormalizeTurnId(turnId);
            var index = normalizedTurnId is null
                ? state.ActiveTurns.Count - 1
                : state.ActiveTurns.FindLastIndex(active =>
                    string.Equals(active.TurnId, normalizedTurnId, StringComparison.Ordinal));
            if (index < 0)
                return HumanConversationTurnMatch.Unmatched;

            var active = state.ActiveTurns[index];
            state.ActiveTurns.RemoveAt(index);
            RemoveSessionIfEmptyLocked(normalizedSessionId, state);
            return active.IsHuman
                ? HumanConversationTurnMatch.Human
                : HumanConversationTurnMatch.Unmatched;
        }
    }

    private SessionState GetOrCreateSessionLocked(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var state))
        {
            state = new SessionState();
            _sessions.Add(sessionId, state);
        }

        return state;
    }

    private void PurgeExpiredLocked(DateTimeOffset now)
    {
        foreach (var pair in _sessions.ToArray())
        {
            pair.Value.PendingSubmits.RemoveAll(pending => pending.ExpiresAt <= now);
            pair.Value.ActiveTurns.RemoveAll(active => active.ExpiresAt <= now);
            RemoveSessionIfEmptyLocked(pair.Key, pair.Value);
        }
    }

    private void RemoveSessionIfEmptyLocked(string sessionId, SessionState state)
    {
        if (state.PendingSubmits.Count == 0 && state.ActiveTurns.Count == 0)
            _sessions.Remove(sessionId);
    }

    private void PublishHumanActivity(HumanConversationSubmitTicket ticket)
    {
        var handlers = HumanActivityRecorded?.GetInvocationList();
        if (handlers is null)
            return;

        var args = new HumanConversationActivityEventArgs(ticket);
        foreach (var handler in handlers)
        {
            try
            {
                ((EventHandler<HumanConversationActivityEventArgs>)handler)(this, args);
            }
            catch
            {
            }
        }
    }

    private static string NormalizeSessionId(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return sessionId.Trim();
    }

    private static string? NormalizeTurnId(string? turnId)
        => string.IsNullOrWhiteSpace(turnId) ? null : turnId.Trim();

    private sealed class SessionState
    {
        public List<PendingSubmit> PendingSubmits { get; } = [];
        public List<ActiveTurn> ActiveTurns { get; } = [];
    }

    private sealed record PendingSubmit(long TicketId, DateTimeOffset ExpiresAt);

    private sealed class ActiveTurn
    {
        public ActiveTurn(string turnId, bool baseHuman, DateTimeOffset expiresAt)
        {
            TurnId = turnId;
            BaseHuman = baseHuman;
            ExpiresAt = expiresAt;
        }

        public string TurnId { get; }
        public bool BaseHuman { get; }
        public DateTimeOffset ExpiresAt { get; }
        public HashSet<long> PromotionTicketIds { get; } = [];
        public bool IsHuman => BaseHuman || PromotionTicketIds.Count > 0;
    }
}
