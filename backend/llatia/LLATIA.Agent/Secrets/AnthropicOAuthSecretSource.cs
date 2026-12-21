using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.Config;
using LLATIA.Agent.Providers;

namespace LLATIA.Agent.Secrets;

public sealed class AnthropicOAuthSecretSource : ISecretSource, IRefreshableSecretSource
{
    private const string AnthropicScope = "anthropic";
    private const string ClientId = "9d1c250a-e61b-44d9-88ed-5944d1962f5e";
    private const int MaximumTokenResponseBytes = 1024 * 1024;
    private const int MaximumSpentFingerprints = 256;

    private static readonly Uri[] TokenEndpoints =
    [
        new("https://platform.claude.com/v1/oauth/token"),
        new("https://console.anthropic.com/v1/oauth/token"),
    ];

    private static readonly TimeSpan ProactiveRefreshWindow = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RefreshLockTimeout = TimeSpan.FromSeconds(35);
    private static readonly TimeSpan RefreshLockRetryDelay = TimeSpan.FromMilliseconds(50);
    private static readonly ConcurrentDictionary<string, byte> ProcessSpentFingerprints =
        new(StringComparer.Ordinal);
    private static readonly ConcurrentQueue<string> ProcessSpentOrder = new();

    private readonly AgentHome _home;
    private readonly AuthJsonStore _authStore;
    private readonly HttpClient _httpClient;
    private readonly TimeProvider _timeProvider;

    public AnthropicOAuthSecretSource(
        AgentHome home,
        AuthJsonStore authStore,
        HttpClient httpClient)
        : this(home, authStore, httpClient, TimeProvider.System)
    {
    }

    internal AnthropicOAuthSecretSource(
        AgentHome home,
        AuthJsonStore authStore,
        HttpClient httpClient,
        TimeProvider timeProvider)
    {
        _home = home ?? throw new ArgumentNullException(nameof(home));
        _authStore = authStore ?? throw new ArgumentNullException(nameof(authStore));
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public string Id => "anthropic-oauth";

    public string DisplayName => "Anthropic OAuth";

    public async ValueTask<SecretHandle?> ResolveAsync(
        SecretRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.AllowPersistentStore
            || !string.Equals(
                ProviderCatalog.Normalize(request.Scope),
                AnthropicScope,
                StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var selected = await SelectAuthorityAsync(cancellationToken).ConfigureAwait(false);
        if (selected is null)
        {
            return null;
        }

        var id = selected == AuthorityKind.ManagedAuthStore
            ? "managed-auth-store"
            : "claude-code-file";

        return new SecretHandle(
            id,
            Id,
            AnthropicScope,
            selected == AuthorityKind.ManagedAuthStore
                ? "LLATIA Anthropic OAuth"
                : "Claude Code OAuth",
            UtcNow());
    }

    public async ValueTask<ISecretLease> LeaseAsync(
        SecretHandle handle,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        var authority = ResolveHandle(handle);
        var token = await GetUsableAccessTokenAsync(
                authority,
                forceRefresh: false,
                rejectedCredentialFingerprint: null,
                cancellationToken)
            .ConfigureAwait(false);
        return new MemorySecretLease(handle, token);
    }

    public async ValueTask<bool> RefreshAsync(
        SecretHandle handle,
        string? rejectedCredentialFingerprint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        try
        {
            await GetUsableAccessTokenAsync(
                    ResolveHandle(handle),
                    forceRefresh: true,
                    rejectedCredentialFingerprint,
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is HttpRequestException
                or IOException
                or JsonException
                or TimeoutException
                or InvalidOperationException)
        {
            return false;
        }
    }

    public ValueTask<SecretSourceHealth> CheckHealthAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new SecretSourceHealth(
            Id,
            DisplayName,
            SecretSourceHealthStatus.Healthy,
            "Refreshable OAuth sources are leased from their authoritative store.",
            UtcNow()));
    }

    private AuthorityKind ResolveHandle(SecretHandle handle)
    {
        if (!string.Equals(handle.SourceId, Id, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The Anthropic OAuth handle belongs to another source.");
        }

        return handle.Id switch
        {
            "managed-auth-store" => AuthorityKind.ManagedAuthStore,
            "claude-code-file" => AuthorityKind.ClaudeCodeFile,
            _ => throw new InvalidOperationException("The Anthropic OAuth handle is unknown."),
        };
    }

    private async Task<AuthorityKind?> SelectAuthorityAsync(CancellationToken cancellationToken)
    {
        OAuthState? firstPresent = null;
        foreach (var authority in new[]
                 {
                     AuthorityKind.ManagedAuthStore,
                     AuthorityKind.ClaudeCodeFile,
                 })
        {
            var state = await ReadStateAsync(authority, cancellationToken).ConfigureAwait(false);
            if (state is null)
            {
                continue;
            }

            firstPresent ??= state;
            if (!IsSpent(state, cancellationToken)
                && (HasUsableRefresh(state)
                    || HasUsableAccess(state) && !IsExpired(state)))
            {
                return authority;
            }
        }

        return firstPresent?.Authority;
    }

    private async Task<string> GetUsableAccessTokenAsync(
        AuthorityKind authority,
        bool forceRefresh,
        string? rejectedCredentialFingerprint,
        CancellationToken cancellationToken)
    {
        var descriptor = Describe(authority);
        await using var refreshLock = await AcquireRefreshLockAsync(
                descriptor.LockPath,
                cancellationToken)
            .ConfigureAwait(false);

        var state = await ReadStateAsync(authority, cancellationToken).ConfigureAwait(false)
            ?? throw ReauthenticationRequired();
        if (IsSpent(state, cancellationToken))
        {
            throw ReauthenticationRequired();
        }

        if (forceRefresh
            && !string.IsNullOrWhiteSpace(rejectedCredentialFingerprint)
            && HasUsableAccess(state)
            && !string.Equals(
                Fingerprint(state.AccessToken),
                rejectedCredentialFingerprint,
                StringComparison.Ordinal))
        {
            return state.AccessToken;
        }

        if (!forceRefresh && !NeedsRefresh(state))
        {
            return state.AccessToken;
        }

        if (!HasUsableRefresh(state))
        {
            if (!forceRefresh && HasUsableAccess(state) && !IsExpired(state))
            {
                return state.AccessToken;
            }

            throw ReauthenticationRequired();
        }

        RefreshResult refreshed;
        try
        {
            refreshed = await RequestRefreshAsync(state, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (
            !forceRefresh
            && HasUsableAccess(state)
            && !IsExpired(state)
            && exception is HttpRequestException or JsonException or IOException)
        {
            return state.AccessToken;
        }

        try
        {
            var committed = await CommitRefreshAsync(
                    state,
                    refreshed,
                    CancellationToken.None)
                .ConfigureAwait(false);
            if (ProviderCredential.IsUsableSecret(committed))
            {
                return committed!;
            }
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or JsonException
                or TimeoutException
                or InvalidOperationException)
        {
            await MarkSpentAsync(state, CancellationToken.None).ConfigureAwait(false);
            throw new InvalidOperationException(
                "Anthropic OAuth rotated its single-use refresh token but the replacement could not be committed. Reconnect the Anthropic account.",
                exception);
        }

        await MarkSpentAsync(state, CancellationToken.None).ConfigureAwait(false);
        throw ReauthenticationRequired();
    }

    private async Task<RefreshResult> RequestRefreshAsync(
        OAuthState state,
        CancellationToken cancellationToken)
    {
        HttpStatusCode? lastStatus = null;
        Exception? lastException = null;
        foreach (var endpoint in TokenEndpoints)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
                request.Content = state.Authority == AuthorityKind.ManagedAuthStore
                    ? new StringContent(
                        new JsonObject
                        {
                            ["grant_type"] = "refresh_token",
                            ["refresh_token"] = state.RefreshToken,
                            ["client_id"] = ClientId,
                        }.ToJsonString(),
                        Encoding.UTF8,
                        "application/json")
                    : new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["grant_type"] = "refresh_token",
                        ["refresh_token"] = state.RefreshToken,
                        ["client_id"] = ClientId,
                    });
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.UserAgent.ParseAdd("claude-code/2.1.207 (external, cli; LLATIA)");

                using var response = await _httpClient.SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        cancellationToken)
                    .ConfigureAwait(false);
                lastStatus = response.StatusCode;
                if (!response.IsSuccessStatusCode)
                {
                    continue;
                }

                byte[]? bytes = null;
                try
                {
                    bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken)
                        .ConfigureAwait(false);
                    if (bytes.Length == 0 || bytes.Length > MaximumTokenResponseBytes)
                    {
                        throw new JsonException("Anthropic OAuth returned an invalid token response size.");
                    }

                    using var document = JsonDocument.Parse(bytes);
                    var accessToken = ReadString(document.RootElement, "access_token");
                    if (!ProviderCredential.IsUsableSecret(accessToken))
                    {
                        throw new JsonException("Anthropic OAuth returned no usable access token.");
                    }

                    var refreshToken = ReadString(document.RootElement, "refresh_token");
                    if (!ProviderCredential.IsUsableSecret(refreshToken))
                    {
                        refreshToken = state.RefreshToken;
                    }

                    var expiresIn = Math.Clamp(
                        ReadInt(document.RootElement, "expires_in", 3600),
                        60,
                        7 * 24 * 60 * 60);
                    return new RefreshResult(
                        accessToken!,
                        refreshToken!,
                        UtcNow().AddSeconds(expiresIn));
                }
                catch (Exception exception) when (
                    exception is OperationCanceledException
                        or IOException
                        or JsonException
                        or FormatException)
                {
                    await MarkSpentAsync(state, CancellationToken.None).ConfigureAwait(false);
                    if (exception is OperationCanceledException)
                    {
                        throw;
                    }

                    throw new InvalidOperationException(
                        "Anthropic OAuth rotated its refresh token but returned an unusable replacement.",
                        exception);
                }
                finally
                {
                    if (bytes is not null)
                    {
                        CryptographicOperations.ZeroMemory(bytes);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (
                exception is HttpRequestException or IOException or JsonException)
            {
                lastException = exception;
            }
        }

        throw new HttpRequestException(
            "Anthropic OAuth refresh failed; reconnect the Anthropic account.",
            lastException,
            lastStatus);
    }

    private async Task<string?> CommitRefreshAsync(
        OAuthState previous,
        RefreshResult refreshed,
        CancellationToken cancellationToken)
    {
        if (previous.Authority == AuthorityKind.ManagedAuthStore)
        {
            var committed = false;
            var changedByAnotherWriter = false;
            await _authStore.UpdateAsync(root =>
            {
                var provider = FindProviderState(root);
                if (provider is null)
                {
                    return;
                }

                var currentRefresh = ReadNodeString(provider["refresh_token"]);
                if (!string.Equals(currentRefresh, previous.RefreshToken, StringComparison.Ordinal))
                {
                    changedByAnotherWriter = true;
                    return;
                }

                provider["access_token"] = refreshed.AccessToken;
                provider["refresh_token"] = refreshed.RefreshToken;
                provider["expires_at"] = refreshed.ExpiresAt.ToString("O", CultureInfo.InvariantCulture);
                provider["last_refresh"] = UtcNow().ToString("O", CultureInfo.InvariantCulture);
                committed = true;
            }, cancellationToken).ConfigureAwait(false);

            if (committed)
            {
                return refreshed.AccessToken;
            }

            if (changedByAnotherWriter)
            {
                var current = await ReadStateAsync(previous.Authority, cancellationToken)
                    .ConfigureAwait(false);
                if (current is not null
                    && HasUsableAccess(current)
                    && !string.Equals(
                        Fingerprint(current.AccessToken),
                        Fingerprint(previous.AccessToken),
                        StringComparison.Ordinal))
                {
                    return current.AccessToken;
                }
            }

            return null;
        }

        var path = ClaudeCodeCredentialsPath();
        if (!File.Exists(path))
        {
            return null;
        }

        var root = JsonNode.Parse(AtomicFile.ReadUtf8Text(path)) as JsonObject
                   ?? throw new JsonException("Claude Code credentials are not a JSON object.");
        var oauth = root["claudeAiOauth"] as JsonObject
                    ?? throw new JsonException("Claude Code OAuth state is missing.");
        var currentRefresh = ReadNodeString(oauth["refreshToken"]);
        if (!string.Equals(currentRefresh, previous.RefreshToken, StringComparison.Ordinal))
        {
            var currentAccess = ReadNodeString(oauth["accessToken"]);
            var current = CreateState(
                AuthorityKind.ClaudeCodeFile,
                currentAccess,
                currentRefresh,
                ReadExternalExpiration(oauth["expiresAt"]));
            return HasUsableAccess(current)
                   && !IsExpired(current)
                   && !string.Equals(
                       Fingerprint(current.AccessToken),
                       Fingerprint(previous.AccessToken),
                       StringComparison.Ordinal)
                ? current.AccessToken
                : null;
        }

        oauth["accessToken"] = refreshed.AccessToken;
        oauth["refreshToken"] = refreshed.RefreshToken;
        oauth["expiresAt"] = refreshed.ExpiresAt.ToUnixTimeMilliseconds();
        var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true })
                   + Environment.NewLine;
        await AtomicFile.WriteTextAsync(path, json, cancellationToken).ConfigureAwait(false);
        ApplyOwnerOnlyMode(path);
        return refreshed.AccessToken;
    }

    private async Task<OAuthState?> ReadStateAsync(
        AuthorityKind authority,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (authority == AuthorityKind.ManagedAuthStore)
        {
            var root = await _authStore.ReadAsync(cancellationToken).ConfigureAwait(false);
            var provider = FindProviderState(root);
            if (provider is null || !LooksLikeOAuthState(provider))
            {
                return null;
            }

            return CreateState(
                authority,
                ReadNodeString(provider["access_token"]),
                ReadNodeString(provider["refresh_token"]),
                ReadTimestamp(provider["expires_at"]));
        }

        var path = ClaudeCodeCredentialsPath();
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var root = JsonNode.Parse(AtomicFile.ReadUtf8Text(path)) as JsonObject;
            var oauth = root?["claudeAiOauth"] as JsonObject;
            return oauth is null
                ? null
                : CreateState(
                    authority,
                    ReadNodeString(oauth["accessToken"]),
                    ReadNodeString(oauth["refreshToken"]),
                    ReadExternalExpiration(oauth["expiresAt"]));
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or JsonException
                or System.Text.DecoderFallbackException)
        {
            return null;
        }
    }

    private OAuthState CreateState(
        AuthorityKind authority,
        string? accessToken,
        string? refreshToken,
        DateTimeOffset? expiresAt)
    {
        var normalizedAccess = accessToken?.Trim() ?? string.Empty;
        return new OAuthState(
            authority,
            normalizedAccess,
            refreshToken?.Trim() ?? string.Empty,
            expiresAt ?? TryReadJwtExpiration(normalizedAccess),
            Describe(authority).SpentRegistryPath);
    }

    private bool IsSpent(
        OAuthState state,
        CancellationToken cancellationToken)
    {
        var accessFingerprint = Fingerprint(state.AccessToken);
        var refreshFingerprint = Fingerprint(state.RefreshToken);
        if (IsProcessSpent(state.SpentRegistryPath, accessFingerprint)
            || IsProcessSpent(state.SpentRegistryPath, refreshFingerprint))
        {
            return true;
        }

        var durable = ReadSpentFingerprints(state.SpentRegistryPath, cancellationToken);
        return durable.Contains(accessFingerprint) || durable.Contains(refreshFingerprint);
    }

    private async Task MarkSpentAsync(OAuthState state, CancellationToken cancellationToken)
    {
        var additions = new[]
            {
                Fingerprint(state.AccessToken),
                Fingerprint(state.RefreshToken),
            }
            .Where(value => value.Length > 0)
            .ToArray();
        foreach (var fingerprint in additions)
        {
            var key = SpentKey(state.SpentRegistryPath, fingerprint);
            if (ProcessSpentFingerprints.TryAdd(key, 0))
            {
                ProcessSpentOrder.Enqueue(key);
            }
        }
        while (ProcessSpentFingerprints.Count > MaximumSpentFingerprints * 2
               && ProcessSpentOrder.TryDequeue(out var oldest))
        {
            ProcessSpentFingerprints.TryRemove(oldest, out _);
        }

        try
        {
            var durable = ReadSpentFingerprints(state.SpentRegistryPath, cancellationToken);
            durable.UnionWith(additions);
            var additionsSet = new HashSet<string>(additions, StringComparer.Ordinal);
            var bounded = durable
                .Where(value => !additionsSet.Contains(value))
                .Order(StringComparer.Ordinal)
                .Concat(additions)
                .Distinct(StringComparer.Ordinal)
                .TakeLast(MaximumSpentFingerprints)
                .ToArray();
            var payload = new JsonObject
            {
                ["version"] = 1,
                ["fingerprints"] = JsonSerializer.SerializeToNode(bounded),
            }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine;
            await AtomicFile.WriteTextAsync(
                    state.SpentRegistryPath,
                    payload,
                    cancellationToken)
                .ConfigureAwait(false);
            ApplyOwnerOnlyMode(state.SpentRegistryPath);
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or JsonException
                or OperationCanceledException)
        {
        }
    }

    private static HashSet<string> ReadSpentFingerprints(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(path))
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        try
        {
            var root = JsonNode.Parse(AtomicFile.ReadUtf8Text(path));
            var values = root?["fingerprints"]?.Deserialize<string[]>() ?? [];
            return new HashSet<string>(
                values.Where(value => !string.IsNullOrWhiteSpace(value)),
                StringComparer.Ordinal);
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or JsonException
                or System.Text.DecoderFallbackException)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }

    private async Task<FileStream> AcquireRefreshLockAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var stream = new FileStream(
                    path,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    1,
                    FileOptions.Asynchronous | FileOptions.WriteThrough);
                if (stream.Length == 0)
                {
                    stream.WriteByte((byte)' ');
                    stream.Flush(flushToDisk: true);
                }

                stream.Position = 0;
                return stream;
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException
                && stopwatch.Elapsed < RefreshLockTimeout)
            {
                await Task.Delay(RefreshLockRetryDelay, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                throw new TimeoutException("Timed out waiting for the Anthropic OAuth refresh lock.", exception);
            }
        }
    }

    private AuthorityDescriptor Describe(AuthorityKind authority)
    {
        if (authority == AuthorityKind.ManagedAuthStore)
        {
            return new AuthorityDescriptor(
                Path.Combine(_home.Directory, "anthropic-oauth-refresh.lock"),
                Path.Combine(_home.Directory, "anthropic-spent-rotations.json"));
        }

        var credentialPath = ClaudeCodeCredentialsPath();
        return new AuthorityDescriptor(
            credentialPath + ".llatia-refresh.lock",
            credentialPath + ".llatia-spent-rotations.json");
    }

    private static string ClaudeCodeCredentialsPath()
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".claude",
            ".credentials.json");

    private static JsonObject? FindProviderState(JsonObject root)
    {
        if (root["providers"] is not JsonObject providers)
        {
            return null;
        }

        return providers
            .FirstOrDefault(pair => string.Equals(
                ProviderCatalog.Normalize(pair.Key),
                AnthropicScope,
                StringComparison.OrdinalIgnoreCase))
            .Value as JsonObject;
    }

    public static bool LooksLikeOAuthState(JsonObject provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var source = ReadNodeString(provider["source"]) ?? string.Empty;
        var authType = ReadNodeString(provider["auth_type"]) ?? string.Empty;
        return ProviderCredential.IsUsableSecret(ReadNodeString(provider["refresh_token"]))
               || source.Contains("pkce", StringComparison.OrdinalIgnoreCase)
               || source.Contains("oauth", StringComparison.OrdinalIgnoreCase)
               || string.Equals(authType, "oauth", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool LooksLikeOAuthPoolEntry(JsonObject entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var source = (ReadNodeString(entry["source"]) ?? string.Empty).ToLowerInvariant();
        return string.Equals(
                   ReadNodeString(entry["auth_type"]),
                   "oauth",
                   StringComparison.OrdinalIgnoreCase)
               || source is "claude_code" or "hermes_pkce" or "llatia_pkce";
    }

    private bool NeedsRefresh(OAuthState state)
        => !HasUsableAccess(state)
           || state.ExpiresAt is { } expiresAt
           && expiresAt <= UtcNow() + ProactiveRefreshWindow;

    private bool IsExpired(OAuthState state)
        => !HasUsableAccess(state)
           || state.ExpiresAt is { } expiresAt && expiresAt <= UtcNow();

    private static bool HasUsableAccess(OAuthState state)
        => ProviderCredential.IsUsableSecret(state.AccessToken);

    private static bool HasUsableRefresh(OAuthState state)
        => ProviderCredential.IsUsableSecret(state.RefreshToken);

    private DateTimeOffset UtcNow() => _timeProvider.GetUtcNow();

    private static HttpRequestException ReauthenticationRequired()
        => new(
            "The Anthropic OAuth credential is expired or unsafe to reuse. Reconnect it with Claude Code.",
            inner: null,
            HttpStatusCode.Unauthorized);

    private static string Fingerprint(string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret))
        {
            return string.Empty;
        }

        var bytes = Encoding.UTF8.GetBytes(secret);
        try
        {
            return Convert.ToHexString(SHA256.HashData(bytes));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static bool IsProcessSpent(string path, string fingerprint)
        => fingerprint.Length > 0
           && ProcessSpentFingerprints.ContainsKey(SpentKey(path, fingerprint));

    private static string SpentKey(string path, string fingerprint)
        => Path.GetFullPath(path).ToUpperInvariant() + "|" + fingerprint;

    private static DateTimeOffset? TryReadJwtExpiration(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        try
        {
            var segments = token.Split('.');
            if (segments.Length < 2)
            {
                return null;
            }

            var payload = segments[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + ((4 - payload.Length % 4) % 4), '=');
            using var document = JsonDocument.Parse(Convert.FromBase64String(payload));
            return document.RootElement.TryGetProperty("exp", out var expiration)
                   && expiration.TryGetInt64(out var seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                : null;
        }
        catch (Exception exception) when (exception is FormatException or JsonException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static DateTimeOffset? ReadTimestamp(JsonNode? node)
        => DateTimeOffset.TryParse(
            ReadNodeString(node),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out var timestamp)
            ? timestamp
            : null;

    private static DateTimeOffset? ReadExternalExpiration(JsonNode? node)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<long>(out var milliseconds))
            {
                try
                {
                    return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
                }
                catch (ArgumentOutOfRangeException)
                {
                    return null;
                }
            }

            if (value.TryGetValue<string>(out var text)
                && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out milliseconds))
            {
                try
                {
                    return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
                }
                catch (ArgumentOutOfRangeException)
                {
                    return null;
                }
            }
        }

        return null;
    }

    private static string? ReadString(JsonElement root, string name)
        => root.TryGetProperty(name, out var property)
           && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static int ReadInt(JsonElement root, string name, int fallback)
    {
        if (!root.TryGetProperty(name, out var property))
        {
            return fallback;
        }

        if (property.TryGetInt32(out var value))
        {
            return value;
        }

        return property.ValueKind == JsonValueKind.String
               && int.TryParse(property.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value)
            ? value
            : fallback;
    }

    private static string? ReadNodeString(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;

    private static void ApplyOwnerOnlyMode(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
        }
    }

    private enum AuthorityKind
    {
        ManagedAuthStore,
        ClaudeCodeFile,
    }

    private sealed record OAuthState(
        AuthorityKind Authority,
        string AccessToken,
        string RefreshToken,
        DateTimeOffset? ExpiresAt,
        string SpentRegistryPath);

    private sealed record RefreshResult(
        string AccessToken,
        string RefreshToken,
        DateTimeOffset ExpiresAt);

    private sealed record AuthorityDescriptor(string LockPath, string SpentRegistryPath);
}
