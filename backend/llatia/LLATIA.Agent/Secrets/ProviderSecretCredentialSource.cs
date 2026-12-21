using System.Text.Json.Nodes;
using LLATIA.Agent.Config;
using LLATIA.Agent.Credentials;
using LLATIA.Agent.Providers;
using LLATIA.Core.Identity;

namespace LLATIA.Agent.Secrets;

public sealed class ProviderSecretCredentialSource :
    IProviderCredentialSource,
    IActiveProviderCredentialSource
{
    private readonly AgentConfigSnapshot _configuration;
    private readonly AuthJsonStore _authStore;
    private readonly ISecretSource _secretSource;
    private readonly CredentialResolver _legacyFallback;
    private readonly TiallaAccountService? _tiallaAccount;

    public ProviderSecretCredentialSource(
        AgentConfigSnapshot configuration,
        AuthJsonStore authStore,
        ISecretSource secretSource,
        TiallaAccountService? tiallaAccount = null)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _authStore = authStore ?? throw new ArgumentNullException(nameof(authStore));
        _secretSource = secretSource ?? throw new ArgumentNullException(nameof(secretSource));
        _legacyFallback = new CredentialResolver(configuration, authStore);
        _tiallaAccount = tiallaAccount;
    }

    public async ValueTask<ProviderCredential?> ResolveAsync(
        ProviderCredentialRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ProviderId == "tialla-ai")
        {
            if (request.BaseUrl != "https://tiallagames.com/inference/v1" || _tiallaAccount is null) return null;
            var token = await _tiallaAccount.GetAiAccessTokenAsync(cancellationToken).ConfigureAwait(false);
            return string.IsNullOrEmpty(token) ? null : new ProviderCredential(token, "tialla-account");
        }
        var candidates = GetEnvironmentCandidates(request).ToArray();
        var externalReference = FindExternalReference(request.ExplicitSecret, candidates);
        var handle = await _secretSource.ResolveAsync(
            new SecretRequest
            {
                Scope = request.CredentialScope,
                CandidateNames = candidates,
                ExternalReference = externalReference,
                LegacyInlineValue = ProviderCredential.IsUsableSecret(request.ExplicitSecret)
                    ? request.ExplicitSecret
                    : null,
                AllowPersistentStore = request.AllowStoredCredential,
            },
            cancellationToken).ConfigureAwait(false);
        if (handle is not null)
        {
            return new ProviderCredential(handle, _secretSource);
        }

        var fallback = await _legacyFallback.ResolveAsync(request, cancellationToken)
            .ConfigureAwait(false);
        if (fallback is null)
        {
            return null;
        }
        handle = await _secretSource.ResolveAsync(
            new SecretRequest
            {
                Scope = request.CredentialScope,
                LegacyInlineValue = fallback.Secret,
                AllowPersistentStore = false,
            },
            cancellationToken).ConfigureAwait(false);
        return handle is null ? null : new ProviderCredential(handle, _secretSource);
    }

    public async ValueTask<string?> GetActiveProviderAsync(
        CancellationToken cancellationToken = default)
    {
        var root = await _authStore.ReadAsync(cancellationToken).ConfigureAwait(false);
        var active = root["active_provider"] is JsonValue value
                     && value.TryGetValue<string>(out var text)
            ? text
            : null;
        return string.IsNullOrWhiteSpace(active)
            ? null
            : ProviderCatalog.Normalize(active);
    }

    private IEnumerable<string> GetEnvironmentCandidates(ProviderCredentialRequest request)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in request.EnvironmentVariables)
        {
            if (!string.IsNullOrWhiteSpace(name) && seen.Add(name.Trim()))
            {
                yield return name.Trim();
            }
        }
        var derived = CredentialResolver.DeriveApiKeyEnvironmentVariable(request.BaseUrl);
        if (derived is not null && seen.Add(derived))
        {
            yield return derived;
        }
    }

    private string? FindExternalReference(
        string? explicitValue,
        IReadOnlyList<string> candidates)
    {
        if (IsExternalReference(explicitValue))
        {
            return explicitValue!.Trim();
        }
        foreach (var name in candidates)
        {
            if (_configuration.Environment.TryGetValue(name, out var value)
                && IsExternalReference(value))
            {
                return value.Trim();
            }
        }
        return null;
    }

    private static bool IsExternalReference(string? value)
        => !string.IsNullOrWhiteSpace(value)
           && (value.StartsWith("op://", StringComparison.OrdinalIgnoreCase)
               || value.StartsWith("bw://", StringComparison.OrdinalIgnoreCase));
}
