using System.Text.Json.Nodes;
using LLATIA.Agent.Config;
using LLATIA.Agent.Credentials;
using LLATIA.Agent.Providers;

namespace LLATIA.Agent.Secrets;

public sealed class LegacyAuthSecretSource : ISecretSource, IRefreshableSecretSource
{
    private static readonly string[] StandardNames =
    [
        "api_key", "token", "access_token", "oauth_token", "agent_key", "refresh_token",
    ];

    private readonly AuthJsonStore _store;
    private readonly OpenAiCodexOAuthTokenRefresher? _oauthTokenRefresher;
    private readonly bool _anthropicOAuthOwnedExternally;
    private readonly Dictionary<string, SecretRequest> _requests = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public LegacyAuthSecretSource(
        AuthJsonStore store,
        OpenAiCodexOAuthTokenRefresher? oauthTokenRefresher = null,
        bool anthropicOAuthOwnedExternally = false)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _oauthTokenRefresher = oauthTokenRefresher;
        _anthropicOAuthOwnedExternally = anthropicOAuthOwnedExternally;
    }

    public string Id => "auth-store-legacy";

    public string DisplayName => "Agent auth store (legacy, read-only)";

    public async ValueTask<SecretHandle?> ResolveAsync(
        SecretRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.AllowPersistentStore)
        {
            return null;
        }
        var root = await _store.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (Find(root, request) is not { Length: > 0 })
        {
            return null;
        }
        var id = Guid.NewGuid().ToString("N");
        lock (_gate)
        {
            _requests[id] = request;
        }
        return new SecretHandle(
            id,
            Id,
            request.Scope,
            "legacy auth reference",
            DateTimeOffset.UtcNow);
    }

    public async ValueTask<ISecretLease> LeaseAsync(
        SecretHandle handle,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        SecretRequest request;
        lock (_gate)
        {
            if (!_requests.TryGetValue(handle.Id, out request!))
            {
                throw new InvalidOperationException("The legacy auth handle is unknown.");
            }
        }
        if (_oauthTokenRefresher is not null)
        {
            await _oauthTokenRefresher.EnsureFreshAsync(
                request.Scope,
                cancellationToken).ConfigureAwait(false);
        }
        var root = await _store.ReadAsync(cancellationToken).ConfigureAwait(false);
        var value = Find(root, request);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException("The legacy auth credential is unavailable.");
        }
        return new MemorySecretLease(handle, value);
    }

    public async ValueTask<bool> RefreshAsync(
        SecretHandle handle,
        string? rejectedCredentialFingerprint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (_oauthTokenRefresher is null)
        {
            return false;
        }

        SecretRequest request;
        lock (_gate)
        {
            if (!_requests.TryGetValue(handle.Id, out request!))
            {
                return false;
            }
        }

        return await _oauthTokenRefresher.RefreshAfterUnauthorizedAsync(
            request.Scope,
            rejectedCredentialFingerprint,
            cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<SecretSourceHealth> CheckHealthAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new SecretSourceHealth(
            Id,
            DisplayName,
            SecretSourceHealthStatus.Healthy,
            "Read-only migration source; plaintext values are never returned by health checks.",
            DateTimeOffset.UtcNow));
    }

    private string? Find(JsonObject root, SecretRequest request)
    {
        var names = request.CandidateNames
            .Concat(StandardNames)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (FindProperty(root["providers"] as JsonObject, request.Scope) is JsonObject provider)
        {
            var anthropicOAuth = _anthropicOAuthOwnedExternally
                                 && string.Equals(
                                     ProviderCatalog.Normalize(request.Scope),
                                     "anthropic",
                                     StringComparison.OrdinalIgnoreCase)
                                 && AnthropicOAuthSecretSource.LooksLikeOAuthState(provider);
            var direct = anthropicOAuth ? null : ReadFirst(provider, names, request.Scope);
            if (direct is not null)
            {
                return direct;
            }
        }
        if (FindProperty(root["credential_pool"] as JsonObject, request.Scope) is JsonArray pool)
        {
            foreach (var entry in pool.OfType<JsonObject>())
            {
                if (_anthropicOAuthOwnedExternally
                    && string.Equals(
                        ProviderCatalog.Normalize(request.Scope),
                        "anthropic",
                        StringComparison.OrdinalIgnoreCase)
                    && AnthropicOAuthSecretSource.LooksLikeOAuthPoolEntry(entry))
                {
                    continue;
                }

                var pooled = ReadFirst(entry, names, request.Scope);
                if (pooled is not null)
                {
                    return pooled;
                }
            }
        }
        return null;
    }

    private static JsonNode? FindProperty(JsonObject? owner, string name) => owner?
        .FirstOrDefault(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
        .Value;

    private static string? ReadFirst(
        JsonObject owner,
        IEnumerable<string> names,
        string providerId)
    {
        foreach (var name in names)
        {
            var node = FindProperty(owner, name);
            if (node is JsonValue value
                && value.TryGetValue<string>(out var text)
                && ProviderCredential.IsUsableForProvider(providerId, text))
            {
                return text.Trim();
            }
        }
        return null;
    }
}
