
using System.Globalization;
using System.Text.Json.Nodes;
using LLATIA.Agent.Config;

namespace LLATIA.Agent.Credentials;

public sealed class CredentialPoolStore
{
    private readonly AgentConfigSnapshot _configuration;
    private readonly AuthJsonStore _authStore;

    public CredentialPoolStore(AgentConfigSnapshot configuration, AuthJsonStore authStore)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _authStore = authStore ?? throw new ArgumentNullException(nameof(authStore));
    }

    public async Task<CredentialPool> LoadAsync(
        string providerId,
        TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        var normalizedProvider = providerId.Trim().ToLowerInvariant();
        var root = await _authStore.ReadAsync(cancellationToken);
        var entries = new List<PooledCredential>();

        if (root["credential_pool"] is JsonObject pools
            && FindProperty(pools, normalizedProvider) is JsonArray array)
        {
            for (var index = 0; index < array.Count; index++)
            {
                if (array[index] is JsonObject item)
                {
                    var source = ReadString(item["source"])?.Trim() ?? "manual";
                    if (ProviderCredentialLifecycle.IsSourceSuppressed(
                            root,
                            normalizedProvider,
                            source))
                    {
                        continue;
                    }

                    entries.Add(ReadEntry(normalizedProvider, index, item));
                }
            }
        }

        var configuredStrategy = Convert.ToString(
            _configuration.Resolve($"credential_pool_strategies.{normalizedProvider}"),
            CultureInfo.InvariantCulture);
        return new CredentialPool(
            normalizedProvider,
            entries,
            CredentialPool.ParseStrategy(configuredStrategy),
            timeProvider);
    }

    public Task PersistRuntimeStateAsync(
        CredentialPool pool,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pool);

        return PersistCoreAsync(pool, cancellationToken);
    }

    private async Task PersistCoreAsync(
        CredentialPool pool,
        CancellationToken cancellationToken)
    {
        var runtimeEntries = pool.Entries.ToDictionary(entry => entry.Id, StringComparer.Ordinal);
        await _authStore.UpdateAsync(
            root =>
            {
                if (root["credential_pool"] is not JsonObject pools
                    || FindProperty(pools, pool.ProviderId) is not JsonArray array)
                {
                    return;
                }

                foreach (var node in array)
                {
                    if (node is not JsonObject storedEntry
                        || ReadString(storedEntry["id"]) is not { } id
                        || !runtimeEntries.TryGetValue(id, out var runtimeEntry))
                    {
                        continue;
                    }

                    storedEntry["priority"] = runtimeEntry.Priority;
                    storedEntry["request_count"] = runtimeEntry.RequestCount;
                    storedEntry["last_status"] = ToWireStatus(runtimeEntry.Status);
                    SetUnixTimestamp(storedEntry, "last_status_at", runtimeEntry.LastStatusAt);
                    SetNullable(storedEntry, "last_error_code", runtimeEntry.LastErrorCode);
                    SetUnixTimestamp(storedEntry, "last_error_reset_at", runtimeEntry.ExhaustedUntil);
                }
            },
            cancellationToken);
    }

    private PooledCredential ReadEntry(string providerId, int index, JsonObject item)
    {
        var source = ReadString(item["source"])?.Trim();
        if (string.IsNullOrWhiteSpace(source))
        {
            source = "manual";
        }

        var secret = ReadFirstString(item, "access_token", "api_key", "token") ?? string.Empty;
        if (source.StartsWith("env:", StringComparison.OrdinalIgnoreCase))
        {
            var environmentVariable = source[4..];
            if (_configuration.Environment.TryGetValue(environmentVariable, out var liveSecret))
            {
                secret = liveSecret;
            }
        }

        var id = ReadString(item["id"]);
        if (string.IsNullOrWhiteSpace(id))
        {
            id = $"{providerId}:{index}";
        }

        var authType = string.Equals(
            ReadString(item["auth_type"]),
            "oauth",
            StringComparison.OrdinalIgnoreCase)
            ? CredentialAuthType.OAuth
            : CredentialAuthType.ApiKey;
        var entry = new PooledCredential(
            id,
            secret,
            source,
            ReadInt32(item["priority"]) ?? index,
            ReadString(item["label"]),
            authType)
        {
            RequestCount = ReadInt64(item["request_count"]) ?? 0,
            Status = ParseStatus(ReadString(item["last_status"])),
            LastStatusAt = ReadUnixTimestamp(item["last_status_at"]),
            LastErrorCode = ReadInt32(item["last_error_code"]),
            ExhaustedUntil = ReadUnixTimestamp(item["last_error_reset_at"]),
        };
        return entry;
    }

    private static JsonNode? FindProperty(JsonObject owner, string propertyName)
    {
        foreach (var pair in owner)
        {
            if (string.Equals(pair.Key, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return null;
    }

    private static CredentialPoolEntryStatus ParseStatus(string? status)
    {
        return status?.Trim().ToLowerInvariant() switch
        {
            "exhausted" => CredentialPoolEntryStatus.Exhausted,
            "dead" => CredentialPoolEntryStatus.Dead,
            _ => CredentialPoolEntryStatus.Ok,
        };
    }

    private static string ToWireStatus(CredentialPoolEntryStatus status)
    {
        return status switch
        {
            CredentialPoolEntryStatus.Exhausted => "exhausted",
            CredentialPoolEntryStatus.Dead => "dead",
            _ => "ok",
        };
    }

    private static string? ReadFirstString(JsonObject owner, params string[] names)
    {
        return names.Select(name => ReadString(owner[name]))
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
    }

    private static string? ReadString(JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;
    }

    private static int? ReadInt32(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<int>(out var integer))
        {
            return integer;
        }

        return value.TryGetValue<long>(out var longInteger)
            && longInteger is >= int.MinValue and <= int.MaxValue
                ? (int)longInteger
                : null;
    }

    private static long? ReadInt64(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<long>(out var longInteger))
        {
            return longInteger;
        }

        return value.TryGetValue<int>(out var integer) ? integer : null;
    }

    private static DateTimeOffset? ReadUnixTimestamp(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<long>(out var seconds))
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }

        if (value.TryGetValue<double>(out var fractionalSeconds))
        {
            return DateTimeOffset.FromUnixTimeMilliseconds((long)(fractionalSeconds * 1000));
        }

        var text = ReadString(node);
        return DateTimeOffset.TryParse(
            text,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out var timestamp)
            ? timestamp
            : null;
    }

    private static void SetUnixTimestamp(
        JsonObject owner,
        string propertyName,
        DateTimeOffset? value)
    {
        if (value is null)
        {
            owner.Remove(propertyName);
        }
        else
        {
            owner[propertyName] = value.Value.ToUnixTimeSeconds();
        }
    }

    private static void SetNullable(JsonObject owner, string propertyName, int? value)
    {
        if (value is null)
        {
            owner.Remove(propertyName);
        }
        else
        {
            owner[propertyName] = value.Value;
        }
    }
}
