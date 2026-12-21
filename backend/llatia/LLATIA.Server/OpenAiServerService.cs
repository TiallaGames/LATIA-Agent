
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using LLATIA.Core.Agents;
using LLATIA.Core.Permissions;
using LLATIA.Core.Ai;
using LLATIA.Core.Ai.Routing;

namespace LLATIA.Server;

public sealed record ServerStartupError(int Port, string Message);

public sealed class OpenAiServerService : IHostedService, IAsyncDisposable
{
    private readonly IAiEngine _engine;
    private readonly IAiEngine? _agenticEngine;
    private readonly LLATIA.Core.Conversation.IConversationOrchestrator? _orchestrator;
    private readonly OpenAiServerOptions _options;
    private readonly ILogger<OpenAiServerService>? _log;
    private readonly IAgentTaskService? _agentTasks;
    private readonly IToolPermissionService? _permissions;
    private readonly LLATIA.Core.Memory.EmbeddingGateway? _embeddings;
    private readonly LLATIA.Core.Tokens.ITokenAccountingService? _tokens;
    private readonly LLATIA.Core.Ai.Resources.IInferenceResourceBudgetService? _resources;
    private readonly ILocalApiRateLimiter? _limiter;
    private readonly LLATIA.Core.Ai.Cancellation.IInferenceCancellationTracker? _cancellation;
    private readonly LLATIA.Core.Execution.IExecutionContextFactory? _executionContexts;
    private readonly IModelEndpointRegistry? _modelEndpoints;
    private readonly IAgentSessionApi? _sessionApi;
    private readonly LLATIA.Core.Api.ICompanionAgentApi? _companionApi;

    private WebApplication? _app;
    private int _currentPort;
    private volatile bool _disposed;
    private readonly SemaphoreSlim _runGate = new(1, 1);

    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };

    public OpenAiServerService(
        IAiEngine engine, OpenAiServerOptions options, ILogger<OpenAiServerService>? log = null,
        IAiEngine? agenticEngine = null, IAgentTaskService? agentTasks = null, IToolPermissionService? permissions = null,
        LLATIA.Core.Memory.EmbeddingGateway? embeddings = null,
        LLATIA.Core.Tokens.ITokenAccountingService? tokens = null,
        LLATIA.Core.Ai.Resources.IInferenceResourceBudgetService? resources = null,
        ILocalApiRateLimiter? limiter = null,
        LLATIA.Core.Ai.Cancellation.IInferenceCancellationTracker? cancellation = null,
        LLATIA.Core.Conversation.IConversationOrchestrator? orchestrator = null,
        Func<bool>? shuttingDown = null,
        LLATIA.Core.Api.ILocalApiSecurityGateway? securityGateway = null,
        LLATIA.Core.Execution.IExecutionContextFactory? executionContexts = null,
        IModelEndpointRegistry? modelEndpoints = null,
        IAgentSessionApi? sessionApi = null,
        LLATIA.Core.Api.ICompanionAgentApi? companionApi = null)
    {
        _security = securityGateway;
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _log = log;
        _agenticEngine = agenticEngine;
        _agentTasks = agentTasks;
        _permissions = permissions;
        _embeddings = embeddings;
        _tokens = tokens;
        _resources = resources;
        _limiter = limiter;
        _cancellation = cancellation;
        _executionContexts = executionContexts;
        _modelEndpoints = modelEndpoints;
        _sessionApi = sessionApi;
        _companionApi = companionApi;
        _orchestrator = orchestrator;
        _shuttingDown = shuttingDown;
    }

    private readonly Func<bool>? _shuttingDown;
    private readonly LLATIA.Core.Api.ILocalApiSecurityGateway? _security;

    public const string OrchestratedModelId = "tialla-auto";

    private static LLATIA.Core.Conversation.ConversationExecutionMode? ParseTiallaMode(string? mode)
        => (mode ?? "").Trim().ToLowerInvariant() switch
        {
            "chat" or "direct" => LLATIA.Core.Conversation.ConversationExecutionMode.DirectChat,
            "memory" => LLATIA.Core.Conversation.ConversationExecutionMode.ChatWithMemory,
            "web" => LLATIA.Core.Conversation.ConversationExecutionMode.ChatWithWebContext,
            "tools" or "agentic" => LLATIA.Core.Conversation.ConversationExecutionMode.AgenticTools,
            "research" => LLATIA.Core.Conversation.ConversationExecutionMode.Research,
            _ => null,
        };

    private static LLATIA.Core.Api.LocalApiRequestDescriptor DescribeRequest(
        HttpContext http, LLATIA.Core.Api.LocalApiEndpoint endpoint, string model = "",
        bool streaming = false, int messages = 0, int longestChars = 0, int tools = 0,
        int batch = 0, int requestedTokens = 0)
    {
        var auth = http.Request.Headers.Authorization.ToString();
        var key = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..].Trim() : null;
        var origin = http.Request.Headers.Origin.ToString();
        return new LLATIA.Core.Api.LocalApiRequestDescriptor
        {
            Endpoint = endpoint,
            ModelId = model,
            Streaming = streaming,
            MessageCount = messages,
            LongestMessageChars = longestChars,
            ToolSchemaCount = tools,
            EmbeddingBatchSize = batch,
            RequestedTokens = requestedTokens,
            PresentedKey = string.IsNullOrEmpty(key) ? null : key,
            RemoteAddress = http.Connection.RemoteIpAddress?.ToString() ?? "",
            Origin = string.IsNullOrEmpty(origin) ? null : origin,
            CorrelationId = http.Response.Headers["X-Correlation-Id"].ToString() is { Length: > 0 } cid ? cid : null,
        };
    }

    private IAiEngine SelectEngine(string? model)
        => _agenticEngine is not null
           && !string.IsNullOrEmpty(model)
           && string.Equals(model, _agenticEngine.ModelId, StringComparison.OrdinalIgnoreCase)
            ? _agenticEngine
            : _engine;

    public bool IsListening => _app is not null;

    public event Action<ServerStartupError>? StartupFailed;

    public event Action<bool>? ListeningChanged;

    private void RaiseStartupFailed(int port, string message)
    {
        _log?.LogWarning("[OpenAiServer] Startup failed on port {Port}: {Message}", port, message);
        try { StartupFailed?.Invoke(new ServerStartupError(port, message)); }
        catch {                                                }
    }

    public Task StartAsync(CancellationToken cancellationToken)
        => ApplyAsync(_options.Enabled, _options.Port, cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken)
        => ApplyAsync(enabled: false, _options.Port, cancellationToken);

    public async Task ApplyAsync(bool enabled, int port, CancellationToken cancellationToken = default)
    {
        if (_disposed) return;

        await _runGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (enabled)
            {
                if (_app is not null && _currentPort == port) return;
                if (_app is not null) await StopCoreAsync().ConfigureAwait(false);
                await StartCoreAsync(port, cancellationToken).ConfigureAwait(false);
            }
            else if (_app is not null)
            {
                await StopCoreAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _runGate.Release();
        }
    }

    private async Task StartCoreAsync(int port, CancellationToken ct)
    {
        if (NetworkGuard.IsPortInUse(port))
        {
            RaiseStartupFailed(port, $"Port {port} is already in use. Please choose a different port in Settings.");
            return;
        }

        WebApplication? app = null;
        try
        {
            var builder = WebApplication.CreateBuilder();

            var bindHost = _options.CompanionOnly ? "127.0.0.1"
                : _security?.Policy.Exposure.EffectiveHost(_options.Host) ?? _options.Host;
            if (!string.Equals(bindHost, _options.Host, StringComparison.OrdinalIgnoreCase))
                _log?.LogWarning("[OpenAiServer] Requested bind '{Requested}' is not loopback and non-loopback exposure is not enabled — binding to {Effective} instead.",
                    _options.Host, bindHost);
            builder.WebHost.UseUrls($"http://{bindHost}:{port}");
            builder.Logging.ClearProviders();

            app = builder.Build();

            if (_options.CompanionOnly)
            {
                app.Use(async (http, next) =>
                {
                    if (!http.Request.Path.StartsWithSegments("/api/companion/v1"))
                    {
                        http.Response.StatusCode = StatusCodes.Status404NotFound;
                        return;
                    }
                    await next().ConfigureAwait(false);
                });
            }

            if (_security is not null)
            {
                var security = _security;
                app.Use(async (httpContext, next) =>
                {
                    var origin = httpContext.Request.Headers.Origin.ToString();
                    if (HttpMethods.IsOptions(httpContext.Request.Method))
                    {
                        if (!string.IsNullOrEmpty(origin) && security.Policy.Cors.IsOriginAllowed(origin, authEnabled: true))
                        {
                            httpContext.Response.Headers.AccessControlAllowOrigin = origin;
                            httpContext.Response.Headers.AccessControlAllowHeaders = "Authorization, Content-Type";
                            httpContext.Response.Headers.AccessControlAllowMethods = "GET, POST, PATCH, DELETE, OPTIONS";
                            httpContext.Response.StatusCode = StatusCodes.Status204NoContent;
                        }
                        else httpContext.Response.StatusCode = StatusCodes.Status403Forbidden;
                        return;
                    }
                    if (!string.IsNullOrEmpty(origin) && security.Policy.Cors.IsOriginAllowed(origin, authEnabled: true))
                        httpContext.Response.Headers.AccessControlAllowOrigin = origin;
                    await next().ConfigureAwait(false);
                });
            }

            Func<string?> keyProvider = _options.ApiKeyProvider ?? (() => _options.ApiKey);
            Func<bool> usesGatewayKeys = () => _security?.UsesGatewayKeys == true;
            app.UseMiddleware<LocalBearerAuthMiddleware>(keyProvider, usesGatewayKeys);

            if (_security is not null)
            {
                var security = _security;
                app.Use(async (httpContext, next) =>
                {
                    if (!httpContext.Request.Path.StartsWithSegments("/api/sessions"))
                    {
                        await next().ConfigureAwait(false);
                        return;
                    }

                    var streaming = httpContext.Request.Path.Value?.EndsWith(
                        "/chat/stream",
                        StringComparison.OrdinalIgnoreCase) == true;
                    var request = DescribeRequest(
                        httpContext,
                        LLATIA.Core.Api.LocalApiEndpoint.Sessions,
                        streaming: streaming);
                    var decision = security.Evaluate(request);
                    if (!decision.Allowed)
                    {
                        httpContext.Response.StatusCode = decision.StatusCode;
                        await httpContext.Response.WriteAsJsonAsync(
                            new { error = new { message = decision.Message, type = decision.ErrorType } },
                            Json,
                            httpContext.RequestAborted).ConfigureAwait(false);
                        return;
                    }

                    security.RecordAccepted(decision, request, "sessions");
                    await next().ConfigureAwait(false);
                });
            }

            app.MapGet("/v1/models", (HttpContext http) =>
            {
                if (_security is not null)
                {
                    var decision = _security.Evaluate(DescribeRequest(http, LLATIA.Core.Api.LocalApiEndpoint.Models));
                    if (!decision.Allowed)
                        return Results.Json(new { error = new { message = decision.Message, type = decision.ErrorType } },
                            Json, statusCode: decision.StatusCode);
                    _security.RecordAccepted(decision, DescribeRequest(http, LLATIA.Core.Api.LocalApiEndpoint.Models), "models");
                }
                return Results.Json(BuildModelList(), Json);
            });
            app.MapGet("/v1/model_capabilities", (HttpContext http) =>
            {
                if (_security is not null)
                {
                    var request = DescribeRequest(http, LLATIA.Core.Api.LocalApiEndpoint.Models);
                    var decision = _security.Evaluate(request);
                    if (!decision.Allowed)
                        return Results.Json(new { error = new { message = decision.Message, type = decision.ErrorType } },
                            Json, statusCode: decision.StatusCode);
                    _security.RecordAccepted(decision, request, "model_capabilities");
                }
                return Results.Json(BuildModelCapabilityList(), Json);
            });
            app.MapPost("/v1/chat/completions", HandleChatCompletionsAsync);
            app.MapPost("/v1/embeddings", HandleEmbeddingsAsync);
            app.MapLlatiaSessionApi(_sessionApi, _engine.ModelId);
            app.MapCompanionApi(_companionApi, _security);

            await app.StartAsync(ct).ConfigureAwait(false);
            _app = app;
            _currentPort = port;
            _log?.LogInformation("[OpenAiServer] Listening on http://{Host}:{Port} (model: {Model}).", _options.Host, port, _engine.ModelId);
            try { ListeningChanged?.Invoke(true); } catch {                                                }
        }
        catch (Exception ex)
        {
            if (app is not null)
            {
                try { await app.DisposeAsync().ConfigureAwait(false); } catch {              }
            }
            _app = null;

            var message = NetworkGuard.IsAddressInUse(ex)
                ? $"Port {port} is already in use. Please choose a different port in Settings."
                : $"The local API server could not start on port {port}: {ex.Message}";
            RaiseStartupFailed(port, message);
        }
    }

    private async Task StopCoreAsync()
    {
        var app = _app;
        _app = null;
        if (app is null) return;
        try { await app.StopAsync().ConfigureAwait(false); } catch {                   }
        await app.DisposeAsync().ConfigureAwait(false);
        _log?.LogInformation("[OpenAiServer] Listener stopped (port {Port} released).", _currentPort);
        try { ListeningChanged?.Invoke(false); } catch {                                                }
    }

    private int _disposeStarted;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0) return;
        _disposed = true;
        await _runGate.WaitAsync().ConfigureAwait(false);
        try { if (_app is not null) await StopCoreAsync().ConfigureAwait(false); }
        finally { _runGate.Release(); _runGate.Dispose(); }
    }

    private const int MaxInlineMediaChars = 256 * 1024;

    private static void ApplyCorrelationHeader(HttpContext http)
    {
        try
        {
            string? incoming = http.Request.Headers.TryGetValue("X-Correlation-Id", out var values)
                ? values.ToString() : null;
            var policy = new LLATIA.Core.Correlation.CorrelationPropagationPolicy();
            var id = policy.IsValidExternalId(incoming)
                ? incoming!
                : LLATIA.Core.Correlation.CorrelationId.New().Value;
            http.Response.Headers["X-Correlation-Id"] = id;
            http.Items["CorrelationId"] = id;
        }
        catch {                                              }
    }

    private LLATIA.Core.Execution.ExecutionContextScope? BeginLocalApiExecutionContext(
        HttpContext http, LocalApiEndpointClass endpointClass, CancellationToken ct)
    {
        if (_executionContexts is null) return null;
        try
        {
            var correlationId = http.Items.TryGetValue("CorrelationId", out var value) ? value?.ToString() : null;
            var identity = LocalApiClientIdentity.From(
                http.Request.Headers.Authorization.ToString(),
                http.Connection.RemoteIpAddress?.ToString());
            return _executionContexts.BeginRoot(new LLATIA.Core.Execution.ExecutionContextOptions
            {
                Kind = LLATIA.Core.Execution.ExecutionContextKind.LocalApiRequest,
                Source = LLATIA.Core.Execution.ExecutionContextSource.LocalApi,
                CorrelationId = correlationId,
                Identity = identity.DisplayKey,
                ExternalCancellation = ct,
                Subsystem = "local-api/" + endpointClass.ToString().ToLowerInvariant(),
                Budget = LLATIA.Core.Execution.ExecutionContextBudget.DefaultFor(
                    LLATIA.Core.Execution.ExecutionContextKind.LocalApiRequest),
                Permission = LLATIA.Core.Execution.ExecutionPermissionSnapshot.Default,
            });
        }
        catch { return null; }
    }

    private async Task HandleEmbeddingsAsync(HttpContext http)
    {
        var ct = http.RequestAborted;

        ApplyCorrelationHeader(http);

        if (_embeddings is null)
        {
            await WriteErrorAsync(http, StatusCodes.Status503ServiceUnavailable,
                "Embeddings are not available on this host.", "service_unavailable");
            return;
        }

        if (_limiter is not null)
        {
            var size = _limiter.CheckBodySize(http.Request.ContentLength);
            if (!size.Allowed)
            {
                await WriteErrorAsync(http, StatusCodes.Status413PayloadTooLarge, size.Message, "invalid_request_error");
                return;
            }
        }
        var (embLimited, embPermit) = await AcquireApiPermitAsync(http, LocalApiEndpointClass.Embeddings).ConfigureAwait(false);
        if (embLimited) return;
        using var heldEmbPermit = embPermit;
        using var embExecutionScope = BeginLocalApiExecutionContext(http, LocalApiEndpointClass.Embeddings, ct);

        LLATIA.Server.EmbeddingsRequest? req;
        try
        {
            req = await JsonSerializer.DeserializeAsync<LLATIA.Server.EmbeddingsRequest>(http.Request.Body, Json, ct).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            await WriteErrorAsync(http, StatusCodes.Status400BadRequest, $"Malformed JSON: {ex.Message}", "invalid_request_error");
            return;
        }

        var inputs = new List<string>();
        if (req?.Input is not { } input)
        {
            await WriteErrorAsync(http, StatusCodes.Status400BadRequest, "'input' is required.", "invalid_request_error");
            return;
        }
        if (input.ValueKind == JsonValueKind.String)
        {
            inputs.Add(input.GetString() ?? string.Empty);
        }
        else if (input.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in input.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    await WriteErrorAsync(http, StatusCodes.Status400BadRequest,
                        "'input' array entries must be strings.", "invalid_request_error");
                    return;
                }
                inputs.Add(item.GetString() ?? string.Empty);
            }
        }
        else
        {
            await WriteErrorAsync(http, StatusCodes.Status400BadRequest,
                "'input' must be a string or an array of strings.", "invalid_request_error");
            return;
        }

        if (_security is not null)
        {
            var embDescriptor = DescribeRequest(http, LLATIA.Core.Api.LocalApiEndpoint.Embeddings,
                model: req.Model ?? "", batch: inputs.Count);
            var embDecision = _security.Evaluate(embDescriptor);
            if (!embDecision.Allowed)
            {
                await WriteErrorAsync(http, embDecision.StatusCode, embDecision.Message, embDecision.ErrorType);
                return;
            }
            _security.RecordAccepted(embDecision, embDescriptor, "embeddings");
        }

        if (req.EncodingFormat is { Length: > 0 } fmt && !string.Equals(fmt, "float", StringComparison.OrdinalIgnoreCase))
        {
            await WriteErrorAsync(http, StatusCodes.Status400BadRequest,
                "Only encoding_format 'float' is supported.", "invalid_request_error");
            return;
        }

        var result = await _embeddings.EmbedBatchAsync(
            new LLATIA.Core.Memory.EmbeddingRequest { Inputs = inputs, ModelOverride = req.Model }, ct).ConfigureAwait(false);

        if (!result.Success)
        {
            var unavailable = result.Error?.Contains("unavailable", StringComparison.OrdinalIgnoreCase) == true;
            await WriteErrorAsync(http,
                unavailable ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status400BadRequest,
                result.Error ?? "Embedding failed.",
                unavailable ? "service_unavailable" : "invalid_request_error");
            return;
        }

        var response = new LLATIA.Server.EmbeddingsResponse
        {
            Model = result.ModelId,
            Usage = result.Usage is { } usage
                ? new EmbeddingsUsage { PromptTokens = usage.PromptTokens, TotalTokens = usage.TotalTokens }
                : null,
        };
        foreach (var v in result.Vectors)
            response.Data.Add(new EmbeddingData { Embedding = v.Values, Index = v.Index });

        await http.Response.WriteAsJsonAsync(response, Json, ct).ConfigureAwait(false);
    }

    private ModelList BuildModelList()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var list = new ModelList();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(ModelInfo model)
        {
            if (string.IsNullOrWhiteSpace(model.Id) || !seen.Add(model.Id)) return;
            list.Data.Add(model);
        }

        Add(BuildModelInfo(_engine.ModelId, now, EndpointForPrimaryEngine()));
        if (_agenticEngine is not null && !string.Equals(_agenticEngine.ModelId, _engine.ModelId, StringComparison.OrdinalIgnoreCase))
            Add(BuildModelInfo(_agenticEngine.ModelId, now, GetEndpoint(ModelEndpointIds.AgenticLoop)));
        if (_orchestrator is not null)
            Add(BuildModelInfo(OrchestratedModelId, now, BuildOrchestratedDescriptor()));
        return list;
    }

    private ModelCapabilityList BuildModelCapabilityList()
    {
        var list = new ModelCapabilityList();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_modelEndpoints is not null)
        {
            try
            {
                foreach (var endpoint in _modelEndpoints.Endpoints)
                    AddCapabilityInfo(list, seen, endpoint, ModelIdForEndpoint(endpoint), IsSelectableEndpoint(endpoint.Id));
            }
            catch {                                                                    }
        }

        AddCapabilityInfo(list, seen, EndpointForPrimaryEngine(), _engine.ModelId, selectable: true);
        if (_agenticEngine is not null)
            AddCapabilityInfo(list, seen, GetEndpoint(ModelEndpointIds.AgenticLoop) ?? BuildFallbackAgenticDescriptor(), _agenticEngine.ModelId, selectable: true);
        if (_orchestrator is not null)
            AddCapabilityInfo(list, seen, BuildOrchestratedDescriptor(), OrchestratedModelId, selectable: true);
        return list;
    }

    private void AddCapabilityInfo(ModelCapabilityList list, HashSet<string> seen, ModelEndpointDescriptor? endpoint, string modelId, bool selectable)
    {
        if (endpoint is null || string.IsNullOrWhiteSpace(modelId)) return;
        var key = endpoint.Id + "\n" + modelId;
        if (!seen.Add(key)) return;
        list.Data.Add(new ModelCapabilityInfo
        {
            Id = modelId,
            EndpointId = endpoint.Id,
            DisplayName = endpoint.DisplayName,
            Provider = endpoint.Provider,
            ModelId = endpoint.ModelId,
            Capabilities = ToCapabilityNames(endpoint.Capabilities),
            Available = endpoint.IsAvailable,
            Selectable = selectable,
            Local = endpoint.IsLocal,
            LatencyClass = endpoint.LatencyClass.ToString(),
            CostClass = endpoint.CostClass.ToString(),
            ContextWindow = ContextWindowFor(endpoint.Id),
            Detail = endpoint.RedactedDetail,
        });
    }

    private ModelInfo BuildModelInfo(string id, long created, ModelEndpointDescriptor? endpoint)
    {
        endpoint ??= BuildFallbackPrimaryDescriptor();
        return new ModelInfo
        {
            Id = id,
            Created = created,
            OwnedBy = endpoint.IsLocal ? "llatia-local" : "llatia-provider",
            TiallaCapabilities = ToCapabilityNames(endpoint.Capabilities),
            TiallaEndpointId = endpoint.Id,
            TiallaProvider = endpoint.Provider,
            TiallaAvailable = endpoint.IsAvailable,
            TiallaLocal = endpoint.IsLocal,
            TiallaContextWindow = ContextWindowFor(endpoint.Id),
        };
    }

    private ModelEndpointDescriptor? EndpointForPrimaryEngine()
    {
        var logicalId = _engine.Kind == AiEngineKind.Cloud ? ModelEndpointIds.CloudChat : ModelEndpointIds.LocalChat;
        return GetEndpoint(logicalId) ?? BuildFallbackPrimaryDescriptor();
    }

    private ModelEndpointDescriptor? GetEndpoint(string endpointId) => _modelEndpoints?.Get(endpointId);

    private string ModelIdForEndpoint(ModelEndpointDescriptor endpoint) => endpoint.Id switch
    {
        ModelEndpointIds.LocalChat when _engine.Kind == AiEngineKind.Local => _engine.ModelId,
        ModelEndpointIds.CloudChat when _engine.Kind == AiEngineKind.Cloud => _engine.ModelId,
        ModelEndpointIds.AgenticLoop when _agenticEngine is not null => _agenticEngine.ModelId,
        _ => endpoint.ModelId,
    };

    private bool IsSelectableEndpoint(string endpointId) => endpointId switch
    {
        ModelEndpointIds.LocalChat => _engine.Kind == AiEngineKind.Local,
        ModelEndpointIds.CloudChat => _engine.Kind == AiEngineKind.Cloud,
        ModelEndpointIds.AgenticLoop => _agenticEngine is not null,
        _ => false,
    };

    private int? ContextWindowFor(string endpointId) =>
        endpointId is ModelEndpointIds.LocalChat or ModelEndpointIds.AgenticLoop or "orchestrated"
            ? _tokens?.CurrentContextWindow
            : null;

    private ModelEndpointDescriptor BuildFallbackPrimaryDescriptor()
    {
        var caps = ModelCapability.Chat | ModelCapability.Streaming;
        caps |= _engine.Kind == AiEngineKind.Local
            ? ModelCapability.Local | ModelCapability.ToolsPromptFallback
            : ModelCapability.Cloud;
        if (_engine is IAiStructuredEngine) caps |= ModelCapability.ToolsNative;
        return new ModelEndpointDescriptor
        {
            Id = _engine.Kind == AiEngineKind.Cloud ? ModelEndpointIds.CloudChat : ModelEndpointIds.LocalChat,
            DisplayName = _engine.Kind == AiEngineKind.Cloud ? "Cloud chat" : "Local chat model",
            Provider = _engine.Kind == AiEngineKind.Cloud ? "cloud" : "llamasharp",
            ModelId = _engine.ModelId,
            Capabilities = caps,
            IsLocal = _engine.Kind == AiEngineKind.Local,
            IsAvailable = _engine.IsReady,
            LatencyClass = ModelLatencyClass.Unknown,
            CostClass = _engine.Kind == AiEngineKind.Local ? ModelCostClass.Free : ModelCostClass.Unknown,
            RedactedDetail = _engine.IsReady ? "ready" : "not ready",
        };
    }

    private ModelEndpointDescriptor BuildFallbackAgenticDescriptor()
    {
        var caps = ModelCapability.Chat | ModelCapability.Local | ModelCapability.ToolsPromptFallback | ModelCapability.SeparateContext;
        return new ModelEndpointDescriptor
        {
            Id = ModelEndpointIds.AgenticLoop,
            DisplayName = "Agentic ReAct loop",
            Provider = "agentic-react",
            ModelId = _agenticEngine?.ModelId ?? "tialla-agentic-search",
            Capabilities = caps,
            IsLocal = true,
            IsAvailable = _agenticEngine?.IsReady == true,
            LatencyClass = ModelLatencyClass.Slow,
            CostClass = ModelCostClass.Free,
            RedactedDetail = _agenticEngine?.IsReady == true ? "ready" : "requires a loaded model",
        };
    }

    private ModelEndpointDescriptor BuildOrchestratedDescriptor()
    {
        var primary = EndpointForPrimaryEngine() ?? BuildFallbackPrimaryDescriptor();
        var agentic = GetEndpoint(ModelEndpointIds.AgenticLoop) ?? (_agenticEngine is null ? null : BuildFallbackAgenticDescriptor());
        var caps = primary.Capabilities | ModelCapability.Chat | ModelCapability.Streaming;
        if (agentic is not null) caps |= agentic.Capabilities;
        return new ModelEndpointDescriptor
        {
            Id = "orchestrated",
            DisplayName = "Tialla auto router",
            Provider = "conversation-orchestrator",
            ModelId = OrchestratedModelId,
            Capabilities = caps,
            IsLocal = primary.IsLocal && (agentic?.IsLocal ?? true),
            IsAvailable = primary.IsAvailable,
            LatencyClass = ModelLatencyClass.Balanced,
            CostClass = primary.CostClass,
            RedactedDetail = "routes each request to the allowed chat, memory, web, tools, or research path",
        };
    }

    private static List<string> ToCapabilityNames(ModelCapability capabilities)
    {
        var names = new List<string>();
        foreach (ModelCapability flag in Enum.GetValues<ModelCapability>())
        {
            if (flag == ModelCapability.None) continue;
            if (capabilities.HasFlag(flag)) names.Add(ToCapabilityName(flag));
        }
        return names;
    }

    private static string ToCapabilityName(ModelCapability capability) => capability switch
    {
        ModelCapability.ToolsNative => "tools_native",
        ModelCapability.ToolsPromptFallback => "tools_prompt_fallback",
        ModelCapability.AudioInput => "audio_input",
        ModelCapability.LongContext => "long_context",
        ModelCapability.SharedWeights => "shared_weights",
        ModelCapability.SeparateContext => "separate_context",
        ModelCapability.SupportsJsonMode => "json_mode",
        _ => capability.ToString().ToLowerInvariant(),
    };

    private async Task HandleChatCompletionsAsync(HttpContext http)
    {
        var ct = http.RequestAborted;

        ApplyCorrelationHeader(http);

        if (_shuttingDown?.Invoke() == true)
        {
            await WriteErrorAsync(http, StatusCodes.Status503ServiceUnavailable,
                "The server is shutting down; no new generation requests are accepted.", "service_unavailable");
            return;
        }

        if (_limiter is not null)
        {
            var size = _limiter.CheckBodySize(http.Request.ContentLength);
            if (!size.Allowed)
            {
                await WriteErrorAsync(http, StatusCodes.Status413PayloadTooLarge, size.Message, "invalid_request_error");
                return;
            }
        }

        ChatCompletionRequest? req;
        try
        {
            req = await JsonSerializer.DeserializeAsync<ChatCompletionRequest>(http.Request.Body, Json, ct).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            await WriteErrorAsync(http, StatusCodes.Status400BadRequest, $"Malformed JSON: {ex.Message}", "invalid_request_error");
            return;
        }

        if (req is null || req.Messages.Count == 0)
        {
            await WriteErrorAsync(http, StatusCodes.Status400BadRequest, "'messages' must be a non-empty array.", "invalid_request_error");
            return;
        }

        foreach (var m in req.Messages)
        {
            if (!m.TryGetMediaParts(MaxInlineMediaChars, out _, out var mediaError))
            {
                await WriteErrorAsync(http, StatusCodes.Status400BadRequest,
                    $"Unsupported or oversized media content: {mediaError}", "invalid_request_error");
                return;
            }
        }

        LLATIA.Core.Api.LocalApiDecision? apiDecision = null;
        if (_security is not null)
        {
            var longest = 0;
            foreach (var m in req.Messages)
                if (m.GetText() is { Length: > 0 } text && text.Length > longest) longest = text.Length;
            var descriptor = DescribeRequest(http, LLATIA.Core.Api.LocalApiEndpoint.Chat,
                model: req.Model ?? "", streaming: req.Stream, messages: req.Messages.Count,
                longestChars: longest, tools: req.Tools?.Count ?? 0, requestedTokens: req.MaxTokens ?? 0);
            apiDecision = _security.Evaluate(descriptor);
            if (!apiDecision.Allowed)
            {
                await WriteErrorAsync(http, apiDecision.StatusCode, apiDecision.Message, apiDecision.ErrorType);
                return;
            }
            _security.RecordAccepted(apiDecision, descriptor,
                string.Equals(req.Model, OrchestratedModelId, StringComparison.OrdinalIgnoreCase) ? "orchestrated"
                : _agenticEngine is not null && string.Equals(req.Model, _agenticEngine.ModelId, StringComparison.OrdinalIgnoreCase) ? "agentic"
                : "chat");
        }

        var engine = SelectEngine(req.Model);

        if (_orchestrator is not null &&
            (string.Equals(req.Model, OrchestratedModelId, StringComparison.OrdinalIgnoreCase) ||
             !string.IsNullOrWhiteSpace(req.TiallaMode)))
        {
            try
            {
                var lastUser = "";
                for (var i = req.Messages.Count - 1; i >= 0; i--)
                    if (string.Equals(req.Messages[i].Role, "user", StringComparison.OrdinalIgnoreCase) &&
                        req.Messages[i].GetText() is { Length: > 0 } t)
                    { lastUser = t; break; }

                var convPlan = _orchestrator.Plan(new LLATIA.Core.Conversation.ConversationRequest
                {
                    Prompt = lastUser,
                    Surface = "LocalApi",
                    ConversationId = "localapi",
                    HasConversationHistory = req.Messages.Count > 1,
                    NonInteractive = true,
                    ExplicitMode = ParseTiallaMode(req.TiallaMode),
                });

                var wantsToolTier = convPlan.Mode is LLATIA.Core.Conversation.ConversationExecutionMode.AgenticTools
                    or LLATIA.Core.Conversation.ConversationExecutionMode.Research
                    or LLATIA.Core.Conversation.ConversationExecutionMode.SubagentCoordination;
                if (wantsToolTier && apiDecision is not null
                    && !apiDecision.GrantedCapabilities.Contains(LLATIA.Core.Api.LocalApiCapability.AgenticTools)
                    && !apiDecision.GrantedCapabilities.Contains(LLATIA.Core.Api.LocalApiCapability.Research))
                    wantsToolTier = false;
                engine = wantsToolTier ? _agenticEngine ?? _engine : _engine;

                http.Response.Headers["x-tialla-mode"] =
                    $"{convPlan.Mode};{string.Join(",", convPlan.Reasons.Take(3).Select(r => r.Code))}";
            }
            catch { engine = _engine; }
        }

        var endpointClass = _agenticEngine is not null && ReferenceEquals(engine, _agenticEngine)
            ? LocalApiEndpointClass.Agentic : LocalApiEndpointClass.Chat;
        var (limited, apiPermit) = await AcquireApiPermitAsync(http, endpointClass).ConfigureAwait(false);
        if (limited) return;
        using var heldApiPermit = apiPermit;
        if (apiPermit is not null) http.Items["tialla.apiPermit"] = apiPermit;

        using var apiTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (_limiter is not null)
            apiTimeout.CancelAfter(TimeSpan.FromSeconds(
                req.Stream ? _limiter.Policy.StreamingTimeoutSeconds : _limiter.Policy.RequestTimeoutSeconds));
        ct = apiTimeout.Token;
        using var apiExecutionScope = BeginLocalApiExecutionContext(http, endpointClass, ct);

        var aiRequest = MapToEngineRequest(req, engine);
        var id = "chatcmpl-" + Guid.NewGuid().ToString("N");
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var model = string.IsNullOrEmpty(req.Model) ? engine.ModelId : req.Model!;

        AgentTaskId? apiTask = null;
        if (_agentTasks is not null && !ReferenceEquals(engine, _agenticEngine))
        {
            apiTask = _agentTasks.CreateTask(
                AgentTaskKind.LocalApiRequest, $"{model} ({(req.Stream ? "stream" : "json")})", "LocalApi").Id;
            _agentTasks.AddSource(apiTask.Value, new AgentTaskSource("model", model));
            _agentTasks.Start(apiTask.Value);
        }

        if (_permissions is not null && !ReferenceEquals(engine, _agenticEngine))
        {
            var verdict = await _permissions.EvaluateAsync(ToolPermissionRequest.Create(
                ToolPermissionCategory.LocalApi, "chat_completions", "Local API request", "model", model,
                ToolRiskLevel.Low, reason: "Serve a local OpenAI-compatible request", taskId: apiTask)).ConfigureAwait(false);
            if (!verdict.IsAllowed)
            {
                if (apiTask is { } deniedId) _agentTasks!.Fail(deniedId, $"Permission denied: {verdict.Reason}");
                await WriteErrorAsync(http, StatusCodes.Status403Forbidden, "Local API access denied by permission policy.", "permission_denied");
                return;
            }
        }

        if (req.Stream)
            await StreamCompletionAsync(http, engine, aiRequest, id, created, model,
                includeUsage: req.StreamOptions?.IncludeUsage == true, apiTask: apiTask, ct: ct).ConfigureAwait(false);
        else
            await WriteCompletionAsync(http, engine, aiRequest, id, created, model, apiTask, ct).ConfigureAwait(false);
    }

    private async Task<(bool Rejected, IDisposable? Lease)> AcquireLocalApiResourceLeaseAsync(
        HttpContext http, bool streaming)
    {
        var (admission, resourceLease) =
            _resources?.TryAdmit(new LLATIA.Core.Ai.Resources.InferenceResourceRequest(
                LLATIA.Core.Ai.Resources.InferenceResourceClass.LocalApiContext)
            {
                Label = streaming ? "chat.completions.stream" : "chat.completions",
                IsInteractive = true,
                LocalOnly = true,
            })
            ?? (null!, null!);

        if (admission is { AdvisoryOnly: false } &&
            admission.Kind is LLATIA.Core.Ai.Resources.InferenceAdmissionKind.Reject
                           or LLATIA.Core.Ai.Resources.InferenceAdmissionKind.Queue
                           or LLATIA.Core.Ai.Resources.InferenceAdmissionKind.RequireLowerContext
                           or LLATIA.Core.Ai.Resources.InferenceAdmissionKind.RequireModelReload
                           or LLATIA.Core.Ai.Resources.InferenceAdmissionKind.Unavailable)
        {
            resourceLease?.Dispose();
            await WriteErrorAsync(http, StatusCodes.Status503ServiceUnavailable,
                $"Local AI resources are busy: {admission.Reason}", "resource_exhausted");
            return (true, null);
        }

        return (false, resourceLease);
    }

    private async Task StreamCompletionAsync(
        HttpContext http, IAiEngine engine, AiChatRequest request, string id, long created, string model,
        bool includeUsage, AgentTaskId? apiTask, CancellationToken ct)
    {
        var (resourceRejected, resourceLease) = await AcquireLocalApiResourceLeaseAsync(http, streaming: true)
            .ConfigureAwait(false);
        if (resourceRejected) return;
        using var heldResourceLease = resourceLease;

        http.Response.Headers.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers["Connection"] = "keep-alive";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        await WriteChunkAsync(http, BuildChunk(id, created, model, role: "assistant", content: null, finish: null), ct).ConfigureAwait(false);

        var finish = AiFinishReason.EndOfSequence;
        Exception? failure = null;
        var streamedText = new StringBuilder();
        int? providerPromptTokens = null;
        int? providerCompletionTokens = null;
        int? providerTotalTokens = null;
        try
        {
            if (engine is IAiStructuredEngine structured)
            {
                await foreach (var chunk in structured.InferStructuredStreamAsync(request, ct).ConfigureAwait(false))
                {
                    if (chunk.TextDelta.Length > 0)
                    {
                        streamedText.Append(chunk.TextDelta);
                        await WriteChunkAsync(http, BuildChunk(id, created, model, role: null, content: chunk.TextDelta, finish: null), ct).ConfigureAwait(false);
                    }
                    if (chunk.IsFinal)
                    {
                        if (chunk.ToolCalls is { Count: > 0 } toolCalls)
                            await WriteChunkAsync(http, BuildChunk(id, created, model, role: null, content: null, finish: null, toolCalls: ToOpenAiToolCalls(toolCalls, includeIndex: true)), ct).ConfigureAwait(false);
                        finish = chunk.FinishReason ?? structured.LastFinishReason;
                        providerPromptTokens = chunk.PromptTokens;
                        providerCompletionTokens = chunk.CompletionTokens;
                        providerTotalTokens = chunk.TotalTokens;
                    }
                }
            }
            else if (AiPromptToolFallback.ShouldApply(request))
            {
                var fallbackRequest = AiPromptToolFallback.PrepareRequest(request);
                var raw = new StringBuilder();
                await foreach (var token in engine.InferStreamAsync(fallbackRequest, ct).ConfigureAwait(false))
                {
                    raw.Append(token);
                }

                var parsed = AiPromptToolFallback.ParseResponse(raw.ToString(), fallbackRequest.Tools);
                streamedText.Append(raw);
                if (parsed.HasToolCalls)
                {
                    await WriteChunkAsync(http, BuildChunk(
                        id, created, model, role: null, content: null, finish: null,
                        toolCalls: ToOpenAiToolCalls(parsed.ToolCalls, includeIndex: true)), ct).ConfigureAwait(false);
                    finish = AiFinishReason.ToolCalls;
                }
                else
                {
                    if (parsed.Text.Length > 0)
                    {
                        await WriteChunkAsync(http, BuildChunk(
                            id, created, model, role: null, content: parsed.Text, finish: null), ct).ConfigureAwait(false);
                    }
                    finish = engine.LastFinishReason;
                }
            }
            else
            {
                await foreach (var token in engine.InferStreamAsync(request, ct).ConfigureAwait(false))
                {
                    streamedText.Append(token);
                    await WriteChunkAsync(http, BuildChunk(id, created, model, role: null, content: token, finish: null), ct).ConfigureAwait(false);
                }
                finish = engine.LastFinishReason;
            }
        }
        catch (OperationCanceledException)
        {
            if (apiTask is { } cId) _agentTasks!.Cancel(cId, "Client disconnected");
            return;
        }
        catch (Exception ex)
        {
            failure = ex;
            _log?.LogWarning(ex, "[OpenAiServer] Streaming generation failed.");
        }

        await WriteChunkAsync(http, BuildChunk(id, created, model, role: null, content: null, finish: MapFinishReason(finish)), ct).ConfigureAwait(false);
        var usage = BuildApiUsage(request, streamedText.ToString(), providerPromptTokens, providerCompletionTokens, providerTotalTokens);
        RecordApiUsage(usage.PromptTokens, usage.CompletionTokens, usage.PromptMode, usage.CompletionMode, "chat.completions.stream");
        if (http.Items.TryGetValue("tialla.apiPermit", out var permitObj) && permitObj is LocalApiRequestPermit tokenPermit)
            tokenPermit.ReportTokens(usage.TotalTokens);
        if (includeUsage)
            await WriteChunkAsync(http, BuildUsageChunk(id, created, model, usage), ct).ConfigureAwait(false);
        await http.Response.WriteAsync("data: [DONE]\n\n", ct).ConfigureAwait(false);
        await http.Response.Body.FlushAsync(ct).ConfigureAwait(false);

        if (apiTask is { } tId)
        {
            if (failure is null) _agentTasks!.Complete(tId, "Streamed response");
            else _agentTasks!.Fail(tId, failure);
        }
    }

    private static async Task WriteChunkAsync(HttpContext http, ChatCompletionChunk chunk, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(chunk, Json);
        await http.Response.WriteAsync($"data: {payload}\n\n", ct).ConfigureAwait(false);
        await http.Response.Body.FlushAsync(ct).ConfigureAwait(false);
    }

    private static ChatCompletionChunk BuildChunk(string id, long created, string model, string? role, string? content, string? finish, List<ToolCall>? toolCalls = null) => new()
    {
        Id = id,
        Created = created,
        Model = model,
        Choices = { new ChunkChoice { Index = 0, Delta = new Delta { Role = role, Content = content, ToolCalls = toolCalls }, FinishReason = finish } }
    };

    private static ChatCompletionChunk BuildUsageChunk(string id, long created, string model, ApiUsageSnapshot usage) => new()
    {
        Id = id,
        Created = created,
        Model = model,
        Usage = new Usage
        {
            PromptTokens = usage.PromptTokens,
            CompletionTokens = usage.CompletionTokens,
            TotalTokens = usage.TotalTokens,
        },
    };

    private async Task WriteCompletionAsync(
        HttpContext http, IAiEngine engine, AiChatRequest request, string id, long created, string model,
        AgentTaskId? apiTask, CancellationToken ct)
    {
        var (resourceRejected, resourceLease) = await AcquireLocalApiResourceLeaseAsync(http, streaming: false)
            .ConfigureAwait(false);
        if (resourceRejected) return;
        using var heldResourceLease = resourceLease;

        string text;
        IReadOnlyList<AiToolCall> toolCalls = Array.Empty<AiToolCall>();
        AiFinishReason finishReason;
        int? providerPromptTokens = null;
        int? providerCompletionTokens = null;
        int? providerTotalTokens = null;
        string? completionAccountingText = null;
        try
        {
            if (engine is IAiStructuredEngine structured)
            {
                var structuredResponse = await structured.CompleteStructuredAsync(request, ct).ConfigureAwait(false);
                text = structuredResponse.Text;
                toolCalls = structuredResponse.ToolCalls;
                finishReason = structuredResponse.FinishReason;
                providerPromptTokens = structuredResponse.PromptTokens;
                providerCompletionTokens = structuredResponse.CompletionTokens;
                providerTotalTokens = structuredResponse.TotalTokens;
            }
            else if (AiPromptToolFallback.ShouldApply(request))
            {
                var fallbackRequest = AiPromptToolFallback.PrepareRequest(request);
                var raw = await engine.CompleteAsync(fallbackRequest, ct).ConfigureAwait(false);
                var parsed = AiPromptToolFallback.ParseResponse(raw, fallbackRequest.Tools);
                text = parsed.Text;
                toolCalls = parsed.ToolCalls;
                finishReason = parsed.HasToolCalls ? AiFinishReason.ToolCalls : engine.LastFinishReason;
                completionAccountingText = raw;
            }
            else
            {
                text = await engine.CompleteAsync(request, ct).ConfigureAwait(false);
                finishReason = engine.LastFinishReason;
            }
        }
        catch (OperationCanceledException)
        {
            var clientGone = http.RequestAborted.IsCancellationRequested;
            if (!clientGone)
            {
                _cancellation?.RecordRequested(LLATIA.Core.Ai.Cancellation.CancellationOrigin.RequestTimeout, "chat.completions");
                _cancellation?.RecordCompleted("chat.completions", cleanupOk: true, delayed: false);
                if (apiTask is { } tId) _agentTasks!.Cancel(tId, "Request timeout");
                await WriteErrorAsync(http, StatusCodes.Status408RequestTimeout,
                    "The request exceeded the configured time limit.", "timeout");
                return;
            }
            _cancellation?.RecordRequested(LLATIA.Core.Ai.Cancellation.CancellationOrigin.ApiClientDisconnected, "chat.completions");
            _cancellation?.RecordCompleted("chat.completions", cleanupOk: true, delayed: false);
            if (apiTask is { } cId) _agentTasks!.Cancel(cId, "Client disconnected");
            return;
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "[OpenAiServer] Generation failed.");
            if (apiTask is { } fId) _agentTasks!.Fail(fId, ex);
            await WriteErrorAsync(http, StatusCodes.Status500InternalServerError, ex.Message, "server_error");
            return;
        }

        var usage = BuildApiUsage(request, completionAccountingText ?? text, providerPromptTokens, providerCompletionTokens, providerTotalTokens);
        RecordApiUsage(usage.PromptTokens, usage.CompletionTokens, usage.PromptMode, usage.CompletionMode, "chat.completions");
        if (http.Items.TryGetValue("tialla.apiPermit", out var permitObj) && permitObj is LocalApiRequestPermit tokenPermit)
            tokenPermit.ReportTokens(usage.TotalTokens);
        var response = new ChatCompletionResponse
        {
            Id = id,
            Created = created,
            Model = model,
            Choices =
            {
                new MessageChoice
                {
                    Index = 0,
                    Message = new OpenAiMessage
                    {
                        Role = "assistant",
                        Content = JsonSerializer.SerializeToElement(text ?? string.Empty),
                        ToolCalls = toolCalls.Count > 0 ? ToOpenAiToolCalls(toolCalls, includeIndex: false) : null
                    },
                    FinishReason = MapFinishReason(finishReason)
                }
            },
            Usage = new Usage { PromptTokens = usage.PromptTokens, CompletionTokens = usage.CompletionTokens, TotalTokens = usage.TotalTokens }
        };

        await http.Response.WriteAsJsonAsync(response, Json, ct).ConfigureAwait(false);

        if (apiTask is { } okId) _agentTasks!.Complete(okId, $"{usage.CompletionTokens} tokens");
    }

    private AiChatRequest MapToEngineRequest(ChatCompletionRequest req, IAiEngine engine)
    {
        var messages = req.Messages.Select(MapOpenAiMessage).ToList();

        var sampling = new AiSamplingOptions
        {
            Temperature      = req.Temperature ?? 0.7f,
            TopP             = req.TopP ?? 0.9f,
            MaxTokens        = req.MaxTokens ?? _options.DefaultMaxTokens,
            FrequencyPenalty = req.FrequencyPenalty ?? 0f,
            PresencePenalty  = req.PresencePenalty ?? 0f,
            Seed             = req.Seed,
            StopSequences    = ExtractStops(req.Stop)
        };

        IReadOnlyList<AiToolDefinition>? tools = null;
        if (req.Tools is { Count: > 0 })
        {
            var defs = req.Tools
                .Where(t => t?.Function is not null && !string.IsNullOrWhiteSpace(t.Function.Name))
                .Select(t => new AiToolDefinition
                {
                    Name = t.Function.Name,
                    Description = t.Function.Description ?? "",
                    ParametersJsonSchema = t.Function.Parameters?.GetRawText() ?? "{}",
                });
            var validated = AiToolSchemaValidator.NormalizeMany(defs, out _);
            if (validated.Count > 0) tools = validated;
        }

        return new AiChatRequest
        {
            Messages = messages,
            SystemPrompt = null,
            Sampling = sampling,
            ResetConversation = true,
            Tools = tools,
            ToolChoice = MapToolChoice(req.ToolChoice),
            ToolCallMode = engine is IAiStructuredEngine ? AiToolCallMode.NativePreferred : AiToolCallMode.PromptFallback
        };
    }

    private static AiToolChoice? MapToolChoice(JsonElement? choice)
    {
        if (choice is not { } el) return null;
        if (el.ValueKind == JsonValueKind.String)
            return el.GetString()?.ToLowerInvariant() switch
            {
                "none" => AiToolChoice.None,
                "required" => AiToolChoice.Required,
                _ => AiToolChoice.Auto
            };
        if (el.ValueKind == JsonValueKind.Object &&
            el.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object &&
            fn.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String &&
            n.GetString() is { Length: > 0 } name)
            return AiToolChoice.For(name);
        return AiToolChoice.Auto;
    }

    private static ChatRole ParseRole(string? role) => role?.ToLowerInvariant() switch
    {
        "system" => ChatRole.System,
        "assistant" => ChatRole.Assistant,
        "tool" => ChatRole.Tool,
        _ => ChatRole.User
    };

    private static ChatMessage MapOpenAiMessage(OpenAiMessage m)
    {
        var role = ParseRole(m.Role);

        if (role == ChatRole.Tool)
        {
            var name = string.IsNullOrWhiteSpace(m.Name) ? "tool" : m.Name!;
            return new ChatMessage(ChatRole.Tool, $"[{name}] {m.GetText() ?? string.Empty}")
            { ToolCallId = string.IsNullOrWhiteSpace(m.ToolCallId) ? null : m.ToolCallId };
        }

        if (role == ChatRole.Assistant && m.ToolCalls is { Count: > 0 })
        {
            var sb = new StringBuilder();
            if (m.GetText() is { Length: > 0 } assistantText) sb.Append(assistantText.Trim()).Append('\n');
            foreach (var tc in m.ToolCalls)
                sb.Append("[tool_call ").Append(tc.Function.Name).Append("] ").Append(tc.Function.Arguments).Append('\n');

            var structured = m.ToolCalls
                .Where(tc => tc?.Function is not null && !string.IsNullOrWhiteSpace(tc.Function.Name))
                .Select((tc, i) => new AiToolCall
                {
                    Id = AiToolCallId.From(tc.Id),
                    Function = new AiToolCallFunction(tc.Function.Name, string.IsNullOrEmpty(tc.Function.Arguments) ? "{}" : tc.Function.Arguments),
                    Index = i
                })
                .ToList();
            return new ChatMessage(ChatRole.Assistant, sb.ToString().TrimEnd())
            { ToolCalls = structured.Count > 0 ? structured : null };
        }

        var text = m.GetText() ?? string.Empty;
        m.TryGetMediaParts(MaxInlineMediaChars, out var imageUrls, out _);
        if (imageUrls.Count > 0)
        {
            var parts = new List<AiContentPart>(1 + imageUrls.Count);
            if (text.Length > 0) parts.Add(new AiTextPart(text));
            foreach (var url in imageUrls)
                parts.Add(new AiImagePart(AiMediaRef.ForUrl(url, new AiMediaMetadata
                {
                    MimeType = url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? "image (inline)" : "image (url)",
                    Source = AiMediaSourceKind.UserUpload,
                    Trust = AiMediaTrust.Untrusted,
                })));
            return new ChatMessage(role, text) { ContentParts = parts };
        }
        return new ChatMessage(role, text);
    }

    private static List<ToolCall> ToOpenAiToolCalls(IReadOnlyList<AiToolCall> calls, bool includeIndex)
    {
        var mapped = new List<ToolCall>(calls.Count);
        foreach (var call in calls.OrderBy(c => c.Index))
        {
            mapped.Add(new ToolCall
            {
                Index = includeIndex ? call.Index : null,
                Id = call.Id.ToString(),
                Type = "function",
                Function = new FunctionCall
                {
                    Name = call.Function.Name,
                    Arguments = string.IsNullOrWhiteSpace(call.Function.ArgumentsJson)
                        ? "{}"
                        : call.Function.ArgumentsJson
                }
            });
        }
        return mapped;
    }

    private static IReadOnlyList<string>? ExtractStops(JsonElement? stop)
    {
        if (stop is not { } el) return null;
        switch (el.ValueKind)
        {
            case JsonValueKind.String:
                var s = el.GetString();
                return string.IsNullOrEmpty(s) ? null : new[] { s };
            case JsonValueKind.Array:
                var list = new List<string>();
                foreach (var item in el.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } v)
                        list.Add(v);
                return list.Count > 0 ? list : null;
            default:
                return null;
        }
    }

    private static string MapFinishReason(AiFinishReason reason) => reason switch
    {
        AiFinishReason.LengthLimit => "length",
        AiFinishReason.ToolCalls => "tool_calls",
        AiFinishReason.ContentFilter => "content_filter",
        _ => "stop"
    };

    private static object Error(string message, string type) => new { error = new { message, type } };

    private static async Task WriteErrorAsync(HttpContext http, int status, string message, string type)
    {
        http.Response.StatusCode = status;
        await http.Response.WriteAsJsonAsync(Error(message, type), Json).ConfigureAwait(false);
    }

    private async Task<(bool Rejected, LocalApiRequestPermit? Permit)> AcquireApiPermitAsync(
        HttpContext http, LocalApiEndpointClass endpointClass)
    {
        if (_limiter is null) return (false, null);
        var identity = LocalApiClientIdentity.From(
            http.Request.Headers.Authorization.ToString(),
            http.Connection.RemoteIpAddress?.ToString());
        var (decision, permit) = await _limiter.TryAcquireAsync(identity, endpointClass, http.RequestAborted).ConfigureAwait(false);
        if (decision.Allowed) return (false, permit);

        var status = decision.Reason switch
        {
            LocalApiRateLimitReason.RejectBodyTooLarge => StatusCodes.Status413PayloadTooLarge,
            LocalApiRateLimitReason.RejectTimeout => StatusCodes.Status408RequestTimeout,
            _ => StatusCodes.Status429TooManyRequests,
        };
        if (decision.RetryAfterSeconds is { } retry)
            http.Response.Headers["Retry-After"] = retry.ToString();
        await WriteErrorAsync(http, status, decision.Message, "rate_limit_exceeded");
        return (true, null);
    }

    private static int EstimateTokens(string? text) => string.IsNullOrEmpty(text) ? 0 : Math.Max(1, text.Length / 4);

    private sealed record ApiUsageSnapshot(
        int PromptTokens,
        int CompletionTokens,
        int TotalTokens,
        LLATIA.Core.Tokens.TokenAccountingMode PromptMode,
        LLATIA.Core.Tokens.TokenAccountingMode CompletionMode);

    private ApiUsageSnapshot BuildApiUsage(
        AiChatRequest request,
        string? completionText,
        int? providerPromptTokens = null,
        int? providerCompletionTokens = null,
        int? providerTotalTokens = null)
    {
        var (estimatedPrompt, promptMode) = CountPromptTokens(request);
        var (estimatedCompletion, completionMode) = CountTextTokens(completionText);
        var prompt = providerPromptTokens ?? estimatedPrompt;
        var completion = providerCompletionTokens ?? estimatedCompletion;
        var total = providerTotalTokens ?? (prompt + completion);
        var finalPromptMode = providerPromptTokens is not null
            ? LLATIA.Core.Tokens.TokenAccountingMode.ProviderReported
            : promptMode;
        var finalCompletionMode = providerCompletionTokens is not null
            ? LLATIA.Core.Tokens.TokenAccountingMode.ProviderReported
            : completionMode;
        return new ApiUsageSnapshot(prompt, completion, total, finalPromptMode, finalCompletionMode);
    }

    private (int Count, LLATIA.Core.Tokens.TokenAccountingMode Mode) CountTextTokens(string? text)
    {
        if (_tokens is not null)
        {
            try
            {
                var result = _tokens.Count(new LLATIA.Core.Tokens.TokenCountRequest(text));
                return (result.Count, result.Mode);
            }
            catch {                                                    }
        }
        return (EstimateTokens(text), LLATIA.Core.Tokens.TokenAccountingMode.HeuristicFallback);
    }

    private (int Count, LLATIA.Core.Tokens.TokenAccountingMode Mode) CountPromptTokens(AiChatRequest request)
    {
        var n = 0;
        var mode = LLATIA.Core.Tokens.TokenAccountingMode.ExactLocalTokenizer;
        foreach (var m in request.Messages)
        {
            var (count, m2) = CountTextTokens(m.Content);
            n += count;
            if (m2 != LLATIA.Core.Tokens.TokenAccountingMode.ExactLocalTokenizer) mode = m2;
        }
        return (n, mode);
    }

    private void RecordApiUsage(int prompt, int completion,
        LLATIA.Core.Tokens.TokenAccountingMode promptMode,
        LLATIA.Core.Tokens.TokenAccountingMode completionMode, string label)
    {
        if (_tokens is null) return;
        try
        {
            var worst = CombineUsageMode(promptMode, completionMode);
            _tokens.Record(new LLATIA.Core.Tokens.TokenUsage(
                LLATIA.Core.Tokens.TokenUsageSource.LocalApi, prompt, completion, worst)
            { Label = label });
            _tokens.CheckBudget(prompt, mode: promptMode, label: label);
        }
        catch {                        }
    }

    private static LLATIA.Core.Tokens.TokenAccountingMode CombineUsageMode(
        LLATIA.Core.Tokens.TokenAccountingMode promptMode,
        LLATIA.Core.Tokens.TokenAccountingMode completionMode)
    {
        if (promptMode == LLATIA.Core.Tokens.TokenAccountingMode.HeuristicFallback ||
            completionMode == LLATIA.Core.Tokens.TokenAccountingMode.HeuristicFallback)
            return LLATIA.Core.Tokens.TokenAccountingMode.HeuristicFallback;
        if (promptMode == LLATIA.Core.Tokens.TokenAccountingMode.Unknown ||
            completionMode == LLATIA.Core.Tokens.TokenAccountingMode.Unknown)
            return LLATIA.Core.Tokens.TokenAccountingMode.Unknown;
        if (promptMode == LLATIA.Core.Tokens.TokenAccountingMode.ProviderEstimated ||
            completionMode == LLATIA.Core.Tokens.TokenAccountingMode.ProviderEstimated)
            return LLATIA.Core.Tokens.TokenAccountingMode.ProviderEstimated;
        if (promptMode == LLATIA.Core.Tokens.TokenAccountingMode.ProviderReported ||
            completionMode == LLATIA.Core.Tokens.TokenAccountingMode.ProviderReported)
            return LLATIA.Core.Tokens.TokenAccountingMode.ProviderReported;
        return LLATIA.Core.Tokens.TokenAccountingMode.ExactLocalTokenizer;
    }
}
