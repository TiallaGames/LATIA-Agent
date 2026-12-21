
namespace LLATIA.Agent.Credentials;

public enum CredentialPoolStrategy
{
    FillFirst,
    RoundRobin,
    Random,
    LeastUsed,
}

public enum CredentialPoolEntryStatus
{
    Ok,
    Exhausted,
    Dead,
}

public enum CredentialAuthType
{
    ApiKey,
    OAuth,
}

public enum CredentialFailureKind
{
    Unauthorized,
    RateLimited,
    BillingOrQuota,
    Transient,
    TerminalAuthentication,
}

public readonly record struct CredentialFailure(
    CredentialFailureKind Kind,
    int? StatusCode = null,
    DateTimeOffset? RetryAt = null);

public interface ICredentialFailureClassifier
{
    CredentialFailure Classify(
        int? statusCode,
        string? reason = null,
        DateTimeOffset? retryAt = null);
}

public sealed class ProviderCredentialFailureClassifier : ICredentialFailureClassifier
{
    private static readonly HashSet<string> TerminalAuthenticationReasons = new(
        [
            "token_invalidated",
            "token_revoked",
            "invalid_token",
            "invalid_grant",
            "unauthorized_client",
            "refresh_token_reused",
        ],
        StringComparer.OrdinalIgnoreCase);

    public CredentialFailure Classify(
        int? statusCode,
        string? reason = null,
        DateTimeOffset? retryAt = null)
    {
        var kind = statusCode switch
        {
            401 when !string.IsNullOrWhiteSpace(reason)
                && TerminalAuthenticationReasons.Contains(reason.Trim())
                => CredentialFailureKind.TerminalAuthentication,
            401 => CredentialFailureKind.Unauthorized,
            429 => CredentialFailureKind.RateLimited,
            402 => CredentialFailureKind.BillingOrQuota,
            _ => CredentialFailureKind.Transient,
        };

        return new CredentialFailure(kind, statusCode, retryAt);
    }
}

public sealed class PooledCredential
{
    public PooledCredential(
        string id,
        string secret,
        string source,
        int priority = 0,
        string? label = null,
        CredentialAuthType authType = CredentialAuthType.ApiKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(secret);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);

        Id = id;
        Secret = secret;
        Source = source;
        Priority = priority;
        Label = label;
        AuthType = authType;
    }

    public string Id { get; }

    public string Secret { get; }

    public string Source { get; }

    public string? Label { get; }

    public CredentialAuthType AuthType { get; }

    public int Priority { get; internal set; }

    public long RequestCount { get; internal set; }

    public CredentialPoolEntryStatus Status { get; internal set; }

    public DateTimeOffset? LastStatusAt { get; internal set; }

    public int? LastErrorCode { get; internal set; }

    public DateTimeOffset? ExhaustedUntil { get; internal set; }

    public override string ToString()
        => $"PooledCredential(Id={Id}, Source={Source}, Status={Status}, Secret=[redacted])";
}

public sealed class CredentialPoolExhaustedException : Exception
{
    public CredentialPoolExhaustedException(
        string providerId,
        int totalCredentials,
        int exhaustedCredentials,
        int deadCredentials)
        : base($"No available credentials remain for provider '{providerId}'.")
    {
        ProviderId = providerId;
        TotalCredentials = totalCredentials;
        ExhaustedCredentials = exhaustedCredentials;
        DeadCredentials = deadCredentials;
    }

    public string ProviderId { get; }

    public int TotalCredentials { get; }

    public int ExhaustedCredentials { get; }

    public int DeadCredentials { get; }
}

public sealed class CredentialPool
{
    public static readonly TimeSpan UnauthorizedCooldown = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan DefaultCooldown = TimeSpan.FromHours(1);

    private readonly object _gate = new();
    private readonly List<PooledCredential> _entries;
    private readonly TimeProvider _timeProvider;
    private readonly Random _random;
    private string? _currentId;

    public CredentialPool(
        string providerId,
        IEnumerable<PooledCredential> entries,
        CredentialPoolStrategy strategy = CredentialPoolStrategy.FillFirst,
        TimeProvider? timeProvider = null,
        Random? random = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentNullException.ThrowIfNull(entries);

        ProviderId = providerId.Trim().ToLowerInvariant();
        Strategy = strategy;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _random = random ?? Random.Shared;
        _entries = entries.OrderBy(entry => entry.Priority).ToList();

        if (_entries.Select(entry => entry.Id).Distinct(StringComparer.Ordinal).Count() != _entries.Count)
        {
            throw new ArgumentException("Credential ids must be unique within a provider pool.", nameof(entries));
        }
    }

    public string ProviderId { get; }

    public CredentialPoolStrategy Strategy { get; }

    public IReadOnlyList<PooledCredential> Entries
    {
        get
        {
            lock (_gate)
            {
                return _entries.ToArray();
            }
        }
    }

    public PooledCredential? Current
    {
        get
        {
            lock (_gate)
            {
                return _entries.FirstOrDefault(entry => entry.Id == _currentId);
            }
        }
    }

    public bool HasCredentials => _entries.Count > 0;

    public bool HasAvailableCredentials
    {
        get
        {
            lock (_gate)
            {
                return GetAvailableEntries(clearExpired: false).Count > 0;
            }
        }
    }

    public PooledCredential Select()
    {
        lock (_gate)
        {
            return SelectUnlocked();
        }
    }

    public PooledCredential MarkFailureAndRotate(
        string credentialId,
        CredentialFailure failure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(credentialId);

        lock (_gate)
        {
            var entry = _entries.FirstOrDefault(candidate => candidate.Id == credentialId)
                ?? throw new ArgumentException(
                    $"Credential id is not part of provider pool '{ProviderId}'.",
                    nameof(credentialId));
            var now = _timeProvider.GetUtcNow();
            entry.Status = failure.Kind == CredentialFailureKind.TerminalAuthentication
                ? CredentialPoolEntryStatus.Dead
                : CredentialPoolEntryStatus.Exhausted;
            entry.LastStatusAt = now;
            entry.LastErrorCode = failure.StatusCode;
            entry.ExhaustedUntil = entry.Status == CredentialPoolEntryStatus.Dead
                ? null
                : failure.RetryAt ?? now + CooldownFor(failure.StatusCode);
            _currentId = null;
            return SelectUnlocked();
        }
    }

    public void MarkSuccess(string credentialId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(credentialId);

        lock (_gate)
        {
            var entry = _entries.FirstOrDefault(candidate => candidate.Id == credentialId)
                ?? throw new ArgumentException(
                    $"Credential id is not part of provider pool '{ProviderId}'.",
                    nameof(credentialId));
            if (entry.Status != CredentialPoolEntryStatus.Dead)
            {
                ResetRuntimeStatus(entry);
            }
        }
    }

    public override string ToString()
        => $"CredentialPool(Provider={ProviderId}, Strategy={Strategy}, Count={_entries.Count}, Secrets=[redacted])";

    internal static CredentialPoolStrategy ParseStrategy(string? value)
    {
        return value?.Trim().ToLowerInvariant() switch
        {
            "round_robin" => CredentialPoolStrategy.RoundRobin,
            "random" => CredentialPoolStrategy.Random,
            "least_used" => CredentialPoolStrategy.LeastUsed,
            _ => CredentialPoolStrategy.FillFirst,
        };
    }

    internal static TimeSpan CooldownFor(int? statusCode)
        => statusCode == 401 ? UnauthorizedCooldown : DefaultCooldown;

    private PooledCredential SelectUnlocked()
    {
        var available = GetAvailableEntries(clearExpired: true);
        if (available.Count == 0)
        {
            _currentId = null;
            throw CreateExhaustedException();
        }

        PooledCredential selected;
        switch (Strategy)
        {
            case CredentialPoolStrategy.Random:
                selected = available[_random.Next(available.Count)];
                break;
            case CredentialPoolStrategy.LeastUsed when available.Count > 1:
                selected = available.MinBy(entry => entry.RequestCount)!;
                selected.RequestCount++;
                break;
            case CredentialPoolStrategy.RoundRobin when available.Count > 1:
                selected = available[0];
                _entries.Remove(selected);
                _entries.Add(selected);
                for (var index = 0; index < _entries.Count; index++)
                {
                    _entries[index].Priority = index;
                }

                break;
            default:
                selected = available[0];
                break;
        }

        _currentId = selected.Id;
        return selected;
    }

    private List<PooledCredential> GetAvailableEntries(bool clearExpired)
    {
        var now = _timeProvider.GetUtcNow();
        var available = new List<PooledCredential>(_entries.Count);
        foreach (var entry in _entries)
        {
            if (!Providers.ProviderCredential.IsUsableForProvider(ProviderId, entry.Secret)
                || entry.Status == CredentialPoolEntryStatus.Dead)
            {
                continue;
            }

            if (entry.Status == CredentialPoolEntryStatus.Exhausted)
            {
                var exhaustedUntil = entry.ExhaustedUntil
                    ?? entry.LastStatusAt + CooldownFor(entry.LastErrorCode);
                if (exhaustedUntil is not null && now < exhaustedUntil)
                {
                    continue;
                }

                if (clearExpired)
                {
                    ResetRuntimeStatus(entry);
                }
            }

            available.Add(entry);
        }

        return available;
    }

    private CredentialPoolExhaustedException CreateExhaustedException()
    {
        return new CredentialPoolExhaustedException(
            ProviderId,
            _entries.Count,
            _entries.Count(entry => entry.Status == CredentialPoolEntryStatus.Exhausted),
            _entries.Count(entry => entry.Status == CredentialPoolEntryStatus.Dead));
    }

    private static void ResetRuntimeStatus(PooledCredential entry)
    {
        entry.Status = CredentialPoolEntryStatus.Ok;
        entry.LastStatusAt = null;
        entry.LastErrorCode = null;
        entry.ExhaustedUntil = null;
    }
}
