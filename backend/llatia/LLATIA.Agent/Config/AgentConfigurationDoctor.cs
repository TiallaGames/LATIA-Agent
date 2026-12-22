
using System.Collections;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LLATIA.Agent.Context;
using LLATIA.Agent.Mcp;
using LLATIA.Agent.Providers;
using LLATIA.Agent.Web;
using LLATIA.Trust;
using YamlDotNet.Serialization;

namespace LLATIA.Agent.Config;

public sealed partial class AgentConfigurationDoctor
{
    private const long MaximumFileBytes = 1024 * 1024;
    private const int MaximumYamlDepth = 64;

    private static readonly string[] SensitiveFileNames = ["config.yaml", ".env", "auth.json"];
    private static readonly HashSet<string> AllowedBrowserChannels = new(
        ["chrome", "google-chrome", "edge", "msedge", "microsoft-edge"],
        StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> KnownRootKeys = new(StringComparer.Ordinal)
    {
        "model",
        "providers",
        "fallback_model",
        "fallback_providers",
        "credential_pool_strategies",
        "toolsets",
        "max_concurrent_sessions",
        "max_live_sessions",
        "agent",
        "terminal",
        "web",
        "browser",
        "checkpoints",
        "context_file_max_chars",
        "file_read_max_chars",
        "mcp_discovery_timeout",
        "mcp",
        "tool_output",
        "tool_loop_guardrails",
        "compression",
        "kanban",
        "prompt_caching",
        "openrouter",
        "bedrock",
        "auxiliary",
        "display",
        "dashboard",
        "privacy",
        "tts",
        "stt",
        "voice",
        "human_delay",
        "context",
        "memory",
        "delegation",
        "prefill_messages_file",
        "goals",
        "moa",
        "skills",
        "curator",
        "honcho",
        "timezone",
        "slack",
        "discord",
        "homeassistant",
        "whatsapp",
        "telegram",
        "mattermost",
        "matrix",
        "approvals",
        "command_allowlist",
        "quick_commands",
        "platform_hints",
        "hooks",
        "hooks_auto_accept",
        "personalities",
        "security",
        "cron",
        "code_execution",
        "tools",
        "logging",
        "model_catalog",
        "network",
        "gateway",
        "streaming",
        "sessions",
        "onboarding",
        "updates",
        "lsp",
        "x_search",
        "secrets",
        "paste_collapse_threshold",
        "paste_collapse_threshold_fallback",
        "paste_collapse_char_threshold",
        "computer_use",
        "desktop",
        "vertex",
        "custom_providers",
        "mcp_servers",
        "model_context_length",
        "_config_version",
    };
    private static readonly (string Legacy, string Replacement)[] DeprecatedConfigKeys =
    [
        ("display.tool_progress_overrides", "display.platforms"),
        ("delegation.max_async_children", "delegation.max_concurrent_children"),
        ("compression.summary_model", "auxiliary.compression.model"),
        ("compression.summary_provider", "auxiliary.compression.provider"),
        ("compression.summary_base_url", "auxiliary.compression.base_url"),
    ];
    private static readonly (string Legacy, string Replacement)[] DeprecatedEnvironmentNames =
    [
        ("HERMES_TOOL_PROGRESS", "display.tool_progress in config.yaml"),
        ("HERMES_TOOL_PROGRESS_MODE", "display.tool_progress in config.yaml"),
        ("TERMINAL_CWD", "terminal.cwd in config.yaml"),
        ("MESSAGING_CWD", "terminal.cwd in config.yaml"),
        ("QQ_HOME_CHANNEL", "QQBOT_HOME_CHANNEL"),
        ("QQ_HOME_CHANNEL_NAME", "QQBOT_HOME_CHANNEL_NAME"),
    ];

    private readonly AgentHome _home;
    private readonly IReadOnlyDictionary<string, string?>? _processEnvironment;
    private readonly ConfigurationDoctor _doctor;

    public AgentConfigurationDoctor(
        AgentHome home,
        IReadOnlyDictionary<string, string?>? processEnvironment = null,
        TimeProvider? timeProvider = null)
    {
        _home = home ?? throw new ArgumentNullException(nameof(home));
        _processEnvironment = processEnvironment;
        _doctor = new ConfigurationDoctor(
        [
            Check("storage", InspectStorageAsync),
            Check("environment", InspectEnvironmentAsync),
            Check("config", InspectConfigAsync),
            Check("authentication", InspectAuthenticationAsync),
            Check("provider", InspectProviderAsync),
            Check("mcp", InspectMcpAsync),
        ], timeProvider);
    }

    public ConfigurationDoctorReport? LatestReport => _doctor.LatestReport;

    public Task<ConfigurationDoctorReport> InspectAsync(
        CancellationToken cancellationToken = default) => _doctor.InspectAsync(cancellationToken);

    private static IConfigurationDoctorCheck Check(
        string name,
        Func<CancellationToken, Task<IReadOnlyList<ConfigurationDoctorFinding>>> inspect) =>
        new DelegateConfigurationDoctorCheck(
            name,
            token => new ValueTask<IReadOnlyList<ConfigurationDoctorFinding>>(inspect(token)));

    private Task<IReadOnlyList<ConfigurationDoctorFinding>> InspectStorageAsync(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var findings = new List<ConfigurationDoctorFinding>();
        if (!Directory.Exists(_home.Directory))
        {
            return Task.FromResult<IReadOnlyList<ConfigurationDoctorFinding>>(findings);
        }

        try
        {
            if ((File.GetAttributes(_home.Directory) & FileAttributes.ReparsePoint) != 0)
            {
                findings.Add(Finding(
                    "home.reparse_point",
                    "agent_home",
                    ConfigurationFindingSeverity.Critical,
                    "The active AgentHome is a reparse point, so configuration inspection failed closed.",
                    "agent_home",
                    "Select a physical, user-owned AgentHome directory.",
                    canContinue: false));
            }
        }
        catch (Exception exception) when (IsFileInspectionException(exception))
        {
            findings.Add(FileReadFailure("home.read_failed", "agent_home"));
        }

        foreach (var fileName in SensitiveFileNames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Combine(_home.Directory, fileName);
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    findings.Add(Finding(
                        "storage.reparse_point",
                        "storage",
                        ConfigurationFindingSeverity.Critical,
                        "A sensitive configuration file is a reparse point and will not be trusted.",
                        fileName,
                        "Replace it with a regular file owned by the current user.",
                        canContinue: false));
                }

                if (!OperatingSystem.IsWindows() && HasBroadUnixPermissions(path))
                {
                    findings.Add(Finding(
                        "storage.permissions",
                        "storage",
                        ConfigurationFindingSeverity.Warning,
                        "A sensitive configuration file is readable or writable by other users.",
                        fileName,
                        "Restrict the file to owner read/write permissions."));
                }
            }
            catch (Exception exception) when (IsFileInspectionException(exception))
            {
                findings.Add(FileReadFailure("storage.read_failed", fileName));
            }
        }

        return Task.FromResult<IReadOnlyList<ConfigurationDoctorFinding>>(findings);
    }

    private async Task<IReadOnlyList<ConfigurationDoctorFinding>> InspectEnvironmentAsync(
        CancellationToken cancellationToken)
    {
        var findings = new List<ConfigurationDoctorFinding>();
        var result = await ReadEnvironmentFileAsync(cancellationToken).ConfigureAwait(false);
        if (result.TooLarge)
        {
            findings.Add(Finding(
                "env.too_large", "environment", ConfigurationFindingSeverity.Critical,
                "The environment file exceeds the safe inspection limit.", ".env",
                "Reduce the file below 1 MiB before loading it.", canContinue: false));
            return findings;
        }

        if (result.ReadFailed)
        {
            findings.Add(FileReadFailure("env.read_failed", ".env"));
            return findings;
        }

        if (result.InvalidLineCount > 0)
        {
            findings.Add(Finding(
                "env.invalid_line", "environment", ConfigurationFindingSeverity.Error,
                $"The environment file contains {result.InvalidLineCount} invalid assignment(s).",
                ".env", "Use NAME=value assignments with valid environment names."));
        }

        if (result.DuplicateCount > 0)
        {
            findings.Add(Finding(
                "env.duplicate_key", "environment", ConfigurationFindingSeverity.Warning,
                $"The environment file defines {result.DuplicateCount} duplicate name(s); the last value wins.",
                ".env", "Keep one assignment for each environment name."));
        }

        if (result.ReferenceCount > 0)
        {
            findings.Add(Finding(
                "env.unresolved_reference", "environment", ConfigurationFindingSeverity.Warning,
                $"The environment file contains {result.ReferenceCount} unresolved external-secret reference(s).",
                ".env", "Resolve external-secret references before starting the Agent."));
        }

        if (result.IgnoredOverrideCount > 0)
        {
            findings.Add(Finding(
                "env.ignored_home_override", "environment", ConfigurationFindingSeverity.Warning,
                "The environment file attempts to change AgentHome or profile after scope selection.",
                ".env", "Set AgentHome and profile in the process environment instead."));
        }

        foreach (var (legacy, replacement) in DeprecatedEnvironmentNames)
        {
            if (!result.NonEmptyNames.Contains(legacy))
            {
                continue;
            }

            findings.Add(Finding(
                "env.deprecated_name", "environment", ConfigurationFindingSeverity.Warning,
                $"The environment file uses deprecated name {legacy}.", legacy,
                $"Replace it with {replacement}; Config Doctor does not edit the file."));
        }

        return findings;
    }

    private async Task<IReadOnlyList<ConfigurationDoctorFinding>> InspectConfigAsync(
        CancellationToken cancellationToken)
    {
        var findings = new List<ConfigurationDoctorFinding>();
        var config = await ReadConfigAsync(cancellationToken).ConfigureAwait(false);
        if (config.Status == ConfigReadStatus.MissingOrEmpty)
        {
            return findings;
        }

        if (config.Status == ConfigReadStatus.TooLarge)
        {
            findings.Add(Finding(
                "config.too_large", "config", ConfigurationFindingSeverity.Critical,
                "The YAML configuration exceeds the safe inspection limit.", "config.yaml",
                "Reduce the file below 1 MiB before loading it.", canContinue: false));
            return findings;
        }

        if (config.Status == ConfigReadStatus.ReadFailed)
        {
            findings.Add(FileReadFailure("config.read_failed", "config.yaml"));
            return findings;
        }

        if (config.Status == ConfigReadStatus.InvalidYaml)
        {
            findings.Add(Finding(
                "config.invalid_yaml", "config", ConfigurationFindingSeverity.Critical,
                "The YAML configuration is malformed or contains duplicate mapping keys.",
                "config.yaml", "Correct the YAML structure and keep mapping keys unique.",
                canContinue: false));
            return findings;
        }

        if (config.Status == ConfigReadStatus.InvalidRoot)
        {
            findings.Add(Finding(
                "config.root_type", "config", ConfigurationFindingSeverity.Critical,
                "The YAML configuration root must be a mapping.", "config.yaml",
                "Use key/value mappings at the document root.", canContinue: false));
            return findings;
        }

        var values = config.Values!;
        if (Depth(values) > MaximumYamlDepth)
        {
            findings.Add(Finding(
                "config.depth", "config", ConfigurationFindingSeverity.Critical,
                "The YAML configuration is nested beyond the safe inspection depth.",
                "config.yaml", "Flatten the configuration below 64 levels.",
                canContinue: false));
            return findings;
        }

        foreach (var key in values.Keys.Order(StringComparer.Ordinal))
        {
            if (!key.StartsWith('_') && !KnownRootKeys.Contains(key))
            {
                findings.Add(Finding(
                    "config.unknown_root", "config", ConfigurationFindingSeverity.Warning,
                    $"Unknown top-level config key {key} is not mapped by the schema and will be preserved unchanged.", key,
                    "Check for a typo. Settings round-trips do not delete unsupported config roots."));
            }
        }

        foreach (var (legacy, replacement) in DeprecatedConfigKeys)
        {
            if (ConfigTree.TryGetValue(values, legacy, out _))
            {
                findings.Add(Finding(
                    "config.deprecated_key", "config", ConfigurationFindingSeverity.Warning,
                    $"Configuration key {legacy} is deprecated.", legacy,
                    $"Replace it with {replacement}; Config Doctor does not edit the file."));
            }
        }

        var environmentNames = await GetDefinedEnvironmentNamesAsync(cancellationToken).ConfigureAwait(false);
        var unresolved = 0;
        var inlineSecrets = 0;
        CountRiskyValues(values, environmentNames, ref unresolved, ref inlineSecrets);
        if (unresolved > 0)
        {
            findings.Add(Finding(
                "config.unresolved_environment", "config", ConfigurationFindingSeverity.Warning,
                $"The YAML configuration contains {unresolved} unresolved environment reference(s).",
                "config.yaml", "Define the referenced names before starting the Agent."));
        }

        if (inlineSecrets > 0)
        {
            findings.Add(Finding(
                "config.inline_secret", "config", ConfigurationFindingSeverity.Critical,
                $"The YAML configuration contains {inlineSecrets} inline credential value(s).",
                "config.yaml", "Move credentials to .env or auth.json and reference them by name.",
                canContinue: false));
        }

        ValidateKnownValues(values, findings);
        return findings;
    }

    private async Task<IReadOnlyList<ConfigurationDoctorFinding>> InspectAuthenticationAsync(
        CancellationToken cancellationToken)
    {
        var findings = new List<ConfigurationDoctorFinding>();
        var auth = await ReadAuthAsync(cancellationToken).ConfigureAwait(false);
        switch (auth.Status)
        {
            case AuthReadStatus.Missing:
                return findings;
            case AuthReadStatus.TooLarge:
                findings.Add(Finding(
                    "auth.too_large", "authentication", ConfigurationFindingSeverity.Critical,
                    "The authentication store exceeds the safe inspection limit.", "auth.json",
                    "Reduce or recreate the store below 1 MiB.", canContinue: false));
                return findings;
            case AuthReadStatus.ReadFailed:
                findings.Add(FileReadFailure("auth.read_failed", "auth.json"));
                return findings;
            case AuthReadStatus.InvalidJson:
                findings.Add(Finding(
                    "auth.invalid_json", "authentication", ConfigurationFindingSeverity.Critical,
                    "The authentication store is not valid JSON; it was left unchanged.", "auth.json",
                    "Repair or replace the store after preserving a private backup.",
                    canContinue: false));
                return findings;
            case AuthReadStatus.InvalidSchema:
                findings.Add(Finding(
                    "auth.invalid_schema", "authentication", ConfigurationFindingSeverity.Error,
                    "The authentication store does not contain a supported provider mapping.",
                    "auth.json", "Use schema version 1 with a providers mapping."));
                return findings;
        }

        if (auth.Version is not null && auth.Version != AuthJsonStore.StoreVersion)
        {
            findings.Add(Finding(
                "auth.version", "authentication", ConfigurationFindingSeverity.Warning,
                "The authentication store uses an unsupported schema version.", "auth.json",
                "Re-authenticate with the current application version."));
        }

        return findings;
    }

    private async Task<IReadOnlyList<ConfigurationDoctorFinding>> InspectProviderAsync(
        CancellationToken cancellationToken)
    {
        var findings = new List<ConfigurationDoctorFinding>();
        var config = await ReadConfigAsync(cancellationToken).ConfigureAwait(false);
        if (config.Status != ConfigReadStatus.Valid
            || !ConfigTree.TryGetValue(config.Values!, "model.provider", out var rawProvider))
        {
            return findings;
        }

        var provider = Convert.ToString(rawProvider, CultureInfo.InvariantCulture)?.Trim();
        if (string.IsNullOrWhiteSpace(provider))
        {
            findings.Add(Finding(
                "provider.invalid", "provider", ConfigurationFindingSeverity.Error,
                "The configured model provider is empty.", "model.provider",
                "Choose a supported provider or remove the setting to use automatic selection."));
            return findings;
        }

        ProviderDefinition? definition = null;
        var isLocal = LocalLlamaRoute.IsPreset(provider);
        var isNamedCustom = provider.StartsWith("custom:", StringComparison.OrdinalIgnoreCase);
        if (!isLocal && !ProviderCatalog.TryGet(provider, out definition!))
        {
            if (!isNamedCustom || !HasNamedCustomProvider(config.Values!, provider[7..]))
            {
                findings.Add(Finding(
                    "provider.invalid", "provider", ConfigurationFindingSeverity.Error,
                    "The configured model provider is not recognized.", "model.provider",
                    "Choose a built-in provider or define a matching custom provider."));
                return findings;
            }
        }

        var model = ReadString(config.Values!, "model.default")
                    ?? ReadString(config.Values!, "model.model");
        if (string.IsNullOrWhiteSpace(model)
            && !isLocal
            && string.IsNullOrWhiteSpace(definition?.DefaultModel))
        {
            findings.Add(Finding(
                "provider.model_missing", "provider", ConfigurationFindingSeverity.Warning,
                "The configured provider has no effective default model.", "model.default",
                "Set model.default to a model supported by the provider."));
        }

        if (!isLocal
            && definition is { AllowsAnonymous: false, ApiKeyEnvironmentVariables.Count: > 0 })
        {
            var environment = await GetUsableEnvironmentNamesAsync(cancellationToken).ConfigureAwait(false);
            var inline = ReadString(config.Values!, "model.api_key");
            if (!IsUsableSecret(inline)
                && !definition.ApiKeyEnvironmentVariables.Any(environment.Contains))
            {
                findings.Add(Finding(
                    "provider.credential_missing", "provider", ConfigurationFindingSeverity.Error,
                    "The configured remote provider has no usable credential.", "model.provider",
                    "Add the provider credential to .env or the authentication store."));
            }
        }

        var normalizedProvider = ProviderCatalog.Normalize(provider);
        if (!isLocal && normalizedProvider == "nous")
        {
            var auth = await ReadAuthAsync(cancellationToken).ConfigureAwait(false);
            if (auth.Status == AuthReadStatus.Missing
                || (auth.Status == AuthReadStatus.Valid
                    && !auth.ProviderNames.Contains(normalizedProvider)))
            {
                findings.Add(Finding(
                    "provider.credential_missing", "provider", ConfigurationFindingSeverity.Error,
                    "The configured authenticated provider has no usable login record.", "model.provider",
                    "Sign in again from the provider settings page."));
            }
        }

        return findings;
    }

    private async Task<IReadOnlyList<ConfigurationDoctorFinding>> InspectMcpAsync(
        CancellationToken cancellationToken)
    {
        if (!File.Exists(_home.ConfigYamlPath))
        {
            return Array.Empty<ConfigurationDoctorFinding>();
        }

        try
        {
            if (!IsSafeBoundedRegularFile(_home.ConfigYamlPath)
                || (File.Exists(_home.EnvPath) && !IsSafeBoundedRegularFile(_home.EnvPath)))
            {
                return Array.Empty<ConfigurationDoctorFinding>();
            }

            var loaded = await new McpConfigurationLoader(_home)
                .LoadWithDiagnosticsAsync(cancellationToken)
                .ConfigureAwait(false);
            return loaded.Errors.Count == 0
                ? Array.Empty<ConfigurationDoctorFinding>()
                :
                [
                    Finding(
                        "mcp.invalid_entry", "mcp", ConfigurationFindingSeverity.Error,
                        $"{loaded.Errors.Count} invalid MCP server definition(s) were skipped; valid servers remain available.",
                        "mcp_servers", "Review MCP transports, URLs, timeouts, and referenced files."),
                ];
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException
                or FormatException or InvalidOperationException or YamlDotNet.Core.YamlException)
        {
            return
            [
                Finding(
                    "mcp.invalid", "mcp", ConfigurationFindingSeverity.Error,
                    "One or more MCP server definitions failed native configuration validation.",
                    "mcp_servers", "Review MCP transports, URLs, timeouts, and referenced files."),
            ];
        }
    }

    private async Task<EnvironmentReadResult> ReadEnvironmentFileAsync(
        CancellationToken cancellationToken)
    {
        if (!File.Exists(_home.EnvPath))
        {
            return new EnvironmentReadResult();
        }

        try
        {
            var text = await ReadBoundedTextAsync(_home.EnvPath, cancellationToken).ConfigureAwait(false);
            if (text is null)
            {
                return new EnvironmentReadResult(TooLarge: true);
            }

            if (text.Length > 0 && text[0] == '\uFEFF')
            {
                text = text[1..];
            }

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var nonEmptyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var usableNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var referenceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var invalid = 0;
            var duplicates = 0;
            var references = 0;
            var ignoredOverrides = 0;
            foreach (var rawLine in text.Split(["\r\n", "\n", "\r"], StringSplitOptions.None))
            {
                cancellationToken.ThrowIfCancellationRequested();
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
                if (separator <= 0 || !EnvironmentNameRegex().IsMatch(line[..separator].Trim()))
                {
                    invalid++;
                    continue;
                }

                var key = line[..separator].Trim();
                var value = ParseEnvironmentValue(line[(separator + 1)..]);
                if (!names.Add(key))
                {
                    duplicates++;
                }

                if (string.IsNullOrWhiteSpace(value))
                {
                    nonEmptyNames.Remove(key);
                }
                else
                {
                    nonEmptyNames.Add(key);
                }

                if (value.StartsWith("op://", StringComparison.OrdinalIgnoreCase))
                {
                    references++;
                    usableNames.Remove(key);
                    referenceNames.Add(key);
                }
                else if (IsUsableSecret(value))
                {
                    referenceNames.Remove(key);
                    usableNames.Add(key);
                }
                else
                {
                    referenceNames.Remove(key);
                    usableNames.Remove(key);
                }

                if (key.Equals(AgentHome.HomeEnvironmentVariable, StringComparison.OrdinalIgnoreCase)
                    || key.Equals(AgentHome.ProfileEnvironmentVariable, StringComparison.OrdinalIgnoreCase))
                {
                    ignoredOverrides++;
                }
            }

            return new EnvironmentReadResult(
                names, nonEmptyNames, usableNames, referenceNames,
                invalid, duplicates, references, ignoredOverrides);
        }
        catch (Exception exception) when (IsFileInspectionException(exception))
        {
            return new EnvironmentReadResult(ReadFailed: true);
        }
    }

    private async Task<ConfigReadResult> ReadConfigAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_home.ConfigYamlPath))
        {
            return new ConfigReadResult(ConfigReadStatus.MissingOrEmpty);
        }

        try
        {
            var text = await ReadBoundedTextAsync(_home.ConfigYamlPath, cancellationToken).ConfigureAwait(false);
            if (text is null)
            {
                return new ConfigReadResult(ConfigReadStatus.TooLarge);
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                return new ConfigReadResult(ConfigReadStatus.MissingOrEmpty);
            }

            object? raw;
            try
            {
                raw = new DeserializerBuilder()
                    .WithMaximumRecursion(MaximumYamlDepth)
                    .WithDuplicateKeyChecking()
                    .Build()
                    .Deserialize<object?>(text);
            }
            catch (Exception exception) when (exception is YamlDotNet.Core.YamlException)
            {
                return new ConfigReadResult(ConfigReadStatus.InvalidYaml);
            }

            if (raw is null)
            {
                return new ConfigReadResult(ConfigReadStatus.MissingOrEmpty);
            }

            if (raw is not IDictionary)
            {
                return new ConfigReadResult(ConfigReadStatus.InvalidRoot);
            }

            return ConfigTree.Normalize(raw) is Dictionary<string, object?> normalized
                ? new ConfigReadResult(ConfigReadStatus.Valid, normalized)
                : new ConfigReadResult(ConfigReadStatus.InvalidRoot);
        }
        catch (Exception exception) when (IsFileInspectionException(exception))
        {
            return new ConfigReadResult(ConfigReadStatus.ReadFailed);
        }
    }

    private async Task<AuthReadResult> ReadAuthAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_home.AuthJsonPath))
        {
            return new AuthReadResult(AuthReadStatus.Missing);
        }

        try
        {
            var text = await ReadBoundedTextAsync(_home.AuthJsonPath, cancellationToken).ConfigureAwait(false);
            if (text is null)
            {
                return new AuthReadResult(AuthReadStatus.TooLarge);
            }

            JsonObject? root;
            try
            {
                root = JsonNode.Parse(
                    text,
                    documentOptions: new JsonDocumentOptions
                    {
                        MaxDepth = MaximumYamlDepth,
                        CommentHandling = JsonCommentHandling.Disallow,
                        AllowTrailingCommas = false,
                    }) as JsonObject;
            }
            catch (JsonException)
            {
                return new AuthReadResult(AuthReadStatus.InvalidJson);
            }

            if (root is null)
            {
                return new AuthReadResult(AuthReadStatus.InvalidSchema);
            }

            LLATIA.Agent.Credentials.OpenRouterKeyVault.Unseal(root);
            var providerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (root["providers"] is JsonObject providers)
            {
                foreach (var pair in providers)
                {
                    if (pair.Value is JsonObject state && HasUsableStoredCredential(state))
                    {
                        providerNames.Add(pair.Key);
                    }
                }
            }
            else if (root["credential_pool"] is not JsonObject)
            {
                return new AuthReadResult(AuthReadStatus.InvalidSchema);
            }

            if (root["credential_pool"] is JsonObject pools)
            {
                foreach (var pair in pools)
                {
                    if (pair.Value is JsonArray entries
                        && entries.OfType<JsonObject>().Any(HasUsableStoredCredential))
                    {
                        providerNames.Add(pair.Key);
                    }
                }
            }

            int? version = null;
            if (root["version"] is JsonValue versionValue
                && versionValue.TryGetValue<int>(out var parsedVersion))
            {
                version = parsedVersion;
            }

            return new AuthReadResult(AuthReadStatus.Valid, providerNames, version);
        }
        catch (Exception exception) when (IsFileInspectionException(exception))
        {
            return new AuthReadResult(AuthReadStatus.ReadFailed);
        }
    }

    private async Task<HashSet<string>> GetDefinedEnvironmentNamesAsync(
        CancellationToken cancellationToken)
    {
        var result = await ReadEnvironmentFileAsync(cancellationToken).ConfigureAwait(false);
        var names = new HashSet<string>(result.DefinedNames, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in ProcessEnvironment())
        {
            if (pair.Value is not null)
            {
                names.Add(pair.Key);
            }
        }

        return names;
    }

    private async Task<HashSet<string>> GetUsableEnvironmentNamesAsync(
        CancellationToken cancellationToken)
    {
        var result = await ReadEnvironmentFileAsync(cancellationToken).ConfigureAwait(false);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in ProcessEnvironment())
        {
            if (IsUsableSecret(pair.Value))
            {
                names.Add(pair.Key);
            }
        }

        foreach (var name in result.DefinedNames)
        {
            if (result.UsableNames.Contains(name))
            {
                names.Add(name);
            }
            else if (!result.ReferenceNames.Contains(name))
            {
                names.Remove(name);
            }
        }

        return names;
    }

    private static bool HasUsableStoredCredential(JsonObject state)
    {
        foreach (var field in new[] { "agent_key", "access_token", "api_key", "token", "oauth_token" })
        {
            if (state[field] is JsonValue value
                && value.TryGetValue<string>(out var text)
                && IsUsableSecret(text))
            {
                return true;
            }
        }

        return false;
    }

    private IEnumerable<KeyValuePair<string, string?>> ProcessEnvironment()
    {
        if (_processEnvironment is not null)
        {
            return _processEnvironment;
        }

        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry pair in Environment.GetEnvironmentVariables())
        {
            if (pair.Key is string key)
            {
                values[key] = pair.Value as string;
            }
        }

        return values;
    }

    private static void CountRiskyValues(
        object? value,
        IReadOnlySet<string> environmentNames,
        ref int unresolved,
        ref int inlineSecrets,
        string? currentKey = null)
    {
        if (value is IReadOnlyDictionary<string, object?> map)
        {
            foreach (var pair in map)
            {
                CountRiskyValues(pair.Value, environmentNames, ref unresolved, ref inlineSecrets, pair.Key);
            }

            return;
        }

        if (value is IEnumerable sequence and not string)
        {
            foreach (var item in sequence)
            {
                CountRiskyValues(item, environmentNames, ref unresolved, ref inlineSecrets, currentKey);
            }

            return;
        }

        if (value is not string text)
        {
            return;
        }

        foreach (Match match in EnvironmentReferenceRegex().Matches(text))
        {
            if (!environmentNames.Contains(match.Groups[1].Value))
            {
                unresolved++;
            }
        }

        if (IsSensitiveConfigKey(currentKey)
            && !string.IsNullOrWhiteSpace(text)
            && !WholeEnvironmentReferenceRegex().IsMatch(text.Trim()))
        {
            inlineSecrets++;
        }
        else if (SecretRedactor.ContainsRejectGradeContent(text))
        {
            inlineSecrets++;
        }
    }

    private static void ValidateKnownValues(
        IReadOnlyDictionary<string, object?> config,
        ICollection<ConfigurationDoctorFinding> findings)
    {
        CheckInteger(config, findings, "model_context_length", 0, int.MaxValue);
        CheckInteger(config, findings, "model.context_length", 0, int.MaxValue);
        CheckInteger(config, findings, "compression.protect_first_n", 0, int.MaxValue);
        CheckInteger(config, findings, "compression.protect_last_n", 0, int.MaxValue);
        CheckInteger(
            config,
            findings,
            "compression.codex_responses_compact_threshold",
            1_024,
            4_000_000);
        CheckNativeCompactionModelPatternList(
            config,
            findings,
            "compression.codex_responses_native_compaction_models");
        CheckInteger(config, findings, "compression.threshold_tokens", 1, int.MaxValue);
        CheckInteger(config, findings, "compression.proactive_prune_tokens", 0, int.MaxValue);
        CheckInteger(config, findings, "compression.proactive_prune_min_result_chars", 200, int.MaxValue);
        CheckInteger(config, findings, "compression.proactive_prune_min_reclaim_tokens", 0, int.MaxValue);
        CheckDouble(config, findings, "compression.threshold", double.Epsilon, 1.0);
        CheckDouble(config, findings, "compression.target_ratio", 0.10, 0.80);
        CheckDouble(config, findings, "compression.context_timeout_seconds", 1, 86_400);
        CheckDouble(config, findings, "compression.context_total_ceiling_seconds", 1, 86_400);
        CheckDouble(config, findings, "compression.failure_cooldown_seconds", 1, 86_400);
        CheckBoolean(config, findings, "compression.checkpoint_required");
        CheckChoice(config, findings, "compression.mode", "auto", "local");
        CheckChoice(config, findings, "compression.tail_mode", "lean", "legacy");
        CheckInteger(config, findings, "browser.max_sessions", 1, 16);
        CheckInteger(config, findings, "browser.idle_timeout_seconds", 30, 86_400);
        CheckInteger(config, findings, "browser.launch_timeout_seconds", 5, 120);
        CheckInteger(config, findings, "browser.navigation_timeout_seconds", 5, 120);
        CheckInteger(config, findings, "browser.action_timeout_seconds", 3, 120);
        CheckInteger(config, findings, "browser.dialog_timeout_seconds", 5, 600);
        CheckCacheExemptHostList(config, findings, "web.cache_exempt_hosts");
        CheckInteger(config, findings, "code_execution.kernel_idle_timeout", 60, 86_400);
        CheckInteger(config, findings, "code_execution.max_session_kernels", 1, 16);
        CheckInteger(config, findings, "approvals.timeout", 0, int.MaxValue);
        CheckBoolean(config, findings, "security.protected_instruction_files");
        CheckBasenameGlobList(
            config,
            findings,
            "security.protected_instruction_extra_patterns");

        var channel = ReadString(config, "browser.channel");
        if (channel is not null && !AllowedBrowserChannels.Contains(channel))
        {
            findings.Add(Finding(
                "browser.unsupported_channel", "browser", ConfigurationFindingSeverity.Error,
                "The configured browser channel is unsupported; only Chrome and Edge are allowed.",
                "browser.channel", "Set the channel to chrome or edge."));
        }

        if (ConfigTree.TryGetValue(config, "approvals.mode", out var mode)
            && mode is not bool)
        {
            var text = Convert.ToString(mode, CultureInfo.InvariantCulture)?.Trim().ToLowerInvariant();
            if (text is null || text is not (
                    "smart" or "manual" or "off"
                    or "full_access" or "full-access" or "fullaccess"))
            {
                findings.Add(InvalidValue("approvals.mode"));
            }
        }
    }

    private static void CheckInteger(
        IReadOnlyDictionary<string, object?> config,
        ICollection<ConfigurationDoctorFinding> findings,
        string key,
        int minimum,
        int maximum)
    {
        if (!ConfigTree.TryGetValue(config, key, out var raw))
        {
            return;
        }

        if (!int.TryParse(
                Convert.ToString(raw, CultureInfo.InvariantCulture),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var value)
            || value < minimum
            || value > maximum)
        {
            findings.Add(InvalidValue(key));
        }
    }

    private static void CheckChoice(
        IReadOnlyDictionary<string, object?> config,
        ICollection<ConfigurationDoctorFinding> findings,
        string key,
        params string[] allowedValues)
    {
        if (!ConfigTree.TryGetValue(config, key, out var raw))
        {
            return;
        }

        var value = raw as string;
        if (string.IsNullOrWhiteSpace(value)
            || !allowedValues.Contains(value.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            findings.Add(InvalidValue(key));
        }
    }

    private static void CheckBoolean(
        IReadOnlyDictionary<string, object?> config,
        ICollection<ConfigurationDoctorFinding> findings,
        string key)
    {
        if (ConfigTree.TryGetValue(config, key, out var raw)
            && raw is not bool
            && (raw is not string text || !bool.TryParse(text.Trim(), out _)))
        {
            findings.Add(InvalidValue(key));
        }
    }

    private static void CheckBasenameGlobList(
        IReadOnlyDictionary<string, object?> config,
        ICollection<ConfigurationDoctorFinding> findings,
        string key)
    {
        if (!ConfigTree.TryGetValue(config, key, out var raw))
        {
            return;
        }

        if (raw is string || raw is not IEnumerable sequence)
        {
            findings.Add(InvalidValue(key));
            return;
        }

        foreach (var item in sequence)
        {
            if (item is not string pattern
                || string.IsNullOrWhiteSpace(pattern)
                || pattern.Trim().Length > 255
                || pattern.Contains('/')
                || pattern.Contains('\\'))
            {
                findings.Add(InvalidValue(key));
                return;
            }
        }
    }

    private static void CheckCacheExemptHostList(
        IReadOnlyDictionary<string, object?> config,
        ICollection<ConfigurationDoctorFinding> findings,
        string key)
    {
        if (!ConfigTree.TryGetValue(config, key, out var raw))
        {
            return;
        }

        if (raw is string || raw is not IEnumerable sequence)
        {
            findings.Add(InvalidValue(key));
            return;
        }

        var patterns = sequence.Cast<object?>().ToArray();
        if (patterns.Length > WebResultCache.MaximumCacheExemptHostPatterns
            || patterns.Any(item => item is not string pattern
                                    || !WebResultCache.TryNormalizeCacheExemptHostPattern(
                                        pattern,
                                        out _)))
        {
            findings.Add(InvalidValue(key));
        }
    }

    private static void CheckNativeCompactionModelPatternList(
        IReadOnlyDictionary<string, object?> config,
        ICollection<ConfigurationDoctorFinding> findings,
        string key)
    {
        if (!ConfigTree.TryGetValue(config, key, out var raw))
        {
            return;
        }

        IEnumerable<string> patterns;
        if (raw is string text)
        {
            patterns = text.Split(
                [',', ';'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        else if (raw is IEnumerable sequence)
        {
            var items = sequence.Cast<object?>().ToArray();
            if (items.Any(item => item is not string))
            {
                findings.Add(InvalidValue(key));
                return;
            }
            patterns = items.Cast<string>();
        }
        else
        {
            findings.Add(InvalidValue(key));
            return;
        }

        foreach (var pattern in patterns)
        {
            if (!ContextOptions.IsValidNativeCompactionModelPattern(pattern))
            {
                findings.Add(InvalidValue(key));
                return;
            }
        }
    }

    private static void CheckDouble(
        IReadOnlyDictionary<string, object?> config,
        ICollection<ConfigurationDoctorFinding> findings,
        string key,
        double minimum,
        double maximum)
    {
        if (!ConfigTree.TryGetValue(config, key, out var raw))
        {
            return;
        }

        if (!double.TryParse(
                Convert.ToString(raw, CultureInfo.InvariantCulture),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var value)
            || !double.IsFinite(value)
            || value < minimum
            || value > maximum)
        {
            findings.Add(InvalidValue(key));
        }
    }

    private static ConfigurationDoctorFinding InvalidValue(string key) => Finding(
        "config.invalid_value", "config", ConfigurationFindingSeverity.Error,
        "A known configuration setting has an invalid type or range.", key,
        "Use the documented value type and supported range.");

    private static bool HasNamedCustomProvider(
        IReadOnlyDictionary<string, object?> config,
        string name)
    {
        foreach (var root in new[] { "providers", "custom_providers" })
        {
            if (ConfigTree.TryGetValue(config, root, out var raw)
                && raw is IReadOnlyDictionary<string, object?> map
                && map.ContainsKey(name))
            {
                return true;
            }
        }

        return false;
    }

    private static string? ReadString(IReadOnlyDictionary<string, object?> config, string key)
    {
        if (!ConfigTree.TryGetValue(config, key, out var value))
        {
            return null;
        }

        var text = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static int Depth(object? value, int current = 1)
    {
        if (current > MaximumYamlDepth)
        {
            return current;
        }

        return value switch
        {
            IReadOnlyDictionary<string, object?> map when map.Count > 0 =>
                map.Values.Max(item => Depth(item, current + 1)),
            IEnumerable sequence and not string =>
                sequence.Cast<object?>()
                    .Select(item => Depth(item, current + 1))
                    .DefaultIfEmpty(current)
                    .Max(),
            _ => current,
        };
    }

    private static bool IsSensitiveConfigKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        var normalized = key.Trim().Replace('-', '_').ToUpperInvariant();
        return SecretKeyRouter.IsSecretEnvironmentKey(normalized)
               || normalized is "KEY" or "API_KEY" or "TOKEN" or "ACCESS_TOKEN"
                   or "REFRESH_TOKEN" or "SECRET" or "PASSWORD" or "PWD"
                   or "AUTHORIZATION" or "CREDENTIAL" or "CLIENT_SECRET"
               || normalized.EndsWith("_PASSWORD", StringComparison.Ordinal)
               || normalized.EndsWith("_SECRET", StringComparison.Ordinal)
               || normalized.EndsWith("_CREDENTIAL", StringComparison.Ordinal);
    }

    private static bool IsUsableSecret(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var normalized = value.Trim().ToLowerInvariant();
        return !normalized.StartsWith("op://", StringComparison.Ordinal)
               && normalized is not ("none" or "null" or "changeme" or "your-key-here"
                   or "no-key-required" or "dummy-lm-api-key");
    }

    private static string ParseEnvironmentValue(string rawValue)
    {
        var value = rawValue.Trim();
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            var result = new StringBuilder(value.Length - 2);
            for (var index = 1; index < value.Length - 1; index++)
            {
                if (value[index] == '\\'
                    && index + 1 < value.Length - 1
                    && value[index + 1] is '"' or '\\')
                {
                    result.Append(value[++index]);
                }
                else
                {
                    result.Append(value[index]);
                }
            }

            return result.ToString();
        }

        return value.Length >= 2 && value[0] == '\'' && value[^1] == '\''
            ? value[1..^1]
            : value;
    }

    private static async Task<string?> ReadBoundedTextAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(directory)
            || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0
            || (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
        {
            throw new IOException("Configuration inspection does not follow reparse points.");
        }

        if (new FileInfo(path).Length > MaximumFileBytes)
        {
            return null;
        }

        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read | FileShare.Delete,
            bufferSize: 16 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > MaximumFileBytes)
        {
            return null;
        }

        using var reader = new StreamReader(
            stream,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
            detectEncodingFromByteOrderMarks: true,
            bufferSize: 16 * 1024,
            leaveOpen: false);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool IsSafeBoundedRegularFile(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(directory)
            || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
        {
            return false;
        }

        var attributes = File.GetAttributes(path);
        return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0
               && new FileInfo(path).Length <= MaximumFileBytes;
    }

    [UnsupportedOSPlatform("windows")]
    private static bool HasBroadUnixPermissions(string path)
    {
        var mode = File.GetUnixFileMode(path);
        const UnixFileMode broad =
            UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        return (mode & broad) != 0;
    }

    private static bool IsFileInspectionException(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or DecoderFallbackException
            or NotSupportedException;

    private static ConfigurationDoctorFinding FileReadFailure(string code, string settingKey) =>
        Finding(
            code, "storage", ConfigurationFindingSeverity.Error,
            "A configuration file could not be inspected safely.", settingKey,
            "Check ownership, permissions, and file integrity.");

    private static ConfigurationDoctorFinding Finding(
        string code,
        string category,
        ConfigurationFindingSeverity severity,
        string message,
        string? settingKey = null,
        string? fixHint = null,
        bool canContinue = true) =>
        new(code, category, severity, message, settingKey, fixHint, canContinue);

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex EnvironmentNameRegex();

    [GeneratedRegex("\\$\\{([^}]+)\\}", RegexOptions.CultureInvariant)]
    private static partial Regex EnvironmentReferenceRegex();

    [GeneratedRegex("^\\$\\{[^}]+\\}$", RegexOptions.CultureInvariant)]
    private static partial Regex WholeEnvironmentReferenceRegex();

    private enum ConfigReadStatus
    {
        MissingOrEmpty,
        Valid,
        TooLarge,
        ReadFailed,
        InvalidYaml,
        InvalidRoot,
    }

    private enum AuthReadStatus
    {
        Missing,
        Valid,
        TooLarge,
        ReadFailed,
        InvalidJson,
        InvalidSchema,
    }

    private sealed record ConfigReadResult(
        ConfigReadStatus Status,
        Dictionary<string, object?>? Values = null);

    private sealed record AuthReadResult(
        AuthReadStatus Status,
        IReadOnlySet<string>? Names = null,
        int? Version = null)
    {
        public IReadOnlySet<string> ProviderNames { get; } =
            Names ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    private sealed record EnvironmentReadResult(
        IReadOnlySet<string>? Names = null,
        IReadOnlySet<string>? NonEmpty = null,
        IReadOnlySet<string>? Usable = null,
        IReadOnlySet<string>? References = null,
        int InvalidLineCount = 0,
        int DuplicateCount = 0,
        int ReferenceCount = 0,
        int IgnoredOverrideCount = 0,
        bool TooLarge = false,
        bool ReadFailed = false)
    {
        public IReadOnlySet<string> DefinedNames { get; } =
            Names ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public IReadOnlySet<string> NonEmptyNames { get; } =
            NonEmpty ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public IReadOnlySet<string> UsableNames { get; } =
            Usable ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public IReadOnlySet<string> ReferenceNames { get; } =
            References ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }
}
