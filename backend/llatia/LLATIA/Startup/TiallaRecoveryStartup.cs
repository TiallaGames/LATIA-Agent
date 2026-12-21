using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Events;
using LLATIA.Core.Recovery;
using LLATIA.Agent.Cron;
using LLATIA.Agent.GitHub;
using LLATIA.Agent.Git;
using LLATIA.Agent.Recovery;
using LLATIA.Agent.Remote;
using LLATIA.Agent.Sandbox;
using LLATIA.Services;

namespace LLATIA.Startup
{
    public static class TiallaRecoveryStartup
    {
        public static IServiceCollection AddTiallaProductRecovery(this IServiceCollection services, AppSettings settings)
        {
            var root = LLATIA.Services.BackendStoragePaths.DocumentsDirectory;

            services.AddSingleton(_ => new OperationLedger(requireStartupRecovery: true));
            services.AddSingleton<IOperationLedger>(sp => sp.GetRequiredService<OperationLedger>());
            services.AddSingleton<IOperationRecoveryProbe>(sp => new DelegateOperationRecoveryProbe(
                "sandbox-lease",
                cancellationToken =>
                {
                    _ = sp.GetRequiredService<IExecutionBroker>().CleanupStaleLeases();
                    return Task.CompletedTask;
                }));
            services.AddSingleton<IOperationRecoveryProbe>(sp => new DelegateOperationRecoveryProbe(
                "session-lease",
                async cancellationToken =>
                {
                    _ = await sp.GetRequiredService<WorktreeManager>()
                        .DiscoverOrphansAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                }));
            services.AddSingleton<IOperationRecoveryProbe>(sp => new DelegateOperationRecoveryProbe(
                "cron-claim",
                cancellationToken => ReconcileCronAsync(sp, cancellationToken)));
            services.AddSingleton<IOperationRecoveryProbe>(sp => new DelegateOperationRecoveryProbe(
                "github-write",
                cancellationToken => ReconcileGitHubAsync(sp, cancellationToken)));
            services.AddSingleton<IOperationRecoveryProbe>(sp => new DelegateOperationRecoveryProbe(
                "remote-job",
                cancellationToken => sp.GetRequiredService<RemoteEnvironmentManager>()
                    .ReconcileOperationsAsync(cancellationToken)));
            services.AddSingleton<IOperationRecoveryProbe>(sp => new DelegateOperationRecoveryProbe(
                "prompt-queue",
                cancellationToken =>
                {
                    var queue = sp.GetRequiredService<LLATIA.Services.Agent.IAgentPromptQueueStore>();
                    if (queue is LLATIA.Services.Agent.JsonAgentPromptQueueStore
                        { IsHealthy: false } persistent)
                    {
                        throw new InvalidDataException(persistent.HealthCode);
                    }
                    _ = queue.Snapshot();
                    return Task.CompletedTask;
                }));
            services.AddSingleton<IOperationRecoveryProbe>(sp => new DelegateOperationRecoveryProbe(
                "gateway-delivery",
                cancellationToken => (sp.GetRequiredService<LLATIA.Services.Messaging.IExternalMessageDeliveryLedger>()
                    as LLATIA.Services.Messaging.ExternalMessageDeliveryLedger)?.ReconcileGlobalAsync(cancellationToken)
                    ?? Task.CompletedTask));
            services.AddSingleton<OperationRecoveryCoordinator>();

            services.AddSingleton<IProductRecoveryService>(sp =>
            {
                var service = new ProductRecoveryService(
                    policy: new ProductRecoveryPolicy(),
                    crashMarker: new CrashLoopMarkerFileStore(root),
                    checks: BuildChecks(sp, settings),
                    storeProbes: BuildStoreProbes(sp, root),
                    bundleSections: BuildBundleSections(sp, settings),
                    checkpointService: sp.GetService<Core.Checkpoints.ICheckpointService>(),
                    artifactStore: sp.GetService<Core.Artifacts.IArtifactStore>(),
                    bus: sp.GetService<IDomainEventBus>(),
                    bundleRoot: Path.Combine(root, "Diagnostics"));
                RegisterActions(service, sp, settings, root);
                return service;
            });
            return services;
        }

        private static async Task ReconcileGitHubAsync(
            IServiceProvider services,
            CancellationToken cancellationToken)
        {
            var store = services.GetRequiredService<GitHubIntegrationStore>();
            var health = await store.InspectReceiptLedgerAsync(cancellationToken).ConfigureAwait(false);
            if (health.State == GitHubReceiptLedgerState.ReconciliationRequired)
                throw new InvalidDataException("github-reconciliation-required");

            var ledger = services.GetRequiredService<IOperationLedger>();
            foreach (var receipt in await store.ListReceiptsAsync(10_000, cancellationToken).ConfigureAwait(false))
            {
                var operation = await ledger.PrepareAsync(new OperationPrepareRequest
                {
                    Kind = "github-" + receipt.Category,
                    IdempotencyKey = "github:" + receipt.IdempotencyKey,
                    LegacyReceiptId = receipt.Id,
                    RetryPolicy = OperationRetryPolicy.ReconcileThenRetry,
                    SafetyRequirements = OperationSafetyRequirement.Approval
                                         | OperationSafetyRequirement.NetworkPolicy
                                         | OperationSafetyRequirement.Permission
                                         | OperationSafetyRequirement.IdempotentTarget
                                         | OperationSafetyRequirement.RemoteReconciliation,
                }, cancellationToken).ConfigureAwait(false);
                if (operation.State is OperationState.SideEffectCommitted or OperationState.Completed)
                {
                    if (receipt.Status != GitHubExternalWriteStatus.Succeeded)
                    {
                        _ = await store.SaveReceiptAsync(
                            receipt with
                            {
                                Status = GitHubExternalWriteStatus.Succeeded,
                                UpdatedUtc = DateTimeOffset.UtcNow,
                                ErrorCode = null,
                            },
                            cancellationToken).ConfigureAwait(false);
                    }
                    if (operation.State == OperationState.SideEffectCommitted)
                    {
                        _ = await ledger.CompleteAsync(
                            operation.Id,
                            "github-reconciled",
                            cancellationToken).ConfigureAwait(false);
                    }
                    continue;
                }

                switch (receipt.Status)
                {
                    case GitHubExternalWriteStatus.Succeeded:
                        if (operation.State == OperationState.Prepared)
                            operation = await ledger.MarkStartedAsync(operation.Id, cancellationToken).ConfigureAwait(false);
                        if (operation.State is OperationState.Started or OperationState.Unknown or OperationState.Failed)
                            operation = await ledger.MarkSideEffectCommittedAsync(
                                operation.Id,
                                "legacy-github-receipt",
                                receipt.RemoteResourceId ?? receipt.Id,
                                cancellationToken).ConfigureAwait(false);
                        if (operation.State == OperationState.SideEffectCommitted)
                            _ = await ledger.CompleteAsync(operation.Id, "github-reconciled", cancellationToken).ConfigureAwait(false);
                        break;
                    case GitHubExternalWriteStatus.Pending:
                    case GitHubExternalWriteStatus.Unknown:
                        if (operation.State == OperationState.Prepared
                            && operation.PreparedAt <= receipt.CreatedUtc)
                            break;
                        if (operation.State == OperationState.Prepared)
                            operation = await ledger.MarkStartedAsync(operation.Id, cancellationToken).ConfigureAwait(false);
                        if (operation.State == OperationState.Started)
                            _ = await ledger.MarkUnknownAsync(operation.Id, "legacy-github-unresolved", cancellationToken).ConfigureAwait(false);
                        break;
                    case GitHubExternalWriteStatus.Failed:
                        if (operation.State == OperationState.Prepared)
                            _ = await ledger.FailAsync(operation.Id, "legacy-github-failed", true, cancellationToken).ConfigureAwait(false);
                        break;
                }
            }
        }

        private static async Task ReconcileCronAsync(
            IServiceProvider services,
            CancellationToken cancellationToken)
        {
            var legacyLedger = new CronExecutionLedger(LLATIA.Agent.Config.AgentHome.Resolve().CronDirectory);
            _ = await legacyLedger.RecoverInterruptedAsync(cancellationToken).ConfigureAwait(false);

            var ledger = services.GetRequiredService<IOperationLedger>();
            CronExecutionCursor? cursor = null;
            while (true)
            {
                var records = await legacyLedger.ListAsync(
                    limit: 500,
                    before: cursor,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                foreach (var record in records)
                {
                    var operation = await ledger.PrepareAsync(new OperationPrepareRequest
                    {
                        Kind = "cron-claim",
                        IdempotencyKey = "cron:" + record.Id,
                        LegacyReceiptId = record.Id,
                        RetryPolicy = OperationRetryPolicy.ReconcileThenRetry,
                        SafetyRequirements = OperationSafetyRequirement.Approval
                                             | OperationSafetyRequirement.NetworkPolicy
                                             | OperationSafetyRequirement.Sandbox
                                             | OperationSafetyRequirement.Permission
                                             | OperationSafetyRequirement.IdempotentTarget,
                    }, cancellationToken).ConfigureAwait(false);
                    if (operation.State == OperationState.Completed)
                        continue;

                    if (record.Status == CronExecutionStatus.Completed)
                    {
                        if (operation.State == OperationState.Prepared)
                            operation = await ledger.MarkStartedAsync(operation.Id, cancellationToken).ConfigureAwait(false);
                        if (operation.State is OperationState.Started or OperationState.Unknown or OperationState.Failed)
                            operation = await ledger.MarkSideEffectCommittedAsync(
                                operation.Id,
                                "legacy-cron-receipt",
                                record.Id,
                                cancellationToken).ConfigureAwait(false);
                        if (operation.State == OperationState.SideEffectCommitted)
                            _ = await ledger.CompleteAsync(operation.Id, "cron-reconciled", cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    if (operation.State == OperationState.Failed && operation.DefinitelyNotStarted)
                        continue;
                    if (operation.State == OperationState.Prepared)
                        operation = await ledger.MarkStartedAsync(operation.Id, cancellationToken).ConfigureAwait(false);
                    if (operation.State is OperationState.Started or OperationState.Failed)
                        _ = await ledger.MarkUnknownAsync(
                            operation.Id,
                            record.Status == CronExecutionStatus.Unknown
                                ? "legacy-cron-interrupted"
                                : "legacy-cron-unresolved",
                            cancellationToken).ConfigureAwait(false);
                }

                if (records.Count < 500)
                    break;
                var oldest = records[^1];
                cursor = new CronExecutionCursor(oldest.ClaimedAt, oldest.Id);
            }
        }


        private static RecoveryCheck[] BuildChecks(IServiceProvider sp, AppSettings settings) => new[]
        {
            new RecoveryCheck("settings-store", RecoveryReason.SettingsValidationCritical, () =>
                sp.GetService<AppSettingsStore>() is null
                    ? RecoveryCheckResult.Fail(RecoverySeverity.Critical, "settings store unavailable — settings may be invalid")
                    : RecoveryCheckResult.Pass()),

            new RecoveryCheck("config-validation", RecoveryReason.SettingsValidationCritical, () =>
            {
                var report = sp.GetService<Core.Validation.IConfigurationValidator>()?.LatestReport;
                return report is { CriticalCount: > 0 }
                    ? RecoveryCheckResult.Fail(RecoverySeverity.Critical, $"{report.CriticalCount} critical configuration issue(s)")
                    : RecoveryCheckResult.Pass();
            }),

            new RecoveryCheck("config-migration", RecoveryReason.SettingsValidationCritical, () =>
            {
                var result = sp.GetService<Core.Configuration.IConfigurationMigrationService>()?.LastResult;
                return result is { RequiresSafeMode: true }
                    ? RecoveryCheckResult.Fail(RecoverySeverity.Critical, "configuration could not be migrated safely: " + result.Outcome)
                    : RecoveryCheckResult.Pass();
            }),

            new RecoveryCheck("previous-shutdown", RecoveryReason.IncompletePreviousShutdown, () =>
                sp.GetService<Core.Shutdown.IShutdownMarkerStore>()?.Read() is not null
                    ? RecoveryCheckResult.Fail(RecoverySeverity.Warning, "the previous shutdown did not complete")
                    : RecoveryCheckResult.Pass()),

            new RecoveryCheck("global-operation-ledger", RecoveryReason.CorruptedOrLockedStore, () =>
            {
                var ledger = sp.GetService<IOperationLedger>();
                if (ledger is null || !ledger.IsHealthy)
                    return RecoveryCheckResult.Fail(RecoverySeverity.Critical, "global operation ledger unavailable; side effects blocked");
                try
                {
                    var unknown = ledger.ListUnresolvedAsync(500).GetAwaiter().GetResult()
                        .Count(item => item.State == OperationState.Unknown);
                    return unknown > 0
                        ? RecoveryCheckResult.Fail(RecoverySeverity.Warning, $"{unknown} external operation(s) may already have executed")
                        : RecoveryCheckResult.Pass();
                }
                catch
                {
                    return RecoveryCheckResult.Fail(RecoverySeverity.Critical, "global operation ledger could not be inspected; side effects blocked");
                }
            }),

            new RecoveryCheck("leaked-children", RecoveryReason.LeakedChildProcess, () =>
                sp.GetService<Core.Shutdown.IChildProcessRegistry>()?.AnyAlive() == true
                    ? RecoveryCheckResult.Fail(RecoverySeverity.Warning, "a previously owned external process is still running")
                    : RecoveryCheckResult.Pass()),

            new RecoveryCheck("extension-state", RecoveryReason.RevokedOrQuarantinedPackage, () =>
            {
                var packages = sp.GetService<Core.Extensions.SupplyChain.IExtensionSupplyChainService>()?.Packages();
                var bad = packages?.Count(p => p.State is Core.Extensions.SupplyChain.ExtensionPackageState.Revoked
                    or Core.Extensions.SupplyChain.ExtensionPackageState.Quarantined) ?? 0;
                return bad > 0
                    ? RecoveryCheckResult.Fail(RecoverySeverity.Warning, $"{bad} extension(s) are quarantined or revoked")
                    : RecoveryCheckResult.Pass();
            }),

            new RecoveryCheck("localapi-exposure", RecoveryReason.LocalApiUnsafeExposure, () =>
            {
                if (!settings.EnableLocalApi) return RecoveryCheckResult.Pass();
                if (settings.LocalApiAllowNonLoopback && string.IsNullOrEmpty(settings.LocalApiKey))
                    return RecoveryCheckResult.Fail(RecoverySeverity.Critical, "local API exposed beyond loopback WITHOUT a key");
                if (settings.LocalApiAllowNonLoopback)
                    return RecoveryCheckResult.Fail(RecoverySeverity.Warning, "local API exposed beyond loopback");
                return RecoveryCheckResult.Pass();
            }),

            new RecoveryCheck("model-path", RecoveryReason.InvalidModelPath, () =>
            {
                var path = settings.ModelRepositoryPath;
                return string.IsNullOrWhiteSpace(path) || Directory.Exists(path)
                    ? RecoveryCheckResult.Pass()
                    : RecoveryCheckResult.Fail(RecoverySeverity.Warning, "the model folder does not exist");
            }),

            new RecoveryCheck("memory-quarantine", RecoveryReason.ContaminatedOrQuarantinedMemory, () =>
            {
                var pending = sp.GetService<Core.Trust.IQuarantineStore>()?.PendingCount ?? 0;
                return pending >= 10
                    ? RecoveryCheckResult.Fail(RecoverySeverity.Warning, $"{pending} memory item(s) await contamination review")
                    : RecoveryCheckResult.Pass();
            }),
        };


        private static Func<StoreIntegrityRow>[] BuildStoreProbes(IServiceProvider sp, string root) => new Func<StoreIntegrityRow>[]
        {
            () => new StoreIntegrityRow("settings", Required: true,
                Readable: sp.GetService<AppSettingsStore>() is not null, "settings persistence"),
            () => new StoreIntegrityRow("memory", Required: true,
                Readable: sp.GetService<Core.Memory.MemoryStore>() is not null, "semantic + chat memory"),
            () => new StoreIntegrityRow("artifacts", Required: false,
                Readable: SafeProbe(() => sp.GetService<Core.Artifacts.IArtifactStore>()?.Stats() is not null),
                "artifact/trace store") { DerivedRebuildable = false },
            () => new StoreIntegrityRow("web-cache", Required: false,
                Readable: sp.GetService<Core.Web.IWebContentCache>() is not null, "web content cache")
                { DerivedRebuildable = true },
            () => new StoreIntegrityRow("quarantine", Required: false,
                Readable: SafeProbe(() => { _ = sp.GetService<Core.Trust.IQuarantineStore>()?.PendingCount; return true; }),
                "trust quarantine store") { DerivedRebuildable = false },
            () => new StoreIntegrityRow("global-operation-ledger", Required: true,
                Readable: sp.GetService<IOperationLedger>()?.IsHealthy == true,
                "metadata-only external operation authority") { DerivedRebuildable = false },
            () => new StoreIntegrityRow("prompt-queue", Required: true,
                Readable: sp.GetService<LLATIA.Services.Agent.IAgentPromptQueueStore>() is { } queue
                          && queue is not LLATIA.Services.Agent.JsonAgentPromptQueueStore { IsHealthy: false },
                "durable queued-prompt attempt markers") { DerivedRebuildable = false },
        };

        private static bool SafeProbe(Func<bool?> probe)
        {
            try { return probe() ?? false; } catch { return false; }
        }


        private static void RegisterActions(ProductRecoveryService service, IServiceProvider sp, AppSettings settings, string root)
        {
            service.RegisterAction(new RecoveryAction
            {
                Id = "reset-exposure", Kind = RecoveryActionKind.ResetUnsafeExposure,
                Title = "Reset local API to loopback-only",
                PlainDescription = "Stops exposing the local API beyond this computer.",
                Risk = RecoveryActionRisk.Reversible,
                Addresses = new[] { RecoveryReason.LocalApiUnsafeExposure },
                ExecuteAsync = _ => { settings.LocalApiAllowNonLoopback = false; return Task.FromResult("exposure reset to loopback-only"); },
                RollbackAsync = _ => { settings.LocalApiAllowNonLoopback = true; return Task.CompletedTask; },
            });

            service.RegisterAction(new RecoveryAction
            {
                Id = "regen-api-key", Kind = RecoveryActionKind.RegenerateApiKey,
                Title = "Regenerate the local API key",
                PlainDescription = "Creates a new key; programs using the old key stop working immediately.",
                Risk = RecoveryActionRisk.Destructive,
                Addresses = new[] { RecoveryReason.LocalApiUnsafeExposure },
                ExecuteAsync = _ =>
                {
                    var gateway = sp.GetService<Core.Api.ILocalApiSecurityGateway>();
                    if (gateway is null) throw new InvalidOperationException("gateway unavailable");
                    var old = gateway.Keys().FirstOrDefault(k => !k.Revoked && k.Companion is null);
                    var (_, raw) = old is null ? gateway.GenerateKey("recovery") : gateway.RotateKey(old.KeyId, "recovery");
                    settings.LocalApiKey = raw;
                    return Task.FromResult("a new key was generated; old keys revoked");
                },
            });

            service.RegisterAction(new RecoveryAction
            {
                Id = "quarantine-extensions", Kind = RecoveryActionKind.DisableAllExtensions,
                Title = "Quarantine all managed extensions",
                PlainDescription = "Holds every supply-chain managed extension for review (nothing is deleted).",
                Risk = RecoveryActionRisk.Destructive,
                Addresses = new[] { RecoveryReason.ExtensionValidationFailure, RecoveryReason.RevokedOrQuarantinedPackage },
                ExecuteAsync = _ =>
                {
                    var chain = sp.GetService<Core.Extensions.SupplyChain.IExtensionSupplyChainService>();
                    if (chain is null) throw new InvalidOperationException("supply chain unavailable");
                    var count = 0;
                    foreach (var p in chain.Packages().Where(p => p.State == Core.Extensions.SupplyChain.ExtensionPackageState.Active))
                        if (chain.QuarantinePackage(p.Identity.PackageId, "recovery")) count++;
                    return Task.FromResult($"{count} extension(s) quarantined for review");
                },
            });

            service.RegisterAction(new RecoveryAction
            {
                Id = "contamination-scan", Kind = RecoveryActionKind.RunContaminationScan,
                Title = "Run memory contamination scan",
                PlainDescription = "Checks stored memories for contamination. Proposal-only — nothing changes.",
                Risk = RecoveryActionRisk.ReadOnly,
                Addresses = new[] { RecoveryReason.ContaminatedOrQuarantinedMemory, RecoveryReason.FailedMemoryMigration },
                ExecuteAsync = async ct =>
                {
                    var scanner = sp.GetService<Core.Trust.IContaminationScanner>()
                        ?? throw new InvalidOperationException("scanner unavailable");
                    var report = await scanner.ScanAsync(500, ct).ConfigureAwait(false);
                    if (report.Findings.Count > 0)
                        sp.GetService<IDomainEventBus>()?.Publish(new MemoryRecoverySuggested("contamination-findings") { Source = "Recovery" });
                    return $"{report.Scanned} scanned; {report.Findings.Count} proposed repair(s) (apply them in Information Trust)";
                },
            });

            service.RegisterAction(new RecoveryAction
            {
                Id = "validate-stores", Kind = RecoveryActionKind.ValidateStore,
                Title = "Validate data stores",
                PlainDescription = "Checks that the app's databases are readable. Read-only.",
                Risk = RecoveryActionRisk.ReadOnly,
                Addresses = new[] { RecoveryReason.CorruptedOrLockedStore, RecoveryReason.ArtifactStoreFailure },
                ExecuteAsync = _ =>
                {
                    var stats = sp.GetService<Core.Artifacts.IArtifactStore>()?.Stats();
                    var memory = sp.GetService<Core.Memory.MemoryStore>() is not null;
                    return Task.FromResult($"memory: {(memory ? "ok" : "UNAVAILABLE")}; artifacts: {(stats is null ? "UNAVAILABLE" : stats.ArtifactCount + " artifact(s)")}");
                },
            });

            service.RegisterAction(new RecoveryAction
            {
                Id = "export-bundle", Kind = RecoveryActionKind.ExportDiagnosticBundle,
                Title = "Export diagnostic bundle",
                PlainDescription = "Creates a redacted diagnostics folder (no prompts, chats, memories, or keys).",
                Risk = RecoveryActionRisk.PrivacySensitive,
                ExecuteAsync = async ct =>
                {
                    var result = await service.CreateDiagnosticBundleAsync(null, ct).ConfigureAwait(false);
                    if (!result.Success) throw new InvalidOperationException(result.RedactedNote);
                    return $"bundle created ({result.SectionCount} sections; checksum {result.Checksum[..12]}…)";
                },
            });

            service.RegisterAction(new RecoveryAction
            {
                Id = "open-backups", Kind = RecoveryActionKind.OpenBackupFolder,
                Title = "Open the backup/diagnostics folder",
                PlainDescription = "Opens the managed app-data folder in your file explorer.",
                Risk = RecoveryActionRisk.ExternalProcess,
                ExecuteAsync = _ =>
                {
                    var dir = Path.Combine(root, "Diagnostics");
                    Directory.CreateDirectory(dir);
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
                    return Task.FromResult("folder opened");
                },
            });

            service.RegisterAction(new RecoveryAction
            {
                Id = "offline-only", Kind = RecoveryActionKind.SwitchOfflineOnly,
                Title = "Keep using without the model",
                PlainDescription = "Runs the app offline-only; settings, memories and diagnostics stay available.",
                Risk = RecoveryActionRisk.ReadOnly,
                Addresses = new[] { RecoveryReason.ModelLoadFailure, RecoveryReason.InvalidModelPath, RecoveryReason.NativeBackendUnavailable },
                ExecuteAsync = _ =>
                {
                    service.ActivateSafeMode(SafeModeProfile.NoModelOfflineOnly, RecoveryReason.ModelLoadFailure);
                    return Task.FromResult("offline/no-model mode active");
                },
            });

            foreach (var (id, kind, title, addresses) in new[]
            {
                ("mark-tasks-interrupted", RecoveryActionKind.MarkTasksInterrupted, "Mark unfinished tasks as Interrupted",
                    new[] { RecoveryReason.IncompletePreviousShutdown }),
                ("restore-settings-checkpoint", RecoveryActionKind.RestoreSettingsCheckpoint, "Restore settings from the last checkpoint",
                    new[] { RecoveryReason.SettingsValidationCritical }),
                ("retry-model-load", RecoveryActionKind.RetryModelLoad, "Retry loading the model with safer settings",
                    new[] { RecoveryReason.ModelLoadFailure }),
                ("rebuild-vector-index", RecoveryActionKind.RebuildVectorIndex, "Rebuild the memory search index",
                    new[] { RecoveryReason.FailedMemoryMigration }),
            })
            {
                service.RegisterAction(new RecoveryAction
                {
                    Id = id, Kind = kind, Title = title,
                    PlainDescription = "Pending adoption: the backing repair flow is not wired yet.",
                    Risk = RecoveryActionRisk.Reversible,
                    Addresses = addresses,
                    ExecuteAsync = null,
                });
            }
        }


        private static DiagnosticSection[] BuildBundleSections(IServiceProvider sp, AppSettings settings) => new[]
        {
            new DiagnosticSection("app-info", () =>
                $"app: LLATIA {typeof(BackendHost).Assembly.GetName().Version}\nos: {Environment.OSVersion} ({(Environment.Is64BitOperatingSystem ? "x64" : "x86")})\n.net: {Environment.Version}\nprocessors: {Environment.ProcessorCount}"),
            new DiagnosticSection("settings-summary", () =>
                $"localApi: enabled={settings.EnableLocalApi}, port={settings.LocalApiPort}, keyConfigured={!string.IsNullOrEmpty(settings.LocalApiKey)}, nonLoopback={settings.LocalApiAllowNonLoopback}, allowlist={settings.LocalApiAllowlistMode}\n"
                + $"learning: enabled={settings.EnableAgentLearning}\ndeveloperMode={settings.DeveloperMode}"),
            new DiagnosticSection("settings-application", () =>
            {
                var apply = sp.GetService<Core.Configuration.ISettingsApplicationService>();
                if (apply is null) return "(settings application service unavailable)";
                var d = apply.Diagnostics();
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"descriptors: {d.DescriptorCount} (hot={d.HotReloadCount}, rebuild={d.RuntimeRebuildCount}, restart={d.RestartRequiredCount}); self-restart: {d.CanSelfRestart}; generated {d.GeneratedUtc.ToLocalTime():HH:mm:ss}");
                sb.AppendLine("pending restart:");
                sb.AppendLine(d.Pending.Count == 0 ? "  (none)"
                    : string.Join("\n", d.Pending.Select(p => $"  - {p.Key} ({p.Behavior}) = {p.SavedValueSummary}; since {p.SinceUtc.ToLocalTime():HH:mm:ss}")));
                sb.AppendLine("active values (redacted):");
                sb.AppendLine(string.Join("\n", d.Values.Select(v => $"  - {v.Key} [{v.Behavior}] = {v.RedactedValueSummary}{(v.PendingRestart ? " · PENDING RESTART" : "")}")));
                if (d.RecentErrors.Count > 0)
                {
                    sb.AppendLine("recent apply/rebuild errors:");
                    sb.AppendLine(string.Join("\n", d.RecentErrors.Select(e => "  - " + e)));
                }
                return sb.ToString();
            }),
            new DiagnosticSection("config-migration", () =>
            {
                var migration = sp.GetService<Core.Configuration.IConfigurationMigrationService>();
                if (migration is null) return "(config migration service unavailable)";
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"currentSchema: {migration.CurrentVersion}; registeredSteps: {migration.Steps.Count}");
                var r = migration.LastResult;
                if (r is null) sb.AppendLine("lastMigration: (none this session)");
                else
                {
                    sb.AppendLine($"lastMigration: {r.Outcome} ({r.FromVersion} → {r.ToVersion}); {r.RedactedNote}; backup={(string.IsNullOrEmpty(r.BackupPath) ? "none" : System.IO.Path.GetFileName(r.BackupPath))}");
                    foreach (var step in r.Steps) sb.AppendLine($"  - v{step.FromVersion}→v{step.ToVersion}: {(step.Ok ? "ok" : "FAILED")} ({step.Note})");
                }
                var backups = sp.GetService<Core.Configuration.IConfigurationBackupService>()?.List();
                sb.AppendLine($"backups: {backups?.Count ?? 0} (newest: {backups?.FirstOrDefault()?.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm})");
                var report = sp.GetService<Core.Validation.IConfigurationValidator>()?.LatestReport;
                sb.AppendLine(report is null ? "validation: (not run yet)"
                    : $"validation: {report.CriticalCount} critical, {report.ErrorCount} error(s), {report.WarningCount} warning(s) — {report.PlainSummary()}");
                return sb.ToString();
            }),
            new DiagnosticSection("execution-contexts", () =>
            {
                var registry = sp.GetService<Core.Execution.IExecutionContextRegistry>();
                if (registry is null) return "(execution context registry unavailable)";
                var recent = registry.Recent(40);
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"active: {registry.ActiveCount}; recent: {recent.Count}; recent failures/exhaustions: {registry.RecentFailureCount}");
                foreach (var c in recent.Take(25))
                    sb.AppendLine($"  - {c.Kind} {c.Id} [{c.Status}] corr {c.CorrelationId}{(c.ParentId is null ? "" : $" parent {c.ParentId}")}"
                        + $"{(c.TaskId is null ? "" : $" task {c.TaskId}")} · {c.Source}/{c.Subsystem} · {c.DurationMs:0} ms · {c.BudgetUsage}"
                        + $"{(c.CleanupFailed ? " · CLEANUP-FAILED" : "")}{(string.IsNullOrEmpty(c.RedactedError) ? "" : " · " + c.RedactedError)}");
                if (recent.Count == 0) sb.AppendLine("  (no execution contexts recorded yet)");
                return sb.ToString();
            }),
            new DiagnosticSection("rolling-context", () =>
            {
                var comp = sp.GetService<Core.Context.IConversationCompactionService>();
                if (comp is null) return "(rolling-context service unavailable)";
                var sb = new System.Text.StringBuilder();
                var p = comp.Policy;
                sb.AppendLine($"policy: warn {p.WarningThreshold:P0} / compact {p.CompactionThreshold:P0} / hardstop {p.HardStopThreshold:P0}; "
                    + $"keep {p.MinRecentTurnsToKeep} turns; summary≤{p.MaxSummaryTokens} tok; tail≤{p.MaxLiveTailTokens} tok");
                sb.AppendLine("token usage: ESTIMATED (LLamaSharp exact KV usage not exposed)");
                foreach (var s in comp.RecentPressure(15))
                    sb.AppendLine($"  pressure {s.ConversationId}: {s.PressureRatio:P0} [{s.State}] live~{s.EstimatedLiveTokens}/{s.ContextSize}");
                foreach (var c in comp.RecentCompactions(15))
                    sb.AppendLine($"  compaction {c.ConversationId}: {c.Outcome}; reset {(c.EngineResetConfirmed ? "ok" : (c.EngineResetRequested ? "REQUESTED" : "n/a"))}"
                        + $"; {c.Compaction?.SourceTokenEstimate ?? 0}→{c.Compaction?.SummaryTokenEstimate ?? 0} tok; {c.RedactedNote}");
                var latest = comp.RecentCompactions(1);
                if (latest.Count > 0 && latest[0].Compaction is { } sc)
                {
                    var preview = sc.Summary.Length > 200 ? sc.Summary[..200] + "…" : sc.Summary;
                    sb.AppendLine("redacted summary preview: " + LLATIA.Core.Agents.SecretRedactor.Redact(preview).Replace('\n', ' '));
                }
                return sb.ToString();
            }),
            new DiagnosticSection("correlation-groups", () =>
            {
                var groups = sp.GetService<Core.Correlation.ICorrelationGroupProvider>();
                if (groups is null) return "(correlation grouping unavailable)";
                var sb = new System.Text.StringBuilder();
                var recent = groups.RecentGroups(maxGroups: 25);
                sb.AppendLine($"recent correlation groups: {recent.Count}");
                foreach (var g in recent)
                {
                    sb.AppendLine($"  - {g.CorrelationId} [{g.SourceChannel}] {g.TerminalStatus} · {g.EventCount} event(s)"
                        + $", {g.WarningCount} warn / {g.ErrorCount} err · {g.DurationMs:0} ms"
                        + (g.TaskIds.Count > 0 ? $" · tasks [{string.Join(",", g.TaskIds)}]" : ""));
                    if (!string.IsNullOrEmpty(g.RedactedErrorSummary))
                        sb.AppendLine($"      ! {g.RedactedErrorSummary}");
                }
                if (recent.Count == 0) sb.AppendLine("  (no correlated activity recorded yet)");
                return sb.ToString();
            }),
            new DiagnosticSection("generation", () =>
            {
                var bus = sp.GetService<IDomainEventBus>();
                if (bus is null) return "(event bus unavailable)";
                var events = bus.RecentEvents(500);
                int Count(string name) => events.Count(e => string.Equals(e.EventName, name, StringComparison.Ordinal));
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"length limits hit: {Count("generation.length_limit_hit")}");
                sb.AppendLine($"continuations started: {Count("generation.continuation.started")}; completed: {Count("generation.continuation.completed")}; failed: {Count("generation.continuation.failed")}");
                sb.AppendLine($"context rebuilt for continuation: {Count("generation.context_rebuilt_for_continuation")}; partials persisted: {Count("generation.partial_persisted")}");
                foreach (var e in events.Where(e => e.EventName.StartsWith("generation.", StringComparison.Ordinal)).Take(20))
                    sb.AppendLine($"  - {e.EventName}{(string.IsNullOrEmpty(e.CorrelationId) ? "" : $" [corr {e.CorrelationId}]")} · {e.Summary}");
                return sb.ToString();
            }),
            new DiagnosticSection("health", () =>
            {
                var snapshot = sp.GetService<Core.Health.IHealthService>()?.LatestSnapshot;
                return snapshot is null ? "(no health snapshot yet)"
                    : $"{snapshot.OverallHealth}/{snapshot.OverallReadiness} — {snapshot.PlainSummary()}";
            }),
            new DiagnosticSection("recovery", () =>
            {
                var recovery = sp.GetService<IProductRecoveryService>()?.Snapshot;
                return recovery is null ? "(no recovery snapshot)" :
                    $"state: {recovery.State}\ncrashCount: {recovery.CrashCount}\nfindings:\n"
                    + string.Join("\n", recovery.Findings.Select(f => $"- {f.Reason} ({f.Severity}): {f.RedactedDetail}"))
                    + "\nstores:\n" + string.Join("\n", recovery.Stores.Select(s => $"- {s.StoreId}: {(s.Readable ? "ok" : "UNREADABLE")}{(s.Required ? " (required)" : "")}"));
            }),
            new DiagnosticSection("operation-recovery", () =>
            {
                var ledger = sp.GetService<IOperationLedger>();
                var coordinator = sp.GetService<OperationRecoveryCoordinator>();
                if (ledger is null) return "health: unavailable; sideEffectsBlocked: true";
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"health: {ledger.Health.Code}; sideEffectsBlocked: {coordinator?.SideEffectsBlocked != false}");
                var metrics = coordinator?.LastMetrics;
                if (metrics is not null)
                    sb.AppendLine($"startup: {metrics.StatusCode}; inspected={metrics.Inspected}; prepared={metrics.Prepared}; finalized={metrics.Finalized}; unknown={metrics.Unknown}; durationMs={metrics.DurationMilliseconds:0}");
                var crash = coordinator?.LastCrashContext;
                if (crash is not null)
                    sb.AppendLine($"last: operation={crash.LastOperationId ?? "none"}; turnHash={crash.LastTurnHash ?? "none"}; attempt={crash.LastAttempt}; state={crash.LastState}");
                try
                {
                    foreach (var operation in ledger.ListUnresolvedAsync(50).GetAwaiter().GetResult())
                        sb.AppendLine($"- {operation.Id} {operation.Kind} {operation.State} attempt={operation.Attempt} receipt={operation.ReceiptCode ?? "none"} error={operation.ErrorCode ?? "none"}");
                }
                catch (Exception exception)
                {
                    sb.AppendLine("inspectionError: " + exception.GetType().Name);
                }
                return sb.ToString();
            }),
            new DiagnosticSection("previous-shutdown", () =>
            {
                var report = sp.GetService<Core.Shutdown.IShutdownMarkerStore>()?.ReadLastReport();
                return report is null ? "(no previous shutdown report)" :
                    $"outcome: {report.Outcome} in {report.ElapsedMs:0} ms; failures: {report.Failures.Count}; flush failures: {report.FailedFlushCategories.Count}; model released cleanly: {report.ModelResourcesReleasedCleanly}";
            }),
            new DiagnosticSection("shutdown-checklist", () =>
            {
                var coordinator = sp.GetService<Core.Shutdown.IShutdownCoordinator>();
                var report = coordinator?.LastResult ?? sp.GetService<Core.Shutdown.IShutdownMarkerStore>()?.ReadLastReport();
                var sb = new System.Text.StringBuilder();
                var plan = coordinator?.BuildPlan("diagnostic");
                if (plan is null)
                {
                    sb.AppendLine("(shutdown coordinator unavailable)");
                }
                else
                {
                    sb.AppendLine($"plan: {plan.Participants.Count} participant(s), {plan.ValidationErrors.Count} validation error(s)");
                    foreach (var error in plan.ValidationErrors.Take(20))
                        sb.AppendLine("  validation: " + error);
                    foreach (var phase in plan.Phases)
                    {
                        sb.AppendLine($"{(int)phase.Phase + 1}. {phase.Phase}: {phase.OrderingReason}");
                        foreach (var p in plan.Participants.Where(p => p.Phase == phase.Phase))
                        {
                            var deps = p.Dependencies.Count == 0
                                ? ""
                                : "; depends on " + string.Join(",", p.Dependencies.Select(d => d.ParticipantId + (d.Required ? "" : "?")));
                            var owns = (p.OwnsChildProcesses ? " children" : "")
                                + (p.OwnsStores ? " stores" : "")
                                + (p.OwnsNativeResources ? " native" : "");
                            sb.AppendLine($"  - {p.Id} [{p.Criticality}] timeout={(p.GracefulTimeout?.TotalSeconds ?? 5):0}s behavior={p.CancellationBehavior}{deps}{(string.IsNullOrWhiteSpace(owns) ? "" : "; owns:" + owns)}");
                        }
                    }
                }

                sb.AppendLine();
                sb.AppendLine("last report:");
                if (report is null)
                {
                    sb.AppendLine("  (no previous shutdown report)");
                    return sb.ToString();
                }

                sb.AppendLine($"  attempt={report.AttemptId}; reason={report.Reason}; outcome={report.Outcome}; elapsed={report.ElapsedMs:0} ms; restartAllowed={report.RestartAllowed}");
                sb.AppendLine($"  failures={report.Failures.Count}; failedFlushes={report.FailedFlushCategories.Count}; modelResourcesReleasedCleanly={report.ModelResourcesReleasedCleanly}");
                foreach (var phase in report.PhaseResults)
                {
                    sb.AppendLine($"  phase {phase.Phase}: {phase.ElapsedMs:0} ms, {phase.Participants.Count} participant(s)");
                    foreach (var p in phase.Participants)
                        sb.AppendLine($"    - {p.ParticipantId}: {p.Outcome} in {p.ElapsedMs:0} ms{(string.IsNullOrWhiteSpace(p.Note) ? "" : "; " + p.Note)}");
                }
                foreach (var f in report.Failures)
                    sb.AppendLine($"  failure {f.ParticipantId}/{f.Phase}: {f.Kind}; critical={f.Critical}; {f.RedactedNote}");
                return sb.ToString();
            }),
            new DiagnosticSection("config-validation", () =>
            {
                var report = sp.GetService<Core.Validation.IConfigurationValidator>()?.LatestReport;
                return report is null ? "(no validation report)" : $"critical: {report.CriticalCount}; errors: {report.ErrorCount}; warnings: {report.WarningCount}";
            }),
            new DiagnosticSection("architecture", () =>
            {
                var report = sp.GetService<Core.Architecture.IArchitectureVerifier>()?.LatestReport;
                return report is null ? "(no architecture report)" :
                    $"capabilities: {report.ManifestCapabilityCount}; wiring-missing: {report.MissingWiring.Count}; critical violations: {report.CriticalCount}; drift: {report.Drift.Count}";
            }),
            new DiagnosticSection("localapi-posture", () =>
            {
                var posture = sp.GetService<Core.Api.ILocalApiSecurityGateway>()?.Posture(settings.EnableLocalApi,
                    settings.LocalApiAllowNonLoopback ? "(configurable)" : "127.0.0.1");
                return posture is null ? "(gateway unavailable)" :
                    $"exposed: {posture.ExposedBeyondLoopback}; auth: {posture.AuthConfigured}; clients: {posture.KnownClients}; recent denied: {posture.RecentDenied}; failed auth: {posture.RecentAuthFailures}";
            }),
            new DiagnosticSection("extensions", () =>
            {
                var packages = sp.GetService<Core.Extensions.SupplyChain.IExtensionSupplyChainService>()?.Packages();
                return packages is null ? "(supply chain unavailable)" :
                    string.Join("\n", packages.Select(p => $"- {p.Identity.PackageId} v{p.Version} ({p.Identity.Kind}; {p.Source}; {p.State}; sig {p.SignatureStatus})"))
                    is { Length: > 0 } text ? text : "(no managed extensions)";
            }),
            new DiagnosticSection("memory-trust", () =>
            {
                var quarantine = sp.GetService<Core.Trust.IQuarantineStore>();
                return quarantine is null ? "(trust pipeline unavailable)" :
                    $"quarantine pending: {quarantine.PendingCount}; suppression rules: {quarantine.SuppressionCount}";
            }),
            new DiagnosticSection("storage", () =>
            {
                var stats = sp.GetService<Core.Artifacts.IArtifactStore>()?.Stats();
                return stats is null ? "(artifact store unavailable)" :
                    $"artifacts: {stats.ArtifactCount}; traces: {stats.TraceCount}; logical bytes: {stats.TotalBytes}; physical bytes: {stats.PhysicalBytes}; LiteDB bytes: {stats.DatabaseBytes}; blob bytes: {stats.BlobBytes}; orphan blobs: {stats.OrphanBlobCount}";
            }),
        };
    }
}
