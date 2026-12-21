using LLATIA.Agent.Context;
using LLATIA.Agent.Providers;

namespace LLATIA.Agent.ContextCompiler;

public enum ContextSegmentTier
{
    Stable,
    Context,
    Volatile,
}

public enum ContextSegmentSensitivity
{
    Public,
    Internal,
    Confidential,
    Restricted,
}

public enum ContextSegmentCachePolicy
{
    Shared,
    Session,
    Ephemeral,
}

public enum ContextDependencyKind
{
    Configuration,
    File,
    Memory,
    ToolCatalog,
    SkillCatalog,
    SecurityPolicy,
    ProviderCapability,
    Runtime,
}

public sealed record ContextSegmentDependency(
    string Key,
    ContextDependencyKind Kind,
    string Fingerprint);

public sealed record ContextSegmentDefinition(
    string Id,
    ContextSegmentTier Tier,
    Func<string> ContentFactory,
    IReadOnlyList<ContextSegmentDependency> Dependencies,
    ContextSegmentSensitivity Sensitivity,
    ContextSegmentCachePolicy CachePolicy);

public sealed record ProviderContextCapabilities(
    ModelProviderApiMode ApiMode,
    string Provider,
    string Model,
    bool SupportsSegmentedSystemPrompt,
    bool SupportsExplicitPromptCaching,
    bool PreservesProviderState,
    string Fingerprint)
{
    public static ProviderContextCapabilities Resolve(
        ModelProviderApiMode apiMode,
        string? provider,
        string? model,
        bool? promptCaching = null)
    {
        var normalizedProvider = provider?.Trim().ToLowerInvariant() ?? string.Empty;
        var normalizedModel = model?.Trim().ToLowerInvariant() ?? string.Empty;
        var segmented = apiMode == ModelProviderApiMode.AnthropicMessages;
        var explicitCaching = promptCaching
            ?? apiMode == ModelProviderApiMode.AnthropicMessages;
        var fingerprint = PromptComponentFingerprint.Compute(
        [
            "provider-context-capabilities-v2",
            apiMode.ToWireName(),
            normalizedProvider,
            normalizedModel,
            promptCaching?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "auto",
            segmented.ToString(System.Globalization.CultureInfo.InvariantCulture),
            explicitCaching.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "preserve-provider-state-v1",
        ]);
        return new ProviderContextCapabilities(
            apiMode,
            normalizedProvider,
            normalizedModel,
            segmented,
            explicitCaching,
            PreservesProviderState: true,
            fingerprint);
    }
}

public sealed record ProviderSegmentSerialization(
    ModelProviderApiMode ApiMode,
    string Format,
    string Payload,
    string ContentHash,
    int ByteCount,
    bool CacheDirective);

public sealed record CompiledContextSegment(
    string Id,
    ContextSegmentTier Tier,
    string Content,
    string ContentHash,
    string DependencyHash,
    string ContentAddress,
    IReadOnlyList<ContextSegmentDependency> Dependencies,
    ContextSegmentSensitivity Sensitivity,
    ContextSegmentCachePolicy CachePolicy,
    int TokenCount,
    ProviderSegmentSerialization ProviderSerialization);

public enum ContextInvalidationKind
{
    ColdStart,
    ExplicitInvalidation,
    DependencyAdded,
    DependencyRemoved,
    DependencyChanged,
    EphemeralRebuild,
    SegmentRemoved,
}

public sealed record ContextInvalidationReason(
    ContextInvalidationKind Kind,
    string DependencyKey,
    ContextDependencyKind? DependencyKind,
    string? PreviousFingerprint,
    string? CurrentFingerprint);

public sealed record ContextInvalidationDiagnostic(
    string SegmentId,
    ContextSegmentTier Tier,
    IReadOnlyList<ContextInvalidationReason> Reasons);

public sealed record PromptManifestSegment(
    string Id,
    ContextSegmentTier Tier,
    string ContentHash,
    string DependencyHash,
    string ContentAddress,
    ContextSegmentSensitivity Sensitivity,
    ContextSegmentCachePolicy CachePolicy,
    int TokenCount,
    string ProviderFormat,
    string ProviderSerializationHash,
    bool ProviderCacheDirective,
    IReadOnlyList<ContextSegmentDependency> Dependencies,
    int RenderedStart = -1,
    int RenderedLength = 0);

public sealed record PromptManifest(
    int Version,
    string ScopeFingerprint,
    string ManifestHash,
    string ProviderCapabilityFingerprint,
    ModelProviderApiMode ProviderApiMode,
    IReadOnlyList<PromptManifestSegment> Segments,
    int TotalTokens,
    string RenderedPromptHash = "",
    int StablePrefixLength = 0,
    int ContextPrefixLength = 0);

public sealed record ContextCompilationResult(
    IReadOnlyList<CompiledContextSegment> Segments,
    PromptManifest Manifest,
    IReadOnlyList<ContextInvalidationDiagnostic> Invalidations,
    IReadOnlySet<string> ScopeCacheHits,
    IReadOnlySet<string> ContentAddressHits)
{
    public bool WasScopeCacheHit(string segmentId) => ScopeCacheHits.Contains(segmentId);
}

public interface IIncrementalContextCompiler
{
    ContextCompilationResult Compile(
        string scopeId,
        IReadOnlyList<ContextSegmentDefinition> definitions,
        ProviderContextCapabilities capabilities);

    void InvalidateScope(string scopeId);

    void InvalidateDependency(string dependencyKey);

    PromptManifest? GetManifest(string scopeId);

    IReadOnlyList<ContextInvalidationDiagnostic> GetInvalidationDiagnostics(string scopeId);
}
