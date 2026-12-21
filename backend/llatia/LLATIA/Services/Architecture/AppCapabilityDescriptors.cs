using System;
using System.Collections.Generic;
using System.Linq;
using LLATIA.Core.Architecture;

namespace LLATIA.Services.Architecture
{
    public static class AppCapabilityDescriptors
    {
        public static ICapabilityDescriptorProvider Build() => new Provider();

        private sealed class Provider : ICapabilityDescriptorProvider
        {
            public IReadOnlyList<CapabilityDescriptor> Describe() => new List<CapabilityDescriptor>
            {
                new()
                {
                    Id = "event-bus", DisplayName = "Unified domain event bus", Module = "LLATIA.Core.Events",
                    Status = ImplementationStatus.ImplementedPartial,
                    ServiceTypes = new[] { typeof(Core.Events.IDomainEventBus) },
                },
                new()
                {
                    Id = "health-service", DisplayName = "Health & readiness aggregation", Module = "LLATIA.Core.Health",
                    Status = ImplementationStatus.ImplementedPartial,
                    ServiceTypes = new[] { typeof(Core.Health.IHealthService) },
                },
                new()
                {
                    Id = "checkpoints", DisplayName = "Checkpoint / rollback service", Module = "LLATIA.Core.Checkpoints",
                    Status = ImplementationStatus.ImplementedPartial,
                    ServiceTypes = new[] { typeof(Core.Checkpoints.ICheckpointService) },
                },
                new()
                {
                    Id = "artifact-store", DisplayName = "Artifact & trace store", Module = "LLATIA.Core.Artifacts",
                    Status = ImplementationStatus.ImplementedPartial,
                    ServiceTypes = new[] { typeof(Core.Artifacts.IArtifactStore) },
                },

                new()
                {
                    Id = "memory-core", DisplayName = "Memory store + ingestion + RAG", Module = "LLATIA.Core.Memory",
                    Status = ImplementationStatus.ImplementedPartial,
                    ServiceTypes = new[] { typeof(Core.Memory.MemoryStore), typeof(Core.Memory.MemoryIngestionService) },
                },
                new()
                {
                    Id = "pii-scrub", DisplayName = "Deterministic PII scrub", Module = "LLATIA.Core.Privacy",
                    Status = ImplementationStatus.ImplementedPartial,
                    ServiceTypes = new[] { typeof(Core.Privacy.IPiiScrubber) },
                },
                new()
                {
                    Id = "dreaming-prompts", DisplayName = "Dreaming prompt template library", Module = "LLATIA.Core.Memory.Prompts",
                    Status = ImplementationStatus.ImplementedPartial,
                    ServiceTypes = new[] { typeof(Core.Memory.Prompts.IMemoryPromptLibrary) },
                    Surfaces = new[]
                    {
                        new CapabilitySurface(CapabilitySurfaceKind.PromptTemplate, "Extractor"),
                        new CapabilitySurface(CapabilitySurfaceKind.PromptTemplate, "Synthesizer"),
                        new CapabilitySurface(CapabilitySurfaceKind.PromptTemplate, "PersonalContext"),
                        new CapabilitySurface(CapabilitySurfaceKind.PromptTemplate, "Retrieval"),
                        new CapabilitySurface(CapabilitySurfaceKind.PromptTemplate, "Summary"),
                    },
                },

                new()
                {
                    Id = "security-policy-center", DisplayName = "Security Policy Center", Module = "LLATIA.Core.Security",
                    Status = ImplementationStatus.ImplementedPartial,
                    ServiceTypes = new[] { typeof(Core.Security.ISecurityPolicyCenter) },
                },
                new()
                {
                    Id = "enforcement-guard", DisplayName = "Execution boundary guard", Module = "LLATIA.Core.Permissions",
                    Status = ImplementationStatus.ImplementedPendingCoverageExpansion,
                    ServiceTypes = new[] { typeof(Core.Permissions.IExecutionBoundaryGuard) },
                    Surfaces = new[] { new CapabilitySurface(CapabilitySurfaceKind.TestSuite, "EnforcementCoverageTests") { Required = false } },
                },
                new()
                {
                    Id = "conversation-orchestrator", DisplayName = "Unified conversation orchestrator", Module = "LLATIA.Core.Conversation",
                    Status = ImplementationStatus.ImplementedPendingOptimization,
                    ServiceTypes = new[] { typeof(Core.Conversation.IConversationOrchestrator) },
                    EventTypes = new[]
                    {
                        typeof(Core.Conversation.ConversationPlanCreated),
                        typeof(Core.Conversation.ConversationExecutionCompleted),
                    },
                    Surfaces = new[] { new CapabilitySurface(CapabilitySurfaceKind.TestSuite, "ConversationOrchestratorTests") { Required = false } },
                },
                new()
                {
                    Id = "trust-pipeline", DisplayName = "Information trust & contamination defense", Module = "LLATIA.Core.Trust",
                    Status = ImplementationStatus.ImplementedPendingOptimization,
                    ServiceTypes = new[]
                    {
                        typeof(Core.Trust.IMemoryWriteGate),
                        typeof(Core.Trust.IQuarantineStore),
                        typeof(Core.Trust.IContaminationScanner),
                    },
                    EventTypes = new[]
                    {
                        typeof(Core.Trust.ContaminationDetected),
                        typeof(Core.Trust.InformationQuarantined),
                        typeof(Core.Trust.ContaminationScanCompleted),
                    },
                    Surfaces = new[]
                    {
                        new CapabilitySurface(CapabilitySurfaceKind.TestSuite, "TrustPipelineTests") { Required = false },
                    },
                },
                new()
                {
                    Id = "research-mode", DisplayName = "Research orchestrator + verification", Module = "LLATIA.Core.Research",
                    Status = ImplementationStatus.ImplementedPartial,
                    ServiceTypes = new[] { typeof(Core.Research.IResearchOrchestrator) },
                },
                new()
                {
                    Id = "query-planner", DisplayName = "Heuristic query planner", Module = "LLATIA.Core.Ai.Planning",
                    Status = ImplementationStatus.ImplementedPartial,
                },
                new()
                {
                    Id = "architecture-ledger", DisplayName = "Architecture conformance & status ledger", Module = "LLATIA.Core.Architecture",
                    Status = ImplementationStatus.ImplementedPendingCoverageExpansion,
                    ServiceTypes = new[] { typeof(IArchitectureVerifier) },
                    EventTypes = new[] { typeof(ArchitectureVerificationCompleted), typeof(DocumentationDriftDetected) },
                    Surfaces = new[]
                    {
                        new CapabilitySurface(CapabilitySurfaceKind.StartupInitializer, "ArchitectureLedger"),
                        new CapabilitySurface(CapabilitySurfaceKind.TestSuite, "ArchitectureLedgerTests") { Required = false },
                    },
                    Checks = new[]
                    {
                        new CapabilityCheck(CapabilityEvidenceKind.StartupRegistered, "ArchitectureLedger",
                            static sp => sp?.GetService(typeof(IEnumerable<Startup.IStartupInitializer>))
                                is IEnumerable<Startup.IStartupInitializer> seq
                                && seq.Any(i => string.Equals(i.Name, "ArchitectureLedger", StringComparison.Ordinal))),
                        new CapabilityCheck(CapabilityEvidenceKind.ConfigResourceValid, "capability-manifest.json",
                            static _ => CapabilityManifestStore.ResolvePath() is not null),
                    },
                },

                new()
                {
                    Id = "localapi-security", DisplayName = "Local API security gateway", Module = "LLATIA.Core.Api",
                    Status = ImplementationStatus.ImplementedPendingOptimization,
                    ServiceTypes = new[] { typeof(Core.Api.ILocalApiSecurityGateway) },
                    EventTypes = new[]
                    {
                        typeof(Core.Api.LocalApiRequestRejected),
                        typeof(Core.Api.LocalApiAuthFailed),
                        typeof(Core.Api.LocalApiClientQuarantined),
                    },
                    Surfaces = new[]
                    {
                        new CapabilitySurface(CapabilitySurfaceKind.TestSuite, "LocalApiGatewayTests") { Required = false },
                    },
                },

                new()
                {
                    Id = "product-recovery", DisplayName = "Product recovery, Safe Mode & diagnostics", Module = "LLATIA.Core.Recovery",
                    Status = ImplementationStatus.ImplementedPendingCoverageExpansion,
                    ServiceTypes = new[] { typeof(Core.Recovery.IProductRecoveryService) },
                    EventTypes = new[]
                    {
                        typeof(Core.Recovery.RecoveryStateChanged),
                        typeof(Core.Recovery.SafeModeActivated),
                        typeof(Core.Recovery.DiagnosticBundleCreated),
                    },
                    Surfaces = new[]
                    {
                        new CapabilitySurface(CapabilitySurfaceKind.HealthProbe, "recovery.state") { Required = false },
                        new CapabilitySurface(CapabilitySurfaceKind.TestSuite, "ProductRecoveryTests") { Required = false },
                    },
                },

                new()
                {
                    Id = "settings-application", DisplayName = "Runtime rebuild & restart-required settings UX", Module = "LLATIA.Core.Configuration",
                    Status = ImplementationStatus.ImplementedPendingCoverageExpansion,
                    ServiceTypes = new[] { typeof(Core.Configuration.ISettingsApplicationService) },
                    EventTypes = new[]
                    {
                        typeof(Core.Configuration.SettingRuntimeRebuildCompleted),
                        typeof(Core.Configuration.SettingRuntimeRebuildFailed),
                        typeof(Core.Configuration.SettingRestartPending),
                    },
                    Surfaces = new[]
                    {
                        new CapabilitySurface(CapabilitySurfaceKind.HealthProbe, "settings.apply") { Required = false },
                        new CapabilitySurface(CapabilitySurfaceKind.TestSuite, "SettingsApplicationTests") { Required = false },
                    },
                },

                new()
                {
                    Id = "config-migration", DisplayName = "Configuration validation & migration hardening", Module = "LLATIA.Core.Configuration",
                    Status = ImplementationStatus.ImplementedPendingCoverageExpansion,
                    ServiceTypes = new[]
                    {
                        typeof(Core.Configuration.IConfigurationMigrationService),
                        typeof(Core.Configuration.IConfigurationBackupService),
                        typeof(Core.Configuration.IConfigurationRecoveryService),
                    },
                    EventTypes = new[]
                    {
                        typeof(Core.Configuration.ConfigurationMigrationCompleted),
                        typeof(Core.Configuration.ConfigurationMigrationFailed),
                        typeof(Core.Configuration.ConfigurationBackupCreated),
                    },
                    Surfaces = new[]
                    {
                        new CapabilitySurface(CapabilitySurfaceKind.HealthProbe, "config.migration") { Required = false },
                        new CapabilitySurface(CapabilitySurfaceKind.TestSuite, "ConfigurationMigrationTests") { Required = false },
                    },
                },

                new()
                {
                    Id = "execution-contexts", DisplayName = "Scoped execution contexts (singleton isolation)", Module = "LLATIA.Core.Execution",
                    Status = ImplementationStatus.ImplementedPendingCoverageExpansion,
                    ServiceTypes = new[]
                    {
                        typeof(Core.Execution.IExecutionContextFactory),
                        typeof(Core.Execution.IExecutionContextRegistry),
                    },
                    EventTypes = new[]
                    {
                        typeof(Core.Execution.ExecutionContextCreated),
                        typeof(Core.Execution.ExecutionContextBudgetExhausted),
                        typeof(Core.Execution.ExecutionContextCleanupFailed),
                    },
                    Surfaces = new[]
                    {
                        new CapabilitySurface(CapabilitySurfaceKind.HealthProbe, "execution.contexts") { Required = false },
                        new CapabilitySurface(CapabilitySurfaceKind.TestSuite, "ExecutionContextTests") { Required = false },
                    },
                },

                new()
                {
                    Id = "rolling-context", DisplayName = "Active rolling context & automatic compaction", Module = "LLATIA.Core.Context",
                    Status = ImplementationStatus.ImplementedPendingCoverageExpansion,
                    ServiceTypes = new[]
                    {
                        typeof(Core.Context.IConversationCompactionService),
                        typeof(Core.Context.ISessionCompactionStore),
                        typeof(Core.Context.IContextSummaryProvider),
                    },
                    EventTypes = new[]
                    {
                        typeof(Core.Context.ContextCompactionCompleted),
                        typeof(Core.Context.ContextCompactionFailed),
                        typeof(Core.Context.ContextEngineContextReset),
                    },
                    Surfaces = new[]
                    {
                        new CapabilitySurface(CapabilitySurfaceKind.HealthProbe, "chat.context") { Required = false },
                        new CapabilitySurface(CapabilitySurfaceKind.TestSuite, "RollingContextTests") { Required = false },
                    },
                },

                new()
                {
                    Id = "generation-budget", DisplayName = "Response generation budget & auto-continuation", Module = "LLATIA.Core.Generation",
                    Status = ImplementationStatus.ImplementedPendingCoverageExpansion,
                    ServiceTypes = new[] { typeof(Core.Generation.IGenerationBudgetService) },
                    EventTypes = new[]
                    {
                        typeof(Core.Generation.GenerationLengthLimitHit),
                        typeof(Core.Generation.GenerationContinuationCompleted),
                        typeof(Core.Generation.GenerationContinuationFailed),
                    },
                    Surfaces = new[]
                    {
                        new CapabilitySurface(CapabilitySurfaceKind.TestSuite, "GenerationBudgetTests") { Required = false },
                    },
                    Checks = new[]
                    {
                        new CapabilityCheck(CapabilityEvidenceKind.ServiceResolves, "IGenerationBudgetService",
                            sp => sp?.GetService(typeof(Core.Generation.IGenerationBudgetService)) is not null) { Required = false },
                    },
                },

                new()
                {
                    Id = "extension-supplychain", DisplayName = "Extension supply chain security", Module = "LLATIA.Core.Extensions.SupplyChain",
                    Status = ImplementationStatus.ImplementedPendingRiskMitigation,
                    ServiceTypes = new[]
                    {
                        typeof(Core.Extensions.SupplyChain.IExtensionSupplyChainService),
                        typeof(Core.Extensions.SupplyChain.IExtensionPreInstallValidator),
                    },
                    EventTypes = new[]
                    {
                        typeof(Core.Extensions.SupplyChain.ExtensionValidationCompleted),
                        typeof(Core.Extensions.SupplyChain.ExtensionQuarantined),
                        typeof(Core.Extensions.SupplyChain.ExtensionCapabilityViolationDetected),
                    },
                    Surfaces = new[]
                    {
                        new CapabilitySurface(CapabilitySurfaceKind.TestSuite, "ExtensionSupplyChainTests") { Required = false },
                    },
                },

                new()
                {
                    Id = "shutdown-coordinator", DisplayName = "Unified graceful shutdown & recovery", Module = "LLATIA.Core.Shutdown",
                    Status = ImplementationStatus.ImplementedPendingHardening,
                    ServiceTypes = new[]
                    {
                        typeof(Core.Shutdown.IShutdownCoordinator),
                        typeof(Core.Shutdown.IChildProcessRegistry),
                        typeof(Core.Shutdown.IShutdownMarkerStore),
                    },
                    EventTypes = new[] { typeof(Core.Shutdown.ShutdownCompleted), typeof(Core.Shutdown.PreviousShutdownIncomplete) },
                    Surfaces = new[]
                    {
                        new CapabilitySurface(CapabilitySurfaceKind.StartupInitializer, "ShutdownRecovery"),
                        new CapabilitySurface(CapabilitySurfaceKind.TestSuite, "ShutdownCoordinatorTests") { Required = false },
                    },
                    Checks = new[]
                    {
                        new CapabilityCheck(CapabilityEvidenceKind.StartupRegistered, "ShutdownRecovery",
                            static sp => sp?.GetService(typeof(IEnumerable<Startup.IStartupInitializer>))
                                is IEnumerable<Startup.IStartupInitializer> seq
                                && seq.Any(i => string.Equals(i.Name, "ShutdownRecovery", StringComparison.Ordinal))),
                    },
                },

                new()
                {
                    Id = "agent-learning", DisplayName = "Agent learning & evolution loop", Module = "LLATIA.Core.Learning",
                    Status = ImplementationStatus.ImplementedPartial,
                    ServiceTypes = new[] { typeof(Core.Learning.IAgentLearningService) },
                    HostedServiceTypes = new[] { typeof(Core.Learning.LearningTriggers) },
                    Surfaces = new[] { new CapabilitySurface(CapabilitySurfaceKind.TestSuite, "AgentLearning tests") { Required = false } },
                },
            };
        }
    }
}
