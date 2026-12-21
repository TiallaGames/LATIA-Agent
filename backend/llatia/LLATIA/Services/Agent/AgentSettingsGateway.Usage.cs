using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Providers;

namespace LLATIA.Services.Agent;

public sealed partial class AgentSettingsGateway
{
    private static readonly TimeSpan ProviderUsageCacheLifetime = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ProviderUsageRequestTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan ProviderUsageManualRefreshInterval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ProviderUsageRateLimitFallback = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ProviderUsageRateLimitMaximum = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, AgentProviderUsageSnapshot> _providerUsageCache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ProviderUsageRefreshThrottle> _providerUsageRefreshThrottles =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _providerUsageRefreshGate = new(1, 1);

    public async Task<AgentProviderUsageSnapshot> GetProviderUsageAsync(
        string provider,
        string model,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var normalizedProvider = string.IsNullOrWhiteSpace(provider)
            ? string.Empty
            : ProviderCatalog.Normalize(provider);
        var providerName = ResolveProviderDisplayName(normalizedProvider);
        if (!SupportsPlanUsage(normalizedProvider))
        {
            return UnavailableUsage(
                normalizedProvider,
                providerName,
                "not_supported",
                "This provider does not publish subscription usage to LLATIA.");
        }

        var cacheKey = normalizedProvider;
        if (!forceRefresh
            && _providerUsageCache.TryGetValue(cacheKey, out var cached)
            && DateTimeOffset.UtcNow - cached.FetchedAt <= ProviderUsageCacheLifetime)
        {
            return cached;
        }

        var now = DateTimeOffset.UtcNow;
        if (TryGetProviderUsageRefreshThrottle(cacheKey, now, out var throttle))
        {
            return UsageRefreshThrottled(cacheKey, normalizedProvider, providerName, throttle);
        }

        await _providerUsageRefreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!forceRefresh
                && _providerUsageCache.TryGetValue(cacheKey, out cached)
                && DateTimeOffset.UtcNow - cached.FetchedAt <= ProviderUsageCacheLifetime)
            {
                return cached;
            }

            now = DateTimeOffset.UtcNow;
            if (TryGetProviderUsageRefreshThrottle(cacheKey, now, out throttle))
            {
                return UsageRefreshThrottled(cacheKey, normalizedProvider, providerName, throttle);
            }

            try
            {
                var configuration = await LoadAsync(cancellationToken).ConfigureAwait(false);
                var resolved = await CreateDesktopProviderResolver(configuration)
                    .ResolveAsync(
                        new ProviderResolutionRequest
                        {
                            Provider = normalizedProvider,
                            Model = string.IsNullOrWhiteSpace(model) ? null : model.Trim(),
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
                var snapshot = await FetchProviderUsageAsync(
                        normalizedProvider,
                        providerName,
                        resolved,
                        cancellationToken)
                    .ConfigureAwait(false);
                _providerUsageCache[cacheKey] = snapshot;
                _providerUsageRefreshThrottles[cacheKey] = new ProviderUsageRefreshThrottle(
                    DateTimeOffset.UtcNow + ProviderUsageManualRefreshInterval,
                    IsRateLimited: false);
                return snapshot;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return UsageRefreshFailure(
                    cacheKey,
                    normalizedProvider,
                    providerName,
                    "Usage status timed out. Try refreshing again.");
            }
            catch (ProviderResolutionException exception)
            {
                var reason = exception.Code switch
                {
                    ProviderResolutionErrorCode.MissingCredential =>
                        "Connect this provider in Settings before checking plan usage.",
                    ProviderResolutionErrorCode.DisabledProvider =>
                        "This provider is disabled in Settings.",
                    _ => "The selected provider could not be resolved.",
                };
                return UsageRefreshFailure(cacheKey, normalizedProvider, providerName, reason);
            }
            catch (ProviderUsageRequestException exception)
            {
                if (exception.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    return RegisterProviderUsageRateLimit(
                        cacheKey,
                        normalizedProvider,
                        providerName,
                        exception.RetryAt);
                }

                return UsageRefreshFailure(
                    cacheKey,
                    normalizedProvider,
                    providerName,
                    DescribeUsageHttpFailure(exception.StatusCode));
            }
            catch (ModelProviderException exception)
            {
                if (exception.StatusCode == (int)HttpStatusCode.TooManyRequests)
                {
                    return RegisterProviderUsageRateLimit(
                        cacheKey,
                        normalizedProvider,
                        providerName,
                        exception.RetryAt);
                }

                return UsageRefreshFailure(
                    cacheKey,
                    normalizedProvider,
                    providerName,
                    "Usage status could not be refreshed. Try again shortly.");
            }
            catch (Exception exception) when (
                exception is HttpRequestException
                    or JsonException
                    or IOException
                    or InvalidOperationException
                    or ObjectDisposedException)
            {
                return UsageRefreshFailure(
                    cacheKey,
                    normalizedProvider,
                    providerName,
                    "Usage status could not be refreshed. Check the connection and try again.");
            }
        }
        finally
        {
            _providerUsageRefreshGate.Release();
        }
    }

    private async Task<AgentProviderUsageSnapshot> FetchProviderUsageAsync(
        string provider,
        string providerName,
        ResolvedProvider resolved,
        CancellationToken cancellationToken)
    {
        if (resolved.Credential is null)
        {
            return UnavailableUsage(
                provider,
                providerName,
                "not_authenticated",
                "Connect this provider in Settings before checking plan usage.");
        }

        if (CodexOAuthModelCatalog.IsCodexOAuthProvider(provider))
        {
            return await FetchCodexUsageAsync(
                    provider,
                    providerName,
                    resolved,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (string.Equals(provider, "anthropic", StringComparison.OrdinalIgnoreCase))
        {
            var isOAuth = await resolved.Credential.UseAsync(
                    static (material, _) => ValueTask.FromResult(IsAnthropicOAuthToken(material.Span)),
                    cancellationToken)
                .ConfigureAwait(false);
            if (!isOAuth)
            {
                return UnavailableUsage(
                    provider,
                    providerName,
                    "oauth_required",
                    "Claude plan limits require a Claude Code OAuth sign-in. Anthropic API keys use pay-as-you-go billing.");
            }

            return await FetchClaudeUsageAsync(
                    provider,
                    providerName,
                    resolved.Credential,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (KimiEndpointPolicy.IsKimiProvider(provider))
        {
            if (!KimiEndpointPolicy.IsConfirmedCodingEndpoint(resolved.BaseUrl))
            {
                return UnavailableUsage(
                    provider,
                    providerName,
                    "kimi_code_required",
                    "Kimi plan limits are available for Kimi Code subscription keys. Moonshot API keys use API billing.");
            }

            return await FetchKimiCodeUsageAsync(
                    provider,
                    providerName,
                    resolved.Credential,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        return UnavailableUsage(
            provider,
            providerName,
            "not_supported",
            "This provider does not publish subscription usage to LLATIA.");
    }

    private async Task<AgentProviderUsageSnapshot> FetchCodexUsageAsync(
        string provider,
        string providerName,
        ResolvedProvider resolved,
        CancellationToken cancellationToken)
    {
        var endpoint = ResolveCodexUsageEndpoint(resolved.BaseUrl);
        var payload = await ReadUsagePayloadAsync(
                endpoint,
                resolved.Credential!,
                static (request, secret) => CodexOAuthModelCatalog.ApplyRequestHeaders(request, secret),
                cancellationToken)
            .ConfigureAwait(false);
        return ParseCodexUsage(provider, providerName, payload);
    }

    private async Task<AgentProviderUsageSnapshot> FetchClaudeUsageAsync(
        string provider,
        string providerName,
        ProviderCredential credential,
        CancellationToken cancellationToken)
    {
        var payload = await ReadUsagePayloadAsync(
                new Uri("https://api.anthropic.com/api/oauth/usage", UriKind.Absolute),
                credential,
                static (request, secret) =>
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
                    request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
                    request.Headers.TryAddWithoutValidation("anthropic-beta", "oauth-2025-04-20");
                    request.Headers.TryAddWithoutValidation("user-agent", "claude-code/2.1.207 (external, cli; LLATIA)");
                    request.Headers.TryAddWithoutValidation("x-app", "cli");
                },
                cancellationToken)
            .ConfigureAwait(false);
        return ParseClaudeUsage(provider, providerName, payload);
    }

    private async Task<AgentProviderUsageSnapshot> FetchKimiCodeUsageAsync(
        string provider,
        string providerName,
        ProviderCredential credential,
        CancellationToken cancellationToken)
    {
        var payload = await ReadUsagePayloadAsync(
                new Uri(KimiEndpointPolicy.CodingOpenAiBaseUrl + "/usages", UriKind.Absolute),
                credential,
                static (request, secret) =>
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret),
                cancellationToken)
            .ConfigureAwait(false);
        return ParseKimiCodeUsage(provider, providerName, payload);
    }

    private async Task<JsonObject> ReadUsagePayloadAsync(
        Uri endpoint,
        ProviderCredential credential,
        Action<HttpRequestMessage, string> applyAuthentication,
        CancellationToken cancellationToken)
    {
        return await credential.UseAsync(
                async (material, leaseToken) =>
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
                    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    applyAuthentication(request, new string(material.Span));
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(leaseToken);
                    timeout.CancelAfter(ProviderUsageRequestTimeout);
                    using var response = await AccountHttpClient.SendAsync(
                            request,
                            HttpCompletionOption.ResponseHeadersRead,
                            timeout.Token)
                        .ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                    {
                        throw new ProviderUsageRequestException(
                            response.StatusCode,
                            ReadUsageRetryAt(response));
                    }

                    await using var stream = await response.Content
                        .ReadAsStreamAsync(timeout.Token)
                        .ConfigureAwait(false);
                    var node = await JsonNode.ParseAsync(
                            stream,
                            cancellationToken: timeout.Token)
                        .ConfigureAwait(false);
                    return node as JsonObject
                           ?? throw new JsonException("Provider usage response must be a JSON object.");
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static AgentProviderUsageSnapshot ParseCodexUsage(
        string provider,
        string providerName,
        JsonObject root)
    {
        var now = DateTimeOffset.UtcNow;
        var windows = new List<AgentProviderUsageWindow>();
        if (root["rate_limit"] is JsonObject primaryRateLimit)
        {
            AppendCodexRateLimitWindows(windows, primaryRateLimit, string.Empty, now);
        }

        if (root["additional_rate_limits"] is JsonArray additional)
        {
            foreach (var item in additional.OfType<JsonObject>())
            {
                var name = FirstText(item, "limit_name", "metered_feature", "name");
                var rateLimit = item["rate_limit"] as JsonObject ?? item;
                AppendCodexRateLimitWindows(windows, rateLimit, name, now);
            }
        }
        else if (root["additional_rate_limits"] is JsonObject keyedAdditional)
        {
            foreach (var (name, node) in keyedAdditional)
            {
                if (node is not JsonObject item)
                {
                    continue;
                }

                var rateLimit = item["rate_limit"] as JsonObject ?? item;
                AppendCodexRateLimitWindows(windows, rateLimit, name, now);
            }
        }

        var details = new List<string>();
        if (root["rate_limit_reset_credits"] is JsonObject resetCredits
            && ReadDecimal(resetCredits["available_count"]) is { } availableCount
            && availableCount > 0)
        {
            details.Add($"Banked limit resets: {decimal.Truncate(availableCount):N0}");
        }

        if (root["credits"] is JsonObject credits
            && (ReadBoolean(credits["has_credits"]) == true || credits["balance"] is not null))
        {
            if (ReadBoolean(credits["unlimited"]) == true)
            {
                details.Add("Usage credits: unlimited");
            }
            else if (ReadDecimal(credits["balance"]) is { } balance)
            {
                details.Add($"Usage credits: ${balance:0.00} remaining");
            }
        }

        if (root["spend_control"] is JsonObject spendControl
            && ReadBoolean(spendControl["reached"]) == true)
        {
            details.Add("Monthly spending limit reached");
        }

        var snapshot = new AgentProviderUsageSnapshot(
            provider,
            providerName,
            "codex_usage_api",
            now,
            TitleCaseSlug(FirstText(root, "plan_type", "plan")),
            windows,
            details);
        return snapshot.IsAvailable
            ? snapshot
            : snapshot with { UnavailableReason = "OpenAI returned no plan usage windows for this account." };
    }

    private static void AppendCodexRateLimitWindows(
        ICollection<AgentProviderUsageWindow> target,
        JsonObject rateLimit,
        string limitName,
        DateTimeOffset now)
    {
        AppendCodexWindow(target, rateLimit["primary_window"] as JsonObject, "primary", limitName, now);
        AppendCodexWindow(target, rateLimit["secondary_window"] as JsonObject, "secondary", limitName, now);
    }

    private static void AppendCodexWindow(
        ICollection<AgentProviderUsageWindow> target,
        JsonObject? window,
        string lane,
        string limitName,
        DateTimeOffset now)
    {
        if (window is null || ReadDouble(window["used_percent"]) is not { } usedPercent)
        {
            return;
        }

        var durationSeconds = ReadDecimal(window["limit_window_seconds"]);
        var baseLabel = FormatDurationLabel(durationSeconds, lane);
        var prettyName = TitleCaseSlug(limitName);
        var label = prettyName.Length == 0
            ? baseLabel
            : lane == "secondary"
                ? $"Weekly · {prettyName}"
                : $"{prettyName} · {baseLabel}";
        var resetsAt = ReadDateTime(window["reset_at"])
                       ?? ReadRelativeReset(window["reset_after_seconds"], now);
        target.Add(new AgentProviderUsageWindow(
            $"codex:{lane}:{limitName}:{target.Count}",
            label,
            ClampPercent(usedPercent),
            resetsAt));
    }

    private static AgentProviderUsageSnapshot ParseClaudeUsage(
        string provider,
        string providerName,
        JsonObject root)
    {
        var now = DateTimeOffset.UtcNow;
        var windows = new List<AgentProviderUsageWindow>();
        foreach (var (key, node) in root)
        {
            if (node is not JsonObject window
                || ReadDouble(window["utilization"]) is not { } utilization)
            {
                continue;
            }

            var usedPercent = utilization <= 1d ? utilization * 100d : utilization;
            windows.Add(new AgentProviderUsageWindow(
                "claude:" + key,
                FormatClaudeWindowLabel(key),
                ClampPercent(usedPercent),
                ReadDateTime(window["resets_at"])
                ?? ReadDateTime(window["reset_at"])));
        }

        var details = new List<string>();
        if (root["extra_usage"] is JsonObject extraUsage
            && ReadBoolean(extraUsage["is_enabled"]) == true)
        {
            var currency = FirstText(extraUsage, "currency");
            var used = ReadDecimal(extraUsage["used_credits"]);
            var limit = ReadDecimal(extraUsage["monthly_limit"]);
            if (used is not null && limit is not null)
            {
                details.Add($"Extra usage: {FormatMoney(used.Value, currency)} / {FormatMoney(limit.Value, currency)}");
            }
            else if (used is not null)
            {
                details.Add($"Extra usage: {FormatMoney(used.Value, currency)} spent");
            }
            else
            {
                details.Add("Extra usage is enabled");
            }
        }

        var snapshot = new AgentProviderUsageSnapshot(
            provider,
            providerName,
            "claude_oauth_usage_api",
            now,
            TitleCaseSlug(FirstText(root, "plan_type", "subscription_type", "plan")),
            windows,
            details);
        return snapshot.IsAvailable
            ? snapshot
            : snapshot with { UnavailableReason = "Claude returned no plan usage windows for this account." };
    }

    private static AgentProviderUsageSnapshot ParseKimiCodeUsage(
        string provider,
        string providerName,
        JsonObject root)
    {
        var now = DateTimeOffset.UtcNow;
        var windows = new List<AgentProviderUsageWindow>();
        if (root["usage"] is JsonObject summary)
        {
            AppendKimiUsageWindow(
                windows,
                summary,
                name: FirstText(summary, "name"),
                duration: 1,
                unit: "week",
                id: "kimi:summary");
        }

        if (root["limits"] is JsonArray limits)
        {
            var index = 0;
            foreach (var item in limits.OfType<JsonObject>())
            {
                if (item["detail"] is not JsonObject detail)
                {
                    continue;
                }

                var duration = ReadDecimal((item["window"] as JsonObject)?["duration"]);
                var unit = NormalizeKimiTimeUnit(FirstText(item["window"] as JsonObject, "timeUnit", "unit"));
                AppendKimiUsageWindow(
                    windows,
                    detail,
                    FirstText(item, "name"),
                    duration,
                    unit,
                    $"kimi:limit:{index++}");
            }
        }

        var details = new List<string>();
        AppendKimiWalletDetails(details, root["boosterWallet"] as JsonObject);
        var snapshot = new AgentProviderUsageSnapshot(
            provider,
            providerName,
            "kimi_code_usage_api",
            now,
            "Kimi Code",
            windows,
            details);
        return snapshot.IsAvailable
            ? snapshot
            : snapshot with { UnavailableReason = "Kimi Code returned no plan usage windows for this account." };
    }

    private static void AppendKimiUsageWindow(
        ICollection<AgentProviderUsageWindow> target,
        JsonObject detail,
        string name,
        decimal? duration,
        string unit,
        string id)
    {
        var used = ReadDecimal(detail["used"]);
        var limit = ReadDecimal(detail["limit"]);
        if (used is null && limit is null)
        {
            return;
        }

        var normalizedDuration = duration;
        var normalizedUnit = unit;
        if (normalizedUnit == "minute"
            && normalizedDuration is { } minutes
            && minutes >= 60
            && minutes % 60 == 0)
        {
            normalizedDuration = minutes / 60;
            normalizedUnit = "hour";
        }

        var baseLabel = FormatKimiWindowLabel(normalizedDuration, normalizedUnit);
        var prettyName = TitleCaseSlug(name);
        var label = prettyName.Length == 0
            ? baseLabel
            : baseLabel.StartsWith("Weekly", StringComparison.Ordinal)
                ? $"Weekly · {prettyName}"
                : $"{baseLabel} · {prettyName}";
        double? usedPercent = limit is > 0 && used is not null
            ? ClampPercent((double)(used.Value / limit.Value * 100m))
            : null;
        var countDetail = used is not null && limit is > 0
            ? $"{FormatCount(used.Value)} / {FormatCount(limit.Value)}"
            : string.Empty;
        target.Add(new AgentProviderUsageWindow(
            id,
            label,
            usedPercent,
            ReadDateTime(detail["resetTime"])
            ?? ReadDateTime(detail["reset_at"]),
            countDetail));
    }

    private static void AppendKimiWalletDetails(
        ICollection<string> target,
        JsonObject? wallet)
    {
        if (wallet?["balance"] is not JsonObject balance
            || !string.Equals(FirstText(balance, "type"), "BOOSTER", StringComparison.OrdinalIgnoreCase)
            || ReadDecimal(balance["amount"]) is not { } rawTotal
            || rawTotal <= 0)
        {
            return;
        }

        var currency = FirstText(wallet["monthlyChargeLimit"] as JsonObject, "currency");
        if (currency.Length == 0)
        {
            currency = FirstText(wallet["monthlyUsed"] as JsonObject, "currency");
        }
        if (currency.Length == 0)
        {
            currency = "USD";
        }

        var total = FixedPointKimiMoney(rawTotal);
        var remaining = ReadDecimal(balance["amountLeft"]) is { } rawRemaining
            ? FixedPointKimiMoney(rawRemaining)
            : 0m;
        target.Add($"Extra usage balance: {FormatMoney(remaining, currency)} / {FormatMoney(total, currency)}");

        var monthlyUsed = ReadMoney(wallet["monthlyUsed"] as JsonObject);
        var monthlyLimit = ReadMoney(wallet["monthlyChargeLimit"] as JsonObject);
        if (ReadBoolean(wallet["monthlyChargeLimitEnabled"]) == true && monthlyLimit is > 0)
        {
            target.Add($"Monthly extra usage: {FormatMoney(monthlyUsed ?? 0m, currency)} / {FormatMoney(monthlyLimit.Value, currency)}");
        }
        else if (monthlyUsed is > 0)
        {
            target.Add($"Monthly extra usage: {FormatMoney(monthlyUsed.Value, currency)}");
        }
    }

    private AgentProviderUsageSnapshot UsageRefreshFailure(
        string cacheKey,
        string provider,
        string providerName,
        string reason)
    {
        if (_providerUsageCache.TryGetValue(cacheKey, out var cached) && cached.IsAvailable)
        {
            return cached with { Warning = reason + " Showing the last successful update." };
        }

        return UnavailableUsage(provider, providerName, "refresh_failed", reason);
    }

    private AgentProviderUsageSnapshot RegisterProviderUsageRateLimit(
        string cacheKey,
        string provider,
        string providerName,
        DateTimeOffset? providerRetryAt)
    {
        var now = DateTimeOffset.UtcNow;
        var minimumRetryAt = now + ProviderUsageManualRefreshInterval;
        var maximumRetryAt = now + ProviderUsageRateLimitMaximum;
        var retryAt = providerRetryAt is { } candidate && candidate > now
            ? candidate
            : now + ProviderUsageRateLimitFallback;
        retryAt = retryAt < minimumRetryAt
            ? minimumRetryAt
            : retryAt > maximumRetryAt
                ? maximumRetryAt
                : retryAt;
        var throttle = new ProviderUsageRefreshThrottle(retryAt, IsRateLimited: true);
        _providerUsageRefreshThrottles[cacheKey] = throttle;
        return UsageRefreshThrottled(cacheKey, provider, providerName, throttle);
    }

    private bool TryGetProviderUsageRefreshThrottle(
        string cacheKey,
        DateTimeOffset now,
        out ProviderUsageRefreshThrottle throttle)
    {
        if (_providerUsageRefreshThrottles.TryGetValue(cacheKey, out var candidate)
            && candidate.RetryAt > now)
        {
            throttle = candidate;
            return true;
        }

        _providerUsageRefreshThrottles.TryRemove(cacheKey, out _);
        throttle = null!;
        return false;
    }

    private AgentProviderUsageSnapshot UsageRefreshThrottled(
        string cacheKey,
        string provider,
        string providerName,
        ProviderUsageRefreshThrottle throttle)
    {
        var prefix = throttle.IsRateLimited
            ? "Usage status is temporarily rate-limited."
            : "Usage was refreshed just now.";
        return UsageRefreshFailure(
            cacheKey,
            provider,
            providerName,
            $"{prefix} Refresh again {FormatUsageRefreshDelay(throttle.RetryAt)}.");
    }

    private static string FormatUsageRefreshDelay(DateTimeOffset retryAt)
    {
        var remaining = retryAt - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            return "now";
        }

        if (remaining.TotalMinutes < 1d)
        {
            return $"in {Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds))} sec";
        }

        if (remaining.TotalHours < 1d)
        {
            return $"in {Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes))} min";
        }

        return $"in {(int)remaining.TotalHours} h {Math.Max(1, remaining.Minutes)} min";
    }

    private static DateTimeOffset? ReadUsageRetryAt(HttpResponseMessage response)
    {
        var now = DateTimeOffset.UtcNow;
        if (response.Headers.RetryAfter?.Delta is { } delay && delay > TimeSpan.Zero)
        {
            return now + delay;
        }

        if (response.Headers.RetryAfter?.Date is { } date && date > now)
        {
            return date;
        }

        if (response.Headers.TryGetValues("anthropic-ratelimit-unified-reset", out var values))
        {
            foreach (var value in values)
            {
                if (DateTimeOffset.TryParse(
                        value,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                        out var parsed)
                    && parsed > now)
                {
                    return parsed;
                }
            }
        }

        return null;
    }

    private static AgentProviderUsageSnapshot UnavailableUsage(
        string provider,
        string providerName,
        string source,
        string reason)
        => new(
            provider,
            providerName,
            source,
            DateTimeOffset.UtcNow,
            string.Empty,
            [],
            [],
            reason);

    private static bool SupportsPlanUsage(string provider)
        => CodexOAuthModelCatalog.IsCodexOAuthProvider(provider)
           || string.Equals(provider, "anthropic", StringComparison.OrdinalIgnoreCase)
           || KimiEndpointPolicy.IsKimiProvider(provider);

    private static string ResolveProviderDisplayName(string provider)
        => ProviderCatalog.TryGet(provider, out var definition)
            ? definition.DisplayName
            : string.IsNullOrWhiteSpace(provider)
                ? "Provider"
                : TitleCaseSlug(provider);

    private static Uri ResolveCodexUsageEndpoint(string baseUrl)
    {
        var normalized = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (normalized.EndsWith("/codex", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[..^"/codex".Length];
        }

        var endpoint = normalized.Contains("/backend-api", StringComparison.OrdinalIgnoreCase)
            ? normalized + "/wham/usage"
            : normalized + "/api/codex/usage";
        return new Uri(endpoint, UriKind.Absolute);
    }

    private static bool IsAnthropicOAuthToken(ReadOnlySpan<char> token)
    {
        if (token.StartsWith("sk-ant-api".AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return token.StartsWith("sk-ant-".AsSpan(), StringComparison.OrdinalIgnoreCase)
               || token.StartsWith("eyJ".AsSpan(), StringComparison.Ordinal)
               || token.StartsWith("cc-".AsSpan(), StringComparison.OrdinalIgnoreCase);
    }

    private static string DescribeUsageHttpFailure(HttpStatusCode statusCode)
        => statusCode switch
        {
            HttpStatusCode.Unauthorized =>
                "The provider sign-in expired. Reconnect the account in Settings.",
            HttpStatusCode.Forbidden =>
                "This account does not currently expose plan usage, or its sign-in no longer has access.",
            HttpStatusCode.NotFound =>
                "This provider endpoint does not expose plan usage.",
            HttpStatusCode.TooManyRequests =>
                "Usage status is temporarily rate-limited. Try again shortly.",
            _ => $"Usage status could not be refreshed (HTTP {(int)statusCode}).",
        };

    private static string FormatDurationLabel(decimal? seconds, string lane)
    {
        if (seconds is > 0)
        {
            var duration = TimeSpan.FromSeconds((double)seconds.Value);
            if (Math.Abs(duration.TotalHours - 5d) < 0.05d)
            {
                return "5-hour limit";
            }
            if (Math.Abs(duration.TotalDays - 7d) < 0.05d)
            {
                return "Weekly limit";
            }
            if (duration.TotalDays >= 1d && duration.TotalDays % 1d < 0.001d)
            {
                return $"{duration.TotalDays:0}-day limit";
            }
            if (duration.TotalHours >= 1d && duration.TotalHours % 1d < 0.001d)
            {
                return $"{duration.TotalHours:0}-hour limit";
            }
        }

        return lane == "secondary" ? "Weekly limit" : "Session limit";
    }

    private static string FormatClaudeWindowLabel(string key)
    {
        var normalized = key.Trim().ToLowerInvariant();
        if (normalized == "five_hour")
        {
            return "5-hour limit";
        }
        if (normalized == "seven_day")
        {
            return "Weekly · all models";
        }
        if (normalized.StartsWith("seven_day_", StringComparison.Ordinal))
        {
            return "Weekly · " + TitleCaseSlug(normalized["seven_day_".Length..]);
        }

        return TitleCaseSlug(normalized);
    }

    private static string FormatKimiWindowLabel(decimal? duration, string unit)
    {
        if (duration is null || string.IsNullOrWhiteSpace(unit))
        {
            return "Plan limit";
        }

        if (unit == "week" && duration == 1)
        {
            return "Weekly · all models";
        }
        if (unit == "hour" && duration == 5)
        {
            return "5-hour limit";
        }

        var suffix = unit switch
        {
            "minute" => "minute",
            "hour" => "hour",
            "day" => "day",
            "week" => "week",
            _ => unit,
        };
        return $"{duration:0.#}-{suffix} limit";
    }

    private static string NormalizeKimiTimeUnit(string value)
        => value.Trim().ToUpperInvariant() switch
        {
            "TIME_UNIT_MINUTE" or "MINUTE" => "minute",
            "TIME_UNIT_HOUR" or "HOUR" => "hour",
            "TIME_UNIT_DAY" or "DAY" => "day",
            "TIME_UNIT_WEEK" or "WEEK" => "week",
            _ => string.Empty,
        };

    private static double ClampPercent(double value)
        => Math.Clamp(double.IsFinite(value) ? value : 0d, 0d, 100d);

    private static DateTimeOffset? ReadRelativeReset(JsonNode? node, DateTimeOffset now)
        => ReadDecimal(node) is { } seconds && seconds >= 0
            ? now.AddSeconds((double)seconds)
            : null;

    private static DateTimeOffset? ReadDateTime(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        if (ReadDecimal(node) is { } numeric)
        {
            try
            {
                return numeric > 10_000_000_000m
                    ? DateTimeOffset.FromUnixTimeMilliseconds(decimal.ToInt64(decimal.Truncate(numeric)))
                    : DateTimeOffset.FromUnixTimeSeconds(decimal.ToInt64(decimal.Truncate(numeric)));
            }
            catch (ArgumentOutOfRangeException)
            {
                return null;
            }
            catch (OverflowException)
            {
                return null;
            }
        }

        var text = ReadText(node);
        return DateTimeOffset.TryParse(
            text,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : null;
    }

    private static decimal? ReadDecimal(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }
        if (value.TryGetValue<decimal>(out var decimalValue))
        {
            return decimalValue;
        }
        if (value.TryGetValue<long>(out var longValue))
        {
            return longValue;
        }
        if (value.TryGetValue<double>(out var doubleValue) && double.IsFinite(doubleValue))
        {
            return (decimal)doubleValue;
        }
        return decimal.TryParse(
            ReadText(value),
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out var parsed)
            ? parsed
            : null;
    }

    private static double? ReadDouble(JsonNode? node)
        => ReadDecimal(node) is { } value ? (double)value : null;

    private static bool? ReadBoolean(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }
        if (value.TryGetValue<bool>(out var boolean))
        {
            return boolean;
        }
        return bool.TryParse(ReadText(value), out var parsed) ? parsed : null;
    }

    private static string ReadText(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return string.Empty;
        }
        if (value.TryGetValue<string>(out var text))
        {
            return text?.Trim() ?? string.Empty;
        }
        return value.ToJsonString().Trim('"').Trim();
    }

    private static string FirstText(JsonObject? value, params string[] keys)
    {
        if (value is null)
        {
            return string.Empty;
        }
        foreach (var key in keys)
        {
            var candidate = ReadText(value[key]);
            if (candidate.Length > 0)
            {
                return candidate;
            }
        }
        return string.Empty;
    }

    private static string TitleCaseSlug(string? value)
    {
        var normalized = (value ?? string.Empty)
            .Trim()
            .Replace('_', ' ')
            .Replace('-', ' ');
        if (normalized.Length == 0)
        {
            return string.Empty;
        }

        var result = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(normalized.ToLowerInvariant());
        return result
            .Replace("Gpt", "GPT", StringComparison.Ordinal)
            .Replace("Api", "API", StringComparison.Ordinal)
            .Replace("Oauth", "OAuth", StringComparison.Ordinal);
    }

    private static string FormatCount(decimal value)
    {
        var absolute = Math.Abs(value);
        return absolute switch
        {
            >= 1_000_000_000m => $"{value / 1_000_000_000m:0.##}B",
            >= 1_000_000m => $"{value / 1_000_000m:0.##}M",
            >= 1_000m => $"{value / 1_000m:0.##}K",
            _ => value.ToString("0.##", CultureInfo.InvariantCulture),
        };
    }

    private static decimal FixedPointKimiMoney(decimal rawValue)
    {
        var cents = rawValue / 1_000_000m;
        if (cents is > 0 and < 1)
        {
            cents = 1;
        }
        else
        {
            cents = decimal.Round(cents, 0, MidpointRounding.AwayFromZero);
        }
        return cents / 100m;
    }

    private static decimal? ReadMoney(JsonObject? money)
        => ReadDecimal(money?["priceInCents"]) is { } cents
            ? cents / 100m
            : null;

    private static string FormatMoney(decimal value, string currency)
    {
        var normalized = string.IsNullOrWhiteSpace(currency)
            ? "USD"
            : currency.Trim().ToUpperInvariant();
        return normalized switch
        {
            "USD" => $"${value:0.00}",
            "CNY" or "RMB" => $"¥{value:0.00}",
            "EUR" => $"€{value:0.00}",
            "GBP" => $"£{value:0.00}",
            _ => $"{value:0.00} {normalized}",
        };
    }

    private sealed record ProviderUsageRefreshThrottle(DateTimeOffset RetryAt, bool IsRateLimited);

    private sealed class ProviderUsageRequestException(
        HttpStatusCode statusCode,
        DateTimeOffset? retryAt) : Exception
    {
        public HttpStatusCode StatusCode { get; } = statusCode;

        public DateTimeOffset? RetryAt { get; } = retryAt;
    }
}
