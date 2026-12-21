namespace LLATIA.Agent.Tools;

public enum TerminalShell
{
    PowerShell,
    Bash,
}

public enum TerminalBackendAvailability
{
    Ready,
    Unavailable,
}

public sealed record TerminalBackendCapability(
    string Name,
    string Label,
    string Description,
    TerminalBackendAvailability Availability,
    string Detail,
    string? ExecutablePath)
{
    public bool IsReady => Availability == TerminalBackendAvailability.Ready;

    public string Status => IsReady ? "ready" : "unavailable";
}

public sealed record TerminalShellCapability(
    TerminalShell Shell,
    string Id,
    string Label,
    string Description,
    TerminalBackendAvailability Availability,
    string Detail,
    string? ExecutablePath)
{
    public bool IsReady => Availability == TerminalBackendAvailability.Ready;

    public string Status => IsReady ? "ready" : "unavailable";
}

public static class TerminalBackendProbe
{
    public static TerminalShell DefaultLocalShell => OperatingSystem.IsWindows()
        ? TerminalShell.PowerShell
        : TerminalShell.Bash;

    public static TerminalBackendCapability ProbeLocalBackend() =>
        ProbeLocalBackend(
            OperatingSystem.IsWindows(),
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            Environment.GetEnvironmentVariable("PATH"));

    public static IReadOnlyList<TerminalShellCapability> ProbeLocalShells() =>
    [
        ProbeLocalShell(TerminalShell.PowerShell),
        ProbeLocalShell(TerminalShell.Bash),
    ];

    public static TerminalShellCapability ProbeLocalShell(TerminalShell shell)
    {
        var executable = ResolveShellExecutable(shell);
        var isWindows = OperatingSystem.IsWindows();
        var (id, label, description, unavailableDetail) = shell switch
        {
            TerminalShell.PowerShell => (
                "powershell",
                "PowerShell",
                isWindows
                    ? "Run commands locally with Windows PowerShell."
                    : "Run commands locally with PowerShell.",
                isWindows
                    ? "powershell.exe was not found in Windows or PATH."
                    : "pwsh was not found on PATH."),
            TerminalShell.Bash => (
                "bash",
                isWindows ? "Git Bash" : "Bash",
                isWindows
                    ? "Run POSIX and Git commands locally with Git Bash."
                    : "Run commands locally with Bash.",
                isWindows
                    ? "Git Bash was not found. Install Git for Windows or select PowerShell."
                    : "bash was not found on PATH."),
            _ => throw new ArgumentOutOfRangeException(nameof(shell), shell, null),
        };

        return executable is not null
            ? new TerminalShellCapability(
                shell,
                id,
                label,
                description,
                TerminalBackendAvailability.Ready,
                $"{Path.GetFileName(executable)} is available.",
                executable)
            : new TerminalShellCapability(
                shell,
                id,
                label,
                description,
                TerminalBackendAvailability.Unavailable,
                unavailableDetail,
                null);
    }

    public static bool TryParseShell(string? value, out TerminalShell shell)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            shell = DefaultLocalShell;
            return true;
        }

        switch (value.Trim().ToLowerInvariant())
        {
            case "powershell":
            case "pwsh":
                shell = TerminalShell.PowerShell;
                return true;
            case "bash":
            case "git-bash":
            case "gitbash":
                shell = TerminalShell.Bash;
                return true;
            default:
                shell = default;
                return false;
        }
    }

    public static string GetShellId(TerminalShell shell) => shell switch
    {
        TerminalShell.PowerShell => "powershell",
        TerminalShell.Bash => "bash",
        _ => throw new ArgumentOutOfRangeException(nameof(shell), shell, null),
    };

    internal static TerminalBackendCapability ProbeLocalBackend(
        bool isWindows,
        string? systemDirectory,
        string? searchPath,
        Func<string, bool>? fileExists = null)
    {
        fileExists ??= File.Exists;
        var executable = ResolveLocalShellExecutable(
            isWindows,
            systemDirectory,
            searchPath,
            fileExists);
        var label = isWindows ? "Local PowerShell" : "Local shell";
        var description = isWindows
            ? "Run commands locally with Windows PowerShell."
            : "Run commands locally with /bin/sh.";
        if (executable is not null)
        {
            return new TerminalBackendCapability(
                "local",
                label,
                description,
                TerminalBackendAvailability.Ready,
                $"{Path.GetFileName(executable)} is available.",
                executable);
        }

        return new TerminalBackendCapability(
            "local",
            label,
            description,
            TerminalBackendAvailability.Unavailable,
            isWindows
                ? "powershell.exe was not found in Windows or PATH."
                : "/bin/sh was not found.",
            null);
    }

    internal static string? ResolveLocalShellExecutable() =>
        ResolveLocalShellExecutable(
            OperatingSystem.IsWindows(),
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            Environment.GetEnvironmentVariable("PATH"),
            File.Exists);

    internal static string? ResolveShellExecutable(TerminalShell shell) => shell switch
    {
        TerminalShell.PowerShell => ResolvePowerShellExecutable(),
        TerminalShell.Bash => ResolveBashExecutable(),
        _ => throw new ArgumentOutOfRangeException(nameof(shell), shell, null),
    };

    private static string? ResolvePowerShellExecutable()
    {
        if (OperatingSystem.IsWindows())
        {
            return ResolveLocalShellExecutable();
        }

        return FindOnPath("pwsh", Environment.GetEnvironmentVariable("PATH"), File.Exists)
               ?? FindOnPath("powershell", Environment.GetEnvironmentVariable("PATH"), File.Exists);
    }

    private static string? ResolveBashExecutable()
    {
        if (!OperatingSystem.IsWindows())
        {
            return File.Exists("/bin/bash")
                ? "/bin/bash"
                : FindOnPath("bash", Environment.GetEnvironmentVariable("PATH"), File.Exists);
        }

        foreach (var candidate in EnumerateWindowsGitBashCandidates())
        {
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        var fromPath = FindOnPath("bash.exe", Environment.GetEnvironmentVariable("PATH"), File.Exists);
        return IsGitBashPath(fromPath) ? fromPath : null;
    }

    private static IEnumerable<string> EnumerateWindowsGitBashCandidates()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new[]
        {
            Path.Combine(programFiles, "Git"),
            Path.Combine(programFilesX86, "Git"),
            Path.Combine(localAppData, "Programs", "Git"),
            Path.Combine(userProfile, "scoop", "apps", "git", "current"),
        };

        return roots.SelectMany(root => new[]
        {
            Path.Combine(root, "bin", "bash.exe"),
            Path.Combine(root, "usr", "bin", "bash.exe"),
        });
    }

    private static bool IsGitBashPath(string? executable)
    {
        if (string.IsNullOrWhiteSpace(executable))
        {
            return false;
        }

        try
        {
            var directory = new DirectoryInfo(Path.GetDirectoryName(executable)!);
            while (directory is not null)
            {
                if (directory.Name.Equals("Git", StringComparison.OrdinalIgnoreCase)
                    && File.Exists(Path.Combine(directory.FullName, "bin", "bash.exe"))
                    && File.Exists(Path.Combine(directory.FullName, "usr", "bin", "sh.exe")))
                {
                    return true;
                }

                directory = directory.Parent;
            }
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or IOException
                or NotSupportedException
                or UnauthorizedAccessException)
        {
        }

        return false;
    }

    internal static string? ResolveLocalShellExecutable(
        bool isWindows,
        string? systemDirectory,
        string? searchPath,
        Func<string, bool> fileExists)
    {
        ArgumentNullException.ThrowIfNull(fileExists);
        if (isWindows && !string.IsNullOrWhiteSpace(systemDirectory))
        {
            var windowsPowerShell = Path.Combine(
                systemDirectory,
                "WindowsPowerShell",
                "v1.0",
                "powershell.exe");
            if (fileExists(windowsPowerShell))
            {
                return Path.GetFullPath(windowsPowerShell);
            }
        }

        if (!isWindows && fileExists("/bin/sh"))
        {
            return "/bin/sh";
        }

        return FindOnPath(
            isWindows ? "powershell.exe" : "sh",
            searchPath,
            fileExists);
    }

    private static string? FindOnPath(
        string executable,
        string? searchPath,
        Func<string, bool> fileExists)
    {
        if (string.IsNullOrWhiteSpace(searchPath))
        {
            return null;
        }

        foreach (var rawDirectory in searchPath.Split(
                     Path.PathSeparator,
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var directory = rawDirectory.Trim().Trim('"');
            if (directory.Length == 0)
            {
                continue;
            }

            try
            {
                var candidate = Path.Combine(directory, executable);
                if (fileExists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
            catch (Exception exception) when (
                exception is ArgumentException
                    or IOException
                    or NotSupportedException
                    or UnauthorizedAccessException)
            {
            }
        }

        return null;
    }
}
