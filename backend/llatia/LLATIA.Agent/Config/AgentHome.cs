
using System.Text.RegularExpressions;

namespace LLATIA.Agent.Config;

public sealed class AgentHome
{
    public const string HomeEnvironmentVariable = "LLATIA_AGENT_HOME";
    public const string ProfileEnvironmentVariable = "LLATIA_AGENT_PROFILE";

    private static readonly Regex ProfileNamePattern = new(
        "^[a-z0-9][a-z0-9_-]{0,63}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private AgentHome(string baseDirectory, string directory, string profileName)
    {
        BaseDirectory = baseDirectory;
        Directory = directory;
        ProfileName = profileName;
    }

    public string BaseDirectory { get; }

    public string Directory { get; }

    public string ProfileName { get; }

    public string ConfigYamlPath => Path.Combine(Directory, "config.yaml");

    public string EnvPath => Path.Combine(Directory, ".env");

    public string AuthJsonPath => Path.Combine(Directory, "auth.json");

    public string AuthLockPath => Path.Combine(Directory, "auth.lock");

    public string SessionsDirectory => Path.Combine(Directory, "sessions");

    public string MemoriesDirectory => Path.Combine(Directory, "memories");

    public string SkillsDirectory => Path.Combine(Directory, "skills");

    public string CronDirectory => Path.Combine(Directory, "cron");

    public string LogsDirectory => Path.Combine(Directory, "logs");

    public static AgentHome Resolve(
        string? profileName = null,
        IReadOnlyDictionary<string, string?>? environment = null,
        string? appDataDirectory = null)
    {
        var configuredRoot = ReadEnvironment(environment, HomeEnvironmentVariable);
        var defaultAppData = appDataDirectory;
        if (string.IsNullOrWhiteSpace(defaultAppData))
        {
            defaultAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        }

        if (string.IsNullOrWhiteSpace(defaultAppData))
        {
            defaultAppData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "AppData",
                "Roaming");
        }

        var root = string.IsNullOrWhiteSpace(configuredRoot)
            ? Path.Combine(defaultAppData!, "LLATIA", "AgentHome")
            : configuredRoot.Trim();
        root = Path.GetFullPath(Environment.ExpandEnvironmentVariables(root));

        var selectedProfile = string.IsNullOrWhiteSpace(profileName)
            ? ReadEnvironment(environment, ProfileEnvironmentVariable)
            : profileName;
        var canonicalProfile = NormalizeProfileName(selectedProfile);
        var selectedDirectory = canonicalProfile == "default"
            ? root
            : Path.Combine(root, "profiles", canonicalProfile);

        return new AgentHome(root, Path.GetFullPath(selectedDirectory), canonicalProfile);
    }

    public void EnsureDirectoryStructure()
    {
        System.IO.Directory.CreateDirectory(Directory);
        System.IO.Directory.CreateDirectory(SessionsDirectory);
        System.IO.Directory.CreateDirectory(MemoriesDirectory);
        System.IO.Directory.CreateDirectory(SkillsDirectory);
        System.IO.Directory.CreateDirectory(CronDirectory);
        System.IO.Directory.CreateDirectory(LogsDirectory);
    }

    public static string NormalizeProfileName(string? profileName)
    {
        var normalized = string.IsNullOrWhiteSpace(profileName)
            ? "default"
            : profileName.Trim().ToLowerInvariant();
        if (normalized == "default")
        {
            return normalized;
        }

        if (!ProfileNamePattern.IsMatch(normalized))
        {
            throw new ArgumentException(
                "Profile names must match [a-z0-9][a-z0-9_-]{0,63}.",
                nameof(profileName));
        }

        return normalized;
    }

    private static string? ReadEnvironment(
        IReadOnlyDictionary<string, string?>? environment,
        string key)
    {
        if (environment is null)
        {
            return Environment.GetEnvironmentVariable(key);
        }

        return environment.TryGetValue(key, out var value) ? value : null;
    }
}
