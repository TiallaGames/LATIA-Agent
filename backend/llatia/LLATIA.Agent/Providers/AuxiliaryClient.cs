
using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.Config;

namespace LLATIA.Agent.Providers;

public sealed record AuxiliaryModelInfo(
    bool Available,
    string Provider,
    string Model,
    int ContextLength,
    string? UnavailableReason = null);

public sealed record AuxiliaryCompletionResult(
    string Text,
    string Reasoning,
    string FinishReason,
    string Provider,
    string Model,
    ModelUsage? Usage)
{
    public bool HasFinalText => !string.IsNullOrWhiteSpace(Text);

    public bool HasReasoning => !string.IsNullOrWhiteSpace(Reasoning);

    public bool IsComplete => string.Equals(FinishReason, "stop", StringComparison.OrdinalIgnoreCase);

    public bool IsOutputLimited => FinishReason is not null
        && (FinishReason.Equals("length", StringComparison.OrdinalIgnoreCase)
            || FinishReason.Equals("max_tokens", StringComparison.OrdinalIgnoreCase)
            || FinishReason.Equals("max_output_tokens", StringComparison.OrdinalIgnoreCase)
            || FinishReason.Equals("model_context_window_exceeded", StringComparison.OrdinalIgnoreCase));
}

public interface IAuxiliaryClient
{
    ValueTask<AuxiliaryModelInfo> ResolveAsync(
        string task,
        CancellationToken cancellationToken = default);

    Task<string> CompleteAsync(
        string task,
        IReadOnlyList<ModelMessage> messages,
        int? maxOutputTokens = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);

    Task<AuxiliaryCompletionResult> CompleteDetailedAsync(
        string task,
        IReadOnlyList<ModelMessage> messages,
        int? maxOutputTokens = null,
        TimeSpan? timeout = null,
        ReasoningConfiguration? reasoning = null,
        CancellationToken cancellationToken = default);
}

public class AuxiliaryUnavailableException : Exception
{
    public AuxiliaryUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

public sealed class AuxiliaryEmptyContentException : AuxiliaryUnavailableException
{
    public AuxiliaryEmptyContentException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

public sealed class AuxiliaryClient : IAuxiliaryClient
{
    public const int DefaultMaxOutputTokens = 8_192;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan CompressionTimeoutFloor = TimeSpan.FromSeconds(300);
    public static readonly TimeSpan DefaultTotalCeilingFloor = TimeSpan.FromSeconds(600);

    private readonly AgentConfigSnapshot _configuration;
    private readonly ProviderResolver _resolver;
    private readonly ModelMetadataCatalog _metadata;
    private readonly Func<ResolvedProvider, IModelProvider> _providerFactory;
    private readonly string? _inheritedProvider;
    private readonly string? _inheritedModel;
    private readonly ResolvedProvider? _pinnedProvider;
    private readonly int? _pinnedContextLength;

    private sealed record AuxiliaryRouteRequest(
        ProviderResolutionRequest Request,
        bool IsConfiguredFallback,
        TimeSpan? TimeoutOverride = null);

    private sealed record AuxiliaryRouteCandidate(
        ResolvedProvider Provider,
        bool IsConfiguredFallback,
        TimeSpan? TimeoutOverride = null);

    public AuxiliaryClient(
        AgentConfigSnapshot configuration,
        ProviderResolver resolver,
        ModelMetadataCatalog metadata,
        Func<ResolvedProvider, IModelProvider> providerFactory,
        string? inheritedProvider = null,
        string? inheritedModel = null,
        ResolvedProvider? pinnedProvider = null,
        int? pinnedContextLength = null)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
        _providerFactory = providerFactory ?? throw new ArgumentNullException(nameof(providerFactory));
        _inheritedProvider = string.IsNullOrWhiteSpace(inheritedProvider) ? null : inheritedProvider.Trim();
        _inheritedModel = string.IsNullOrWhiteSpace(inheritedModel) ? null : inheritedModel.Trim();
        _pinnedProvider = pinnedProvider;
        _pinnedContextLength = pinnedContextLength;
    }

    public AuxiliaryClient(
        AgentConfigSnapshot configuration,
        ProviderResolver resolver,
        ModelMetadataCatalog metadata,
        HttpClient httpClient)
        : this(configuration, resolver, metadata, resolved => CreateProvider(httpClient, resolved))
    {
    }

    public async ValueTask<AuxiliaryModelInfo> ResolveAsync(
        string task,
        CancellationToken cancellationToken = default)
    {
        ValidateTask(task);
        try
        {
            var candidates = await ResolveProviderCandidatesAsync(task, cancellationToken)
                .ConfigureAwait(false);
            var resolved = candidates[0].Provider;
            var configuredContext = _pinnedContextLength ?? ReadPositiveInt($"auxiliary.{task}.context_length");
            var metadata = await _metadata.ResolveAsync(
                resolved.ProviderId,
                resolved.Model,
                cancellationToken).ConfigureAwait(false);
            if (string.Equals(task, "vision", StringComparison.OrdinalIgnoreCase)
                && !metadata.SupportsVision)
            {
                return new AuxiliaryModelInfo(
                    false,
                    resolved.ProviderId,
                    resolved.Model,
                    configuredContext ?? metadata.ContextWindow,
                    "The configured auxiliary vision model does not advertise image input support.");
            }
            return new AuxiliaryModelInfo(
                true,
                resolved.ProviderId,
                resolved.Model,
                configuredContext ?? metadata.ContextWindow);
        }
        catch (Exception exception) when (
            exception is ProviderResolutionException
                or ArgumentException
                or NotSupportedException)
        {
            return new AuxiliaryModelInfo(
                false,
                string.Empty,
                string.Empty,
                0,
                SafeUnavailableReason(exception));
        }
    }

    public async Task<string> CompleteAsync(
        string task,
        IReadOnlyList<ModelMessage> messages,
        int? maxOutputTokens = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var completion = await CompleteCoreAsync(
                task,
                messages,
                maxOutputTokens,
                timeout,
                reasoning: null,
                requireFinalText: false,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var result = completion.HasFinalText ? completion.Text : completion.Reasoning;
        if (string.IsNullOrWhiteSpace(result))
        {
            throw new AuxiliaryEmptyContentException(
                $"Auxiliary task '{task}' returned no usable text.");
        }

        return result.Trim();
    }

    public Task<AuxiliaryCompletionResult> CompleteDetailedAsync(
        string task,
        IReadOnlyList<ModelMessage> messages,
        int? maxOutputTokens = null,
        TimeSpan? timeout = null,
        ReasoningConfiguration? reasoning = null,
        CancellationToken cancellationToken = default)
        => CompleteCoreAsync(
            task,
            messages,
            maxOutputTokens,
            timeout,
            reasoning,
            requireFinalText: true,
            cancellationToken: cancellationToken);

    private async Task<AuxiliaryCompletionResult> CompleteCoreAsync(
        string task,
        IReadOnlyList<ModelMessage> messages,
        int? maxOutputTokens,
        TimeSpan? timeout,
        ReasoningConfiguration? reasoning,
        bool requireFinalText,
        CancellationToken cancellationToken)
    {
        ValidateTask(task);
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count == 0)
        {
            throw new ArgumentException("An auxiliary call requires at least one message.", nameof(messages));
        }

        IReadOnlyList<AuxiliaryRouteCandidate> candidates;
        try
        {
            candidates = await ResolveProviderCandidatesAsync(task, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AuxiliaryUnavailableException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is ProviderResolutionException
                or ArgumentException
                or NotSupportedException)
        {
            throw new AuxiliaryUnavailableException(SafeUnavailableReason(exception), exception);
        }

        var idleTimeout = timeout ?? ResolveConfiguredTimeout(task);
        var blockedProviders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var attemptedRoutes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AuxiliaryTimeoutException? stalledCompression = null;
        AuxiliaryEmptyContentException? emptyContentFailure = null;
        Exception? lastFailure = null;
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var recoveringStalledCompression = stalledCompression is not null;
            if (recoveringStalledCompression && !candidate.IsConfiguredFallback)
            {
                continue;
            }

            var resolved = candidate.Provider;
            var routeKey = RouteKey(resolved);
            if (blockedProviders.Contains(resolved.ProviderId)
                || !attemptedRoutes.Add(routeKey))
            {
                continue;
            }

            var routeIdleTimeout = candidate.TimeoutOverride ?? idleTimeout;
            var routeTotalCeiling = ResolveTotalCeiling(task, routeIdleTimeout);
            var routeControls = ResolveRouteControls(
                task,
                candidate,
                maxOutputTokens,
                reasoning);

            try
            {
                var provider = _providerFactory(resolved)
                    ?? throw new AuxiliaryUnavailableException(
                        "The auxiliary provider factory returned null.");
                var completion = await CompleteRouteWithCompatibilityRetryAsync(
                        task,
                        resolved,
                        provider,
                        messages,
                        routeControls.MaxOutputTokens,
                        routeIdleTimeout,
                        routeTotalCeiling,
                        routeControls.Reasoning,
                        cancellationToken)
                    .ConfigureAwait(false);
                EnsureUsableCompletion(task, completion, requireFinalText);
                return completion;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (ModelProviderException exception)
            {
                if (IsEmptyProviderResponse(exception))
                {
                    var emptyResponse = new AuxiliaryEmptyContentException(
                        $"Auxiliary task '{task}' returned no usable provider response.",
                        exception);
                    if (recoveringStalledCompression)
                    {
                        throw BuildCompressionFallbackFailure(
                            task,
                            stalledCompression!,
                            emptyResponse);
                    }

                    emptyContentFailure ??= emptyResponse;
                    lastFailure = emptyResponse;
                    continue;
                }

                if (recoveringStalledCompression)
                {
                    throw BuildCompressionFallbackFailure(
                        task,
                        stalledCompression!,
                        exception);
                }

                lastFailure = exception;
                if (IsProviderWideFailure(exception))
                {
                    blockedProviders.Add(resolved.ProviderId);
                }
            }
            catch (AuxiliaryTimeoutException exception)
            {
                if (recoveringStalledCompression)
                {
                    throw BuildCompressionFallbackFailure(
                        task,
                        stalledCompression!,
                        exception);
                }

                if (string.Equals(task, "compression", StringComparison.OrdinalIgnoreCase)
                    && !candidate.IsConfiguredFallback
                    && candidates.Any(item => item.IsConfiguredFallback
                                              && !attemptedRoutes.Contains(RouteKey(item.Provider))))
                {
                    stalledCompression = exception;
                    continue;
                }

                throw;
            }
            catch (AuxiliaryEmptyContentException exception)
            {
                if (recoveringStalledCompression)
                {
                    throw BuildCompressionFallbackFailure(
                        task,
                        stalledCompression!,
                        exception);
                }

                emptyContentFailure ??= exception;
                lastFailure = exception;
            }
            catch (AuxiliaryUnavailableException exception)
            {
                if (recoveringStalledCompression)
                {
                    throw BuildCompressionFallbackFailure(
                        task,
                        stalledCompression!,
                        exception);
                }

                lastFailure = exception;
            }
            catch (Exception exception) when (
                exception is ArgumentException or NotSupportedException)
            {
                if (recoveringStalledCompression)
                {
                    throw BuildCompressionFallbackFailure(
                        task,
                        stalledCompression!,
                        exception);
                }

                lastFailure = exception;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (stalledCompression is not null)
        {
            throw stalledCompression;
        }

        if (emptyContentFailure is not null)
        {
            throw new AuxiliaryEmptyContentException(
                attemptedRoutes.Count <= 1
                    ? $"Auxiliary task '{task}' returned empty content."
                    : $"Auxiliary task '{task}' returned empty content and no fallback route produced a usable response.",
                lastFailure ?? emptyContentFailure);
        }

        throw new AuxiliaryUnavailableException(
            attemptedRoutes.Count == 0
                ? $"Auxiliary task '{task}' has no usable provider route."
                : $"Auxiliary task '{task}' failed across all configured routes.",
            lastFailure);
    }

    private async Task<AuxiliaryCompletionResult> CompleteRouteWithCompatibilityRetryAsync(
        string task,
        ResolvedProvider resolved,
        IModelProvider provider,
        IReadOnlyList<ModelMessage> messages,
        int? maxOutputTokens,
        TimeSpan idleTimeout,
        TimeSpan totalCeiling,
        ReasoningConfiguration? reasoning,
        CancellationToken cancellationToken)
    {
        var additionalParameters = ResolveExtraBody(task);
        var retryParameters = WithoutStructuredOutputFormat(additionalParameters);
        try
        {
            return await CompleteRouteAsync(
                    task,
                    resolved,
                    provider,
                    messages,
                    maxOutputTokens,
                    idleTimeout,
                    totalCeiling,
                    reasoning,
                    additionalParameters,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ModelProviderException exception) when (
            retryParameters is not null
            && IsStructuredOutputRejection(exception))
        {
            return await CompleteRouteAsync(
                    task,
                    resolved,
                    provider,
                    messages,
                    maxOutputTokens,
                    idleTimeout,
                    totalCeiling,
                    reasoning,
                    retryParameters,
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public TimeSpan GetConfiguredTimeout(string task)
    {
        ValidateTask(task);
        return ResolveConfiguredTimeout(task);
    }

    private async Task<AuxiliaryCompletionResult> CompleteRouteAsync(
        string task,
        ResolvedProvider resolved,
        IModelProvider provider,
        IReadOnlyList<ModelMessage> messages,
        int? maxOutputTokens,
        TimeSpan idleTimeout,
        TimeSpan totalCeiling,
        ReasoningConfiguration? reasoning,
        IReadOnlyDictionary<string, JsonNode?> additionalParameters,
        CancellationToken cancellationToken)
    {
        using var idleDeadline = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        using var totalDeadline = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            idleDeadline.Token,
            totalDeadline.Token);
        idleDeadline.CancelAfter(idleTimeout);
        totalDeadline.CancelAfter(totalCeiling);
        var text = new StringBuilder();
        var reasoningText = new StringBuilder();
        string? finishReason = null;
        var responseModel = resolved.Model;
        ModelUsage? usage = null;
        try
        {
            await foreach (var item in provider.StreamChatAsync(
                               new ModelChatRequest
                               {
                                   Model = resolved.Model,
                                   Messages = messages,
                                   MaxOutputTokens = maxOutputTokens
                                                     ?? (string.Equals(
                                                             task,
                                                             "compression",
                                                             StringComparison.OrdinalIgnoreCase)
                                                         ? null
                                                         : DefaultMaxOutputTokens),
                                   Temperature = ResolveTemperature(task),
                                   Reasoning = reasoning ?? (string.Equals(task, "compression", StringComparison.OrdinalIgnoreCase)
                                       ? DefaultCompressionReasoning(resolved) : null),
                                   AdditionalParameters = additionalParameters,
                               },
                               deadline.Token).ConfigureAwait(false))
            {
                if (IsSubstantiveProgress(item))
                {
                    idleDeadline.CancelAfter(idleTimeout);
                }

                switch (item)
                {
                    case ProviderFailureEvent failure:
                        throw failure.ToException();
                    case TextDeltaEvent delta:
                        text.Append(delta.Text);
                        break;
                    case ReasoningDeltaEvent delta:
                        reasoningText.Append(delta.Text);
                        break;
                    case UsageEvent usageEvent:
                        usage = usageEvent.Usage;
                        break;
                    case FinishEvent finish:
                        finishReason = finish.Reason;
                        if (!string.IsNullOrWhiteSpace(finish.Model))
                        {
                            responseModel = finish.Model.Trim();
                        }
                        break;
                }
            }
        }
        catch (OperationCanceledException exception) when (
            !cancellationToken.IsCancellationRequested
            && (idleDeadline.IsCancellationRequested || totalDeadline.IsCancellationRequested))
        {
            throw new AuxiliaryTimeoutException(
                totalDeadline.IsCancellationRequested
                    ? $"Auxiliary task '{task}' exceeded its "
                      + $"{totalCeiling.TotalSeconds:0}-second total ceiling."
                    : $"Auxiliary task '{task}' produced no substantive provider output for "
                      + $"{idleTimeout.TotalSeconds:0} seconds.",
                totalDeadline.IsCancellationRequested,
                exception);
        }

        return new AuxiliaryCompletionResult(
            text.ToString(),
            reasoningText.ToString(),
            finishReason?.Trim() ?? string.Empty,
            resolved.ProviderId,
            responseModel,
            usage);
    }

    private static bool IsSubstantiveProgress(ModelStreamEvent item)
        => item switch
        {
            TextDeltaEvent delta => !string.IsNullOrEmpty(delta.Text),
            ReasoningDeltaEvent delta => !string.IsNullOrEmpty(delta.Text),
            CommentaryDeltaEvent delta => !string.IsNullOrEmpty(delta.Text),
            ProviderProgressEvent progress => !string.IsNullOrEmpty(progress.Kind),
            ToolCallDeltaEvent delta =>
                !string.IsNullOrEmpty(delta.Id)
                || !string.IsNullOrEmpty(delta.Name)
                || !string.IsNullOrEmpty(delta.ArgumentsDelta)
                || !string.IsNullOrEmpty(delta.ArgumentsSnapshot)
                || HasSubstantiveJson(delta.InitialArguments),
            ProviderStateItemEvent state => state.Item.Count > 0,
            _ => false,
        };

    private static bool HasSubstantiveJson(JsonNode? node)
        => node switch
        {
            null => false,
            JsonObject value => value.Count > 0,
            JsonArray value => value.Count > 0,
            JsonValue value when value.TryGetValue<string>(out var text) =>
                !string.IsNullOrEmpty(text),
            JsonValue => true,
            _ => true,
        };

    private static void EnsureUsableCompletion(
        string task,
        AuxiliaryCompletionResult completion,
        bool requireFinalText)
    {
        if (!completion.HasFinalText && !completion.HasReasoning)
        {
            throw new AuxiliaryEmptyContentException(
                $"Auxiliary task '{task}' returned no usable text.");
        }

        if (!completion.IsComplete)
        {
            var detail = completion.IsOutputLimited
                ? "reached its output limit before producing a complete response"
                : string.IsNullOrWhiteSpace(completion.FinishReason)
                    ? "ended without a provider completion status"
                    : $"ended with status '{completion.FinishReason}'";
            throw new AuxiliaryUnavailableException(
                $"Auxiliary task '{task}' {detail}.");
        }

        if (requireFinalText && !completion.HasFinalText)
        {
            throw new AuxiliaryUnavailableException(
                $"Auxiliary task '{task}' returned reasoning without a final answer.");
        }

    }

    private async ValueTask<IReadOnlyList<AuxiliaryRouteCandidate>> ResolveProviderCandidatesAsync(
        string task,
        CancellationToken cancellationToken)
    {
        if (_pinnedProvider is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return [new AuxiliaryRouteCandidate(_pinnedProvider, IsConfiguredFallback: false)];
        }
        var requests = new List<AuxiliaryRouteRequest>
        {
            new(BuildPrimaryResolutionRequest(task), IsConfiguredFallback: false),
        };
        requests.AddRange(ReadFallbackRequests(task));
        if (_inheritedProvider is not null || _inheritedModel is not null)
        {
            requests.Add(new AuxiliaryRouteRequest(
                new ProviderResolutionRequest
                {
                    Provider = _inheritedProvider ?? "auto",
                    Model = _inheritedModel,
                },
                IsConfiguredFallback: false));
        }

        var resolved = new List<AuxiliaryRouteCandidate>(requests.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Exception? lastFailure = null;
        foreach (var route in requests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var provider = await _resolver.ResolveAsync(route.Request, cancellationToken)
                    .ConfigureAwait(false);
                if (seen.Add(RouteKey(provider)))
                {
                    resolved.Add(new AuxiliaryRouteCandidate(
                        provider,
                        route.IsConfiguredFallback,
                        route.TimeoutOverride));
                }
            }
            catch (Exception exception) when (
                exception is ProviderResolutionException
                    or ArgumentException
                    or NotSupportedException)
            {
                lastFailure = exception;
            }
        }

        if (resolved.Count == 0)
        {
            throw lastFailure
                  ?? new ProviderResolutionException(
                      ProviderResolutionErrorCode.NoProviderConfigured,
                      "auto",
                      "No auxiliary provider route is configured.");
        }

        return resolved;
    }

    private ProviderResolutionRequest BuildPrimaryResolutionRequest(string task)
    {
        var prefix = $"auxiliary.{task}.";
        var provider = ReadString(prefix + "provider");
        var model = ReadString(prefix + "model");
        if (string.Equals(model, "auto", StringComparison.OrdinalIgnoreCase))
        {
            model = null;
        }

        return new ProviderResolutionRequest
        {
            Provider = string.IsNullOrWhiteSpace(provider)
                ? _inheritedProvider ?? "auto"
                : provider,
            Model = model ?? _inheritedModel,
            BaseUrl = ReadString(prefix + "base_url"),
            ApiKey = ReadString(prefix + "api_key"),
        };
    }

    private CompressionRouteControls ResolveRouteControls(
        string task,
        AuxiliaryRouteCandidate candidate,
        int? callerMaxOutputTokens,
        ReasoningConfiguration? callerReasoning)
    {
        if (!string.Equals(task, "compression", StringComparison.OrdinalIgnoreCase)
            || candidate.IsConfiguredFallback)
        {
            return new CompressionRouteControls(callerMaxOutputTokens, callerReasoning);
        }

        var configuredProvider = ReadString("auxiliary.compression.provider");
        var configuredModel = ReadString("auxiliary.compression.model");
        if (string.IsNullOrWhiteSpace(configuredProvider)
            || string.Equals(configuredProvider, "auto", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(configuredModel)
            || string.Equals(configuredModel, "auto", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(
                ProviderCatalog.Normalize(configuredProvider),
                ProviderCatalog.Normalize(candidate.Provider.ProviderId),
                StringComparison.Ordinal)
            || !string.Equals(
                configuredModel,
                candidate.Provider.Model,
                StringComparison.OrdinalIgnoreCase))
        {
            return new CompressionRouteControls(callerMaxOutputTokens, callerReasoning);
        }

        if (!ReasoningConfigurationResolver.TryParse(
                _configuration.Resolve("auxiliary.compression.reasoning_effort"),
                out var configuredReasoning)
            || configuredReasoning.Enabled
            || callerReasoning is { Enabled: true })
        {
            return new CompressionRouteControls(callerMaxOutputTokens, callerReasoning);
        }

        var configuredCap = ReadPositiveInt("auxiliary.compression.max_output_tokens");
        return new CompressionRouteControls(
            callerMaxOutputTokens is { } runtimeCap && configuredCap is { } userCap
                ? Math.Min(runtimeCap, userCap)
                : callerMaxOutputTokens ?? configuredCap,
            callerReasoning ?? ReasoningConfiguration.Disabled);
    }

    private ReasoningConfiguration? DefaultCompressionReasoning(ResolvedProvider provider)
    {
        var configured = _configuration.Resolve("auxiliary.compression.reasoning_effort");
        if (!(configured is string text && string.Equals(text, "auto", StringComparison.OrdinalIgnoreCase))
            && ReasoningConfigurationResolver.TryParse(configured, out var parsed)) return parsed;
        return Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out var endpoint) && endpoint.IsLoopback
            ? ReasoningConfiguration.Disabled : null;
    }

    private TimeSpan ResolveConfiguredTimeout(string task)
    {
        var seconds = ReadPositiveDouble($"auxiliary.{task}.timeout")
            ?? (task == "compression"
                ? 120
                : task == "vision"
                    ? 120
                    : DefaultTimeout.TotalSeconds);
        var configured = TimeSpan.FromSeconds(Math.Min(seconds, 86_400));
        return task == "compression" && configured < CompressionTimeoutFloor
            ? CompressionTimeoutFloor
            : configured;
    }

    private TimeSpan ResolveTotalCeiling(string task, TimeSpan idleTimeout)
    {
        var configuredSeconds = task == "compression"
            ? ReadPositiveDouble("compression.context_total_ceiling_seconds")
            : null;
        configuredSeconds ??= ReadPositiveDouble($"auxiliary.{task}.total_timeout")
            ?? ReadPositiveDouble($"auxiliary.{task}.total_ceiling");
        var floorSeconds = Math.Max(
            DefaultTotalCeilingFloor.TotalSeconds,
            idleTimeout.TotalSeconds * 4);
        return TimeSpan.FromSeconds(Math.Max(
            idleTimeout.TotalSeconds,
            configuredSeconds ?? floorSeconds));
    }

    private IReadOnlyList<AuxiliaryRouteRequest> ReadFallbackRequests(string task)
    {
        if (_configuration.Resolve($"auxiliary.{task}.fallback_chain") is not IEnumerable chain
            || chain is string)
        {
            return Array.Empty<AuxiliaryRouteRequest>();
        }

        var result = new List<AuxiliaryRouteRequest>();
        foreach (var entry in chain)
        {
            if (entry is not IDictionary mapping)
            {
                continue;
            }

            var provider = ReadMappingString(mapping, "provider");
            if (string.IsNullOrWhiteSpace(provider))
            {
                continue;
            }

            var model = ReadMappingString(mapping, "model");
            if (string.Equals(model, "auto", StringComparison.OrdinalIgnoreCase))
            {
                model = null;
            }

            var timeoutSeconds = ReadMappingPositiveDouble(mapping, "timeout");
            result.Add(new AuxiliaryRouteRequest(
                new ProviderResolutionRequest
                {
                    Provider = provider,
                    Model = model,
                    BaseUrl = ReadMappingString(mapping, "base_url"),
                    ApiKey = ReadMappingString(mapping, "api_key"),
                },
                IsConfiguredFallback: true,
                TimeoutOverride: timeoutSeconds is null
                    ? null
                    : TimeSpan.FromSeconds(Math.Min(timeoutSeconds.Value, 86_400))));
        }

        return result;
    }

    private IReadOnlyDictionary<string, JsonNode?> ResolveExtraBody(string task)
    {
        var raw = _configuration.Resolve($"auxiliary.{task}.extra_body");
        if (raw is not IDictionary mapping)
        {
            return new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        }

        var result = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in mapping)
        {
            var key = Convert.ToString(entry.Key, CultureInfo.InvariantCulture);
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            result[key] = JsonSerializer.SerializeToNode(entry.Value);
        }

        return result;
    }

    private static IReadOnlyDictionary<string, JsonNode?>? WithoutStructuredOutputFormat(
        IReadOnlyDictionary<string, JsonNode?> additionalParameters)
    {
        if (!additionalParameters.Keys.Any(
                key => string.Equals(
                    key,
                    "response_format",
                    StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        return additionalParameters
            .Where(pair => !string.Equals(
                pair.Key,
                "response_format",
                StringComparison.OrdinalIgnoreCase))
            .ToDictionary(
                pair => pair.Key,
                pair => pair.Value?.DeepClone(),
                StringComparer.Ordinal);
    }

    private static bool IsStructuredOutputRejection(ModelProviderException exception)
    {
        if (exception.StatusCode is not (null or 400 or 422))
        {
            return false;
        }

        var signal = exception.Message;
        if (signal.Contains("guided_grammar", StringComparison.OrdinalIgnoreCase)
            || signal.Contains("xgrammar", StringComparison.OrdinalIgnoreCase)
            || signal.Contains("compile_grammar_error", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (signal.Contains("extra inputs are not permitted", StringComparison.OrdinalIgnoreCase)
            && (signal.Contains("response_format", StringComparison.OrdinalIgnoreCase)
                || signal.Contains("output_config", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (signal.Contains("response_format", StringComparison.OrdinalIgnoreCase)
            && signal.Contains("unavailable", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return (signal.Contains("response_format", StringComparison.OrdinalIgnoreCase)
                || signal.Contains("output_config", StringComparison.OrdinalIgnoreCase))
               && (signal.Contains("not supported", StringComparison.OrdinalIgnoreCase)
                   || signal.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
                   || signal.Contains("unknown", StringComparison.OrdinalIgnoreCase)
                   || signal.Contains("unrecognized", StringComparison.OrdinalIgnoreCase));
    }

    private string? ReadString(string key)
    {
        var text = Convert.ToString(_configuration.Resolve(key), CultureInfo.InvariantCulture)?.Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private int? ReadPositiveInt(string key)
    {
        var value = _configuration.Resolve(key);
        return value switch
        {
            int number when number > 0 => number,
            long number when number is > 0 and <= int.MaxValue => (int)number,
            string text when int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
                             && number > 0 => number,
            _ => null,
        };
    }

    private double? ReadPositiveDouble(string key)
    {
        var value = _configuration.Resolve(key);
        if (value is double number && double.IsFinite(number) && number > 0)
        {
            return number;
        }

        var text = Convert.ToString(value, CultureInfo.InvariantCulture);
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number)
               && double.IsFinite(number)
               && number > 0
            ? number
            : null;
    }

    private static string? ReadMappingString(IDictionary mapping, string key)
    {
        foreach (DictionaryEntry entry in mapping)
        {
            if (!string.Equals(
                    Convert.ToString(entry.Key, CultureInfo.InvariantCulture),
                    key,
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = Convert.ToString(entry.Value, CultureInfo.InvariantCulture)?.Trim();
            return string.IsNullOrEmpty(value) ? null : value;
        }

        return null;
    }

    private static double? ReadMappingPositiveDouble(IDictionary mapping, string key)
    {
        var value = ReadMappingString(mapping, key);
        return double.TryParse(
                   value,
                   NumberStyles.Float,
               CultureInfo.InvariantCulture,
               out var number)
               && double.IsFinite(number)
               && number > 0
            ? number
            : null;
    }

    private static double? ResolveTemperature(string task)
        => string.Equals(task, "approval", StringComparison.OrdinalIgnoreCase)
           || string.Equals(
               task,
               LLATIA.Agent.Kanban.AuxiliaryKanbanGoalJudge.TaskName,
               StringComparison.OrdinalIgnoreCase)
           || string.Equals(
               task,
               LLATIA.Agent.Memory.AuxiliaryMemoryQueryRewriter.TaskName,
               StringComparison.OrdinalIgnoreCase)
            ? 0
            : string.Equals(task, "vision", StringComparison.OrdinalIgnoreCase)
                ? 0.1
                : null;

    private static string RouteKey(ResolvedProvider resolved)
        => string.Join(
            "\n",
            resolved.ProviderId.Trim(),
            resolved.Model.Trim(),
            resolved.BaseUrl.Trim());

    private sealed record CompressionRouteControls(
        int? MaxOutputTokens,
        ReasoningConfiguration? Reasoning);

    private static bool IsProviderWideFailure(ModelProviderException exception)
        => exception.StatusCode is 401 or 402 or 403;

    private static bool IsEmptyProviderResponse(ModelProviderException exception)
    {
        if (exception.Kind != ModelProviderErrorKind.ProtocolError)
        {
            return false;
        }

        var message = exception.Message.Trim();
        return message.EndsWith(
                   "returned an empty SSE stream.",
                   StringComparison.OrdinalIgnoreCase)
               || message.EndsWith(
                   "sent an invalid choice in the SSE stream.",
                   StringComparison.OrdinalIgnoreCase);
    }

    private static AuxiliaryTimeoutException BuildCompressionFallbackFailure(
        string task,
        AuxiliaryTimeoutException primaryTimeout,
        Exception fallbackFailure)
        => new(
            $"Auxiliary task '{task}' stalled on its primary route and its configured "
            + "fallback attempt also failed. The original context was preserved.",
            primaryTimeout.TotalCeilingReached
            || fallbackFailure is AuxiliaryTimeoutException { TotalCeilingReached: true },
            new AggregateException(primaryTimeout, fallbackFailure));

    private static IModelProvider CreateProvider(HttpClient httpClient, ResolvedProvider resolved)
        => resolved.ApiMode switch
        {
            ModelProviderApiMode.ChatCompletions => new OpenAiCompatProvider(httpClient, resolved),
            ModelProviderApiMode.AnthropicMessages => new AnthropicProvider(httpClient, resolved),
            ModelProviderApiMode.CodexResponses => new CodexResponsesProvider(httpClient, resolved),
            _ => throw new NotSupportedException("Unsupported auxiliary provider API mode."),
        };

    private static void ValidateTask(string task)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(task);
        if (task.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '_'))
        {
            throw new ArgumentException("Auxiliary task names may contain only letters, digits, and underscore.", nameof(task));
        }
    }

    private static string SafeUnavailableReason(Exception exception)
        => exception switch
        {
            ProviderResolutionException resolution =>
                $"Auxiliary provider resolution failed ({resolution.Code.ToString().ToLowerInvariant()}).",
            NotSupportedException => "The configured auxiliary API mode is not supported.",
            _ => "The configured auxiliary provider is unavailable.",
        };
}

public sealed class UnavailableAuxiliaryClient : IAuxiliaryClient
{
    public static UnavailableAuxiliaryClient Instance { get; } = new();

    private UnavailableAuxiliaryClient()
    {
    }

    public ValueTask<AuxiliaryModelInfo> ResolveAsync(
        string task,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new AuxiliaryModelInfo(
            false,
            string.Empty,
            string.Empty,
            0,
            "No auxiliary provider was supplied."));
    }

    public Task<string> CompleteAsync(
        string task,
        IReadOnlyList<ModelMessage> messages,
        int? maxOutputTokens = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
        => Task.FromException<string>(new AuxiliaryUnavailableException(
            "No auxiliary provider was supplied."));

    public Task<AuxiliaryCompletionResult> CompleteDetailedAsync(
        string task,
        IReadOnlyList<ModelMessage> messages,
        int? maxOutputTokens = null,
        TimeSpan? timeout = null,
        ReasoningConfiguration? reasoning = null,
        CancellationToken cancellationToken = default)
        => Task.FromException<AuxiliaryCompletionResult>(new AuxiliaryUnavailableException(
            "No auxiliary provider was supplied."));
}

public sealed class AuxiliaryTimeoutException : AuxiliaryUnavailableException
{
    public AuxiliaryTimeoutException(
        string message,
        bool totalCeilingReached,
        Exception? innerException = null)
        : base(message, innerException)
    {
        TotalCeilingReached = totalCeilingReached;
    }

    public bool TotalCeilingReached { get; }
}
