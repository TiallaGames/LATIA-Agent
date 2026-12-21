using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LLATIA.Agent.Providers;

public static class CodexOAuthModelCatalog
{
    public const int DefaultOutputReservation = 8_192;
    public const int UnknownModelFallbackContext = ModelMetadataCatalog.DefaultFallbackContext;

    public static readonly Uri CatalogUri = new(
        "https://chatgpt.com/backend-api/codex/models?client_version=1.0.0");

    private static readonly TimeSpan CacheTimeToLive = TimeSpan.FromHours(1);
    private static readonly TimeSpan NetworkTimeout = TimeSpan.FromSeconds(10);
    private static readonly SemaphoreSlim RefreshGate = new(1, 1);
    private static readonly ConcurrentDictionary<string, CacheEntry> Cache =
        new(StringComparer.Ordinal);

    private static readonly KeyValuePair<string, int>[] ContextFallbacks =
    [
        new("gpt-5.3-codex-spark", 128_000),
        new("gpt-5.1-codex-mini", 272_000),
        new("gpt-5.1-codex-max", 272_000),
        new("gpt-5.3-codex", 272_000),
        new("gpt-5.2-codex", 272_000),
        new("gpt-5.4-mini", 272_000),
        new("gpt-5.6-terra", 272_000),
        new("gpt-5.6-luna", 272_000),
        new("gpt-5.6-sol", 272_000),
        new("gpt-5.5", 272_000),
        new("gpt-5.4", 272_000),
        new("gpt-5.2", 272_000),
        new("gpt-5", 272_000),
    ];

    public static bool IsCodexOAuthProvider(string? providerId)
        => providerId?.Trim().ToLowerInvariant() is "openai-codex" or "codex";

    public static int ResolveFallbackContextWindow(string model)
    {
        var normalized = StripProviderPrefix(model).ToLowerInvariant();
        foreach (var (slug, contextWindow) in ContextFallbacks)
        {
            if (normalized.Contains(slug, StringComparison.Ordinal))
            {
                return contextWindow;
            }
        }

        return UnknownModelFallbackContext;
    }

    public static ModelMetadata ApplyConservativeLimits(
        string providerId,
        string model,
        ModelMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        if (!IsCodexOAuthProvider(providerId))
        {
            return metadata;
        }

        return metadata with
        {
            ContextWindow = Math.Min(
                metadata.ContextWindow,
                ResolveFallbackContextWindow(model)),
            MaxOutputTokens = Math.Min(
                metadata.MaxOutputTokens,
                DefaultOutputReservation),
        };
    }

    public static async ValueTask<CodexOAuthContextResolution> ResolveContextWindowAsync(
        HttpClient httpClient,
        ProviderCredential credential,
        string model,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);

        var fallback = new CodexOAuthContextResolution(
            ResolveFallbackContextWindow(model),
            IsLive: false);
        try
        {
            return await credential.UseAsync(
                async (material, leaseToken) =>
                {
                    var accessToken = new string(material.Span);
                    var fingerprint = Fingerprint(accessToken);
                    var cachedContext = 0;
                    if (TryGetCachedCatalog(fingerprint, out var cachedModels))
                    {
                        return TryResolve(cachedModels, model, out cachedContext)
                            ? new CodexOAuthContextResolution(cachedContext, IsLive: true)
                            : fallback;
                    }

                    await RefreshGate.WaitAsync(leaseToken).ConfigureAwait(false);
                    try
                    {
                        if (TryGetCachedCatalog(fingerprint, out cachedModels))
                        {
                            return TryResolve(cachedModels, model, out cachedContext)
                                ? new CodexOAuthContextResolution(cachedContext, IsLive: true)
                                : fallback;
                        }

                        using var request = new HttpRequestMessage(HttpMethod.Get, CatalogUri);
                        ApplyRequestHeaders(request, accessToken);
                        using var requestCancellation =
                            CancellationTokenSource.CreateLinkedTokenSource(leaseToken);
                        requestCancellation.CancelAfter(NetworkTimeout);
                        using var response = await httpClient.SendAsync(
                                request,
                                HttpCompletionOption.ResponseHeadersRead,
                                requestCancellation.Token)
                            .ConfigureAwait(false);
                        if (!response.IsSuccessStatusCode)
                        {
                            return fallback;
                        }

                        await using var stream = await response.Content
                            .ReadAsStreamAsync(requestCancellation.Token)
                            .ConfigureAwait(false);
                        using var document = await JsonDocument.ParseAsync(
                                stream,
                                cancellationToken: requestCancellation.Token)
                            .ConfigureAwait(false);
                        var models = ReadContextWindows(document.RootElement);
                        if (models.Count == 0)
                        {
                            return fallback;
                        }

                        Cache[fingerprint] = new CacheEntry(models, DateTimeOffset.UtcNow);
                        return TryResolve(models, model, out var liveContext)
                            ? new CodexOAuthContextResolution(liveContext, IsLive: true)
                            : fallback;
                    }
                    finally
                    {
                        RefreshGate.Release();
                    }
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return fallback;
        }
        catch (Exception exception) when (
            exception is HttpRequestException
                or JsonException
                or IOException
                or InvalidOperationException
                or ObjectDisposedException)
        {
            return fallback;
        }
    }

    public static void ApplyRequestHeaders(
        HttpRequestMessage request,
        string accessToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.TryAddWithoutValidation("User-Agent", "codex_cli_rs/0.0.0 (LLATIA)");
        request.Headers.TryAddWithoutValidation("originator", "codex_cli_rs");
        var accountId = CodexResponsesProvider.TryReadChatGptAccountId(accessToken);
        if (!string.IsNullOrWhiteSpace(accountId))
        {
            request.Headers.TryAddWithoutValidation("ChatGPT-Account-ID", accountId);
        }
    }

    private static IReadOnlyDictionary<string, int> ReadContextWindows(JsonElement root)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (!root.TryGetProperty("models", out var models)
            || models.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var entry in models.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object
                || !entry.TryGetProperty("slug", out var slugElement)
                || slugElement.ValueKind != JsonValueKind.String
                || !entry.TryGetProperty("context_window", out var contextElement)
                || !contextElement.TryGetInt32(out var contextWindow)
                || contextWindow <= 0)
            {
                continue;
            }

            var slug = slugElement.GetString()?.Trim();
            if (!string.IsNullOrWhiteSpace(slug))
            {
                result[slug] = contextWindow;
            }
        }

        return result;
    }

    private static bool TryGetCachedCatalog(
        string fingerprint,
        out IReadOnlyDictionary<string, int> models)
    {
        models = new Dictionary<string, int>();
        if (!Cache.TryGetValue(fingerprint, out var cached))
        {
            return false;
        }

        if (DateTimeOffset.UtcNow - cached.FetchedAt >= CacheTimeToLive)
        {
            Cache.TryRemove(fingerprint, out _);
            return false;
        }

        models = cached.Models;
        return true;
    }

    private static bool TryResolve(
        IReadOnlyDictionary<string, int> models,
        string model,
        out int contextWindow)
    {
        var normalized = StripProviderPrefix(model);
        if (models.TryGetValue(normalized, out contextWindow))
        {
            return true;
        }

        foreach (var candidate in models)
        {
            if (candidate.Key.Equals(normalized, StringComparison.OrdinalIgnoreCase))
            {
                contextWindow = candidate.Value;
                return true;
            }
        }

        contextWindow = 0;
        return false;
    }

    private static string StripProviderPrefix(string model)
    {
        var normalized = model.Trim();
        var separator = normalized.LastIndexOf('/');
        return separator >= 0 && separator + 1 < normalized.Length
            ? normalized[(separator + 1)..]
            : normalized;
    }

    private static string Fingerprint(string accessToken)
    {
        var bytes = Encoding.UTF8.GetBytes(accessToken);
        try
        {
            var digest = SHA256.HashData(bytes);
            return Convert.ToHexString(digest.AsSpan(0, 8));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private sealed record CacheEntry(
        IReadOnlyDictionary<string, int> Models,
        DateTimeOffset FetchedAt);
}

public readonly record struct CodexOAuthContextResolution(
    int ContextWindow,
    bool IsLive);
