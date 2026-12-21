using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Companion;
using LLATIA.Agent.Approvals;
using LLATIA.Agent.Config;
using LLATIA.Agent.Context;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Providers;
using LLATIA.Core.Api;
using LLATIA.Policy;
using Microsoft.Extensions.Logging;

namespace LLATIA.Services.Agent;

public sealed partial class AgentEngineHost
{
    private readonly SemaphoreSlim _companionGate = new(1, 1);
    private CompanionAgentBridge? _companionBridge;

    private async Task<CompanionAgentBridge> GetCompanionBridgeAsync(CancellationToken cancellationToken)
    {
        await _companionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (State != AgentHostState.Running)
                throw new CompanionApiException(503, "agent_unavailable", "The Agent host is not ready.");
            return _companionBridge ??= await CompanionAgentBridge.OpenAsync(
                Path.Combine(Home.Directory, "companion"),
                () => _sharedModelHost?.IsLoaded == true && _localAiEngine is not null,
                CreateCompanionEngineAsync,
                cancellationToken,
                approvalPolicy: _desktopPolicy,
                approvalOptions: () => ApprovalOptionsFactory.FromConfig(Configuration),
                privateRoots: [Home.BaseDirectory, Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LLATIA")]).ConfigureAwait(false);
        }
        finally { _companionGate.Release(); }
    }

    private async Task<AgentEngine> CreateCompanionEngineAsync(
        CompanionEngineContext context, CancellationToken cancellationToken)
    {
        var configuration = await AgentConfigSnapshot.LoadAsync(Home, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var resolver = CreateProviderResolverForDesktop(configuration);
        var resolution = LocalLlamaRoute.CreateResolutionRequest(LocalLlamaRoute.DefaultModel, port: _settings.LocalApiPort);
        if (context.UseConfiguredModel)
        {
            var providerName = ReadConfigurationString(configuration.Resolve("model.provider", "HERMES_INFERENCE_PROVIDER"));
            var modelName = ReadConfigurationString(configuration.Resolve("model.default"));
            if (providerName.Equals("moa", StringComparison.OrdinalIgnoreCase))
                throw new CompanionApiException(400, "task_model", "Select a single Workspace model for companion tasks.");
            if (!string.IsNullOrWhiteSpace(providerName) && !LocalLlamaRoute.IsPreset(providerName))
                resolution = new ProviderResolutionRequest { Provider = providerName, Model = string.IsNullOrWhiteSpace(modelName) ? null : modelName };
        }
        bool embeddedTialla = EmbeddedHost.Active && context.UseConfiguredModel && !string.IsNullOrEmpty(EmbeddedHost.CloudAccessToken);
        var resolved = embeddedTialla ? new ResolvedProvider
        {
            ProviderId = "tialla-ai", RequestedProvider = "tialla-ai", CredentialScope = "tialla-ai",
            ApiMode = ModelProviderApiMode.ChatCompletions, BaseUrl = "https://tiallagames.com/inference/v1",
            Model = EmbeddedHost.CloudModel, ResolutionSource = "embedded-tialla-account"
        } : await resolver.ResolveAsync(resolution, cancellationToken).ConfigureAwait(false);
        var local = LocalLlamaRoute.IsPreset(resolved.RequestedProvider);
        if (!context.UseConfiguredModel && !local)
            throw new InvalidOperationException("The companion chat must use the local model.");
        if (local && (_sharedModelHost?.IsLoaded != true || _localAiEngine is null))
            throw new CompanionApiException(503, "model_unavailable", "The local GGUF model is unavailable.");
        var catalog = new ModelMetadataCatalog(Home, _modelMetadataHttpClient
            ?? throw new InvalidOperationException("Model metadata catalog is unavailable."));
        var metadata = await ResolveRuntimeModelMetadataAsync(resolved, catalog, cancellationToken)
            .ConfigureAwait(false);
        var options = (ContextOptions.FromConfiguration(configuration, metadata.ContextWindow, metadata.MaxOutputTokens) with
        {
            ContextLength = metadata.ContextWindow,
            MaxOutputTokens = metadata.MaxOutputTokens,
            CheckpointRequired = false,
        }).Validate();
        var route = CreateProviderRuntimeRoute(resolved, metadata, reasoning: null);
        if (_desktopPolicy is not null) PolicyProviderRuntime.AuthorizeRoute(_desktopPolicy, route);
        IProviderRuntime runtime = new FixedProviderRuntime(CreateProvider(resolved), route);
        if (_desktopPolicy is not null) runtime = new PolicyProviderRuntime(runtime, _desktopPolicy);
        var auxiliary = new AuxiliaryClient(configuration, resolver, catalog, candidate =>
        {
            if (_desktopPolicy is not null) PolicyProviderRuntime.AuthorizeRoute(_desktopPolicy, route);
            return CreateProvider(candidate);
        },
            pinnedProvider: resolved, pinnedContextLength: metadata.ContextWindow);
        return CompanionEngineFactory.Create(context, Home, runtime, options, auxiliary,
            _executionBroker, resolved.Model, resolved.ProviderId);
    }

    private CompanionAccess WithCompanionLifetime(CompanionAccess access)
        => access with
        {
            IsAuthorized = () => State == AgentHostState.Running && (EmbeddedHost.Active || _settings.EnableLocalApi) && access.IsAuthorized(),
        };

    async Task<CompanionStatus> ICompanionAgentApi.GetStatusAsync(CompanionAccess access, CancellationToken cancellationToken)
        => await (await GetCompanionBridgeAsync(cancellationToken).ConfigureAwait(false))
            .GetStatusAsync(WithCompanionLifetime(access), cancellationToken).ConfigureAwait(false);

    async Task<CompanionRunSnapshot> ICompanionAgentApi.StartRunAsync(
        CompanionAccess access, CompanionRunRequest request, CancellationToken cancellationToken)
        => await (await GetCompanionBridgeAsync(cancellationToken).ConfigureAwait(false))
            .StartRunAsync(WithCompanionLifetime(access), request, cancellationToken).ConfigureAwait(false);

    async Task<CompanionRunSnapshot> ICompanionAgentApi.GetRunAsync(
        CompanionAccess access, string runId, long after, CancellationToken cancellationToken)
        => await (await GetCompanionBridgeAsync(cancellationToken).ConfigureAwait(false))
            .GetRunAsync(WithCompanionLifetime(access), runId, after, cancellationToken).ConfigureAwait(false);

    async Task<CompanionRunSnapshot> ICompanionAgentApi.CancelRunAsync(
        CompanionAccess access, string runId, CancellationToken cancellationToken)
        => await (await GetCompanionBridgeAsync(cancellationToken).ConfigureAwait(false))
            .CancelRunAsync(WithCompanionLifetime(access), runId, cancellationToken).ConfigureAwait(false);

    async Task<CompanionRunSnapshot> ICompanionAgentApi.RespondAsync(
        CompanionAccess access, string runId, CompanionApprovalRequest request, CancellationToken cancellationToken)
        => await (await GetCompanionBridgeAsync(cancellationToken).ConfigureAwait(false))
            .RespondAsync(WithCompanionLifetime(access), runId, request, cancellationToken).ConfigureAwait(false);

    async Task<CompanionRunSnapshot> ICompanionAgentApi.SetApprovalModeAsync(
        CompanionAccess access, string runId, CompanionApprovalModeRequest request, CancellationToken cancellationToken)
        => await (await GetCompanionBridgeAsync(cancellationToken).ConfigureAwait(false))
            .SetApprovalModeAsync(WithCompanionLifetime(access), runId, request, cancellationToken).ConfigureAwait(false);

    async Task<CompanionMemorySnapshot> ICompanionAgentApi.GetMemoryAsync(
        CompanionAccess access, string playerId, CancellationToken cancellationToken)
        => await (await GetCompanionBridgeAsync(cancellationToken).ConfigureAwait(false))
            .GetMemoryAsync(WithCompanionLifetime(access), playerId, cancellationToken).ConfigureAwait(false);

    async Task<CompanionMemorySnapshot> ICompanionAgentApi.MutateMemoryAsync(
        CompanionAccess access, string playerId, CompanionMemoryMutation request, CancellationToken cancellationToken)
        => await (await GetCompanionBridgeAsync(cancellationToken).ConfigureAwait(false))
            .MutateMemoryAsync(WithCompanionLifetime(access), playerId, request, cancellationToken).ConfigureAwait(false);

    private async Task StopCompanionBridgeAsync()
    {
        await _companionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_companionBridge is null) return;
            try { await _companionBridge.DisposeAsync().ConfigureAwait(false); }
            finally { _companionBridge = null; }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Companion Agent shutdown encountered a storage or runtime error ({ErrorType}).", ex.GetType().Name);
        }
        finally { _companionGate.Release(); }
    }
}
