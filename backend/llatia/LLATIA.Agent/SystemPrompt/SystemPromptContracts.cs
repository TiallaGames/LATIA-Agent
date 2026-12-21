
using System.Text;
using System.Text.Json.Nodes;
using LLATIA.Agent.ContextCompiler;
using LLATIA.Agent.Memory;
using LLATIA.Agent.Providers;

namespace LLATIA.Agent.SystemPrompt;

public sealed record SystemPromptContext(
    string SessionId,
    string WorkingDirectory,
    IReadOnlyList<JsonObject> Tools,
    MemoryTurnSnapshot? Memory = null,
    string? Personality = null,
    string? PersonalityOverlay = null,
    string? Model = null,
    string? Provider = null,
    IReadOnlyList<string>? Toolsets = null,
    bool? ThinkingEnabled = null,
    string? ToolCatalogFingerprint = null,
    ModelProviderApiMode? ProviderApiMode = null,
    string? SecurityPolicyFingerprint = null,
    DateTimeOffset? ConversationStartedAt = null,
    string? SessionSource = null,
    bool? PromptCaching = null,
    bool CompactConversation = false);

public sealed record SystemPromptCompilationStats(
    long CacheHits,
    long StableCompilations,
    long ContextCompilations);

public interface ISystemPromptCompilerDiagnostics
{
    SystemPromptCompilationStats GetCompilationStats();
}

public interface ISystemPromptManifestProvider
{
    PromptManifest? GetPromptManifest(string sessionId);

    IReadOnlyList<ContextInvalidationDiagnostic> GetInvalidationDiagnostics(
        string sessionId);

    void InvalidateDependency(string dependencyKey);
}

public sealed record SystemPromptParts(string Stable, string Context, string Volatile)
{
    public const string StableBegin = "<system_prompt_stable>";
    public const string StableEnd = "</system_prompt_stable>";
    public const string ContextBegin = "<system_prompt_context>";
    public const string ContextEnd = "</system_prompt_context>";
    public const string VolatileBegin = "<system_prompt_volatile>";
    public const string VolatileEnd = "</system_prompt_volatile>";

    public PromptManifest? Manifest { get; init; }

    public string Render()
    {
        var tiers = new List<string>(3);
        Add(tiers, StableBegin, Stable, StableEnd);
        Add(tiers, ContextBegin, Context, ContextEnd);
        Add(tiers, VolatileBegin, Volatile, VolatileEnd);
        return string.Join("\n\n", tiers);
    }

    private static void Add(List<string> tiers, string begin, string value, string end)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            tiers.Add($"{begin}\n{value.Trim()}\n{end}");
        }
    }
}

public interface ISystemPromptComposer
{
    string Compose(SystemPromptContext context);

    SystemPromptParts ComposeParts(SystemPromptContext context)
        => new(Compose(context), string.Empty, string.Empty);

    void Invalidate(string sessionId)
    {
    }
}

public interface IPersonalityCatalog
{
    IReadOnlyCollection<string> PersonalityNames { get; }

    bool TryResolvePersonality(string name, out string overlay);
}

public interface ISkillsIndexPromptProvider
{
    string BuildPrompt(IReadOnlyList<JsonObject> tools);

    string BuildPrompt(
        IReadOnlyList<JsonObject> tools,
        IReadOnlyList<string>? toolsets)
        => BuildPrompt(tools);
}

public interface IVersionedSkillsIndexPromptProvider : ISkillsIndexPromptProvider
{
    long Generation { get; }
}

public sealed class EmptySkillsIndexPromptProvider : ISkillsIndexPromptProvider
{
    public static EmptySkillsIndexPromptProvider Instance { get; } = new();

    private EmptySkillsIndexPromptProvider()
    {
    }

    public string BuildPrompt(IReadOnlyList<JsonObject> tools) => string.Empty;
}

public sealed class StaticSystemPromptComposer : ISystemPromptComposer
{
    public const string BaseInstruction =
        "You are LLATIA Agent. Follow the user's request, use available tools when needed, "
        + "and report tool results accurately.";

    public string Compose(SystemPromptContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var builder = new StringBuilder(BaseInstruction);
        if (context.Tools.Count == 0)
        {
            return builder.ToString();
        }

        builder.AppendLine().AppendLine().AppendLine("Available tools:");
        foreach (var schema in context.Tools)
        {
            var function = schema["function"] as JsonObject ?? schema;
            var name = function["name"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var description = function["description"]?.GetValue<string>();
            builder.Append("- ").Append(name);
            if (!string.IsNullOrWhiteSpace(description))
            {
                builder.Append(": ").Append(description.Trim());
            }

            builder.AppendLine();
        }

        return builder.ToString().TrimEnd();
    }
}
