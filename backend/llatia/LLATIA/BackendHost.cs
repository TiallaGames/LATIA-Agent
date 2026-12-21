using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Recovery;
using LLATIA.Core;
using LLATIA.Core.Recovery;
using LLATIA.Core.Lifecycle;
using LLATIA.Core.Shutdown;
using LLATIA.Services;
using LLATIA.Startup;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LLATIA;

public static class BackendHost
{
    public static async Task<int> RunAsync()
    {
        if (EmbeddedHost.Active && !BackendStoragePaths.IsIsolated)
            Environment.SetEnvironmentVariable("LLATIA_DATA_ROOT", Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TIALLA", "LATIA", "AgentBackend"));
        if (BackendStoragePaths.IsIsolated)
        {
            Directory.CreateDirectory(BackendStoragePaths.DocumentsDirectory);
            Directory.CreateDirectory(BackendStoragePaths.ApplicationDirectory);
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("LLATIA_AGENT_HOME")))
                Environment.SetEnvironmentVariable("LLATIA_AGENT_HOME", Path.Combine(BackendStoragePaths.DocumentsDirectory, "agent-home"));
        }
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = [],
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Services.Configure<TiallaHostOptions>(
            builder.Configuration.GetSection(TiallaHostOptions.SectionName));
        builder.Services.AddLLATIAHost();

        if (EmbeddedHost.Requested && !EmbeddedHost.Active)
        {
            return 3;
        }

        var workspaceBackend = Services.Agent.WorkspaceBackendMode.ReadOptions();
        if (Services.Agent.WorkspaceBackendMode.Requested && workspaceBackend is null)
        {
            return 3;
        }

        var (settings, settingsStore) = builder.Services.AddTiallaSettings();
        builder.Services.PostConfigure<TiallaHostOptions>(o =>
        {
            var applicationData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var storageRoot = BackendStoragePaths.IsIsolated ? BackendStoragePaths.ApplicationDirectory : string.IsNullOrWhiteSpace(applicationData)
                ? AppContext.BaseDirectory
                : Path.Combine(applicationData, "LLATIA");
            if (!Path.IsPathRooted(o.DatabasePath))
                o.DatabasePath = Path.GetFullPath(Path.Combine(storageRoot, o.DatabasePath));
            o.PersonaDirectory = LegacyPromptProfileMigration.ResolveDirectory(
                o.PersonaDirectory, AppContext.BaseDirectory, storageRoot);

        });

        builder.Services.AddTiallaLocalization(settings);
        builder.Services.AddTiallaWebContentCache();
        builder.Services.AddTiallaToolBoundary();
        builder.Services.AddTiallaPromptPreview(settings);
        builder.Services.AddTiallaLoraSandbox();
        builder.Services.AddTiallaBackendServices();
        builder.Services.AddTiallaAgentEngine(settings);
        builder.Services.AddTiallaMemoryServices(settings);
        builder.Services.AddTiallaLocalApiSecurity(settings);
        builder.Services.AddTiallaAccount();
        builder.Services.AddTiallaAiServices(settings);
        builder.Services.AddTiallaExtensionSupplyChain(settings);
        builder.Services.AddTiallaExtensionServices(settings);
        builder.Services.AddTiallaAgentServices(settings);
        builder.Services.AddTiallaConnectorServices(settings);
        builder.Services.AddTiallaPersonaServices();
        builder.Services.AddTiallaVoiceServices();
        builder.Services.AddTiallaArtifactsAndTracing();
        builder.Services.AddTiallaSecurityPolicyCenter(settings);
        builder.Services.AddTiallaEnforcement(settings);
        builder.Services.AddTiallaDataLifecycle(settings);
        builder.Services.AddTiallaPiiScrub(settings);
        builder.Services.AddTiallaTrustPipeline(settings);
        builder.Services.AddTiallaAgentLearning(settings);
        builder.Services.AddTiallaConversation(settings);
        builder.Services.AddTiallaArchitectureLedger(settings);
        builder.Services.AddTiallaShutdown(settings);
        builder.Services.AddTiallaProductRecovery(settings);
        builder.Services.AddTiallaConfigurationValidation(settings);
        builder.Services.AddTiallaHealth(settings);
        builder.Services.AddTiallaLifecycle(settings);
        builder.Services.AddTiallaBackgroundTasks(settings);
        builder.Services.AddTiallaConfigurationReload(settings);
        builder.Services.AddTiallaSettingsApplication(settings);
        builder.Services.AddTiallaExecutionContexts();
        builder.Services.AddTiallaRollingContext(settings);
        builder.Services.AddTiallaGenerationBudget(settings);
        builder.Services.AddTiallaTokenAccounting();
        builder.Services.AddTiallaPromptTemplates(settings);
        builder.Services.AddTiallaResourceBudget(settings);
        builder.Services.AddTiallaCancellationTracking();
        builder.Services.AddTiallaModelLoadFallback(settings);
        builder.Services.AddTiallaRedaction();
        builder.Services.AddTiallaVectorIndex();
        builder.Services.AddTiallaReranker(settings);
        builder.Services.AddTiallaQueryPlanner(settings);
        builder.Services.AddSingleton<Services.Agent.WorkspaceApprovalBroker>();
        builder.Services.AddSingleton<Services.Agent.ExtensionCatalogService>();
        builder.Services.AddTiallaLocalApiServer(settings, true, EmbeddedHost.Active ? EmbeddedHost.Port : null);
        if (workspaceBackend is not null)
        {
            builder.Services.AddSingleton(workspaceBackend);
            builder.Services.AddSingleton<Services.Agent.WorkspaceRpc>();
            builder.Services.AddHostedService<Services.Agent.WorkspaceBridgeServer>();
        }

        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.Configure<HostOptions>(h => h.ShutdownTimeout = TimeSpan.FromSeconds(20));


        using var host = builder.Build();
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        var lifecycle = host.Services.GetService<IHostLifecycleService>();
        var recovery = host.Services.GetService<IProductRecoveryService>();
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(BackendHost));
        var started = false;
        try
        {
            var coordinator = host.Services.GetRequiredService<OperationRecoveryCoordinator>();
            var operationRecovery = await coordinator.RunStartupAsync().ConfigureAwait(false);
            if (operationRecovery.SideEffectsBlocked)
            {
                lifecycle?.MarkFailed("Operation recovery blocked external side effects.");
                return 4;
            }
            TiallaRuntimeStartupCoordinator.WireRuntime(host, settings, settingsStore);
            RecoveryStartupDecision? decision = null;
            if (recovery is not null)
            {
                recovery.BeginStartup();
                try { decision = (await recovery.RunStartupChecksAsync().ConfigureAwait(false))?.Decision; }
                catch (Exception error) { logger.LogWarning("Recovery startup checks failed ({Type}).", error.GetType().Name); }
            }
            lifecycle?.ReportPhase(LifecyclePhase.StartLocalApi);
            lifecycle?.ReportPhase(LifecyclePhase.StartBackgroundServices);
            await host.StartAsync().ConfigureAwait(false);
            started = true;
            lifecycle?.MarkRunning();
            if (EmbeddedHost.Active) EmbeddedHost.Start(host.Services);
            recovery?.MarkStartupReady();
            var modelRestore = RestoreModelAsync(host, settings, decision, lifetime.ApplicationStopping, logger);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, lifetime.ApplicationStopping).ConfigureAwait(false); }
            catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested) { }
            await modelRestore.ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception error)
        {
            logger.LogError("Backend startup failed ({Type}): {Message}", error.GetType().Name, LLATIA.Trust.SecretRedactor.Redact(error.Message));
            lifecycle?.MarkFailed("Backend startup failed.");
            return 1;
        }
        finally
        {
            settingsStore.Flush();
            if (started)
            {
                var shutdown = host.Services.GetService<IShutdownCoordinator>();
                try
                {
                    if (shutdown is not null)
                        await shutdown.RequestShutdownAsync(new ShutdownRequest(ShutdownReason.MainProcessTermination)).ConfigureAwait(false);
                    else
                        await host.StopAsync().ConfigureAwait(false);
                }
                catch (Exception error) { logger.LogWarning("Backend shutdown failed ({Type}).", error.GetType().Name); }
            }
        }
    }

    private static async Task RestoreModelAsync(IHost host, AppSettings settings, RecoveryStartupDecision? decision,
        CancellationToken stopping, ILogger logger)
    {
        var config = EmbeddedHost.Active ? EmbeddedHost.ReadModelConfiguration() : LlamaEngineManager.ReadCompanionBackendModel(settings);
        if (decision?.AllowModelLoad == false || config is not { ModelPath: { Length: > 0 } path }
            || !File.Exists(path) || host.Services.GetService<LlamaEngineManager>() is not { } engine) return;
        try { await engine.LoadModelAsync(path, config.Clone(), stopping).ConfigureAwait(false); }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (Exception error) { logger.LogWarning("Backend model restore failed ({Type}).", error.GetType().Name); }
    }
}
