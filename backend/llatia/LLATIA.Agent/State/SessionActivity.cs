namespace LLATIA.Agent.State;

public enum SessionActivityProvenance
{
    Unknown,
    Compression,
    CompressionTimeout,
    CompressionCooldown,
}

public static class SessionActivityProvenanceWire
{
    public static string ToWireValue(this SessionActivityProvenance provenance)
        => provenance switch
        {
            SessionActivityProvenance.Compression => "agent.compression",
            SessionActivityProvenance.CompressionTimeout => "agent.compression_timeout",
            SessionActivityProvenance.CompressionCooldown => "agent.compression_cooldown",
            _ => "unknown",
        };

    public static SessionActivityProvenance Parse(string? value)
    {
        var normalized = value?.Trim() ?? string.Empty;
        return normalized.ToLowerInvariant() switch
        {
            "agent.compression" => SessionActivityProvenance.Compression,
            "agent.compression_timeout" => SessionActivityProvenance.CompressionTimeout,
            "agent.compression_cooldown" => SessionActivityProvenance.CompressionCooldown,
            "unknown" or "" => SessionActivityProvenance.Unknown,
            _ when Enum.TryParse<SessionActivityProvenance>(
                normalized,
                ignoreCase: true,
                out var legacy) && Enum.IsDefined(legacy) => legacy,
            _ => SessionActivityProvenance.Unknown,
        };
    }
}

public sealed record SessionActivitySnapshot(
    DateTimeOffset? LastActivityAt,
    string Description,
    SessionActivityProvenance Provenance)
{
    public const int MaximumDescriptionCharacters = 120;

    public double? SecondsSinceActivity(DateTimeOffset now)
        => LastActivityAt is { } last
            ? Math.Max(0, (now - last).TotalSeconds)
            : null;

    public static string BoundDescription(string? description)
    {
        var value = description?.Trim() ?? string.Empty;
        if (value.Length <= MaximumDescriptionCharacters)
        {
            return value;
        }

        return value[..(MaximumDescriptionCharacters - 1)] + "…";
    }
}

internal sealed class SessionActivityTracker(SessionDb database, string sessionId)
{
    private static readonly TimeSpan PersistInterval = TimeSpan.FromSeconds(60);
    private readonly object _gate = new();
    private SessionActivitySnapshot _snapshot = new(null, string.Empty, SessionActivityProvenance.Unknown);
    private DateTimeOffset? _lastPersistedAt;
    private string _sessionId = sessionId;

    public SessionActivitySnapshot Snapshot
    {
        get
        {
            lock (_gate)
            {
                return _snapshot;
            }
        }
    }

    public ValueTask TouchAsync(
        string description,
        SessionActivityProvenance provenance,
        CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var bounded = SessionActivitySnapshot.BoundDescription(description);
        var persist = false;
        lock (_gate)
        {
            _snapshot = new SessionActivitySnapshot(now, bounded, provenance);
            if (_lastPersistedAt is null || now - _lastPersistedAt >= PersistInterval)
            {
                _lastPersistedAt = now;
                persist = true;
            }
        }

        string currentSessionId;
        lock (_gate)
        {
            currentSessionId = _sessionId;
        }
        return persist
            ? PersistBestEffortAsync(currentSessionId, now, bounded, provenance, cancellationToken)
            : ValueTask.CompletedTask;
    }

    public void Rebind(string nextSessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nextSessionId);
        lock (_gate)
        {
            _sessionId = nextSessionId;
            _lastPersistedAt = null;
        }
    }

    public async ValueTask ClearLabelsAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _snapshot = _snapshot with
            {
                Description = string.Empty,
                Provenance = SessionActivityProvenance.Unknown,
            };
        }

        try
        {
            string currentSessionId;
            lock (_gate)
            {
                currentSessionId = _sessionId;
            }
            await database.ClearSessionActivityLabelsAsync(currentSessionId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
        }
    }

    private async ValueTask PersistBestEffortAsync(
        string currentSessionId,
        DateTimeOffset timestamp,
        string description,
        SessionActivityProvenance provenance,
        CancellationToken cancellationToken)
    {
        try
        {
            await database.TouchSessionActivityAsync(
                    currentSessionId,
                    timestamp,
                    description,
                    provenance,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
        }
    }
}
