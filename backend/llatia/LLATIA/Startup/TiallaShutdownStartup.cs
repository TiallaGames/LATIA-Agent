using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using LLATIA.Core;
using LLATIA.Core.Events;
using LLATIA.Core.Shutdown;
using LLATIA.Services;

namespace LLATIA.Startup
{
    public static class TiallaShutdownStartup
    {
        public static IServiceCollection AddTiallaShutdown(this IServiceCollection services, AppSettings settings)
        {
            var root = LLATIA.Services.BackendStoragePaths.DocumentsDirectory;

            services.AddSingleton<IShutdownMarkerStore>(_ => new ShutdownMarkerFileStore(root));
            services.AddSingleton<IChildProcessRegistry>(_ => new ChildProcessRegistry());

            services.AddSingleton<IShutdownCoordinator>(sp =>
            {
                var coordinator = new ShutdownCoordinator(
                    policy: new ShutdownPolicy(),
                    lifecycle: sp.GetService<Core.Lifecycle.IHostLifecycleService>(),
                    markerStore: sp.GetService<IShutdownMarkerStore>(),
                    bus: sp.GetService<IDomainEventBus>(),
                    childSnapshotProvider: () => sp.GetService<IChildProcessRegistry>()?.Snapshot()
                        .Where(c => c.State is ChildProcessShutdownState.Running or ChildProcessShutdownState.GracefulRequested)
                        .Select(ShutdownMarkerFileStore.EncodeChild).ToList() ?? (IReadOnlyList<string>)Array.Empty<string>());
                RegisterParticipants(coordinator, sp);
                return coordinator;
            });

            services.AddSingleton(sp => new StartupShutdownRecovery(
                sp.GetRequiredService<IShutdownMarkerStore>(),
                checks: new[]
                {
                    new StartupRecoveryCheck("settings-store", () => sp.GetService<AppSettingsStore>() is not null),
                    new StartupRecoveryCheck("memory-store", () => sp.GetService<Core.Memory.MemoryStore>() is not null),
                    new StartupRecoveryCheck("artifact-store", () =>
                    {
                        var stats = sp.GetService<Core.Artifacts.IArtifactStore>()?.Stats();
                        return stats is not null;
                    }),
                },
                reconcileInterrupted: null,
                bus: sp.GetService<IDomainEventBus>()));

            services.AddSingleton<IStartupInitializer>(sp => new ShutdownRecoveryInitializer(sp));
            return services;
        }


        private static void RegisterParticipants(IShutdownCoordinator coordinator, IServiceProvider sp)
        {
            coordinator.RegisterParticipant(new ShutdownParticipant
            {
                Id = "cancel.origin", OwningModule = "Core.Ai.Cancellation", Phase = ShutdownPhase.StopAcceptingWork,
                CancellationBehavior = "stop-only",
                StopAsync = _ =>
                {
                    var tracker = sp.GetService<Core.Ai.Cancellation.IInferenceCancellationTracker>();
                    tracker?.RecordRequested(Core.Ai.Cancellation.CancellationOrigin.AppShutdown, "host-shutdown");
                    tracker?.RecordCompleted("host-shutdown", cleanupOk: true);
                    return Task.CompletedTask;
                },
            });

            coordinator.RegisterParticipant(new ShutdownParticipant
            {
                Id = "health.notready", OwningModule = "Core.Health", Phase = ShutdownPhase.MarkHostNotReady,
                CancellationBehavior = "cooperative-cancel-and-drain",
                StopAsync = async ctx =>
                {
                    var health = sp.GetService<Core.Health.IHealthService>();
                    if (health is not null)
                        await health.StopAsync(ctx.GracefulToken).ConfigureAwait(false);
                },
            });

            coordinator.RegisterParticipant(new ShutdownParticipant
            {
                Id = "ingress.api-gate", OwningModule = "LLATIA.Server", Phase = ShutdownPhase.StopExternalIngress,
                CancellationBehavior = "stop-only", RecoveryBehavior = "none",
                StopAsync = _ => Task.CompletedTask,
                StatusProbe = () => "new generation requests rejected (503)",
            });

            coordinator.RegisterParticipant(new ShutdownParticipant
            {
                Id = "inference.scheduler", OwningModule = "Core.Ai.Scheduling", Phase = ShutdownPhase.CancelInteractiveWork,
                CancellationBehavior = "drain-then-cancel", GracefulTimeout = TimeSpan.FromSeconds(6),
                StopAsync = async _ =>
                {
                    var scheduler = sp.GetService<Core.Ai.Scheduling.IInferenceScheduler>();
                    if (scheduler is not null) await scheduler.ShutdownAsync().ConfigureAwait(false);
                },
            });

            coordinator.RegisterParticipant(new ShutdownParticipant
            {
                Id = "background.supervisor", OwningModule = "Core.Background", Phase = ShutdownPhase.StopAutomationsAndBackgroundJobs,
                CancellationBehavior = "cooperative-cancel", GracefulTimeout = TimeSpan.FromSeconds(8),
                StopAsync = async _ =>
                {
                    var supervisor = sp.GetService<Core.Background.IBackgroundTaskSupervisor>();
                    if (supervisor is not null) await supervisor.ShutdownAllAsync().ConfigureAwait(false);
                },
            });

            coordinator.RegisterParticipant(new ShutdownParticipant
            {
                Id = "browser.sessions", OwningModule = "Core.Browser", Phase = ShutdownPhase.StopSubagentsResearchAndBrowserSessions,
                OwnsChildProcesses = true, CancellationBehavior = "cooperative-cancel",
                StopAsync = async _ =>
                {
                    var browser = sp.GetService<Core.Browser.IBrowserAutomationService>();
                    if (browser is not null) await browser.ShutdownAsync().ConfigureAwait(false);
                },
            });

            coordinator.RegisterParticipant(new ShutdownParticipant
            {
                Id = "connectors.mcp", OwningModule = "Core.Connectors", Phase = ShutdownPhase.StopConnectorsMcpAndExternalProcesses,
                Criticality = ShutdownParticipantCriticality.Critical, OwnsChildProcesses = true,
                Dependencies = new[] { new ShutdownParticipantDependency("background.supervisor"), new ShutdownParticipantDependency("browser.sessions") },
                GracefulTimeout = TimeSpan.FromSeconds(8),
                StopAsync = async _ =>
                {
                    var connectors = sp.GetService<Core.Connectors.IAgentConnectorService>();
                    if (connectors is not null) await connectors.ShutdownAllAsync().ConfigureAwait(false);
                },
            });

            coordinator.RegisterParticipant(new ShutdownParticipant
            {
                Id = "flush.producers-quiesced", OwningModule = "Core.Learning/Memory", Phase = ShutdownPhase.FlushLearningDreamingAndMemoryJobs,
                CancellationBehavior = "stop-only", RecoveryBehavior = "marker",
                StopAsync = _ => Task.CompletedTask,
                StatusProbe = () => "producers stop in reverse hosted order before the final memory flush",
            });

            coordinator.RegisterParticipant(new ShutdownParticipant
            {
                Id = "settings.flush", OwningModule = "LLATIA.Services", Phase = ShutdownPhase.FlushArtifactsTracesSettingsAndStores,
                Criticality = ShutdownParticipantCriticality.Critical, OwnsStores = true,
                CancellationBehavior = "stop-only", RecoveryBehavior = "marker",
                StopAsync = _ => { sp.GetService<AppSettingsStore>()?.Flush(); return Task.CompletedTask; },
            });

            coordinator.RegisterParticipant(new ShutdownParticipant
            {
                Id = "host.stop", OwningModule = "Microsoft.Extensions.Hosting", Phase = ShutdownPhase.StopIpcAndLocalApi,
                Criticality = ShutdownParticipantCriticality.Critical, OwnsStores = true,
                Dependencies = new[] { new ShutdownParticipantDependency("settings.flush"), new ShutdownParticipantDependency("unity.processes") },
                CancellationBehavior = "drain-then-cancel",
                GracefulTimeout = TimeSpan.FromSeconds(20), ForceTimeout = TimeSpan.FromSeconds(5),
                StopAsync = async ctx =>
                {
                    var host = sp.GetService<IHost>();
                    if (host is not null) await host.StopAsync(ctx.ForceToken).ConfigureAwait(false);
                },
            });

            coordinator.RegisterParticipant(new ShutdownParticipant
            {
                Id = "ai.context-pool", OwningModule = "Core.Ai.Contexts", Phase = ShutdownPhase.DisposeContextsEmbeddingsAndModel,
                Criticality = ShutdownParticipantCriticality.Critical, OwnsNativeResources = true,
                Dependencies = new[] { new ShutdownParticipantDependency("host.stop"), new ShutdownParticipantDependency("inference.scheduler") },
                CancellationBehavior = "drain-then-cancel", GracefulTimeout = TimeSpan.FromSeconds(10),
                StopAsync = async _ =>
                {
                    var pool = sp.GetService<Core.Ai.Contexts.IAiContextPool>();
                    if (pool is not null) await pool.DisposeAsync().ConfigureAwait(false);
                },
            });

            coordinator.RegisterParticipant(new ShutdownParticipant
            {
                Id = "leak.check", OwningModule = "Core.Shutdown", Phase = ShutdownPhase.CompleteShutdown,
                CancellationBehavior = "stop-only",
                StopAsync = _ =>
                {
                    var registry = sp.GetService<IChildProcessRegistry>();
                    return registry?.AnyAlive() == true
                        ? throw new InvalidOperationException("owned child process still alive at exit")
                        : Task.CompletedTask;
                },
            });
        }

        private sealed class ShutdownRecoveryInitializer : IStartupInitializer
        {
            private readonly IServiceProvider _services;
            public ShutdownRecoveryInitializer(IServiceProvider services) => _services = services;
            public string Name => "ShutdownRecovery";

            public void Initialize(IHost host)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var recovery = _services.GetService<StartupShutdownRecovery>();
                        if (recovery is not null) await recovery.RunAsync().ConfigureAwait(false);
                        _services.GetService<Core.Health.IHealthService>()?.RefreshSoon();
                    }
                    catch {                                                                  }
                });
            }
        }
    }
}
