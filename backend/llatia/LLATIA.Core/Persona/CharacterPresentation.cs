using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace LLATIA.Core.Persona;

public enum CharacterPresentationLayer
{
    Activity,
    Affect,
    Gesture,
}

public enum CharacterPresentationCue
{
    Idle,
    Listening,
    Thinking,
    Working,
    Waiting,
    Responding,
    Success,
    Concerned,
    Greeting,
}

public enum CharacterPresentationChangeReason
{
    Presented,
    Updated,
    Ended,
    Cleared,
    Expired,
}

public static class CharacterPresentationPriorities
{
    public const int Idle = 0;
    public const int Greeting = 20;
    public const int Success = 30;
    public const int Responding = 40;
    public const int Listening = 45;
    public const int Thinking = 50;
    public const int Working = 60;
    public const int Concerned = 70;
    public const int Waiting = 80;

    public static int For(CharacterPresentationCue cue) => cue switch
    {
        CharacterPresentationCue.Waiting => Waiting,
        CharacterPresentationCue.Concerned => Concerned,
        CharacterPresentationCue.Working => Working,
        CharacterPresentationCue.Thinking => Thinking,
        CharacterPresentationCue.Listening => Listening,
        CharacterPresentationCue.Responding => Responding,
        CharacterPresentationCue.Success => Success,
        CharacterPresentationCue.Greeting => Greeting,
        _ => Idle,
    };
}

public sealed record CharacterPresentationRequest
{
    public required CharacterPresentationLayer Layer { get; init; }

    public required CharacterPresentationCue Cue { get; init; }

    public required string CorrelationId { get; init; }

    public string? SessionId { get; init; }

    public int Priority { get; init; }

    public double Intensity { get; init; } = 1d;

    public TimeSpan? Duration { get; init; }

    public string? Source { get; init; }
}

public sealed record CharacterPresentationSnapshot
{
    public required CharacterPresentationLayer Layer { get; init; }

    public required CharacterPresentationCue Cue { get; init; }

    public string? SessionId { get; init; }

    public string? CorrelationId { get; init; }

    public int Priority { get; init; }

    public double Intensity { get; init; }

    public DateTimeOffset OccurredAt { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }

    public string? Source { get; init; }

    public bool IsFallback { get; init; }

    internal static CharacterPresentationSnapshot Fallback(
        string? sessionId,
        CharacterPresentationLayer layer) => new()
    {
        SessionId = sessionId,
        Layer = layer,
        Cue = CharacterPresentationCue.Idle,
        Priority = CharacterPresentationPriorities.Idle,
        Intensity = 0d,
        OccurredAt = DateTimeOffset.UnixEpoch,
        IsFallback = true,
    };
}

public sealed class CharacterPresentationChangedEventArgs : EventArgs
{
    public CharacterPresentationChangedEventArgs(
        CharacterPresentationSnapshot previous,
        CharacterPresentationSnapshot current,
        CharacterPresentationChangeReason reason)
    {
        Previous = previous;
        Current = current;
        Reason = reason;
    }

    public CharacterPresentationSnapshot Previous { get; }

    public CharacterPresentationSnapshot Current { get; }

    public CharacterPresentationChangeReason Reason { get; }

    public string? SessionId => Current.SessionId;

    public CharacterPresentationLayer Layer => Current.Layer;
}

public interface ICharacterPresentationLease : IDisposable
{
    string? SessionId { get; }

    CharacterPresentationLayer Layer { get; }

    string CorrelationId { get; }

    bool IsEnded { get; }

    void End();
}

public interface ICharacterPresentationService : IDisposable
{
    event EventHandler<CharacterPresentationChangedEventArgs>? PresentationChanged;

    ICharacterPresentationLease Present(CharacterPresentationRequest request);

    CharacterPresentationSnapshot GetCurrent(
        string? sessionId,
        CharacterPresentationLayer layer);

    bool End(
        string? sessionId,
        CharacterPresentationLayer layer,
        string correlationId);

    int Clear(
        string? sessionId,
        CharacterPresentationLayer? layer = null);

    int ClearAll();
}

public sealed class CharacterPresentationService : ICharacterPresentationService
{
    private static readonly TimeSpan Infinite = Timeout.InfiniteTimeSpan;

    private readonly object _sync = new();
    private readonly TimeProvider _timeProvider;
    private readonly ITimer _expiryTimer;
    private readonly Dictionary<ScopeKey, Dictionary<string, Entry>> _entries = new();
    private readonly Dictionary<ScopeKey, CharacterPresentationSnapshot> _effective = new();
    private long _revision;
    private bool _disposed;

    public CharacterPresentationService()
        : this(TimeProvider.System)
    {
    }

    public CharacterPresentationService(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _expiryTimer = _timeProvider.CreateTimer(OnExpiryTimer, null, Infinite, Infinite);
    }

    public event EventHandler<CharacterPresentationChangedEventArgs>? PresentationChanged;

    public ICharacterPresentationLease Present(CharacterPresentationRequest request)
    {
        Validate(request);
        var scope = ScopeKey.Create(request.SessionId, request.Layer);
        var correlationId = request.CorrelationId.Trim();
        List<CharacterPresentationChangedEventArgs> changes = [];
        long revision;

        lock (_sync)
        {
            ThrowIfDisposed();
            var now = _timeProvider.GetUtcNow();
            CollectExpiredLocked(now, changes);

            if (!_entries.TryGetValue(scope, out var byCorrelation))
            {
                byCorrelation = new Dictionary<string, Entry>(StringComparer.Ordinal);
                _entries.Add(scope, byCorrelation);
            }

            var update = byCorrelation.ContainsKey(correlationId);
            revision = ++_revision;
            byCorrelation[correlationId] = new Entry(
                correlationId,
                request.Cue,
                request.Priority,
                request.Intensity,
                now,
                request.Duration is { } duration ? now.Add(duration) : null,
                NormalizeOptional(request.Source),
                revision);
            CollectEffectiveChangeLocked(
                scope,
                now,
                update
                    ? CharacterPresentationChangeReason.Updated
                    : CharacterPresentationChangeReason.Presented,
                changes);
            ScheduleNextExpiryLocked(now);
        }

        Publish(changes);
        return new Lease(this, scope, correlationId, revision);
    }

    public CharacterPresentationSnapshot GetCurrent(
        string? sessionId,
        CharacterPresentationLayer layer)
    {
        ValidateLayer(layer);
        var scope = ScopeKey.Create(sessionId, layer);
        List<CharacterPresentationChangedEventArgs> changes = [];
        CharacterPresentationSnapshot current;

        lock (_sync)
        {
            ThrowIfDisposed();
            var now = _timeProvider.GetUtcNow();
            CollectExpiredLocked(now, changes);
            current = SelectEffectiveLocked(scope, now);
            CacheEffectiveLocked(scope, current);
            ScheduleNextExpiryLocked(now);
        }

        Publish(changes);
        return current;
    }

    public bool End(
        string? sessionId,
        CharacterPresentationLayer layer,
        string correlationId)
    {
        ValidateLayer(layer);
        ArgumentException.ThrowIfNullOrWhiteSpace(correlationId);
        return EndCore(
            ScopeKey.Create(sessionId, layer),
            correlationId.Trim(),
            expectedRevision: null);
    }

    public int Clear(
        string? sessionId,
        CharacterPresentationLayer? layer = null)
    {
        if (layer is { } concreteLayer)
        {
            ValidateLayer(concreteLayer);
        }

        var normalizedSessionId = NormalizeSessionId(sessionId);
        List<CharacterPresentationChangedEventArgs> changes = [];
        var removed = 0;

        lock (_sync)
        {
            ThrowIfDisposed();
            var now = _timeProvider.GetUtcNow();
            CollectExpiredLocked(now, changes);
            var scopes = _entries.Keys
                .Where(scope => string.Equals(
                    scope.SessionId,
                    normalizedSessionId,
                    StringComparison.Ordinal))
                .Where(scope => layer is null || scope.Layer == layer)
                .ToArray();
            foreach (var scope in scopes)
            {
                removed += _entries[scope].Count;
                _entries.Remove(scope);
                CollectEffectiveChangeLocked(
                    scope,
                    now,
                    CharacterPresentationChangeReason.Cleared,
                    changes);
            }

            ScheduleNextExpiryLocked(now);
        }

        Publish(changes);
        return removed;
    }

    public int ClearAll()
    {
        List<CharacterPresentationChangedEventArgs> changes = [];
        var removed = 0;

        lock (_sync)
        {
            ThrowIfDisposed();
            var now = _timeProvider.GetUtcNow();
            CollectExpiredLocked(now, changes);
            var scopes = _entries.Keys.ToArray();
            foreach (var scope in scopes)
            {
                removed += _entries[scope].Count;
                _entries.Remove(scope);
                CollectEffectiveChangeLocked(
                    scope,
                    now,
                    CharacterPresentationChangeReason.Cleared,
                    changes);
            }

            ScheduleNextExpiryLocked(now);
        }

        Publish(changes);
        return removed;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _entries.Clear();
            _effective.Clear();
            _expiryTimer.Change(Infinite, Infinite);
        }

        _expiryTimer.Dispose();
    }

    private bool EndCore(
        ScopeKey scope,
        string correlationId,
        long? expectedRevision)
    {
        List<CharacterPresentationChangedEventArgs> changes = [];
        var removed = false;

        lock (_sync)
        {
            if (_disposed)
            {
                return false;
            }

            var now = _timeProvider.GetUtcNow();
            CollectExpiredLocked(now, changes);
            if (_entries.TryGetValue(scope, out var byCorrelation)
                && byCorrelation.TryGetValue(correlationId, out var entry)
                && (expectedRevision is null || entry.Revision == expectedRevision))
            {
                removed = byCorrelation.Remove(correlationId);
                if (byCorrelation.Count == 0)
                {
                    _entries.Remove(scope);
                }

                CollectEffectiveChangeLocked(
                    scope,
                    now,
                    CharacterPresentationChangeReason.Ended,
                    changes);
            }

            ScheduleNextExpiryLocked(now);
        }

        Publish(changes);
        return removed;
    }

    private void OnExpiryTimer(object? state)
    {
        List<CharacterPresentationChangedEventArgs> changes = [];
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            var now = _timeProvider.GetUtcNow();
            CollectExpiredLocked(now, changes);
            ScheduleNextExpiryLocked(now);
        }

        Publish(changes);
    }

    private void CollectExpiredLocked(
        DateTimeOffset now,
        ICollection<CharacterPresentationChangedEventArgs> changes)
    {
        foreach (var scope in _entries.Keys.ToArray())
        {
            var byCorrelation = _entries[scope];
            var expired = byCorrelation.Values
                .Where(entry => entry.ExpiresAt is { } expiresAt && expiresAt <= now)
                .Select(entry => entry.CorrelationId)
                .ToArray();
            if (expired.Length == 0)
            {
                continue;
            }

            foreach (var correlationId in expired)
            {
                byCorrelation.Remove(correlationId);
            }

            if (byCorrelation.Count == 0)
            {
                _entries.Remove(scope);
            }

            CollectEffectiveChangeLocked(
                scope,
                now,
                CharacterPresentationChangeReason.Expired,
                changes);
        }
    }

    private void CollectEffectiveChangeLocked(
        ScopeKey scope,
        DateTimeOffset now,
        CharacterPresentationChangeReason reason,
        ICollection<CharacterPresentationChangedEventArgs> changes)
    {
        var previous = _effective.TryGetValue(scope, out var cached)
            ? cached
            : CharacterPresentationSnapshot.Fallback(scope.SessionId, scope.Layer);
        var current = SelectEffectiveLocked(scope, now);
        CacheEffectiveLocked(scope, current);
        if (!HasSameEffectivePresentation(previous, current))
        {
            changes.Add(new CharacterPresentationChangedEventArgs(previous, current, reason));
        }
    }

    private static bool HasSameEffectivePresentation(
        CharacterPresentationSnapshot left,
        CharacterPresentationSnapshot right) =>
        left.Layer == right.Layer
        && string.Equals(left.SessionId, right.SessionId, StringComparison.Ordinal)
        && left.Cue == right.Cue
        && string.Equals(left.CorrelationId, right.CorrelationId, StringComparison.Ordinal)
        && left.Priority == right.Priority
        && left.Intensity.Equals(right.Intensity)
        && string.Equals(left.Source, right.Source, StringComparison.Ordinal)
        && left.IsFallback == right.IsFallback;

    private CharacterPresentationSnapshot SelectEffectiveLocked(
        ScopeKey scope,
        DateTimeOffset now)
    {
        if (!_entries.TryGetValue(scope, out var byCorrelation))
        {
            return CharacterPresentationSnapshot.Fallback(scope.SessionId, scope.Layer);
        }

        var winner = byCorrelation.Values
            .Where(entry => entry.ExpiresAt is null || entry.ExpiresAt > now)
            .OrderByDescending(entry => entry.Priority)
            .ThenByDescending(entry => entry.OccurredAt)
            .ThenByDescending(entry => entry.Revision)
            .FirstOrDefault();
        return winner is null
            ? CharacterPresentationSnapshot.Fallback(scope.SessionId, scope.Layer)
            : winner.ToSnapshot(scope);
    }

    private void CacheEffectiveLocked(
        ScopeKey scope,
        CharacterPresentationSnapshot snapshot)
    {
        if (snapshot.IsFallback && !_entries.ContainsKey(scope))
        {
            _effective.Remove(scope);
            return;
        }

        _effective[scope] = snapshot;
    }

    private void ScheduleNextExpiryLocked(DateTimeOffset now)
    {
        DateTimeOffset? next = null;
        foreach (var entry in _entries.Values.SelectMany(static entries => entries.Values))
        {
            if (entry.ExpiresAt is not { } expiresAt)
            {
                continue;
            }

            if (next is null || expiresAt < next)
            {
                next = expiresAt;
            }
        }

        if (next is null)
        {
            _expiryTimer.Change(Infinite, Infinite);
            return;
        }

        var due = next.Value - now;
        _expiryTimer.Change(due > TimeSpan.Zero ? due : TimeSpan.Zero, Infinite);
    }

    private void Publish(IReadOnlyCollection<CharacterPresentationChangedEventArgs> changes)
    {
        if (changes.Count == 0)
        {
            return;
        }

        var handlers = PresentationChanged?.GetInvocationList();
        if (handlers is null)
        {
            return;
        }

        foreach (var change in changes)
        {
            foreach (var handler in handlers)
            {
                try
                {
                    ((EventHandler<CharacterPresentationChangedEventArgs>)handler)(this, change);
                }
                catch
                {
                }
            }
        }
    }

    private static void Validate(CharacterPresentationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateLayer(request.Layer);
        if (!Enum.IsDefined(request.Cue))
        {
            throw new ArgumentOutOfRangeException(nameof(request), request.Cue, "Unknown presentation cue.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(request.CorrelationId);
        if (!double.IsFinite(request.Intensity)
            || request.Intensity < 0d
            || request.Intensity > 1d)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                request.Intensity,
                "Presentation intensity must be finite and between 0 and 1.");
        }

        if (request.Duration is { } duration && duration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                duration,
                "Presentation duration must be positive.");
        }
    }

    private static void ValidateLayer(CharacterPresentationLayer layer)
    {
        if (!Enum.IsDefined(layer))
        {
            throw new ArgumentOutOfRangeException(nameof(layer), layer, "Unknown presentation layer.");
        }
    }

    private void ThrowIfDisposed()
        => ObjectDisposedException.ThrowIf(_disposed, this);

    private static string? NormalizeSessionId(string? sessionId)
        => string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim();

    private static string? NormalizeOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private readonly record struct ScopeKey(string? SessionId, CharacterPresentationLayer Layer)
    {
        public static ScopeKey Create(string? sessionId, CharacterPresentationLayer layer)
            => new(NormalizeSessionId(sessionId), layer);
    }

    private sealed record Entry(
        string CorrelationId,
        CharacterPresentationCue Cue,
        int Priority,
        double Intensity,
        DateTimeOffset OccurredAt,
        DateTimeOffset? ExpiresAt,
        string? Source,
        long Revision)
    {
        public CharacterPresentationSnapshot ToSnapshot(ScopeKey scope) => new()
        {
            SessionId = scope.SessionId,
            Layer = scope.Layer,
            Cue = Cue,
            CorrelationId = CorrelationId,
            Priority = Priority,
            Intensity = Intensity,
            OccurredAt = OccurredAt,
            ExpiresAt = ExpiresAt,
            Source = Source,
            IsFallback = false,
        };
    }

    private sealed class Lease : ICharacterPresentationLease
    {
        private CharacterPresentationService? _owner;
        private readonly ScopeKey _scope;
        private readonly long _revision;

        public Lease(
            CharacterPresentationService owner,
            ScopeKey scope,
            string correlationId,
            long revision)
        {
            _owner = owner;
            _scope = scope;
            CorrelationId = correlationId;
            _revision = revision;
        }

        public string? SessionId => _scope.SessionId;

        public CharacterPresentationLayer Layer => _scope.Layer;

        public string CorrelationId { get; }

        public bool IsEnded => Volatile.Read(ref _owner) is null;

        public void End()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.EndCore(_scope, CorrelationId, _revision);
        }

        public void Dispose() => End();
    }
}
