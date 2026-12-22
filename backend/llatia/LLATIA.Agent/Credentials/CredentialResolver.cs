
using System.Text.Json.Nodes;
using LLATIA.Agent.Config;
using LLATIA.Agent.Providers;

namespace LLATIA.Agent.Credentials;

public sealed class CredentialResolver : IProviderCredentialSource, IActiveProviderCredentialSource
{
    private static readonly string[] ExistingTokenFields =
    [
        "agent_key", "access_token", "api_key", "token", "oauth_token",
    ];

    private static readonly HashSet<string> ExplicitHostVendors = new(
        ["OPENAI", "OPENROUTER", "OLLAMA"],
        StringComparer.Ordinal);

    private readonly AgentConfigSnapshot _configuration;
    private readonly AuthJsonStore _authStore;

    public CredentialResolver(AgentConfigSnapshot configuration, AuthJsonStore authStore)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _authStore = authStore ?? throw new ArgumentNullException(nameof(authStore));
    }

    public async ValueTask<ProviderCredential?> ResolveAsync(
        ProviderCredentialRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.ProviderId == "tialla-ai") return null; // The native TIALLA account vault supplies this credential.

        if (ProviderCredential.IsUsableSecret(request.ExplicitSecret))
        {
            return new ProviderCredential(
                request.ExplicitSecret!.Trim(),
                "configuration-explicit");
        }

        JsonObject? authRoot = null;
        if (request.ProviderId == "openrouter" && request.AllowStoredCredential)
        {
            authRoot = await _authStore.ReadAsync(cancellationToken).ConfigureAwait(false);
            var connected = FindProviderState(authRoot, request.CredentialScope) ?? FindProviderState(authRoot, request.ProviderId);
            if (ReadString(connected?["source"]) is "oauth-pkce" or "api-key-ui")
            {
                var secret = ReadExistingToken(connected, request.ProviderId);
                return ProviderCredential.IsUsableForProvider(request.ProviderId, secret)
                    ? new ProviderCredential(secret!.Trim(), $"auth.json:{request.CredentialScope}") : null;
            }
        }
        foreach (var environmentVariable in GetEnvironmentCandidates(request))
        {
            if (_configuration.Environment.TryGetValue(environmentVariable, out var value)
                && ProviderCredential.IsUsableForProvider(request.ProviderId, value))
            {
                authRoot ??= await _authStore.ReadAsync(cancellationToken).ConfigureAwait(false);
                if (ProviderCredentialLifecycle.IsSourceSuppressed(
                        authRoot,
                        request.ProviderId,
                        $"env:{environmentVariable}"))
                {
                    continue;
                }

                return new ProviderCredential(
                    value.Trim(),
                    $"environment:{environmentVariable}");
            }
        }

        if (!request.AllowStoredCredential)
        {
            return null;
        }

        var root = authRoot ?? await _authStore.ReadAsync(cancellationToken).ConfigureAwait(false);
        var state = FindProviderState(root, request.CredentialScope)
            ?? FindProviderState(root, request.ProviderId);
        var token = ReadExistingToken(state, request.ProviderId);
        if (ProviderCredential.IsUsableForProvider(request.ProviderId, token))
        {
            return new ProviderCredential(token!.Trim(), $"auth.json:{request.CredentialScope}");
        }

        var pooledToken = await ReadAvailablePooledTokenAsync(
            request.CredentialScope,
            cancellationToken).ConfigureAwait(false);
        if (pooledToken is null
            && !string.Equals(
                request.CredentialScope,
                request.ProviderId,
                StringComparison.OrdinalIgnoreCase))
        {
            pooledToken = await ReadAvailablePooledTokenAsync(
                request.ProviderId,
                cancellationToken).ConfigureAwait(false);
        }
        if (ProviderCredential.IsUsableSecret(pooledToken))
        {
            return new ProviderCredential(
                pooledToken!.Trim(),
                $"auth.json-pool:{request.CredentialScope}");
        }

        var external = await ReadExternalCredentialAsync(
            request.CredentialScope,
            cancellationToken).ConfigureAwait(false);
        return ProviderCredential.IsUsableSecret(external.Token)
            ? new ProviderCredential(external.Token!.Trim(), external.Source)
            : null;
    }

    public async ValueTask<string?> GetActiveProviderAsync(
        CancellationToken cancellationToken = default)
    {
        var root = await _authStore.ReadAsync(cancellationToken);
        var activeProvider = ReadString(root["active_provider"]);
        return string.IsNullOrWhiteSpace(activeProvider)
            ? null
            : ProviderCatalog.Normalize(activeProvider);
    }

    public static string? DeriveApiKeyEnvironmentVariable(string? baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var hostname = uri.Host.TrimEnd('.').ToLowerInvariant();
        if (hostname.Length == 0
            || hostname == "localhost"
            || hostname.Contains(':', StringComparison.Ordinal))
        {
            return null;
        }

        var labels = hostname.Split('.', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (labels.Count == 0 || labels[^1].Any(char.IsDigit))
        {
            return null;
        }

        while (labels.Count > 0 && labels[0] is "api" or "www")
        {
            labels.RemoveAt(0);
        }

        if (labels.Count < 2)
        {
            return null;
        }

        var vendor = string.Concat(labels[^2].Select(character =>
            char.IsLetterOrDigit(character) ? char.ToUpperInvariant(character) : '_'));
        if (vendor.Length == 0
            || !char.IsLetter(vendor[0])
            || ExplicitHostVendors.Contains(vendor))
        {
            return null;
        }

        return $"{vendor}_API_KEY";
    }

    private static IEnumerable<string> GetEnvironmentCandidates(ProviderCredentialRequest request)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var environmentVariable in request.EnvironmentVariables)
        {
            if (!string.IsNullOrWhiteSpace(environmentVariable)
                && seen.Add(environmentVariable.Trim()))
            {
                yield return environmentVariable.Trim();
            }
        }

        var derived = DeriveApiKeyEnvironmentVariable(request.BaseUrl);
        if (derived is not null && seen.Add(derived))
        {
            yield return derived;
        }
    }

    private static JsonObject? FindProviderState(JsonObject root, string provider)
    {
        if (root["providers"] is not JsonObject providers)
        {
            return null;
        }

        foreach (var pair in providers)
        {
            if (string.Equals(pair.Key, provider, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value as JsonObject;
            }
        }

        return null;
    }

    private static string? ReadExistingToken(JsonObject? state, string providerId)
    {
        if (state is null)
        {
            return null;
        }

        foreach (var field in ExistingTokenFields)
        {
            var value = ReadString(state[field]);
            if (ProviderCredential.IsUsableForProvider(providerId, value))
            {
                return value;
            }
        }

        return null;
    }

    private async ValueTask<string?> ReadAvailablePooledTokenAsync(
        string scope,
        CancellationToken cancellationToken)
    {
        var pool = await new CredentialPoolStore(_configuration, _authStore).LoadAsync(
            scope,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!pool.HasCredentials || !pool.HasAvailableCredentials)
        {
            return null;
        }

        try
        {
            return pool.Select().Secret;
        }
        catch (CredentialPoolExhaustedException)
        {
            return null;
        }
    }

    private static string? ReadString(JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;
    }

    private static async Task<(string? Token, string Source)> ReadExternalCredentialAsync(
        string provider,
        CancellationToken cancellationToken)
    {
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var normalized = provider.Trim().ToLowerInvariant();
        var path = normalized switch
        {
            "openai-codex" => Path.Combine(user, ".codex", "auth.json"),
            "anthropic" or "claude-code" => Path.Combine(user, ".claude", ".credentials.json"),
            "qwen-oauth" => Path.Combine(user, ".qwen", "oauth_creds.json"),
            _ => string.Empty,
        };
        if (path.Length == 0 || !File.Exists(path))
        {
            return (null, string.Empty);
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var root = JsonNode.Parse(AtomicFile.ReadUtf8Text(path)) as JsonObject;
            var token = normalized switch
            {
                "openai-codex" => ReadString(root?["tokens"]?["access_token"])
                                  ?? ReadString(root?["access_token"]),
                "anthropic" or "claude-code" => ReadString(root?["claudeAiOauth"]?["accessToken"])
                                                   ?? ReadString(root?["accessToken"]),
                "qwen-oauth" => ReadString(root?["access_token"])
                                  ?? ReadString(root?["accessToken"]),
                _ => null,
            };
            return (token, $"external:{Path.GetFileName(Path.GetDirectoryName(path))}/{Path.GetFileName(path)}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.Text.DecoderFallbackException)
        {
            return (null, string.Empty);
        }
    }
}
