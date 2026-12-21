using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Providers;
using LLATIA.Services;

namespace LLATIA.Services.Agent;

public sealed partial class AgentEngineHost
{
    private readonly object _modelMetadataGate = new();
    private ModelMetadataCatalog? _modelMetadataCatalog;

    internal ModelMetadataCatalog GetModelMetadataCatalog()
    {
        lock (_modelMetadataGate)
        {
            return _modelMetadataCatalog ??= new ModelMetadataCatalog(
                Home,
                _modelMetadataHttpClient);
        }
    }

    internal async Task<int?> ReadCurrentContextWindowAsync(
        string? provider,
        string? model,
        CancellationToken cancellationToken)
    {
        if (string.Equals(provider, "tialla-ai", StringComparison.OrdinalIgnoreCase))
        {
            var http = _providerHttpClient;
            if (http is null) return null;
            var token = EmbeddedHost.Active ? EmbeddedHost.CloudAccessToken : null;
            if (string.IsNullOrEmpty(token) && TiallaAccount is not null)
            {
                token = await TiallaAccount.GetAiAccessTokenAsync(cancellationToken).ConfigureAwait(false);
            }
            if (string.IsNullOrEmpty(token)) return null;
            var modelId = model is "gpt" or "claude" ? model : "qwen4";
            try
            {
                return await TiallaRelayCatalog.ReadContextWindowAsync(http, token, modelId, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException)
            {
                return null;
            }
        }

        if (LocalLlamaRoute.IsPreset(provider))
        {
            var runtimeContext = _sharedModelHost?.CurrentOptions?.ContextSize;
            return runtimeContext is > 0 and <= int.MaxValue ? (int)runtimeContext.Value : null;
        }

        return null;
    }
}
