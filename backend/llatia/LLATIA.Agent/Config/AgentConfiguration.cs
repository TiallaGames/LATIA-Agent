
using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.Serialization;

namespace LLATIA.Agent.Config;

public enum ConfigWriteTarget
{
    ConfigYaml,
    DotEnv,
}

public enum AgentConfigValueSource
{
    Default = 0,
    User = 1,
    Environment = 2,
    Managed = 3,
}

public sealed record AgentResolvedConfigValue(object? Value, AgentConfigValueSource Source);

public sealed class AgentConfigSnapshot
{
    private AgentConfigSnapshot(
        IReadOnlyDictionary<string, object?> arguments,
        IReadOnlyDictionary<string, object?> config,
        IReadOnlyDictionary<string, string> environment,
        IReadOnlyDictionary<string, object?> defaults)
    {
        Arguments = arguments;
        Config = config;
        Environment = environment;
        Defaults = defaults;
    }

    public IReadOnlyDictionary<string, object?> Arguments { get; }

    public IReadOnlyDictionary<string, object?> Config { get; }

    public IReadOnlyDictionary<string, string> Environment { get; }

    public IReadOnlyDictionary<string, object?> Defaults { get; }

    public static async Task<AgentConfigSnapshot> LoadAsync(
        AgentHome home,
        IReadOnlyDictionary<string, object?>? arguments = null,
        IReadOnlyDictionary<string, object?>? defaults = null,
        IReadOnlyDictionary<string, string?>? processEnvironment = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(home);

        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (processEnvironment is null)
        {
            foreach (DictionaryEntry entry in System.Environment.GetEnvironmentVariables())
            {
                if (entry.Key is string key && entry.Value is string value)
                {
                    environment[key] = value;
                }
            }
        }
        else
        {
            foreach (var pair in processEnvironment)
            {
                if (pair.Value is not null)
                {
                    environment[pair.Key] = pair.Value;
                }
            }
        }

        foreach (var pair in await DotEnvFile.LoadAsync(home.EnvPath, cancellationToken))
        {
            if (pair.Value.StartsWith("op://", StringComparison.Ordinal)
                && environment.TryGetValue(pair.Key, out var resolvedValue)
                && !string.IsNullOrWhiteSpace(resolvedValue)
                && !resolvedValue.StartsWith("op://", StringComparison.Ordinal))
            {
                continue;
            }

            environment[pair.Key] = pair.Value;
        }

        var rawConfig = await YamlConfigFile.LoadAsync(home.ConfigYamlPath, cancellationToken);
        var expandedConfig = ConfigTree.ExpandEnvironmentReferences(rawConfig, environment);

        return new AgentConfigSnapshot(
            arguments is null
                ? new Dictionary<string, object?>(StringComparer.Ordinal)
                : new Dictionary<string, object?>(arguments, StringComparer.Ordinal),
            expandedConfig,
            environment,
            defaults is null
                ? new Dictionary<string, object?>(StringComparer.Ordinal)
                : new Dictionary<string, object?>(defaults, StringComparer.Ordinal));
    }

    public object? Resolve(string dottedKey, string? environmentVariable = null)
        => ResolveWithSource(dottedKey, environmentVariable).Value;

    public AgentResolvedConfigValue ResolveWithSource(string dottedKey, string? environmentVariable = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dottedKey);

        if (ConfigTree.TryGetValue(Arguments, dottedKey, out var argumentValue))
        {
            return new AgentResolvedConfigValue(argumentValue, AgentConfigValueSource.Managed);
        }

        if (ConfigTree.TryGetValue(Config, dottedKey, out var configValue))
        {
            return new AgentResolvedConfigValue(configValue, AgentConfigValueSource.User);
        }

        var envKey = string.IsNullOrWhiteSpace(environmentVariable)
            ? dottedKey.Replace('.', '_').ToUpperInvariant()
            : environmentVariable;
        if (Environment.TryGetValue(envKey, out var environmentValue))
        {
            return new AgentResolvedConfigValue(environmentValue, AgentConfigValueSource.Environment);
        }

        return new AgentResolvedConfigValue(
            ConfigTree.TryGetValue(Defaults, dottedKey, out var defaultValue) ? defaultValue : null,
            AgentConfigValueSource.Default);
    }

    public T? Resolve<T>(string dottedKey, string? environmentVariable = null)
    {
        var value = Resolve(dottedKey, environmentVariable);
        if (value is null)
        {
            return default;
        }

        if (value is T typed)
        {
            return typed;
        }

        return (T?)Convert.ChangeType(value, typeof(T), CultureInfo.InvariantCulture);
    }
}

public sealed class AgentConfigStore
{
    public AgentConfigStore(AgentHome home)
    {
        Home = home ?? throw new ArgumentNullException(nameof(home));
    }

    public AgentHome Home { get; }

    public async Task<IReadOnlyDictionary<string, object?>> ReadConfigAsync(
        CancellationToken cancellationToken = default)
    {
        Home.EnsureDirectoryStructure();
        return await YamlConfigFile.LoadAsync(Home.ConfigYamlPath, cancellationToken);
    }

    public async Task ReplaceConfigAsync(
        IReadOnlyDictionary<string, object?> config,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        Home.EnsureDirectoryStructure();
        var normalized = ConfigTree.Normalize(config) as Dictionary<string, object?>
            ?? new Dictionary<string, object?>(StringComparer.Ordinal);
        await YamlConfigFile.SaveAsync(Home.ConfigYamlPath, normalized, cancellationToken);
    }

    public Task ResetConfigAsync(CancellationToken cancellationToken = default) =>
        ReplaceConfigAsync(new Dictionary<string, object?>(StringComparer.Ordinal), cancellationToken);

    public async Task<IReadOnlyDictionary<string, string>> ReadEnvironmentAsync(
        CancellationToken cancellationToken = default)
    {
        Home.EnsureDirectoryStructure();
        return await DotEnvFile.LoadAsync(Home.EnvPath, cancellationToken);
    }

    public Task RemoveEnvironmentAsync(
        string key,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        Home.EnsureDirectoryStructure();
        return DotEnvFile.RemoveAsync(Home.EnvPath, key.Trim().ToUpperInvariant(), cancellationToken);
    }

    public Task SetApprovalYoloAsync(
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        Home.EnsureDirectoryStructure();
        return DotEnvFile.SetApprovalYoloAsync(Home.EnvPath, enabled, cancellationToken);
    }

    public async Task RemoveConfigValueAsync(
        string key,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        Home.EnsureDirectoryStructure();
        var config = await YamlConfigFile.LoadAsync(Home.ConfigYamlPath, cancellationToken);
        if (!ConfigTree.RemoveValue(config, key))
        {
            return;
        }

        await YamlConfigFile.SaveAsync(Home.ConfigYamlPath, config, cancellationToken);
    }

    public async Task<ConfigWriteTarget> SetAsync(
        string key,
        object? value,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        Home.EnsureDirectoryStructure();

        if (SecretKeyRouter.IsSecretEnvironmentKey(key))
        {
            var stringValue = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
            await DotEnvFile.SetAsync(
                Home.EnvPath,
                key.ToUpperInvariant(),
                stringValue,
                cancellationToken);
            return ConfigWriteTarget.DotEnv;
        }

        var config = await YamlConfigFile.LoadAsync(Home.ConfigYamlPath, cancellationToken);
        ConfigTree.SetValue(config, key, value);
        await YamlConfigFile.SaveAsync(Home.ConfigYamlPath, config, cancellationToken);
        return ConfigWriteTarget.ConfigYaml;
    }
}

public static class SecretKeyRouter
{
    private static readonly HashSet<string> ExplicitEnvironmentKeys = new(
        new[]
        {
            "OPENROUTER_API_KEY", "OPENAI_API_KEY", "ANTHROPIC_API_KEY",
            "VOICE_TOOLS_OPENAI_KEY", "EXA_API_KEY", "PARALLEL_API_KEY",
            "FIRECRAWL_API_KEY", "FIRECRAWL_API_URL", "FIRECRAWL_GATEWAY_URL",
            "TOOL_GATEWAY_DOMAIN", "TOOL_GATEWAY_SCHEME", "TOOL_GATEWAY_USER_TOKEN",
            "TAVILY_API_KEY", "BROWSERBASE_API_KEY", "BROWSERBASE_PROJECT_ID",
            "BROWSER_USE_API_KEY", "FAL_KEY", "TELEGRAM_BOT_TOKEN",
            "DISCORD_BOT_TOKEN", "TERMINAL_SSH_HOST", "TERMINAL_SSH_USER",
            "QQ_APP_ID", "QQ_CLIENT_SECRET",
            "TERMINAL_SSH_KEY", "SUDO_PASSWORD", "SLACK_BOT_TOKEN",
            "SLACK_APP_TOKEN", "GITHUB_TOKEN", "HONCHO_API_KEY",
        },
        StringComparer.OrdinalIgnoreCase);

    public static bool IsSecretEnvironmentKey(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var upper = key.ToUpperInvariant();
        return ExplicitEnvironmentKeys.Contains(upper)
            || upper.EndsWith("_API_KEY", StringComparison.Ordinal)
            || upper.EndsWith("_TOKEN", StringComparison.Ordinal)
            || upper.StartsWith("TERMINAL_SSH", StringComparison.Ordinal);
    }
}

public static class DotEnvFile
{
    private static readonly Regex EnvironmentNamePattern = new(
        "^[A-Za-z_][A-Za-z0-9_]*$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly HashSet<string> WriterDenyList = new(
        new[]
        {
            "LD_PRELOAD", "LD_LIBRARY_PATH", "LD_AUDIT", "LD_DEBUG",
            "DYLD_INSERT_LIBRARIES", "DYLD_LIBRARY_PATH", "DYLD_FRAMEWORK_PATH",
            "DYLD_FALLBACK_LIBRARY_PATH", "DYLD_FALLBACK_FRAMEWORK_PATH",
            "PYTHONPATH", "PYTHONHOME", "PYTHONSTARTUP", "PYTHONUSERBASE",
            "PYTHONEXECUTABLE", "PYTHONNOUSERSITE",
            "NODE_OPTIONS", "NODE_PATH",
            "DOTNET_STARTUP_HOOKS", "DOTNET_ADDITIONAL_DEPS", "DOTNET_SHARED_STORE",
            "COR_ENABLE_PROFILING", "COR_PROFILER", "COR_PROFILER_PATH",
            "CORECLR_ENABLE_PROFILING", "CORECLR_PROFILER", "CORECLR_PROFILER_PATH",
            "PATH", "PATHEXT", "COMSPEC", "PSMODULEPATH", "SHELL", "BROWSER", "EDITOR",
            "VISUAL", "PAGER", "GIT_SSH_COMMAND", "GIT_EXEC_PATH", "GIT_SHELL",
            "HERMES_HOME", "HERMES_PROFILE", "HERMES_CONFIG", "HERMES_ENV",
            "HERMES_CONFIG_PATH", "HERMES_ENV_PATH",
            "HERMES_YOLO_MODE", "HERMES_ACCEPT_HOOKS", "HERMES_REDACT_SECRETS",
            "HERMES_INTERACTIVE", "HERMES_EXEC_ASK", "HERMES_GATEWAY_SESSION",
            "HERMES_CRON_SESSION", "HERMES_SINGLE_QUERY_SESSION",
            "HERMES_SESSION_KEY", "HERMES_SESSION_PLATFORM",
            "HERMES_KANBAN_TASK", "HERMES_KANBAN_BOARD",
            "LLATIA_AGENT_WRITE_SAFE_ROOT", "LLATIA_UI_AUTOMATION",
            "LLATIA_RECOVERY_FAULT_POINT", "LLATIA_SELFHOST_RECOVERY",
            "LLATIA_SELFHOST_RECOVERY_FILE", "LLATIA_SELFHOST_INSTANCE",
            "LLATIA_EXECUTION_PROFILE", "LLATIA_SANDBOX_LEASE",
            "LLATIA_CODE_KERNEL_RESPONSE_DIR",
            AgentHome.HomeEnvironmentVariable, AgentHome.ProfileEnvironmentVariable,
        },
        StringComparer.OrdinalIgnoreCase);

    public static async Task<IReadOnlyDictionary<string, string>> LoadAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path))
        {
            return values;
        }

        var text = await File.ReadAllTextAsync(path, Encoding.UTF8, cancellationToken);
        if (text.Length > 0 && text[0] == '\uFEFF')
        {
            text = text[1..];
        }

        foreach (var rawLine in text.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (line.StartsWith("export ", StringComparison.Ordinal))
            {
                line = line[7..];
            }

            var separator = line.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            var key = line[..separator].Trim();
            if (!EnvironmentNamePattern.IsMatch(key))
            {
                continue;
            }

            values[key] = ParseValue(line[(separator + 1)..]);
        }

        return values;
    }

    public static async Task SetAsync(
        string path,
        string key,
        string value,
        CancellationToken cancellationToken = default)
    {
        ValidateNameForWrite(key);
        await SetCoreAsync(path, key, value, cancellationToken).ConfigureAwait(false);
    }

    public static void ValidateNameForWrite(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (!EnvironmentNamePattern.IsMatch(key))
        {
            throw new ArgumentException($"Invalid environment variable name: {key}", nameof(key));
        }

        if (WriterDenyList.Contains(key))
        {
            throw new ArgumentException($"Environment variable {key} is on the writer denylist.", nameof(key));
        }
    }

    internal static Task SetApprovalYoloAsync(
        string path,
        bool enabled,
        CancellationToken cancellationToken = default)
        => SetCoreAsync(
            path,
            "HERMES_YOLO_MODE",
            enabled ? "true" : "false",
            cancellationToken);

    private static async Task SetCoreAsync(
        string path,
        string key,
        string value,
        CancellationToken cancellationToken)
    {
        value = value.Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal);
        value = new string(value.Where(character => character <= 0x7F).ToArray());

        var lines = File.Exists(path)
            ? (await File.ReadAllTextAsync(path, Encoding.UTF8, cancellationToken))
                .Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None)
                .ToList()
            : new List<string>();

        if (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        var replacement = $"{key}={QuoteValue(value)}";
        var found = false;
        for (var index = 0; index < lines.Count; index++)
        {
            if (!DefinesKey(lines[index], key))
            {
                continue;
            }

            lines[index] = replacement;
            found = true;
            break;
        }

        if (!found)
        {
            lines.Add(replacement);
        }

        await AtomicFile.WriteTextAsync(
            path,
            string.Join(Environment.NewLine, lines) + Environment.NewLine,
            cancellationToken);
    }

    public static async Task RemoveAsync(
        string path,
        string key,
        CancellationToken cancellationToken = default)
    {
        if (!EnvironmentNamePattern.IsMatch(key))
        {
            throw new ArgumentException($"Invalid environment variable name: {key}", nameof(key));
        }

        if (!File.Exists(path))
        {
            return;
        }

        var lines = (await File.ReadAllTextAsync(path, Encoding.UTF8, cancellationToken))
            .Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None)
            .Where(line => !DefinesKey(line, key))
            .ToList();
        while (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        await AtomicFile.WriteTextAsync(
            path,
            lines.Count == 0 ? string.Empty : string.Join(Environment.NewLine, lines) + Environment.NewLine,
            cancellationToken);
    }

    private static bool DefinesKey(string line, string key)
        => DefinesKey(line, key, OperatingSystem.IsWindows());

    internal static bool DefinesKey(string line, string key, bool isWindows)
    {
        var candidate = line.Trim();
        if (candidate.StartsWith("export ", StringComparison.Ordinal))
        {
            candidate = candidate[7..];
        }

        var separator = candidate.IndexOf('=');
        if (separator <= 0)
        {
            return false;
        }

        var assignedKey = candidate[..separator].Trim();
        return string.Equals(
            assignedKey,
            key,
            isWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static string ParseValue(string rawValue)
    {
        var value = rawValue.Trim();
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            var parsed = new StringBuilder(value.Length - 2);
            for (var index = 1; index < value.Length - 1; index++)
            {
                var character = value[index];
                if (character == '\\' && index + 1 < value.Length - 1
                    && value[index + 1] is '"' or '\\')
                {
                    parsed.Append(value[++index]);
                }
                else
                {
                    parsed.Append(character);
                }
            }

            return parsed.ToString();
        }

        if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
        {
            return value[1..^1];
        }

        return value;
    }

    private static string QuoteValue(string value)
    {
        if (value.Length == 0)
        {
            return value;
        }

        var requiresQuotes = value.Contains('#')
            || value.Contains('"')
            || value.Contains('\'')
            || value != value.Trim();
        if (!requiresQuotes)
        {
            return value;
        }

        return $"\"{value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}\"";
    }
}

internal static class YamlConfigFile
{
    public static async Task<Dictionary<string, object?>> LoadAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(path))
        {
            return new Dictionary<string, object?>(StringComparer.Ordinal);
        }

        var text = await File.ReadAllTextAsync(path, Encoding.UTF8, cancellationToken);
        if (string.IsNullOrWhiteSpace(text))
        {
            return new Dictionary<string, object?>(StringComparer.Ordinal);
        }

        var deserializer = new DeserializerBuilder()
            .WithAttemptingUnquotedStringTypeDeserialization()
            .Build();
        var raw = deserializer.Deserialize<object?>(text);
        if (raw is null)
        {
            return new Dictionary<string, object?>(StringComparer.Ordinal);
        }

        if (ConfigTree.Normalize(raw) is Dictionary<string, object?> mapping)
        {
            return mapping;
        }

        throw new InvalidDataException(
            "The config.yaml root must be a mapping; the existing file was not modified.");
    }

    public static Task SaveAsync(
        string path,
        IReadOnlyDictionary<string, object?> config,
        CancellationToken cancellationToken = default)
    {
        var serializer = new SerializerBuilder().WithQuotingNecessaryStrings().Build();
        var yaml = serializer.Serialize(config);
        return AtomicFile.WriteTextAsync(path, yaml, cancellationToken);
    }
}

internal static class ConfigTree
{
    private static readonly Regex EnvironmentReferencePattern = new(
        "\\$\\{([^}]+)\\}",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static object? Normalize(object? value)
    {
        if (value is IDictionary mapping)
        {
            var normalized = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (DictionaryEntry entry in mapping)
            {
                var key = Convert.ToString(entry.Key, CultureInfo.InvariantCulture);
                if (key is not null)
                {
                    normalized[key] = Normalize(entry.Value);
                }
            }

            return normalized;
        }

        if (value is IList list)
        {
            return list.Cast<object?>().Select(Normalize).ToList();
        }

        return value;
    }

    public static Dictionary<string, object?> ExpandEnvironmentReferences(
        IReadOnlyDictionary<string, object?> config,
        IReadOnlyDictionary<string, string> environment)
    {
        return (Dictionary<string, object?>)ExpandValue(config, environment)!;
    }

    public static bool TryGetValue(
        IReadOnlyDictionary<string, object?> root,
        string dottedKey,
        out object? value)
    {
        if (root.TryGetValue(dottedKey, out value))
        {
            return true;
        }

        object? current = root;
        foreach (var segment in dottedKey.Split('.'))
        {
            if (current is IReadOnlyDictionary<string, object?> readOnlyMap
                && readOnlyMap.TryGetValue(segment, out current))
            {
                continue;
            }

            if (current is IDictionary<string, object?> map
                && map.TryGetValue(segment, out current))
            {
                continue;
            }

            if (current is IList<object?> list
                && int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                && index >= 0
                && index < list.Count)
            {
                current = list[index];
                continue;
            }

            value = null;
            return false;
        }

        value = current;
        return true;
    }

    public static void SetValue(Dictionary<string, object?> root, string dottedKey, object? value)
    {
        var segments = dottedKey.Split('.');
        object current = root;
        for (var offset = 0; offset < segments.Length - 1; offset++)
        {
            var segment = segments[offset];
            if (current is Dictionary<string, object?> map)
            {
                if (!map.TryGetValue(segment, out var child)
                    || child is not (Dictionary<string, object?> or List<object?>))
                {
                    child = new Dictionary<string, object?>(StringComparer.Ordinal);
                    map[segment] = child;
                }

                current = child;
                continue;
            }

            if (current is List<object?> list
                && int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                && index >= 0
                && index < list.Count
                && list[index] is not null)
            {
                current = list[index]!;
                continue;
            }

            throw new InvalidOperationException($"Cannot navigate config key '{dottedKey}' at '{segment}'.");
        }

        var leaf = segments[^1];
        if (current is Dictionary<string, object?> leafMap)
        {
            leafMap[leaf] = value;
            return;
        }

        if (current is List<object?> leafList
            && int.TryParse(leaf, NumberStyles.None, CultureInfo.InvariantCulture, out var leafIndex)
            && leafIndex >= 0
            && leafIndex < leafList.Count)
        {
            leafList[leafIndex] = value;
            return;
        }

        throw new InvalidOperationException($"Cannot set config key '{dottedKey}'.");
    }

    public static bool RemoveValue(Dictionary<string, object?> root, string dottedKey)
    {
        var segments = dottedKey.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return false;
        }

        var parents = new Stack<(Dictionary<string, object?> Map, string Segment)>();
        var current = root;
        for (var index = 0; index < segments.Length - 1; index++)
        {
            var segment = segments[index];
            if (!current.TryGetValue(segment, out var child)
                || child is not Dictionary<string, object?> childMap)
            {
                return false;
            }

            parents.Push((current, segment));
            current = childMap;
        }

        if (!current.Remove(segments[^1]))
        {
            return false;
        }

        while (current.Count == 0 && parents.TryPop(out var parent))
        {
            parent.Map.Remove(parent.Segment);
            current = parent.Map;
        }

        return true;
    }

    private static object? ExpandValue(
        object? value,
        IReadOnlyDictionary<string, string> environment)
    {
        return value switch
        {
            string text => EnvironmentReferencePattern.Replace(
                text,
                match => ExpandEnvironmentReference(match, environment)),
            IReadOnlyDictionary<string, object?> map => map.ToDictionary(
                pair => pair.Key,
                pair => ExpandValue(pair.Value, environment),
                StringComparer.Ordinal),
            IEnumerable<object?> list => list.Select(item => ExpandValue(item, environment)).ToList(),
            _ => value,
        };
    }

    private static string ExpandEnvironmentReference(
        Match match,
        IReadOnlyDictionary<string, string> environment)
    {
        var reference = match.Groups[1].Value;
        var variableName = reference.StartsWith("env:", StringComparison.OrdinalIgnoreCase)
            ? reference["env:".Length..]
            : reference;

        return !string.IsNullOrWhiteSpace(variableName)
               && environment.TryGetValue(variableName, out var replacement)
            ? replacement
            : match.Value;
    }
}

internal static class AtomicFile
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static string ReadUtf8Text(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }))
        {
            bytes = bytes[3..];
        }

        if ((bytes.Length >= 2 &&
             ((bytes[0] == 0xFF && bytes[1] == 0xFE) ||
              (bytes[0] == 0xFE && bytes[1] == 0xFF))) ||
            (bytes.Length >= 4 &&
             ((bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00) ||
              (bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF))))
        {
            throw new DecoderFallbackException("Only UTF-8 text is supported.");
        }

        return StrictUtf8.GetString(bytes);
    }

    public static async Task WriteTextAsync(
        string path,
        string content,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(path)
            ?? throw new ArgumentException("The path must have a parent directory.", nameof(path));
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(path)}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}");

        try
        {
            await using (var stream = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            await using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true))
            {
                await writer.WriteAsync(content.AsMemory(), cancellationToken);
                await writer.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }
}
