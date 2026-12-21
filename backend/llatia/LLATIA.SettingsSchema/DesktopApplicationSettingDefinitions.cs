using LLATIA.Core.Configuration;

namespace LLATIA.SettingsSchema;

internal static class DesktopApplicationSettingDefinitions
{
    public static IReadOnlyList<SettingDescriptor> Build() =>
    [
        Field("AgenticWorkspaceRoot", "workspace", "Project", "Agentic workspace folder", "File-tool sandbox used by Agentic tools, skills, and subagents.", SettingValueType.Path, ""),
        Field("BrowserDriverMode", "safety", "Browser", "Browser driver mode", "Driver used by new browser automation sessions.", SettingValueType.Choice, "auto", ["auto", "playwright", "webview"]),
        Field("ModelRepositoryPath", "model", "Local Runtime", "Model library folder", "Folder scanned for local model files.", SettingValueType.Path, ""),
        Field("ModelLoadMode", "model", "Local Runtime", "Inference backend mode", "GPU/CPU inference backend selection.", SettingValueType.Choice, "auto", ["auto", "gpu", "cpu"]),
        Field("AllowCpuFallback", "model", "Local Runtime", "Allow CPU fallback", "Allow a local model load to fall back to CPU.", SettingValueType.Boolean, true),
        Field("LoraFailurePolicy", "model", "Local Runtime", "LoRA failure policy", "Behavior when a requested LoRA cannot be loaded.", SettingValueType.Text, ""),
        Field("EnableLocalApi", "model", "Local Runtime", "Local API on/off", "Expose the loopback-only OpenAI-compatible local API.", SettingValueType.Boolean, false),
        Field("LocalApiPort", "model", "Local Runtime", "Local API port", "Loopback port used by the local API.", SettingValueType.Integer, 0, minimum: 0, maximum: 65_535),
        Field("PromptTemplateOverride", "model", "Local Runtime", "Prompt template override", "Optional prompt rendering override for the local engine.", SettingValueType.Text, ""),
        Field("EmbeddingModelPath", "memory", "Embeddings", "Embedding model file", "Local embedding model used by memory retrieval.", SettingValueType.Path, ""),
        Field("BackendSocketBaseUrl", "gateway", "Connection", "Backend socket URL", "Backend socket destination used on the next reconnect.", SettingValueType.Text, ""),
        Managed("ConnectorConfiguration", "tools", "Connectors", "MCP / connector configuration"),
        Managed("ActiveModelFilePath", "model", "Local Runtime", "Active model file"),
        Managed("DreamingLearningPromptPaths", "memory", "Memory", "Dreaming / Learning prompt paths"),
        Managed("ExtensionPackageRoots", "tools", "Extensions", "Extension / plugin package roots"),
        Managed("LogVerbosity", "diagnostics", "Diagnostics", "Logging / diagnostic verbosity"),
        Managed("MemoryDatabasePath", "memory", "Storage", "Memory database location"),
    ];

    private static SettingDescriptor Field(
        string key,
        string route,
        string group,
        string label,
        string description,
        SettingValueType type,
        object? defaultValue,
        IReadOnlyList<string>? options = null,
        double? minimum = null,
        double? maximum = null) => new()
    {
        Key = key,
        DisplayName = label,
        Category = group,
        SectionId = route,
        Route = route,
        Group = group,
        ValueType = type,
        DefaultValue = defaultValue,
        Options = options ?? Array.Empty<string>(),
        Minimum = minimum,
        Maximum = maximum,
        StorageScope = SettingStorageScope.DesktopApplication,
        Behavior = SettingApplyBehavior.HotReload,
        PlainLanguage = description,
        SearchKeywords = [route, group],
        ValidateCandidate = value => DesktopSettingsSchema.ValidateCandidate(
            type, label, value, options, minimum, maximum),
    };

    private static SettingDescriptor Managed(string key, string route, string group, string label) => new()
    {
        Key = key,
        DisplayName = label,
        Category = group,
        SectionId = route,
        Route = route,
        Group = group,
        ValueType = SettingValueType.Text,
        StorageScope = SettingStorageScope.DesktopApplication,
        Availability = SettingAvailability.FixedManaged,
        Visibility = SettingVisibility.Managed,
        Behavior = SettingApplyBehavior.RestartRequired,
        PlainLanguage = "Managed by the application.",
    };
}
