using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Background;

namespace LLATIA.Services.Background
{
    public static class AppBackgroundTasks
    {
        public static IReadOnlyList<BackgroundTaskRegistration> Build(AppSettings settings, IServiceProvider sp)
        {
            return new List<BackgroundTaskRegistration>
            {
                new(BackgroundTaskId.From("storage.cleanup"), "Artifact & trace retention cleanup",
                    BackgroundTaskKind.ArtifactCleanup, "ArtifactTraceStore",
                    new BackgroundTaskPolicy
                    {
                        Interval = TimeSpan.FromHours(6),
                        StartupDelay = TimeSpan.FromMinutes(5),
                        Criticality = BackgroundTaskCriticality.Optional,
                        Retry = new BackgroundTaskRetryPolicy(BackgroundRetryKind.FixedDelay, MaxAttempts: 2) { BaseDelay = TimeSpan.FromMinutes(10) },
                    })
                {
                    SafeToRunOnDemand = true,
                    Run = _ =>
                    {
                        sp.GetService<Core.Artifacts.ArtifactTraceStore>()?.Cleanup();
                        return Task.CompletedTask;
                    },
                },

                new(BackgroundTaskId.From("data.lifecycle.scan"), "Data lifecycle scan (usage + storage pressure)",
                    BackgroundTaskKind.Custom, "DataLifecycle",
                    new BackgroundTaskPolicy
                    {
                        Interval = TimeSpan.FromHours(12),
                        StartupDelay = TimeSpan.FromMinutes(6),
                        Criticality = BackgroundTaskCriticality.Optional,
                        Retry = new BackgroundTaskRetryPolicy(BackgroundRetryKind.FixedDelay, MaxAttempts: 2) { BaseDelay = TimeSpan.FromMinutes(15) },
                    })
                {
                    SafeToRunOnDemand = true,
                    Run = _ =>
                    {
                        sp.GetService<Core.DataLifecycle.IDataLifecycleService>()?.Scan();
                        return Task.CompletedTask;
                    },
                },

                new(BackgroundTaskId.From("memory.sweep"), "Expired memory sweep",
                    BackgroundTaskKind.MemoryCuration, "MemoryStore",
                    new BackgroundTaskPolicy
                    {
                        Interval = TimeSpan.FromHours(1),
                        StartupDelay = TimeSpan.FromMinutes(3),
                        Criticality = BackgroundTaskCriticality.Important,
                        Retry = new BackgroundTaskRetryPolicy(BackgroundRetryKind.ExponentialBackoff, MaxAttempts: 3) { BaseDelay = TimeSpan.FromMinutes(1) },
                    })
                {
                    SafeToRunOnDemand = true,
                    Run = async _ =>
                    {
                        var store = sp.GetService<Core.Memory.MemoryStore>();
                        if (store is not null) await store.CleanupExpiredAsync().ConfigureAwait(false);
                    },
                },

                new(BackgroundTaskId.From("vector.rebuild"), "Semantic vector index rebuild",
                    BackgroundTaskKind.RagReindex, "VectorIndexProvider",
                    new BackgroundTaskPolicy
                    {
                        Interval = TimeSpan.FromMinutes(10),
                        StartupDelay = TimeSpan.FromSeconds(20),
                        RunOnStartup = true,
                        Criticality = BackgroundTaskCriticality.Optional,
                        Retry = new BackgroundTaskRetryPolicy(BackgroundRetryKind.FixedDelay, MaxAttempts: 2) { BaseDelay = TimeSpan.FromMinutes(2) },
                        Shutdown = BackgroundShutdownBehavior.CancelImmediately,
                    })
                {
                    SafeToRunOnDemand = true,
                    Run = async ctx =>
                    {
                        var provider = sp.GetService<Core.Memory.Vector.IVectorIndexProvider>();
                        if (provider is null) { ctx.ProgressNote = "skipped (no provider)"; return; }
                        var ok = await provider.RebuildAsync(ctx.CancellationToken).ConfigureAwait(false);
                        ctx.ProgressNote = ok ? $"indexed {provider.Stats().IndexedCount} vector(s)" : "rebuild reported failure (scan fallback active)";
                    },
                },

                new(BackgroundTaskId.From("memory.embedding.reconcile"), "Persistent embedding reconciliation",
                    BackgroundTaskKind.RagReindex, "PersistentEmbeddingReconciler",
                    new BackgroundTaskPolicy
                    {
                        Interval = TimeSpan.FromMinutes(30),
                        StartupDelay = TimeSpan.FromSeconds(10),
                        RunOnStartup = true,
                        Criticality = BackgroundTaskCriticality.Optional,
                        Retry = new BackgroundTaskRetryPolicy(BackgroundRetryKind.FixedDelay, MaxAttempts: 2)
                        { BaseDelay = TimeSpan.FromMinutes(5) },
                        Shutdown = BackgroundShutdownBehavior.CancelImmediately,
                    })
                {
                    SafeToRunOnDemand = true,
                    Run = async ctx =>
                    {
                        var reconciler = sp.GetService<Core.Memory.PersistentEmbeddingReconciler>();
                        if (reconciler is null) { ctx.ProgressNote = "skipped (no reconciler)"; return; }
                        var result = await reconciler
                            .ReconcileAsync(cancellationToken: ctx.CancellationToken)
                            .ConfigureAwait(false);
                        ctx.ProgressNote = result.State switch
                        {
                            Core.Memory.PersistentEmbeddingReconcileState.Reembedded =>
                                $"re-embedded {result.Reembedded}; {result.Remaining} remaining; {result.Failed} failed",
                            Core.Memory.PersistentEmbeddingReconcileState.AlreadyCurrent => "embedding corpus is current",
                            Core.Memory.PersistentEmbeddingReconcileState.Busy => "skipped (re-embed already running)",
                            Core.Memory.PersistentEmbeddingReconcileState.SkippedUnavailable => "skipped (dedicated model unavailable)",
                            _ => "skipped (no dedicated embedding model configured)",
                        };
                    },
                },

                new(BackgroundTaskId.From("plugins.refresh"), "Plugin directory re-discovery",
                    BackgroundTaskKind.ConnectorRefresh, "PluginRegistry",
                    new BackgroundTaskPolicy
                    {
                        Interval = TimeSpan.FromHours(1),
                        StartupDelay = TimeSpan.FromMinutes(10),
                        Criticality = BackgroundTaskCriticality.Optional,
                        Retry = new BackgroundTaskRetryPolicy(BackgroundRetryKind.None),
                    })
                {
                    SafeToRunOnDemand = true,
                    Run = _ =>
                    {
                        sp.GetService<Core.Plugins.IAgentPluginService>()?.Refresh();
                        return Task.CompletedTask;
                    },
                },

                new(BackgroundTaskId.From("health.periodic"), "Health checks (periodic)",
                    BackgroundTaskKind.HealthCheck, "HealthService",
                    new BackgroundTaskPolicy { Criticality = BackgroundTaskCriticality.Important })
                {
                    StatusProbe = () => sp.GetService<Core.Health.IHealthService>() is not null
                        ? BackgroundTaskStatus.Running : BackgroundTaskStatus.Degraded,
                },

                new(BackgroundTaskId.From("automation.loop"), "Automation scheduler loop",
                    BackgroundTaskKind.AutomationLoop, "AutomationScheduler",
                    new BackgroundTaskPolicy { Criticality = BackgroundTaskCriticality.Important })
                {
                    StatusProbe = () => sp.GetService<Core.Automations.IAutomationScheduler>() is not null
                        ? BackgroundTaskStatus.Running : BackgroundTaskStatus.Degraded,
                },

                new(BackgroundTaskId.From("memory.extraction"), "Memory extraction loop",
                    BackgroundTaskKind.MemoryExtraction, "MemoryIngestionService",
                    new BackgroundTaskPolicy { Criticality = BackgroundTaskCriticality.Important })
                {
                    StatusProbe = () => sp.GetService<Core.Memory.MemoryIngestionService>() is not null
                        ? BackgroundTaskStatus.Running : BackgroundTaskStatus.Degraded,
                },

                new(BackgroundTaskId.From("memory.curation"), "Memory curator",
                    BackgroundTaskKind.MemoryCuration, "MemoryCurator",
                    new BackgroundTaskPolicy { Criticality = BackgroundTaskCriticality.Optional })
                {
                    StatusProbe = () => sp.GetService<Core.Memory.Curator.IMemoryCurator>() is not null
                        ? BackgroundTaskStatus.Running : BackgroundTaskStatus.Scheduled,
                },
            };
        }
    }
}
