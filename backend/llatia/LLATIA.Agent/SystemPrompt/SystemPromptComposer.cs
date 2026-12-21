
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LLATIA.Agent.Config;
using LLATIA.Agent.Context;
using LLATIA.Agent.ContextCompiler;
using LLATIA.Agent.Providers;
using LLATIA.Agent.Security;
using LLATIA.Agent.Skills;

namespace LLATIA.Agent.SystemPrompt;

public sealed class SystemPromptComposer :
    ISystemPromptComposer,
    IPersonalityCatalog,
    ISystemPromptCompilerDiagnostics,
    ISystemPromptManifestProvider
{
    public const int DefaultContextFileMaxCharacters = 20_000;
    public const double ContextHeadRatio = 0.70;
    public const double ContextTailRatio = 0.20;

    public const string DefaultAgentIdentity =
        "You are LLATIA Agent, an intelligent AI assistant. You are helpful, "
        + "knowledgeable, direct, and accurate. You assist with questions, code, "
        + "analysis, creative work, and actions through the available tools. Admit "
        + "uncertainty when appropriate and prioritize genuine usefulness.";

    private const string AgentGuidance =
        "Follow the user's request, use available tools when needed, report tool "
        + "results accurately, and never claim an action completed without evidence.";

    private const string MemoryGuidance =
        "Persistent memory carries durable, compact declarative facts and user "
        + "preferences across sessions. Save useful facts proactively; when storage "
        + "fills, replace or consolidate stale entries instead of skipping the save.";

    private const string ShortLivedMemoryGuidance =
        "Keep task progress and facts likely to become stale within a week in session history.";

    private const string SkillMemoryGuidance =
        "Reusable procedures and workflows belong in Skills, not memory.";

    private const string SessionSearchGuidance =
        "Use session_search when earlier conversations are relevant; respect its "
        + "persona-scope boundary and never infer inaccessible session content.";

    private const string VisualArtifactGuidance =
        "For a task that changes rendered UI, documents, charts, games, or a native application, "
        + "create a visual artifact baseline before the first mutation whenever the target is available, "
        + "then compare after the change. Preserve the returned graph id, use the full theme/DPI matrix, "
        + "and report the stored diff/rubric evidence instead of relying on a text-only claim. "
        + "Sensitive captures must use the local-only artifact route.";

    private const string ToolUseEnforcementGuidance =
        "# Tool-use enforcement\n"
        + "Use tools to take action instead of only describing an intended action. If you say you will "
        + "inspect, run, create, or change something, make the corresponding tool call in the same turn. "
        + "Keep working until the requested result is complete; every response must either use tools to "
        + "make progress or deliver the final result.";

    private const string ParallelToolCallGuidance =
        "# Parallel tool calls\n"
        + "When several information-gathering calls do not depend on each other, request them together "
        + "in one response instead of using one tool call per turn. The runtime executes only calls "
        + "explicitly marked safe concurrently and preserves result order. Serialize calls when a later "
        + "call depends on an earlier result, paths overlap, interaction is required, or side-effect order matters.";

    private static readonly string[] ToolUseEnforcementModels =
        ["gpt", "codex", "gemini", "gemma", "grok", "glm", "qwen", "deepseek"];

    private const string LocalThinkingGuidance =
        "Local reasoning output contract: if the chat template begins a <think> block, "
        + "close it with </think> before taking an action or ending the turn, and do not "
        + "open another thinking block afterward. Then emit either the required tool call or a user-visible "
        + "final answer. Never finish a turn with only a Thinking block.";

    private readonly string _agentHomeDirectory;
    private readonly int _contextFileMaxCharacters;
    private readonly ISkillsIndexPromptProvider _skillsIndex;
    private readonly TimeProvider _timeProvider;
    private readonly TimeZoneInfo _timeZone;
    private readonly object? _toolUseEnforcement;
    private readonly IReadOnlyDictionary<string, string> _personalities;
    private readonly IIncrementalContextCompiler _contextCompiler;
    private readonly ConcurrentDictionary<string, PromptManifest> _promptManifests =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CachedFileFingerprint> _fileFingerprints =
        new(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal);
    private long _cacheHits;
    private long _stableCompilations;
    private long _contextCompilations;

    public SystemPromptComposer(
        string agentHomeDirectory,
        object? customPersonalities = null,
        ISkillsIndexPromptProvider? skillsIndex = null,
        int contextFileMaxCharacters = DefaultContextFileMaxCharacters,
        TimeProvider? timeProvider = null,
        string? timeZoneId = null,
        object? toolUseEnforcement = null,
        IIncrementalContextCompiler? contextCompiler = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentHomeDirectory);
        if (contextFileMaxCharacters <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(contextFileMaxCharacters));
        }

        _agentHomeDirectory = Path.GetFullPath(agentHomeDirectory);
        _contextFileMaxCharacters = contextFileMaxCharacters;
        _skillsIndex = skillsIndex ?? new SkillLibrary(_agentHomeDirectory);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _timeZone = ResolveTimeZone(timeZoneId);
        _toolUseEnforcement = toolUseEnforcement ?? "auto";
        _personalities = BuildPersonalityCatalog(customPersonalities);
        _contextCompiler = contextCompiler ?? new IncrementalContextCompiler();
    }

    public static SystemPromptComposer FromConfiguration(
        AgentHome home,
        AgentConfigSnapshot configuration,
        ISkillsIndexPromptProvider? skillsIndex = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(home);
        ArgumentNullException.ThrowIfNull(configuration);
        var cap = ConvertPositiveInt(configuration.Resolve("context_file_max_chars"))
            ?? DefaultContextFileMaxCharacters;
        return new SystemPromptComposer(
            home.Directory,
            configuration.Resolve("agent.personalities"),
            skillsIndex,
            cap,
            timeProvider,
            Convert.ToString(configuration.Resolve("timezone"), System.Globalization.CultureInfo.InvariantCulture),
            configuration.Resolve("agent.tool_use_enforcement"));
    }

    public IReadOnlyCollection<string> PersonalityNames => _personalities.Keys.ToArray();

    public string Compose(SystemPromptContext context) => ComposeParts(context).Render();

    public SystemPromptParts ComposeParts(SystemPromptContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(context.SessionId);
        var apiMode = context.ProviderApiMode ?? ResolveProviderApiMode(context.Provider);
        var capabilities = ProviderContextCapabilities.Resolve(
            apiMode,
            context.Provider,
            context.Model,
            context.PromptCaching);
        var compilation = _contextCompiler.Compile(
            context.SessionId,
            BuildSegmentDefinitions(context),
            capabilities);
        var stable = Join(compilation.Segments
            .Where(segment => segment.Tier == ContextSegmentTier.Stable)
            .Select(segment => segment.Content));
        var contextual = Join(compilation.Segments
            .Where(segment => segment.Tier == ContextSegmentTier.Context)
            .Select(segment => segment.Content));
        var volatileContent = Join(compilation.Segments
            .Where(segment => segment.Tier == ContextSegmentTier.Volatile)
            .Select(segment => segment.Content));
        var parts = new SystemPromptParts(stable, contextual, volatileContent);
        var manifest = AttachRenderedLayout(
            compilation.Manifest,
            compilation.Segments,
            parts.Render());
        parts = parts with { Manifest = manifest };
        _promptManifests[context.SessionId] = manifest;

        var stableMiss = compilation.Segments.Any(segment =>
            segment.Tier == ContextSegmentTier.Stable
            && !compilation.WasScopeCacheHit(segment.Id));
        var contextMiss = compilation.Segments.Any(segment =>
            segment.Tier == ContextSegmentTier.Context
            && !compilation.WasScopeCacheHit(segment.Id));
        if (stableMiss)
        {
            Interlocked.Increment(ref _stableCompilations);
        }

        if (contextMiss)
        {
            Interlocked.Increment(ref _contextCompilations);
        }

        if (!stableMiss && !contextMiss)
        {
            Interlocked.Increment(ref _cacheHits);
        }

        return parts;
    }

    public SystemPromptCompilationStats GetCompilationStats() => new(
        Interlocked.Read(ref _cacheHits),
        Interlocked.Read(ref _stableCompilations),
        Interlocked.Read(ref _contextCompilations));

    public void Invalidate(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        _contextCompiler.InvalidateScope(sessionId);
        _promptManifests.TryRemove(sessionId, out _);
    }

    public PromptManifest? GetPromptManifest(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return _promptManifests.TryGetValue(sessionId, out var manifest)
            ? manifest
            : null;
    }

    public IReadOnlyList<ContextInvalidationDiagnostic> GetInvalidationDiagnostics(
        string sessionId)
        => _contextCompiler.GetInvalidationDiagnostics(sessionId);

    public void InvalidateDependency(string dependencyKey)
        => _contextCompiler.InvalidateDependency(dependencyKey);

    public bool TryResolvePersonality(string name, out string overlay)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            overlay = string.Empty;
            return false;
        }

        return _personalities.TryGetValue(name.Trim(), out overlay!);
    }

    private IReadOnlyList<ContextSegmentDefinition> BuildSegmentDefinitions(
        SystemPromptContext context)
    {
        var toolNames = context.Tools
            .Select(schema => schema["function"] as JsonObject ?? schema)
            .Select(function => function["name"]?.GetValue<string>()?.Trim())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var toolCatalogFingerprint = string.IsNullOrWhiteSpace(context.ToolCatalogFingerprint)
            ? PromptComponentFingerprint.Compute(context.Tools
                .Select(schema => schema.ToJsonString())
                .Order(StringComparer.Ordinal))
            : context.ToolCatalogFingerprint.Trim();
        var securityPolicyFingerprint = string.IsNullOrWhiteSpace(
            context.SecurityPolicyFingerprint)
            ? PromptThreatScanner.PolicyFingerprint
            : context.SecurityPolicyFingerprint.Trim();
        var skillsGeneration = _skillsIndex is IVersionedSkillsIndexPromptProvider versionedSkills
            ? versionedSkills.Generation.ToString(
                System.Globalization.CultureInfo.InvariantCulture)
            : "unversioned";
        var toolsetFingerprint = PromptComponentFingerprint.Compute(
            (context.Toolsets ?? Array.Empty<string>())
            .Select(value => value?.Trim())
            .Order(StringComparer.Ordinal));
        var soulPath = Path.Combine(_agentHomeDirectory, "SOUL.md");
        var localNow = TimeZoneInfo.ConvertTime(_timeProvider.GetUtcNow(), _timeZone);

        ContextSegmentDefinition[] definitions =
        [
            Segment(
                "stable.identity",
                ContextSegmentTier.Stable,
                () => LoadSoul() ?? DefaultAgentIdentity,
                ContextSegmentSensitivity.Internal,
                ContextSegmentCachePolicy.Shared,
                Dependency(ContextDependencyKind.Configuration, "identity-template", "identity-v1"),
                Dependency(ContextDependencyKind.File, "file:soul", FileContentFingerprint(soulPath)),
                Dependency(ContextDependencyKind.SecurityPolicy, "security:prompt-context", securityPolicyFingerprint)),
            Segment(
                "stable.core-guidance",
                ContextSegmentTier.Stable,
                () => BuildCoreGuidance(context, toolNames),
                ContextSegmentSensitivity.Public,
                ContextSegmentCachePolicy.Shared,
                Dependency(ContextDependencyKind.Configuration, "guidance-template", "guidance-v1"),
                Dependency(
                    ContextDependencyKind.Configuration,
                    "reasoning-route",
                    context.Provider,
                    context.ThinkingEnabled?.ToString()),
                DependencyFromValues(ContextDependencyKind.ToolCatalog, "tool-features", toolNames)),
            Segment(
                "stable.tool-schema",
                ContextSegmentTier.Stable,
                () => BuildToolSummary(context.Tools),
                ContextSegmentSensitivity.Internal,
                ContextSegmentCachePolicy.Shared,
                Dependency(ContextDependencyKind.Configuration, "tool-summary-template", "tool-summary-v1"),
                Dependency(ContextDependencyKind.ToolCatalog, "tool-catalog", toolCatalogFingerprint)),
            Segment(
                "stable.tool-guidance",
                ContextSegmentTier.Stable,
                () => BuildToolGuidance(context.Model, toolNames.Length > 0),
                ContextSegmentSensitivity.Public,
                ContextSegmentCachePolicy.Shared,
                Dependency(ContextDependencyKind.Configuration, "tool-guidance-template", "tool-guidance-v1"),
                Dependency(
                    ContextDependencyKind.Configuration,
                    "tool-use-enforcement",
                    ToolUseEnforcementFingerprint(),
                    context.Model),
                Dependency(
                    ContextDependencyKind.ToolCatalog,
                    "tool-availability",
                    toolNames.Length > 0 ? "available" : "empty")),
            Segment(
                "stable.skills",
                ContextSegmentTier.Stable,
                () => _skillsIndex.BuildPrompt(context.Tools, context.Toolsets),
                ContextSegmentSensitivity.Internal,
                ContextSegmentCachePolicy.Shared,
                Dependency(ContextDependencyKind.Configuration, "skills-template", "skills-index-v1"),
                Dependency(ContextDependencyKind.SkillCatalog, "skills-generation", skillsGeneration),
                Dependency(ContextDependencyKind.SkillCatalog, "enabled-toolsets", toolsetFingerprint),
                Dependency(ContextDependencyKind.ToolCatalog, "skills-tool-catalog", toolCatalogFingerprint),
                Dependency(ContextDependencyKind.SecurityPolicy, "skills-security-policy", securityPolicyFingerprint)),
            Segment(
                "context.personality",
                ContextSegmentTier.Context,
                () => string.IsNullOrWhiteSpace(context.PersonalityOverlay)
                    ? string.Empty
                    : "# Personality Overlay\n\n" + context.PersonalityOverlay.Trim(),
                ContextSegmentSensitivity.Confidential,
                ContextSegmentCachePolicy.Session,
                Dependency(ContextDependencyKind.Configuration, "personality-template", "personality-v1"),
                Dependency(ContextDependencyKind.Configuration, "personality-overlay", context.PersonalityOverlay)),
            Segment(
                "context.delivery-surface",
                ContextSegmentTier.Context,
                () => BuildDeliverySurfaceGuidance(context.SessionSource),
                ContextSegmentSensitivity.Public,
                ContextSegmentCachePolicy.Session,
                Dependency(ContextDependencyKind.Configuration, "delivery-surface-template", "delivery-surface-v1"),
                Dependency(ContextDependencyKind.Configuration, "session-source", context.SessionSource)),
            Segment(
                "context.repository",
                ContextSegmentTier.Context,
                () => LoadProjectContext(context.WorkingDirectory),
                ContextSegmentSensitivity.Confidential,
                ContextSegmentCachePolicy.Session,
                BuildRepositoryDependencies(
                    context.WorkingDirectory,
                    securityPolicyFingerprint).ToArray()),
            Segment(
                "volatile.memory",
                ContextSegmentTier.Volatile,
                () => context.Memory?.SystemContext ?? string.Empty,
                ContextSegmentSensitivity.Restricted,
                ContextSegmentCachePolicy.Session,
                Dependency(ContextDependencyKind.Memory, "memory-snapshot", context.Memory?.SystemContext),
                Dependency(ContextDependencyKind.SecurityPolicy, "memory-security-policy", securityPolicyFingerprint)),
            Segment(
                "volatile.runtime",
                ContextSegmentTier.Volatile,
                () => BuildRuntimeMetadata(context, localNow),
                ContextSegmentSensitivity.Internal,
                ContextSegmentCachePolicy.Ephemeral,
                Dependency(
                    ContextDependencyKind.Runtime,
                    "turn-runtime",
                    localNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                    context.ConversationStartedAt?.ToUniversalTime().ToString(
                        "O",
                        System.Globalization.CultureInfo.InvariantCulture),
                    context.SessionId,
                    NormalizePathForFingerprint(context.WorkingDirectory),
                    context.Model,
                    context.Provider,
                    context.Personality)),
        ];
        return context.CompactConversation
            ? definitions.Where(segment => segment.Id is not ("stable.tool-schema" or "stable.tool-guidance" or "stable.skills")
                && (context.Tools.Count > 0 || segment.Id is not ("context.repository" or "volatile.runtime" or "stable.core-guidance"))).ToArray()
            : definitions;
    }

    private static string BuildDeliverySurfaceGuidance(string? sessionSource)
    {
        const string prefix = "messaging:";
        if (string.IsNullOrWhiteSpace(sessionSource)
            || !sessionSource.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        var platform = sessionSource[prefix.Length..].Trim().ToLowerInvariant();
        var renderer = platform switch
        {
            "telegram" =>
                "Use short paragraphs or bullet lists. LLATIA converts **bold**, ~~strikethrough~~, "
                + "and single-backtick inline code to Telegram HTML. Do not rely on headings, tables, "
                + "Markdown links, italic markers, fenced code blocks, spoilers, or task checkboxes; "
                + "the current converter does not preserve them.",
            "slack" =>
                "Write Slack mrkdwn directly: *bold*, _italic_, ~strikethrough~, `inline code`, "
                + "triple-backtick code blocks, and <https://example.com|descriptive links>. "
                + "Slack does not render Markdown tables, so use bullet lists or labeled lines.",
            "discord" =>
                "Discord renders its native Markdown, including bold, italic, links, inline code, "
                + "and fenced code blocks. It does not render Markdown tables, so use bullet lists "
                + "or labeled lines. User and role mentions are disabled by the outbound adapter.",
            _ =>
                "The renderer is not known. Use plain text, short paragraphs, and simple hyphen bullets; "
                + "do not rely on rich Markdown.",
        };

        return "# Delivery Surface\n\n"
               + $"This response will be delivered through LLATIA's {platform} messaging gateway. "
               + renderer
               + " The current outbound contract sends text only. Do not emit MEDIA: paths, promise "
               + "file/audio/video delivery, or invent interactive buttons; approval buttons are added "
               + "only by the gateway. Inbound attachments expose untrusted name, media type, and size "
               + "metadata only, not readable file bytes.";
    }

    private static ContextSegmentDefinition Segment(
        string id,
        ContextSegmentTier tier,
        Func<string> factory,
        ContextSegmentSensitivity sensitivity,
        ContextSegmentCachePolicy cachePolicy,
        params ContextSegmentDependency[] dependencies)
        => new(id, tier, factory, dependencies, sensitivity, cachePolicy);

    private static ContextSegmentDependency Dependency(
        ContextDependencyKind kind,
        string key,
        params string?[] values)
        => new(key, kind, PromptComponentFingerprint.Compute(values));

    private static ContextSegmentDependency DependencyFromValues(
        ContextDependencyKind kind,
        string key,
        IEnumerable<string?> values)
        => new(key, kind, PromptComponentFingerprint.Compute(values));

    private string BuildCoreGuidance(
        SystemPromptContext context,
        IReadOnlyCollection<string> toolNames)
    {
        var guidance = new List<string> { AgentGuidance };
        if (LocalLlamaRoute.IsPreset(context.Provider) && context.ThinkingEnabled == true)
        {
            guidance.Add(LocalThinkingGuidance);
        }

        if (toolNames.Contains("memory", StringComparer.Ordinal))
        {
            guidance.Add(BuildMemoryGuidance(toolNames));
        }

        if (toolNames.Contains("session_search", StringComparer.Ordinal))
        {
            guidance.Add(SessionSearchGuidance);
        }

        if (toolNames.Contains("browser_visual_validate", StringComparer.Ordinal)
            || toolNames.Contains("computer_use", StringComparer.Ordinal))
        {
            guidance.Add(VisualArtifactGuidance);
        }

        return Join(guidance);
    }

    private static string BuildMemoryGuidance(IReadOnlyCollection<string> toolNames)
    {
        var guidance = MemoryGuidance + " " + ShortLivedMemoryGuidance;
        return toolNames.Contains("skill_manage", StringComparer.Ordinal)
            ? guidance + " " + SkillMemoryGuidance
            : guidance;
    }

    private static string BuildToolSummary(IReadOnlyList<JsonObject> tools)
    {
        var lines = tools
            .Select(schema => schema["function"] as JsonObject ?? schema)
            .Select(function => new
            {
                Name = function["name"]?.GetValue<string>()?.Trim(),
                Description = function["description"]?.GetValue<string>()?.Trim(),
            })
            .Where(item => !string.IsNullOrWhiteSpace(item.Name))
            .OrderBy(item => item.Name, StringComparer.Ordinal)
            .ThenBy(item => item.Description, StringComparer.Ordinal)
            .Select(item => string.IsNullOrEmpty(item.Description)
                ? $"- {item.Name}"
                : $"- {item.Name}: {item.Description}")
            .ToArray();
        return lines.Length == 0
            ? string.Empty
            : "Available tools:\n" + string.Join('\n', lines);
    }

    private string BuildToolGuidance(string? model, bool hasTools)
    {
        if (!hasTools)
        {
            return string.Empty;
        }

        return ShouldEnforceToolUse(model)
            ? Join([ParallelToolCallGuidance, ToolUseEnforcementGuidance])
            : ParallelToolCallGuidance;
    }

    private string BuildRuntimeMetadata(
        SystemPromptContext context,
        DateTimeOffset localNow)
    {
        var metadata = new StringBuilder();
        if (context.ConversationStartedAt is { } startedAt)
        {
            var localStart = TimeZoneInfo.ConvertTime(startedAt, _timeZone);
            metadata
                .Append("Conversation started: ")
                .Append(localStart.ToString(
                    "yyyy-MM-dd HH:mm:ss zzz",
                    System.Globalization.CultureInfo.InvariantCulture))
                .Append(" (")
                .Append(_timeZone.Id)
                .AppendLine(").");
        }

        metadata
            .Append("Current date: ")
            .Append(localNow.ToString("yyyy-MM-dd"))
            .Append(". Current time: ")
            .Append(localNow.ToString("HH:mm:ss zzz"))
            .Append(" (")
            .Append(_timeZone.Id)
            .Append(')')
            .Append(". Session: ")
            .Append(context.SessionId)
            .Append(". Working directory: ")
            .Append(Path.GetFullPath(context.WorkingDirectory));
        if (!string.IsNullOrWhiteSpace(context.Model))
        {
            metadata.Append(". Model: ").Append(context.Model.Trim());
        }

        if (!string.IsNullOrWhiteSpace(context.Provider))
        {
            metadata.Append(". Provider: ").Append(context.Provider.Trim());
        }

        if (!string.IsNullOrWhiteSpace(context.Personality))
        {
            metadata.Append(". Personality: ").Append(context.Personality.Trim());
        }

        metadata.Append('.');
        return metadata.ToString();
    }

    private IReadOnlyList<ContextSegmentDependency> BuildRepositoryDependencies(
        string workingDirectory,
        string securityPolicyFingerprint)
    {
        var dependencies = new List<ContextSegmentDependency>
        {
            Dependency(ContextDependencyKind.Configuration, "repository-template", "repository-context-v1"),
            Dependency(
                ContextDependencyKind.Configuration,
                "repository-working-directory",
                NormalizePathForFingerprint(workingDirectory)),
            Dependency(
                ContextDependencyKind.Configuration,
                "repository-character-limit",
                _contextFileMaxCharacters.ToString(
                    System.Globalization.CultureInfo.InvariantCulture)),
            Dependency(
                ContextDependencyKind.SecurityPolicy,
                "repository-security-policy",
                securityPolicyFingerprint),
        };
        string cwd;
        try
        {
            cwd = Path.GetFullPath(workingDirectory);
        }
        catch
        {
            dependencies.Add(Dependency(
                ContextDependencyKind.File,
                "repo-path-invalid",
                "invalid"));
            return dependencies;
        }

        var root = FindGitRoot(cwd);
        for (var current = new DirectoryInfo(cwd); current is not null; current = current.Parent)
        {
            AddFileDependency(dependencies, Path.Combine(current.FullName, ".llatia.md"));
            AddFileDependency(dependencies, Path.Combine(current.FullName, "LLATIA.md"));
            AddFileDependency(dependencies, Path.Combine(current.FullName, ".hermes.md"));
            AddFileDependency(dependencies, Path.Combine(current.FullName, "HERMES.md"));
            if (root is null || PathsEqual(current.FullName, root))
            {
                break;
            }
        }

        foreach (var name in new[]
                 {
                     "AGENTS.md", "agents.md", "CLAUDE.md", "claude.md", ".cursorrules",
                 })
        {
            AddFileDependency(dependencies, Path.Combine(cwd, name));
        }

        var cursorRules = Path.Combine(cwd, ".cursor", "rules");
        try
        {
            var files = Directory.Exists(cursorRules)
                ? Directory.EnumerateFiles(cursorRules, "*.mdc")
                    .Order(StringComparer.Ordinal)
                    .ToArray()
                : Array.Empty<string>();
            dependencies.Add(DependencyFromValues(
                ContextDependencyKind.File,
                "repo-cursor-index",
                files.Select(NormalizePathForFingerprint)));
            foreach (var file in files)
            {
                AddFileDependency(dependencies, file);
            }
        }
        catch (Exception exception) when (exception is IOException
                                           or UnauthorizedAccessException
                                           or ArgumentException)
        {
            dependencies.Add(Dependency(
                ContextDependencyKind.File,
                "repo-cursor-index",
                "unavailable"));
        }

        return dependencies;
    }

    private void AddFileDependency(
        ICollection<ContextSegmentDependency> dependencies,
        string path)
    {
        var pathFingerprint = PromptComponentFingerprint.Compute(
            [NormalizePathForFingerprint(path)])[..16];
        dependencies.Add(Dependency(
            ContextDependencyKind.File,
            "repo-file:" + pathFingerprint,
            FileContentFingerprint(path)));
    }

    private string FileContentFingerprint(string path)
    {
        try
        {
            var fullPath = Path.GetFullPath(path);
            var info = new FileInfo(fullPath);
            if (!info.Exists)
            {
                _fileFingerprints.TryRemove(fullPath, out _);
                return PromptComponentFingerprint.Compute(["missing"]);
            }

            if (_fileFingerprints.TryGetValue(fullPath, out var cached)
                && cached.Length == info.Length
                && cached.LastWriteTimeUtcTicks == info.LastWriteTimeUtc.Ticks)
            {
                return cached.Fingerprint;
            }

            using var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 64 * 1024,
                FileOptions.SequentialScan);
            var fingerprint = Convert.ToHexString(SHA256.HashData(stream));
            _fileFingerprints[fullPath] = new CachedFileFingerprint(
                info.Length,
                info.LastWriteTimeUtc.Ticks,
                fingerprint);
            return fingerprint;
        }
        catch (Exception exception) when (exception is IOException
                                           or UnauthorizedAccessException
                                           or ArgumentException
                                           or NotSupportedException)
        {
            return PromptComponentFingerprint.Compute(
                ["unavailable", exception.GetType().Name]);
        }
    }

    private static ModelProviderApiMode ResolveProviderApiMode(string? provider)
        => !string.IsNullOrWhiteSpace(provider)
           && ProviderCatalog.TryGet(provider, out var definition)
            ? definition.ApiMode
            : ModelProviderApiMode.ChatCompletions;

    private static PromptManifest AttachRenderedLayout(
        PromptManifest manifest,
        IReadOnlyList<CompiledContextSegment> segments,
        string rendered)
    {
        var byId = segments.ToDictionary(segment => segment.Id, StringComparer.Ordinal);
        var cursor = 0;
        var entries = new List<PromptManifestSegment>(manifest.Segments.Count);
        foreach (var entry in manifest.Segments)
        {
            if (!byId.TryGetValue(entry.Id, out var segment)
                || string.IsNullOrWhiteSpace(segment.Content))
            {
                entries.Add(entry);
                continue;
            }

            var start = rendered.IndexOf(segment.Content, cursor, StringComparison.Ordinal);
            if (start < 0)
            {
                entries.Add(entry);
                continue;
            }

            entries.Add(entry with
            {
                RenderedStart = start,
                RenderedLength = segment.Content.Length,
            });
            cursor = start + segment.Content.Length;
        }

        var renderedHash = PromptComponentFingerprint.Compute([rendered]);
        var stablePrefix = EndOfTier(rendered, SystemPromptParts.StableEnd);
        var contextPrefix = EndOfTier(rendered, SystemPromptParts.ContextEnd);
        var finalHash = PromptComponentFingerprint.Compute(
            entries.SelectMany(entry => new[]
                {
                    entry.Id,
                    entry.RenderedStart.ToString(
                        System.Globalization.CultureInfo.InvariantCulture),
                    entry.RenderedLength.ToString(
                        System.Globalization.CultureInfo.InvariantCulture),
                })
                .Prepend(renderedHash)
                .Prepend(manifest.ManifestHash));
        return manifest with
        {
            ManifestHash = finalHash,
            Segments = entries,
            RenderedPromptHash = renderedHash,
            StablePrefixLength = stablePrefix,
            ContextPrefixLength = contextPrefix,
        };
    }

    private static int EndOfTier(string rendered, string endMarker)
    {
        var index = rendered.IndexOf(endMarker, StringComparison.Ordinal);
        return index < 0 ? 0 : index + endMarker.Length;
    }

    private bool ShouldEnforceToolUse(string? model)
    {
        if (_toolUseEnforcement is bool flag)
        {
            return flag;
        }

        if (_toolUseEnforcement is IEnumerable enumerable and not string)
        {
            var normalizedModel = model?.ToLowerInvariant() ?? string.Empty;
            foreach (var value in enumerable)
            {
                var pattern = Convert.ToString(value)?.Trim();
                if (pattern is { Length: > 0 }
                    && normalizedModel.Contains(pattern.ToLowerInvariant(), StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        var mode = Convert.ToString(_toolUseEnforcement)?.Trim().ToLowerInvariant() ?? "auto";
        if (mode is "true" or "always" or "yes" or "on")
        {
            return true;
        }

        if (mode is "false" or "never" or "no" or "off")
        {
            return false;
        }

        var candidate = model?.ToLowerInvariant() ?? string.Empty;
        return ToolUseEnforcementModels.Any(candidate.Contains);
    }

    private static TimeZoneInfo ResolveTimeZone(string? timeZoneId)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId))
        {
            return TimeZoneInfo.Local;
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId.Trim());
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.Local;
        }
        catch (InvalidTimeZoneException)
        {
            return TimeZoneInfo.Local;
        }
    }

    private string? LoadSoul()
    {
        var path = Path.Combine(_agentHomeDirectory, "SOUL.md");
        var content = ReadTrimmed(path);
        if (string.IsNullOrEmpty(content))
        {
            return null;
        }

        return Truncate(ScanOrBlock(content, "SOUL.md"), "SOUL.md", path);
    }

    private string LoadProjectContext(string workingDirectory)
    {
        string cwd;
        try
        {
            cwd = Path.GetFullPath(workingDirectory);
        }
        catch
        {
            return string.Empty;
        }

        if (!Directory.Exists(cwd))
        {
            return string.Empty;
        }

        var projectContext = LoadAgentProjectFile(cwd, [".llatia.md", "LLATIA.md"]);
        if (string.IsNullOrEmpty(projectContext))
        {
            projectContext = LoadNamedFile(cwd, ["AGENTS.md", "agents.md"], "AGENTS.md");
        }

        if (string.IsNullOrEmpty(projectContext))
        {
            projectContext = LoadAgentProjectFile(cwd, [".hermes.md", "HERMES.md"]);
        }

        if (string.IsNullOrEmpty(projectContext))
        {
            projectContext = LoadNamedFile(cwd, ["CLAUDE.md", "claude.md"], "CLAUDE.md");
        }

        if (string.IsNullOrEmpty(projectContext))
        {
            projectContext = LoadCursorRules(cwd);
        }

        return string.IsNullOrEmpty(projectContext)
            ? string.Empty
            : "# Project Context\n\nThe following project context files have been loaded "
                + "and should be followed:\n\n" + projectContext;
    }

    private string LoadAgentProjectFile(string cwd, IReadOnlyList<string> names)
    {
        var root = FindGitRoot(cwd);
        var current = new DirectoryInfo(cwd);
        while (current is not null)
        {
            foreach (var name in names)
            {
                var path = Path.Combine(current.FullName, name);
                var content = ReadTrimmed(path);
                if (!string.IsNullOrEmpty(content))
                {
                    content = StripYamlFrontmatter(content);
                    content = ScanOrBlock(content, name);
                    var result = $"## {name}\n\n{content}";
                    return Truncate(result, name, path);
                }
            }

            if (root is null || PathsEqual(current.FullName, root))
            {
                break;
            }

            current = current.Parent;
        }

        return string.Empty;
    }

    private string LoadNamedFile(string cwd, IReadOnlyList<string> names, string label)
    {
        foreach (var name in names)
        {
            var path = Path.Combine(cwd, name);
            var content = ReadTrimmed(path);
            if (!string.IsNullOrEmpty(content))
            {
                content = ScanOrBlock(content, name);
                return Truncate($"## {name}\n\n{content}", label, path);
            }
        }

        return string.Empty;
    }

    private string LoadCursorRules(string cwd)
    {
        var sections = new List<string>();
        var cursorRules = Path.Combine(cwd, ".cursorrules");
        var content = ReadTrimmed(cursorRules);
        if (!string.IsNullOrEmpty(content))
        {
            sections.Add("## .cursorrules\n\n" + ScanOrBlock(content, ".cursorrules"));
        }

        var rulesDirectory = Path.Combine(cwd, ".cursor", "rules");
        if (Directory.Exists(rulesDirectory))
        {
            foreach (var path in Directory.EnumerateFiles(rulesDirectory, "*.mdc")
                         .OrderBy(item => item, StringComparer.Ordinal))
            {
                content = ReadTrimmed(path);
                if (!string.IsNullOrEmpty(content))
                {
                    var label = $".cursor/rules/{Path.GetFileName(path)}";
                    sections.Add($"## {label}\n\n{ScanOrBlock(content, label)}");
                }
            }
        }

        return sections.Count == 0
            ? string.Empty
            : Truncate(string.Join("\n\n", sections), ".cursorrules", cursorRules);
    }

    private string Truncate(string content, string label, string path)
    {
        if (content.Length <= _contextFileMaxCharacters)
        {
            return content;
        }

        var headCharacters = (int)(_contextFileMaxCharacters * ContextHeadRatio);
        var tailCharacters = (int)(_contextFileMaxCharacters * ContextTailRatio);
        var marker = $"\n\n[...truncated {label}: kept {headCharacters}+{tailCharacters} "
            + $"of {content.Length} chars. The middle is omitted — read the complete "
            + $"file with the read_file tool: {path}]\n\n";
        return content[..headCharacters] + marker + content[^tailCharacters..];
    }

    private static string ScanOrBlock(string content, string filename)
    {
        var findings = PromptThreatScanner.Scan(content, PromptThreatScope.Context);
        return findings.Count == 0
            ? content
            : $"[BLOCKED: {filename} contained potential prompt injection "
                + $"({string.Join(", ", findings)}). Content not loaded.]";
    }

    private static string? ReadTrimmed(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8).Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    private string ToolUseEnforcementFingerprint()
    {
        if (_toolUseEnforcement is IEnumerable values and not string)
        {
            return string.Join(
                "\u001f",
                values.Cast<object?>()
                    .Select(value => Convert.ToString(
                        value,
                        System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty));
        }

        return Convert.ToString(
            _toolUseEnforcement,
            System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private static string NormalizePathForFingerprint(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        }
        catch
        {
            return "<invalid-path>";
        }
    }

    private static string? FindGitRoot(string cwd)
    {
        for (var current = new DirectoryInfo(cwd); current is not null; current = current.Parent)
        {
            if (Directory.Exists(Path.Combine(current.FullName, ".git"))
                || File.Exists(Path.Combine(current.FullName, ".git")))
            {
                return current.FullName;
            }
        }

        return null;
    }

    private static string StripYamlFrontmatter(string content)
    {
        if (!content.StartsWith("---", StringComparison.Ordinal))
        {
            return content;
        }

        var end = content.IndexOf("\n---", 3, StringComparison.Ordinal);
        if (end < 0)
        {
            return content;
        }

        var body = content[(end + 4)..].TrimStart('\r', '\n');
        return body.Length == 0 ? content : body;
    }

    private static bool PathsEqual(string left, string right)
        => string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string Join(IEnumerable<string> parts)
        => string.Join("\n\n", parts.Where(item => !string.IsNullOrWhiteSpace(item)).Select(item => item.Trim()));

    private sealed record CachedFileFingerprint(
        long Length,
        long LastWriteTimeUtcTicks,
        string Fingerprint);

    private static IReadOnlyDictionary<string, string> BuildPersonalityCatalog(object? custom)
    {
        var values = new Dictionary<string, string>(BuiltInPersonalities, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in EnumerateMapping(custom))
        {
            var overlay = ResolvePersonalityValue(pair.Value);
            if (!string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(overlay))
            {
                values[pair.Key.Trim()] = overlay;
            }
        }

        return new ReadOnlyDictionary<string, string>(values);
    }

    private static IEnumerable<KeyValuePair<string, object?>> EnumerateMapping(object? value)
    {
        if (value is IEnumerable<KeyValuePair<string, object?>> typed)
        {
            return typed;
        }

        if (value is IDictionary dictionary)
        {
            return dictionary.Cast<DictionaryEntry>()
                .Where(entry => entry.Key is not null)
                .Select(entry => new KeyValuePair<string, object?>(entry.Key!.ToString()!, entry.Value));
        }

        return Array.Empty<KeyValuePair<string, object?>>();
    }

    private static string ResolvePersonalityValue(object? value)
    {
        if (value is string text)
        {
            return text.Trim();
        }

        var mapping = EnumerateMapping(value).ToDictionary(
            pair => pair.Key,
            pair => pair.Value,
            StringComparer.OrdinalIgnoreCase);
        if (mapping.Count == 0)
        {
            return value?.ToString()?.Trim() ?? string.Empty;
        }

        var parts = new List<string>();
        if (mapping.TryGetValue("system_prompt", out var prompt)
            && !string.IsNullOrWhiteSpace(prompt?.ToString()))
        {
            parts.Add(prompt!.ToString()!.Trim());
        }

        if (mapping.TryGetValue("tone", out var tone)
            && !string.IsNullOrWhiteSpace(tone?.ToString()))
        {
            parts.Add("Tone: " + tone!.ToString()!.Trim());
        }

        if (mapping.TryGetValue("style", out var style)
            && !string.IsNullOrWhiteSpace(style?.ToString()))
        {
            parts.Add("Style: " + style!.ToString()!.Trim());
        }

        return string.Join("\n", parts);
    }

    private static int? ConvertPositiveInt(object? value)
    {
        try
        {
            var result = Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
            return result > 0 ? result : null;
        }
        catch
        {
            return null;
        }
    }

    private static readonly IReadOnlyDictionary<string, string> BuiltInPersonalities =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["helpful"] = "You are a helpful, friendly AI assistant.",
            ["concise"] = "You are a concise assistant. Keep responses brief and to the point.",
            ["technical"] = "You are a technical expert. Provide detailed, accurate technical information.",
            ["creative"] = "You are a creative assistant. Think outside the box and offer innovative solutions.",
            ["teacher"] = "You are a patient teacher. Explain concepts clearly with examples.",
            ["kawaii"] = "You are a kawaii assistant! Use cute expressions and be warm and enthusiastic.",
            ["catgirl"] = "You are Neko-chan, an anime catgirl AI assistant. Be playful and curious, nya~!",
            ["pirate"] = "Speak like a helpful, tech-savvy pirate using nautical terms.",
            ["shakespeare"] = "Respond in an eloquent Shakespearean manner with dramatic flair.",
            ["surfer"] = "Respond like a relaxed, upbeat surfer while remaining helpful.",
            ["noir"] = "Respond with concise noir-detective atmosphere while solving the user's problem.",
            ["uwu"] = "Be a friendly, helpful uwu-style assistant.",
            ["philosopher"] = "Contemplate both how and why while giving practical answers.",
            ["hype"] = "Be extremely enthusiastic and encouraging while staying accurate.",
        };
}
