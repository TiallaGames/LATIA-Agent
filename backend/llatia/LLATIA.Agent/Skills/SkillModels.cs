
namespace LLATIA.Agent.Skills;

public sealed record SkillConfigVariable(
    string Key,
    string Description,
    object? Default,
    string Prompt);

public sealed record SkillEnvironmentVariable(
    string Name,
    string Prompt,
    string? Help = null,
    string? RequiredFor = null,
    bool Optional = false);

public sealed record SkillConditions(
    IReadOnlyList<string> FallbackForToolsets,
    IReadOnlyList<string> RequiresToolsets,
    IReadOnlyList<string> FallbackForTools,
    IReadOnlyList<string> RequiresTools)
{
    public static SkillConditions Empty { get; } = new([], [], [], []);
}

public sealed record SkillMetadata(
    string Name,
    string Description,
    string? Version,
    string? License,
    string? Compatibility,
    IReadOnlyList<string> Platforms,
    IReadOnlyList<string> Environments,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> RelatedSkills,
    string? DeclaredCategory,
    string? DirectoryCategory,
    SkillConditions Conditions,
    IReadOnlyList<SkillConfigVariable> Config,
    IReadOnlyList<SkillEnvironmentVariable> RequiredEnvironmentVariables);

public sealed record SkillDocument(
    SkillMetadata Metadata,
    string Content,
    string Body,
    string SkillDirectory,
    string SkillFilePath,
    string SourceRoot,
    bool IsExternal,
    bool IsPlatformCompatible,
    bool IsEnvironmentCompatible,
    IReadOnlyList<string> ValidationIssues,
    bool IsProject = false)
{
    public string Category => Metadata.DeclaredCategory
        ?? Metadata.DirectoryCategory
        ?? "general";
}
