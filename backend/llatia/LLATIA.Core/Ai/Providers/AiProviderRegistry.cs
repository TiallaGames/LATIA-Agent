
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Events;
using LLATIA.Core.Permissions;

namespace LLATIA.Core.Ai.Providers;

public sealed class AiProviderFactory : IAiProviderFactory
{
    private readonly OpenAiCompatibleAdapter _openAi;
    private readonly ClaudeMessagesAdapter _claude;

    public AiProviderFactory(HttpClient http)
    {
        _openAi = new OpenAiCompatibleAdapter(http);
        _claude = new ClaudeMessagesAdapter(http);
    }

    public IReadOnlyList<AiProviderKind> ImplementedKinds { get; } =
        new[] { AiProviderKind.OpenAiCompatible, AiProviderKind.LocalOpenAiCompatible, AiProviderKind.DeepSeekCompatible, AiProviderKind.ClaudeNative };

    public IAiProviderAdapter? GetAdapter(AiProviderKind kind) => kind switch
    {
        AiProviderKind.OpenAiCompatible or AiProviderKind.LocalOpenAiCompatible or AiProviderKind.DeepSeekCompatible => _openAi,
        AiProviderKind.ClaudeNative => _claude,
        _ => null
    };
}

public sealed class AiProviderRegistry : IAiProviderRegistry
{
    public const string LegacyCloudId = "legacy-cloud";

    private readonly AiProviderEndpointStore _store;
    private readonly AiProviderKeyStore _keys;
    private readonly IAiProviderFactory _factory;
    private readonly HttpClient _http;
    private readonly Func<CloudEngineOptions?>? _legacyCloud;
    private readonly IToolPermissionService? _permissions;
    private readonly IDomainEventBus? _bus;

    private readonly object _gate = new();
    private readonly Dictionary<string, (bool Ok, string Message, DateTimeOffset TimeUtc)> _validation = new(StringComparer.OrdinalIgnoreCase);

    public event Action? Changed;

    public AiProviderRegistry(
        AiProviderEndpointStore store,
        AiProviderKeyStore keys,
        IAiProviderFactory factory,
        HttpClient http,
        Func<CloudEngineOptions?>? legacyCloud = null,
        IToolPermissionService? permissions = null,
        IDomainEventBus? bus = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _keys = keys ?? throw new ArgumentNullException(nameof(keys));
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _legacyCloud = legacyCloud;
        _permissions = permissions;
        _bus = bus;
    }

    public IReadOnlyList<AiProviderEndpoint> Endpoints => _store.All;

    public IReadOnlyList<AiProviderDescriptor> Descriptors
    {
        get
        {
            var list = new List<AiProviderDescriptor>();
            var legacy = TryLegacy();
            if (legacy is not null) list.Add(legacy);
            foreach (var e in _store.All) list.Add(Describe(e));
            return list;
        }
    }

    public AiProviderDescriptor? Get(AiProviderId id)
    {
        if (string.Equals(id.Value, LegacyCloudId, StringComparison.OrdinalIgnoreCase)) return TryLegacy();
        var e = _store.Get(id);
        return e is null ? null : Describe(e);
    }

    public void AddOrUpdate(AiProviderEndpoint endpoint, string? apiKey = null)
    {
        if (endpoint is null || endpoint.Id.IsEmpty) return;
        if (string.Equals(endpoint.Id.Value, LegacyCloudId, StringComparison.OrdinalIgnoreCase)) return;

        var keyRef = endpoint.ApiKeyRef;
        if (!string.IsNullOrEmpty(apiKey))
        {
            if (string.IsNullOrWhiteSpace(keyRef)) keyRef = "provider:" + endpoint.Id.Value;
            _keys.Set(keyRef, apiKey);
        }
        _store.Set(endpoint with { ApiKeyRef = keyRef });
        Publish(new AiProviderRegisteredEvent(endpoint.Id.Value, endpoint.Kind.ToString()));
        RaiseChanged();
    }

    public void Remove(AiProviderId id)
    {
        var e = _store.Get(id);
        if (e is null) return;
        if (!string.IsNullOrEmpty(e.ApiKeyRef)) _keys.Remove(e.ApiKeyRef);
        _store.Remove(id);
        lock (_gate) _validation.Remove(id.Value);
        RaiseChanged();
    }

    public void SetEnabled(AiProviderId id, bool enabled)
    {
        var e = _store.Get(id);
        if (e is null || e.Enabled == enabled) return;
        _store.Set(e with { Enabled = enabled });
        RaiseChanged();
    }

    public async Task<AiProviderValidationResult> ValidateAsync(AiProviderId id, CancellationToken cancellationToken = default)
    {
        var e = _store.Get(id);
        if (e is null) return new(false, "Provider not found.");
        var adapter = _factory.GetAdapter(e.Kind);
        if (adapter is null)
        {
            var ni = new AiProviderValidationResult(false, $"Kind '{e.Kind}' is a placeholder (no adapter implemented).", AiProviderError.NotImplementedError(e.Kind));
            Record(id, ni);
            return ni;
        }
        if (!await Permit(ToolPermissionCategory.Network, "provider_test_connection", $"Test provider '{e.Name}'",
                "provider", e.Id.Value, ToolRiskLevel.Low, "Test an AI provider endpoint connection", cancellationToken).ConfigureAwait(false))
        {
            var denied = new AiProviderValidationResult(false, "Denied by permission policy.");
            Record(id, denied);
            return denied;
        }

        var result = await adapter.ValidateAsync(e, _keys.Get(e.ApiKeyRef), cancellationToken).ConfigureAwait(false);
        Record(id, result);
        return result;
    }

    public IAiEngine? CreateEngine(AiProviderId id)
    {
        if (string.Equals(id.Value, LegacyCloudId, StringComparison.OrdinalIgnoreCase))
        {
            var opts = TryGetLegacyOptions();
            return opts is null ? null : new CloudAiEngine(opts, _http);
        }
        var e = _store.Get(id);
        if (e is null || !e.Enabled) return null;
        var adapter = _factory.GetAdapter(e.Kind);
        if (adapter is null) return null;
        if (string.IsNullOrWhiteSpace(e.BaseUrl) || string.IsNullOrWhiteSpace(e.ModelId)) return null;
        return new AiProviderEngine(adapter, e, () => _keys.Get(e.ApiKeyRef), _permissions, _bus);
    }

    private AiProviderDescriptor Describe(AiProviderEndpoint e)
    {
        var adapter = _factory.GetAdapter(e.Kind);
        var implemented = adapter is not null;
        (bool Ok, string Message, DateTimeOffset TimeUtc)? v = null;
        lock (_gate) { if (_validation.TryGetValue(e.Id.Value, out var got)) v = got; }

        var status = !implemented ? AiProviderStatus.NotImplemented
            : !e.Enabled ? AiProviderStatus.Disabled
            : string.IsNullOrWhiteSpace(e.BaseUrl) || string.IsNullOrWhiteSpace(e.ModelId) ? AiProviderStatus.NotConfigured
            : v is { } val ? (val.Ok ? AiProviderStatus.Validated : AiProviderStatus.Failed)
            : AiProviderStatus.Configured;

        return new AiProviderDescriptor
        {
            Id = e.Id,
            Kind = e.Kind,
            DisplayName = e.Name,
            ModelId = e.ModelId,
            RedactedBaseUrl = e.RedactedBaseUrl,
            Capabilities = (adapter?.BaseCapabilities ?? AiProviderCapabilities.None) | e.CapabilityOverrides,
            Status = status,
            Enabled = e.Enabled,
            IsLocal = e.IsLocal,
            Implemented = implemented,
            LastError = v is { Ok: false } bad ? bad.Message : null,
            LastValidatedUtc = v?.TimeUtc,
            HasKey = e.HasKey && _keys.Has(e.ApiKeyRef),
        };
    }

    private AiProviderDescriptor? TryLegacy()
    {
        var opts = TryGetLegacyOptions();
        if (opts is null) return null;
        return new AiProviderDescriptor
        {
            Id = AiProviderId.From(LegacyCloudId),
            Kind = AiProviderKind.OpenAiCompatible,
            DisplayName = "Cloud fallback (host options)",
            ModelId = opts.Model,
            RedactedBaseUrl = AiProviderRedaction.RedactUrl(opts.BaseUrl),
            Capabilities = AiProviderCapabilities.Chat | AiProviderCapabilities.Streaming | AiProviderCapabilities.ToolsPromptFallback,
            Status = AiProviderStatus.Configured,
            Enabled = true,
            IsLocal = false,
            Implemented = true,
            HasKey = true,
        };
    }

    private CloudEngineOptions? TryGetLegacyOptions()
    {
        try { return _legacyCloud?.Invoke(); } catch { return null; }
    }

    private void Record(AiProviderId id, AiProviderValidationResult result)
    {
        lock (_gate) _validation[id.Value] = (result.Ok, result.Message, DateTimeOffset.UtcNow);
        Publish(new AiProviderValidatedEvent(id.Value, result.Ok, result.Message)
        { Severity = result.Ok ? DomainEventSeverity.Info : DomainEventSeverity.Warning });
        RaiseChanged();
    }

    private async Task<bool> Permit(ToolPermissionCategory cat, string action, string title, string resKind, string resDisplay,
        ToolRiskLevel risk, string reason, CancellationToken ct)
    {
        if (_permissions is null) return true;
        try
        {
            var verdict = await _permissions.EvaluateAsync(ToolPermissionRequest.Create(
                cat, action, title, resKind, resDisplay, risk, reason), ct).ConfigureAwait(false);
            return verdict.IsAllowed;
        }
        catch { return false; }
    }

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "AiProviders" }); } catch { }
    }

    private void RaiseChanged() { try { Changed?.Invoke(); } catch { } }
}

public sealed class AiProviderEngine : IAiStructuredEngine
{
    private readonly IAiProviderAdapter _adapter;
    private readonly AiProviderEndpoint _endpoint;
    private readonly Func<string?> _keyProvider;
    private readonly IToolPermissionService? _permissions;
    private readonly IDomainEventBus? _bus;
    private volatile bool _ready;

    public AiProviderEngine(IAiProviderAdapter adapter, AiProviderEndpoint endpoint, Func<string?> keyProvider,
        IToolPermissionService? permissions = null, IDomainEventBus? bus = null)
    {
        _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
        _endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
        _keyProvider = keyProvider ?? throw new ArgumentNullException(nameof(keyProvider));
        _permissions = permissions;
        _bus = bus;
    }

    public AiEngineKind Kind => _endpoint.IsLocal ? AiEngineKind.Local : AiEngineKind.Cloud;
    public string ModelId => _endpoint.ModelId;
    public bool IsReady => _ready;
    public AiFinishReason LastFinishReason { get; private set; } = AiFinishReason.Unknown;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_endpoint.BaseUrl)) throw new InvalidOperationException("BaseUrl is required.");
        if (string.IsNullOrWhiteSpace(_endpoint.ModelId)) throw new InvalidOperationException("Model is required.");
        if (!_endpoint.IsLocal && _permissions is not null)
        {
            try
            {
                var verdict = await _permissions.EvaluateAsync(ToolPermissionRequest.Create(
                    ToolPermissionCategory.Network, "provider_cloud_use", $"Use cloud provider '{_endpoint.Name}'",
                    "provider", _endpoint.Id.Value, ToolRiskLevel.Medium, "Send inference requests to a cloud provider"),
                    cancellationToken).ConfigureAwait(false);
                if (!verdict.IsAllowed) throw new InvalidOperationException("Cloud provider use denied by permission policy.");
            }
            catch (InvalidOperationException) { throw; }
            catch {                                                                                           }
        }
        _ready = true;
    }

    public async IAsyncEnumerable<string> InferStreamAsync(AiChatRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var chunk in InferStructuredStreamAsync(request, cancellationToken).ConfigureAwait(false))
            if (chunk.TextDelta.Length > 0)
                yield return chunk.TextDelta;
    }

    public async Task<AiStructuredResponse> CompleteStructuredAsync(
        AiChatRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!_ready) throw new InvalidOperationException("Engine not initialized. Call InitializeAsync first.");
        LastFinishReason = AiFinishReason.Unknown;
        Publish(new AiProviderRequestStartedEvent(_endpoint.Id.Value, _endpoint.ModelId));

        var mediaSummary = FirstMediaSummary(request);
        if (mediaSummary is not null)
            Publish(new MultimodalRequestStartedEvent(_endpoint.Id.Value, mediaSummary));

        var response = await _adapter.CompleteAsync(
            _endpoint, _keyProvider(), BuildProviderRequest(request), cancellationToken).ConfigureAwait(false);

        if (!response.Success)
        {
            var error = response.Error ?? new AiProviderError(AiProviderErrorKind.Unknown, "Provider request failed.");
            ThrowProviderError(error, mediaSummary);
        }

        LastFinishReason = response.FinishReason;
        Publish(new AiProviderStreamCompletedEvent(_endpoint.Id.Value, LastFinishReason.ToString(), response.Usage?.TotalTokens ?? 0));
        if (mediaSummary is not null)
            Publish(new MultimodalRequestCompletedEvent(_endpoint.Id.Value, LastFinishReason.ToString()));

        return new AiStructuredResponse
        {
            Text = response.Text,
            ToolCalls = response.ToolCalls,
            FinishReason = response.FinishReason,
            PromptTokens = response.Usage?.PromptTokens,
            CompletionTokens = response.Usage?.CompletionTokens,
            TotalTokens = response.Usage?.TotalTokens,
        };
    }

    public async IAsyncEnumerable<AiStructuredStreamChunk> InferStructuredStreamAsync(AiChatRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (!_ready) throw new InvalidOperationException("Engine not initialized. Call InitializeAsync first.");
        LastFinishReason = AiFinishReason.Unknown;
        Publish(new AiProviderRequestStartedEvent(_endpoint.Id.Value, _endpoint.ModelId));

        var mediaSummary = FirstMediaSummary(request);
        if (mediaSummary is not null)
            Publish(new MultimodalRequestStartedEvent(_endpoint.Id.Value, mediaSummary));

        AiProviderError? error = null;
        AiProviderUsage? usage = null;
        IReadOnlyList<AiToolCall>? toolCalls = null;
        await foreach (var chunk in _adapter.StreamAsync(_endpoint, _keyProvider(), BuildProviderRequest(request), cancellationToken).ConfigureAwait(false))
        {
            if (chunk.Error is not null) { error = chunk.Error; break; }
            if (chunk.IsFinal)
            {
                LastFinishReason = chunk.FinishReason ?? AiFinishReason.EndOfSequence;
                usage = chunk.Usage;
                toolCalls = chunk.ToolCalls;
                break;
            }
            if (chunk.TextDelta.Length > 0) yield return AiStructuredStreamChunk.Delta(chunk.TextDelta);
        }

        if (error is not null)
            ThrowProviderError(error, mediaSummary);

        Publish(new AiProviderStreamCompletedEvent(_endpoint.Id.Value, LastFinishReason.ToString(), usage?.TotalTokens ?? 0));
        if (mediaSummary is not null)
            Publish(new MultimodalRequestCompletedEvent(_endpoint.Id.Value, LastFinishReason.ToString()));
        yield return AiStructuredStreamChunk.Final(
            LastFinishReason,
            toolCalls,
            usage?.PromptTokens,
            usage?.CompletionTokens,
            usage?.TotalTokens);
    }

    private AiProviderRequest BuildProviderRequest(AiChatRequest request) => new()
    {
        Messages = request.Messages,
        SystemPrompt = request.SystemPrompt,
        Sampling = request.Sampling,
        Tools = request.Tools,
        ToolChoice = request.ToolChoice,
        ToolCallMode = request.ToolCallMode,
        ResponseFormat = request.ResponseFormat,
        ToolResults = request.ToolResults,
    };

    private static string? FirstMediaSummary(AiChatRequest request) =>
        request.Messages
            .Where(m => m.HasMedia)
            .Select(m => AiContentParts.Describe(m.ContentParts))
            .FirstOrDefault(s => s.Length > 0);

    private void ThrowProviderError(AiProviderError error, string? mediaSummary)
    {
        LastFinishReason = error.Kind == AiProviderErrorKind.Cancelled ? AiFinishReason.Cancelled : AiFinishReason.Error;
        Publish(new AiProviderRequestFailedEvent(_endpoint.Id.Value, error.Kind.ToString(), error.Message)
        { Severity = DomainEventSeverity.Warning });
        if (mediaSummary is not null && error.Kind == AiProviderErrorKind.UnsupportedCapability)
            Publish(new MultimodalRouteRejectedEvent(_endpoint.Id.Value, error.Message) { Severity = DomainEventSeverity.Warning });
        if (error.Kind == AiProviderErrorKind.Cancelled) throw new OperationCanceledException();
        throw new HttpRequestException($"Provider '{_endpoint.Id}' failed ({error.Kind}): {error.Message}");
    }

    private void Publish(DomainEvent evt) { try { _bus?.Publish(evt with { Source = "AiProviders" }); } catch { } }

    public ValueTask DisposeAsync() { GC.SuppressFinalize(this); return ValueTask.CompletedTask; }
}
