using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Events;

namespace LLATIA.Server;


public enum LocalApiEndpointClass { Models = 0, Chat = 1, Agentic = 2, Embeddings = 3 }

public enum LocalApiRateLimitReason
{
    Allowed = 0, Queued = 1, RejectTooManyRequests = 2, RejectQueueFull = 3,
    RejectBodyTooLarge = 4, RejectTimeout = 5, RejectUnauthorized = 6, RejectPolicy = 7,
}

public sealed record LocalApiClientIdentity(string ClientKey, string DisplayKey)
{
    public static LocalApiClientIdentity From(string? authorizationHeader, string? remoteAddress)
    {
        var bearer = authorizationHeader is { Length: > 7 } h && h.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? h[7..].Trim() : null;
        if (!string.IsNullOrEmpty(bearer))
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(bearer!)))[..12].ToLowerInvariant();
            return new LocalApiClientIdentity($"key:{hash}", $"key:{hash[..6]}…");
        }
        var addr = string.IsNullOrWhiteSpace(remoteAddress) ? "loopback" : remoteAddress!;
        return new LocalApiClientIdentity($"addr:{addr}", $"addr:{addr}");
    }
}

public sealed record LocalApiLimitPolicy
{
    public int MaxGlobalConcurrent { get; init; } = 4;
    public int MaxPerClientConcurrent { get; init; } = 2;
    public int MaxChatConcurrent { get; init; } = 2;
    public int MaxAgenticConcurrent { get; init; } = 1;
    public int MaxEmbeddingsConcurrent { get; init; } = 2;
    public int MaxQueueDepth { get; init; } = 8;
    public double QueueWaitTimeoutSeconds { get; init; } = 10;
    public int RequestsPerMinute { get; init; } = 60;
    public int AgenticRequestsPerMinute { get; init; } = 10;
    public int TokensPerMinute { get; init; }
    public long MaxBodyBytes { get; init; } = 2 * 1024 * 1024;
    public double RequestTimeoutSeconds { get; init; } = 120;
    public double StreamingTimeoutSeconds { get; init; } = 600;
}

public sealed record LocalApiRequestLimit(string Dimension, int Limit, int Current);

public sealed record LocalApiRateLimitDecision(
    bool Allowed, LocalApiRateLimitReason Reason, string Message, int? RetryAfterSeconds = null);

public sealed record LocalApiUsageWindow(int RequestsInWindow, long TokensInWindow);

public sealed record LocalApiLimiterStats(
    int ActiveGlobal,
    IReadOnlyDictionary<LocalApiEndpointClass, int> ActiveByClass,
    int Queued,
    long AcceptedTotal,
    long RejectedTotal,
    long TimeoutTotal,
    int RateLimitedClientsInWindow,
    IReadOnlyList<string> RecentDecisions);

public sealed class LocalApiRequestPermit : IDisposable
{
    private LocalApiRateLimiter? _owner;
    internal LocalApiRequestPermit(LocalApiRateLimiter owner, string clientKey, LocalApiEndpointClass cls)
    { _owner = owner; ClientKey = clientKey; Class = cls; }

    internal string ClientKey { get; }
    internal LocalApiEndpointClass Class { get; }

    public void ReportTokens(int tokens) => _owner?.ReportTokens(ClientKey, tokens);

    public void Dispose()
    {
        var owner = Interlocked.Exchange(ref _owner, null);
        owner?.Release(this);
    }
}

public interface ILocalApiRateLimiter
{
    LocalApiLimitPolicy Policy { get; }

    LocalApiRateLimitDecision CheckBodySize(long? contentLength);

    Task<(LocalApiRateLimitDecision Decision, LocalApiRequestPermit? Permit)> TryAcquireAsync(
        LocalApiClientIdentity identity, LocalApiEndpointClass endpointClass, CancellationToken ct);

    LocalApiLimiterStats Stats();
    void ResetCounters();
    event Action? Changed;
}

public sealed class LocalApiRateLimiter : ILocalApiRateLimiter
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _global;
    private readonly Dictionary<string, int> _activePerClient = new(StringComparer.Ordinal);
    private readonly Dictionary<LocalApiEndpointClass, int> _activePerClass = new();
    private readonly Dictionary<string, Queue<DateTimeOffset>> _requestWindows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<(DateTimeOffset At, int Tokens)>> _tokenWindows = new(StringComparer.Ordinal);
    private readonly HashSet<string> _limitedClients = new(StringComparer.Ordinal);
    private readonly List<string> _recent = new();
    private readonly IDomainEventBus? _bus;
    private int _queued;
    private long _accepted, _rejected, _timeouts;

    public LocalApiRateLimiter(LocalApiLimitPolicy? policy = null, IDomainEventBus? bus = null)
    {
        Policy = policy ?? new LocalApiLimitPolicy();
        _bus = bus;
        _global = new SemaphoreSlim(Math.Max(1, Policy.MaxGlobalConcurrent), Math.Max(1, Policy.MaxGlobalConcurrent));
    }

    public LocalApiLimitPolicy Policy { get; }

    public event Action? Changed;

    public LocalApiRateLimitDecision CheckBodySize(long? contentLength)
    {
        if (contentLength is { } len && len > Policy.MaxBodyBytes)
        {
            Count(ref _rejected);
            Record($"body too large ({len:N0} B)", null);
            return new LocalApiRateLimitDecision(false, LocalApiRateLimitReason.RejectBodyTooLarge,
                "Request body exceeds the configured limit.");
        }
        return new LocalApiRateLimitDecision(true, LocalApiRateLimitReason.Allowed, "OK");
    }

    public async Task<(LocalApiRateLimitDecision, LocalApiRequestPermit?)> TryAcquireAsync(
        LocalApiClientIdentity identity, LocalApiEndpointClass endpointClass, CancellationToken ct)
    {
        try
        {
            var rpm = endpointClass == LocalApiEndpointClass.Agentic ? Policy.AgenticRequestsPerMinute : Policy.RequestsPerMinute;
            if (rpm > 0)
            {
                lock (_gate)
                {
                    var window = WindowFor(_requestWindows, identity.ClientKey);
                    Prune(window);
                    if (window.Count >= rpm)
                    {
                        _limitedClients.Add(identity.ClientKey);
                        Count(ref _rejected);
                        Record($"{identity.DisplayKey} {endpointClass}: rate limited ({rpm}/min)", LocalApiRateLimitReason.RejectTooManyRequests);
                        Publish(new LocalApiRequestRateLimited(endpointClass.ToString(), identity.DisplayKey));
                        return (new LocalApiRateLimitDecision(false, LocalApiRateLimitReason.RejectTooManyRequests,
                            "Too many requests — slow down.", RetryAfterSeconds: 15), null);
                    }
                    window.Enqueue(DateTimeOffset.UtcNow);
                }
            }

            if (Policy.TokensPerMinute > 0)
            {
                lock (_gate)
                {
                    var tokens = WindowFor(_tokenWindows, identity.ClientKey);
                    while (tokens.Count > 0 && tokens.Peek().At < DateTimeOffset.UtcNow.AddMinutes(-1)) tokens.Dequeue();
                    if (tokens.Sum(t => (long)t.Tokens) >= Policy.TokensPerMinute)
                    {
                        _limitedClients.Add(identity.ClientKey);
                        Count(ref _rejected);
                        Record($"{identity.DisplayKey}: token window exhausted", LocalApiRateLimitReason.RejectTooManyRequests);
                        return (new LocalApiRateLimitDecision(false, LocalApiRateLimitReason.RejectTooManyRequests,
                            "Token budget for this minute is exhausted.", RetryAfterSeconds: 30), null);
                    }
                }
            }

            var entered = _global.Wait(0, CancellationToken.None);
            if (!entered)
            {
                lock (_gate)
                {
                    if (_queued >= Policy.MaxQueueDepth)
                    {
                        Count(ref _rejected);
                        Record($"{identity.DisplayKey} {endpointClass}: queue full", LocalApiRateLimitReason.RejectQueueFull);
                        Publish(new LocalApiRequestRateLimited(endpointClass.ToString(), identity.DisplayKey));
                        return (new LocalApiRateLimitDecision(false, LocalApiRateLimitReason.RejectQueueFull,
                            "The server is busy and its queue is full.", RetryAfterSeconds: 10), null);
                    }
                    _queued++;
                }
                Publish(new LocalApiRequestQueued(endpointClass.ToString()));
                NotifyChanged();
                try
                {
                    entered = await _global.WaitAsync(TimeSpan.FromSeconds(Policy.QueueWaitTimeoutSeconds), ct).ConfigureAwait(false);
                }
                finally { lock (_gate) _queued = Math.Max(0, _queued - 1); }
                if (!entered)
                {
                    Count(ref _timeouts);
                    Record($"{identity.DisplayKey} {endpointClass}: queue wait timeout", LocalApiRateLimitReason.RejectTimeout);
                    Publish(new LocalApiRequestTimedOut(endpointClass.ToString()));
                    return (new LocalApiRateLimitDecision(false, LocalApiRateLimitReason.RejectTimeout,
                        "Timed out waiting for a free slot.", RetryAfterSeconds: 10), null);
                }
            }

            lock (_gate)
            {
                var perClient = _activePerClient.TryGetValue(identity.ClientKey, out var c) ? c : 0;
                var perClass = _activePerClass.TryGetValue(endpointClass, out var e) ? e : 0;
                var classMax = endpointClass switch
                {
                    LocalApiEndpointClass.Chat => Policy.MaxChatConcurrent,
                    LocalApiEndpointClass.Agentic => Policy.MaxAgenticConcurrent,
                    LocalApiEndpointClass.Embeddings => Policy.MaxEmbeddingsConcurrent,
                    _ => int.MaxValue,
                };
                if (perClient >= Policy.MaxPerClientConcurrent || perClass >= classMax)
                {
                    _global.Release();
                    _limitedClients.Add(identity.ClientKey);
                    Count(ref _rejected);
                    Record($"{identity.DisplayKey} {endpointClass}: concurrency limit", LocalApiRateLimitReason.RejectTooManyRequests);
                    Publish(new LocalApiRequestRateLimited(endpointClass.ToString(), identity.DisplayKey));
                    return (new LocalApiRateLimitDecision(false, LocalApiRateLimitReason.RejectTooManyRequests,
                        "Too many concurrent requests.", RetryAfterSeconds: 5), null);
                }
                _activePerClient[identity.ClientKey] = perClient + 1;
                _activePerClass[endpointClass] = perClass + 1;
                _accepted++;
            }
            Record($"{identity.DisplayKey} {endpointClass}: accepted", LocalApiRateLimitReason.Allowed);
            Publish(new LocalApiRequestAccepted(endpointClass.ToString()));
            NotifyChanged();
            return (new LocalApiRateLimitDecision(true, LocalApiRateLimitReason.Allowed, "OK"),
                    new LocalApiRequestPermit(this, identity.ClientKey, endpointClass));
        }
        catch (OperationCanceledException)
        {
            return (new LocalApiRateLimitDecision(false, LocalApiRateLimitReason.RejectTimeout, "Client disconnected."), null);
        }
        catch
        {
            return (new LocalApiRateLimitDecision(true, LocalApiRateLimitReason.Allowed,
                "Limiter unavailable — request allowed (graceful degradation)."), null);
        }
    }

    internal void Release(LocalApiRequestPermit permit)
    {
        lock (_gate)
        {
            if (_activePerClient.TryGetValue(permit.ClientKey, out var c)) _activePerClient[permit.ClientKey] = Math.Max(0, c - 1);
            if (_activePerClass.TryGetValue(permit.Class, out var e)) _activePerClass[permit.Class] = Math.Max(0, e - 1);
        }
        _global.Release();
        Publish(new LocalApiRequestCompleted(permit.Class.ToString()));
        NotifyChanged();
    }

    internal void ReportTokens(string clientKey, int tokens)
    {
        if (tokens <= 0) return;
        lock (_gate)
        {
            var window = WindowFor(_tokenWindows, clientKey);
            window.Enqueue((DateTimeOffset.UtcNow, tokens));
            while (window.Count > 0 && window.Peek().At < DateTimeOffset.UtcNow.AddMinutes(-1)) window.Dequeue();
        }
    }

    public LocalApiLimiterStats Stats()
    {
        lock (_gate)
        {
            var active = Math.Max(1, Policy.MaxGlobalConcurrent) - _global.CurrentCount;
            return new LocalApiLimiterStats(
                active,
                new Dictionary<LocalApiEndpointClass, int>(_activePerClass),
                _queued, _accepted, _rejected, _timeouts,
                _limitedClients.Count,
                _recent.ToList());
        }
    }

    public void ResetCounters()
    {
        lock (_gate)
        {
            _accepted = 0; _rejected = 0; _timeouts = 0;
            _limitedClients.Clear();
            _recent.Clear();
        }
        NotifyChanged();
    }


    private static Queue<T> WindowFor<T>(Dictionary<string, Queue<T>> map, string key)
    {
        if (!map.TryGetValue(key, out var q)) map[key] = q = new Queue<T>();
        return q;
    }

    private static void Prune(Queue<DateTimeOffset> window)
    {
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-1);
        while (window.Count > 0 && window.Peek() < cutoff) window.Dequeue();
    }

    private void Count(ref long counter) { lock (_gate) counter++; }

    private void Record(string line, LocalApiRateLimitReason? reason)
    {
        lock (_gate)
        {
            _recent.Insert(0, $"{DateTimeOffset.Now:HH:mm:ss} {line}");
            if (_recent.Count > 20) _recent.RemoveAt(_recent.Count - 1);
        }
    }

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "LocalApi" }); } catch {                   }
    }

    private void NotifyChanged()
    {
        try { Changed?.Invoke(); } catch { }
    }
}


public sealed record LocalApiRequestAccepted(string Endpoint) : DomainEvent
{
    public override string EventName => "localapi.request.accepted";
    public override string Summary => $"Local API request accepted ({Endpoint})";
}

public sealed record LocalApiRequestQueued(string Endpoint) : DomainEvent
{
    public override string EventName => "localapi.request.queued";
    public override string Summary => $"Local API request queued ({Endpoint})";
}

public sealed record LocalApiRequestRateLimited(string Endpoint, string ClientDisplay) : DomainEvent
{
    public override string EventName => "localapi.request.ratelimited";
    public override string Summary => $"Local API request rate-limited ({Endpoint}, {ClientDisplay})";
}

public sealed record LocalApiRequestCompleted(string Endpoint) : DomainEvent
{
    public override string EventName => "localapi.request.completed";
    public override string Summary => $"Local API request completed ({Endpoint})";
}

public sealed record LocalApiRequestTimedOut(string Endpoint) : DomainEvent
{
    public override string EventName => "localapi.request.timeout";
    public override string Summary => $"Local API request timed out waiting for a slot ({Endpoint})";
}
