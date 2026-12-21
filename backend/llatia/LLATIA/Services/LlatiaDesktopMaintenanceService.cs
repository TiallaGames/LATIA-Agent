using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Config;
using LLATIA.Core.Text;

namespace LLATIA.Services;

public sealed record LlatiaDesktopVersion(
    string Version,
    string Runtime,
    string Platform,
    string ExecutablePath,
    string RepositoryRoot);

public sealed record LlatiaUpdateCommit(string Sha, string Summary, string Author, DateTimeOffset At);

public enum LlatiaUpdateKind
{
    None,
    SourceCheckout,
    SignedRelease,
}

public sealed record LlatiaUpdateStatus(
    bool Supported,
    bool UpdateAvailable,
    string Branch,
    string CurrentSha,
    string TargetSha,
    int Behind,
    bool WorkingTreeClean,
    string Message,
    string Error,
    DateTimeOffset FetchedAt,
    IReadOnlyList<LlatiaUpdateCommit> Commits)
{
    public LlatiaUpdateKind Kind { get; init; }

    public string ReleaseId { get; init; } = string.Empty;
}

public sealed record LlatiaUninstallSummary(
    bool Supported,
    bool EmbeddedAgent,
    string RunningAppPath,
    string InstallDirectory,
    string AppDataDirectory,
    string LocalDataDirectory,
    string DocumentsDataDirectory,
    string AgentHomeDirectory,
    bool AgentHomeIsCustom,
    bool AgentHomeCoveredByManagedData,
    bool CanDeleteCustomAgentHome,
    string CredentialSummary,
    string Message);

public sealed partial class LlatiaDesktopMaintenanceService
{
    private static readonly IReadOnlyDictionary<string, string> ComplianceDocuments =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["license"] = "LICENSE",
            ["privacy"] = "PRIVACY.md",
            ["data-flow"] = "DATA_FLOW.md",
            ["security"] = "SECURITY.md",
            ["third-party"] = "THIRD_PARTY_NOTICES.md",
        };
    private static readonly TimeSpan MaintenanceProcessTimeout = TimeSpan.FromSeconds(60);
    private static readonly UTF8Encoding PowerShellFileEncoding = new(
        encoderShouldEmitUTF8Identifier: true,
        throwOnInvalidBytes: true);
    private readonly string _updateConfigPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "LLATIA", "desktop-update.json");

    public LlatiaDesktopVersion GetVersion()
    {
        var assembly = Assembly.GetEntryAssembly() ?? typeof(LlatiaDesktopMaintenanceService).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var version = informational?.Split('+')[0]
                      ?? assembly.GetName().Version?.ToString(3)
                      ?? "unavailable";
        return new LlatiaDesktopVersion(
            version,
            System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            Environment.ProcessPath ?? string.Empty,
            FindRepositoryRoot() ?? string.Empty);
    }

    public string GetComplianceDocumentPath(string document)
    {
        if (!ComplianceDocuments.TryGetValue(document, out var fileName))
            throw new ArgumentOutOfRangeException(nameof(document), "Unknown compliance document.");
        foreach (var root in new[] { AppContext.BaseDirectory, FindRepositoryRoot() }
                     .Where(value => !string.IsNullOrWhiteSpace(value)))
        {
            var candidate = Path.Combine(root!, fileName);
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        throw new FileNotFoundException($"{fileName} is not available in this build.", fileName);
    }

    public void OpenComplianceDocument(string document)
    {
        var path = GetComplianceDocumentPath(document);
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    public async Task<string?> GetReleaseNotesUrlAsync(CancellationToken cancellationToken = default)
    {
        if (_pendingRelease is { } release)
        {
            return release.Manifest.ReleaseNotesUri;
        }

        if (FindRepositoryRoot() is not { } root)
        {
            return null;
        }

        var remote = await RunProcessAsync("git", ["-C", root, "remote", "get-url", "origin"], cancellationToken)
            .ConfigureAwait(false);
        var value = remote.StdOut.Trim();
        if (value.StartsWith("git@github.com:", StringComparison.OrdinalIgnoreCase))
        {
            value = "https://github.com/" + value["git@github.com:".Length..];
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            return null;
        }

        var repository = uri.AbsoluteUri.TrimEnd('/');
        if (repository.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            repository = repository[..^4];
        }
        return repository + "/releases";
    }

    public async Task<string> GetLocalChangesPolicyAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var snapshot = await AgentConfigSnapshot.LoadAsync(
                    AgentHome.Resolve(),
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return NormalizeLocalChangesPolicy(snapshot.Resolve("updates.non_interactive_local_changes"));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return "stash";
        }
    }

    public async Task<LlatiaUpdateStatus> CheckUpdatesAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var root = FindRepositoryRoot();
        if (root is null)
            return await CheckSignedReleaseUpdatesAsync(now, cancellationToken).ConfigureAwait(false);
        var branch = ReadUpdateBranch(root);
        if (!IsSafeGitBranchName(branch))
            return FailedUpdate("invalid", "The configured update branch is invalid.", string.Empty, now);
        try
        {
            var remote = await RunProcessAsync("git", ["-C", root, "remote", "get-url", "origin"], cancellationToken)
                .ConfigureAwait(false);
            if (remote.ExitCode != 0) return UnsupportedUpdate("The Git checkout has no origin remote.", now, branch);
            var fetch = await RunProcessAsync("git", ["-C", root, "fetch", "--quiet", "origin", branch], cancellationToken)
                .ConfigureAwait(false);
            if (fetch.ExitCode != 0)
                return FailedUpdate(branch, "Could not fetch the update branch.", fetch.StdErr, now);

            var current = await GitTextAsync(root, cancellationToken, "rev-parse", "HEAD").ConfigureAwait(false);
            var target = await GitTextAsync(root, cancellationToken, "rev-parse", $"origin/{branch}").ConfigureAwait(false);
            var behindText = await GitTextAsync(root, cancellationToken, "rev-list", "--count", $"HEAD..origin/{branch}")
                .ConfigureAwait(false);
            _ = int.TryParse(behindText, out var behind);
            var status = await RunProcessAsync("git", ["-C", root, "status", "--porcelain"], cancellationToken)
                .ConfigureAwait(false);
            var log = await RunProcessAsync(
                "git",
                ["-C", root, "log", "--max-count=30", "--format=%H%x1f%an%x1f%at%x1f%s", $"HEAD..origin/{branch}"],
                cancellationToken).ConfigureAwait(false);
            var commits = ParseCommits(log.StdOut);
            return new LlatiaUpdateStatus(
                true,
                behind > 0,
                branch,
                current,
                target,
                behind,
                string.IsNullOrWhiteSpace(status.StdOut),
                behind > 0 ? $"{behind} update commit(s) are ready." : "This checkout is on the latest configured branch.",
                string.Empty,
                now,
                commits)
            {
                Kind = LlatiaUpdateKind.SourceCheckout,
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return FailedUpdate(branch, "Could not check for updates.", exception.Message, now);
        }
    }

    public async Task<string> StageSourceUpdateAsync(
        LlatiaUpdateStatus status,
        CancellationToken cancellationToken = default)
    {
        if (status.Kind == LlatiaUpdateKind.SignedRelease)
            return await StageSignedReleaseUpdateAsync(status, cancellationToken).ConfigureAwait(false);
        return await StageDevelopmentSourceUpdateAsync(status, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> StageDevelopmentSourceUpdateAsync(
        LlatiaUpdateStatus status,
        CancellationToken cancellationToken)
    {
        if (!status.Supported || !status.UpdateAvailable)
            throw new InvalidOperationException("No applicable source update is available.");
        var root = FindRepositoryRoot() ?? throw new InvalidOperationException("The source checkout is unavailable.");
        var dirty = await RunProcessAsync("git", ["-C", root, "status", "--porcelain"], cancellationToken)
            .ConfigureAwait(false);
        if (dirty.ExitCode != 0)
            throw new InvalidOperationException("The source checkout status could not be read before updating.");
        var hasLocalChanges = !string.IsNullOrWhiteSpace(dirty.StdOut);
        var localChangesPolicy = await GetLocalChangesPolicyAsync(cancellationToken).ConfigureAwait(false);
        var project = Path.Combine(root, "LLATIA.Desktop", "LLATIA.Desktop.csproj");
        if (!File.Exists(project)) throw new InvalidOperationException("LLATIA.Desktop.csproj was not found in the update checkout.");
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Automatic source rebuild/relaunch is currently available on Windows only.");
        await ValidateSourceTargetAsync(root, status, cancellationToken).ConfigureAwait(false);
        var log = Path.Combine(Path.GetTempPath(), "llatia-update.log");
        var helper = await CreateMaintenanceHelperAsync("source", cancellationToken).ConfigureAwait(false);
        LaunchMaintenanceHelper(
            helper,
            "--llatia-apply-source-update",
            "--parent-pid", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--repository-root", root,
            "--project", project,
            "--original-sha", status.CurrentSha,
            "--target-sha", status.TargetSha,
            "--local-changes", hasLocalChanges ? localChangesPolicy : "none",
            "--log", log);
        var changeText = hasLocalChanges
            ? localChangesPolicy == "discard" ? " Local changes will be discarded." : " Local changes will be stashed and restored."
            : string.Empty;
        return $"Verified local source update helper started.{changeText} Progress is written to {log}.";
    }

    public LlatiaUninstallSummary GetUninstallSummary()
    {
        var processPath = Environment.ProcessPath ?? string.Empty;
        var installDirectory = string.IsNullOrEmpty(processPath) ? string.Empty : Path.GetDirectoryName(processPath) ?? string.Empty;
        var appData = ResolveOwnedDataDirectory(Environment.SpecialFolder.ApplicationData);
        var localData = ResolveOwnedDataDirectory(Environment.SpecialFolder.LocalApplicationData);
        var documentsData = ResolveOwnedDataDirectory(Environment.SpecialFolder.MyDocuments);
        var defaultAgentHome = string.IsNullOrWhiteSpace(appData) ? string.Empty : Path.Combine(appData, "AgentHome");
        var agentHome = AgentHome.Resolve().BaseDirectory;
        var customAgentHome = string.IsNullOrWhiteSpace(defaultAgentHome)
                              || !PathsEqual(agentHome, defaultAgentHome);
        var coveredByManagedData = new[] { appData, localData, documentsData }
            .Any(root => IsUnderOrEqual(agentHome, root));
        var canDeleteCustom = customAgentHome
                              && !coveredByManagedData
                              && IsSafeCustomAgentHomeDirectory(agentHome);
        const string credentials =
            "This build registers no Windows Credential Manager entries. Full uninstall removes app-owned credential files inside deleted LLATIA data roots, but it does not revoke provider-side sessions or delete external CLI stores such as .codex or .claude.";
        var sourceRoot = FindRepositoryRoot();
        if (sourceRoot is not null && IsUnder(installDirectory, sourceRoot))
            return new LlatiaUninstallSummary(false, true, processPath, installDirectory, appData, localData,
                documentsData, agentHome, customAgentHome, coveredByManagedData, canDeleteCustom, credentials,
                "This is a source/development build. Automatic uninstall will not delete a Git checkout.");
        if (!OperatingSystem.IsWindows() || !IsSafeInstalledDirectory(installDirectory))
            return new LlatiaUninstallSummary(false, true, processPath, installDirectory, appData, localData,
                documentsData, agentHome, customAgentHome, coveredByManagedData, canDeleteCustom, credentials,
                "The running application directory is outside LLATIA's recognized installation roots; remove it manually.");
        return new LlatiaUninstallSummary(true, true, processPath, installDirectory, appData, localData,
            documentsData, agentHome, customAgentHome, coveredByManagedData, canDeleteCustom, credentials,
            "The Agent is embedded in LLATIA. App-only uninstall keeps user data; full uninstall removes only the listed, verified LLATIA data roots.");
    }

    public async Task<string> StageUninstallAsync(
        string mode,
        bool deleteCustomAgentHome = false,
        CancellationToken cancellationToken = default)
    {
        var summary = GetUninstallSummary();
        if (!summary.Supported) throw new InvalidOperationException(summary.Message);
        if (mode is not ("keep-data" or "full")) throw new ArgumentOutOfRangeException(nameof(mode));
        if (deleteCustomAgentHome && mode != "full")
            throw new InvalidOperationException("A custom AgentHome can only be removed by full uninstall.");
        if (deleteCustomAgentHome && (!summary.AgentHomeIsCustom || summary.AgentHomeCoveredByManagedData))
            deleteCustomAgentHome = false;
        if (deleteCustomAgentHome && !summary.CanDeleteCustomAgentHome)
            throw new InvalidOperationException("The custom AgentHome path is not safe for automatic recursive deletion; remove it manually after review.");

        var script = Path.Combine(Path.GetTempPath(), $"llatia-uninstall-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.ps1");
        IReadOnlyList<string> dataTargets = mode == "full"
            ? GetVerifiedFullUninstallTargets(summary, deleteCustomAgentHome)
            : Array.Empty<string>();
        var removeData = string.Join(
            Environment.NewLine,
            dataTargets.Select(target =>
                $"Remove-Item -LiteralPath '{EscapePowerShell(target)}' -Recurse -Force -ErrorAction SilentlyContinue"));
        var body = $$"""
            $ErrorActionPreference = 'SilentlyContinue'
            Wait-Process -Id {{Environment.ProcessId}} -ErrorAction SilentlyContinue
            Remove-Item -LiteralPath '{{EscapePowerShell(summary.InstallDirectory)}}' -Recurse -Force
            {{removeData}}
            Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
            """;
        await WritePowerShellScriptAsync(script, body, cancellationToken).ConfigureAwait(false);
        _ = Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            ArgumentList = { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script },
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        }) ?? throw new InvalidOperationException("The detached uninstall helper could not be started.");
        if (mode != "full") return "Uninstall helper started; all listed user-data locations will be kept.";
        var customOutcome = summary.AgentHomeIsCustom && !summary.AgentHomeCoveredByManagedData
            ? deleteCustomAgentHome
                ? " The separately confirmed custom AgentHome is included."
                : " The custom AgentHome is retained and must be reviewed manually."
            : string.Empty;
        return $"Full uninstall helper started for {dataTargets.Count} verified data location(s).{customOutcome} External provider sessions and CLI credential stores are unchanged.";
    }

    private static IReadOnlyList<string> GetVerifiedFullUninstallTargets(
        LlatiaUninstallSummary summary,
        bool deleteCustomAgentHome)
    {
        var expected = new[]
        {
            (summary.AppDataDirectory, Environment.SpecialFolder.ApplicationData),
            (summary.LocalDataDirectory, Environment.SpecialFolder.LocalApplicationData),
            (summary.DocumentsDataDirectory, Environment.SpecialFolder.MyDocuments),
        };
        var targets = new List<string>();
        foreach (var (path, folder) in expected)
        {
            var exactOwnedPath = ResolveOwnedDataDirectory(folder);
            if (string.IsNullOrWhiteSpace(path) || !PathsEqual(path, exactOwnedPath))
                throw new InvalidOperationException($"The {folder} LLATIA data path could not be verified for deletion.");
            if (!targets.Any(existing => PathsEqual(existing, path))) targets.Add(Path.GetFullPath(path));
        }
        if (deleteCustomAgentHome)
        {
            if (!IsSafeCustomAgentHomeDirectory(summary.AgentHomeDirectory))
                throw new InvalidOperationException("The custom AgentHome path failed the final deletion safety check.");
            if (!targets.Any(root => IsUnderOrEqual(summary.AgentHomeDirectory, root)))
                targets.Add(Path.GetFullPath(summary.AgentHomeDirectory));
        }
        return targets;
    }

    private string ReadUpdateBranch(string root)
    {
        try
        {
            if (File.Exists(_updateConfigPath))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(_updateConfigPath));
                if (document.RootElement.TryGetProperty("branch", out var value)
                    && !string.IsNullOrWhiteSpace(value.GetString())) return value.GetString()!.Trim();
            }
        }
        catch { }
        var current = RunProcessAsync("git", ["-C", root, "branch", "--show-current"], CancellationToken.None)
            .GetAwaiter().GetResult().StdOut.Trim();
        return current.Length > 0 ? current : "master";
    }

    private static async Task<string> GitTextAsync(
        string root,
        CancellationToken cancellationToken,
        params string[] arguments)
    {
        var result = await RunProcessAsync("git", ["-C", root, .. arguments], cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0) throw new InvalidOperationException(result.StdErr.Trim());
        return result.StdOut.Trim();
    }

    private static async Task<ProcessResult> RunProcessAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null)
    {
        var effectiveTimeout = timeout ?? MaintenanceProcessTimeout;
        if (effectiveTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            },
        };
        Utf8Text.ConfigureRedirectedStandardStreams(process.StartInfo);
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        if (!process.Start()) throw new InvalidOperationException($"Could not start {fileName}.");
        var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using var deadline = new CancellationTokenSource(effectiveTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            deadline.Token);
        try
        {
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            return new ProcessResult(
                process.ExitCode,
                await stdout.ConfigureAwait(false),
                await stderr.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            await WaitAfterKillAsync(process).ConfigureAwait(false);
            await DrainAfterKillAsync(stdout, stderr).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException(
                $"{Path.GetFileName(fileName)} exceeded the {effectiveTimeout.TotalSeconds:0.#}-second maintenance timeout.");
        }
    }

    private static Task WritePowerShellScriptAsync(
        string path,
        string body,
        CancellationToken cancellationToken) =>
        File.WriteAllTextAsync(path, body, PowerShellFileEncoding, cancellationToken);

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static async Task WaitAfterKillAsync(Process process)
    {
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or TimeoutException)
        {
        }
    }

    private static async Task DrainAfterKillAsync(Task<string> stdout, Task<string> stderr)
    {
        try
        {
            await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or TimeoutException)
        {
        }
    }

    private static string? FindRepositoryRoot()
    {
        var entryDirectory = Path.GetDirectoryName(Assembly.GetEntryAssembly()?.Location ?? string.Empty);
        var starts = new[] { AppContext.BaseDirectory, entryDirectory }
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.GetFullPath(path!))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var start in starts)
        {
            var directory = new DirectoryInfo(start);
            while (directory is not null)
            {
                var gitMarker = Path.Combine(directory.FullName, ".git");
                if ((Directory.Exists(gitMarker) || File.Exists(gitMarker))
                    && File.Exists(Path.Combine(
                        directory.FullName,
                        "LLATIA.Desktop",
                        "LLATIA.Desktop.csproj")))
                    return directory.FullName;
                directory = directory.Parent;
            }
        }
        return null;
    }

    private static bool IsSafeInstalledDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return false;
        var leaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
        if (!leaf.Contains("LLATIA", StringComparison.OrdinalIgnoreCase)
            && !leaf.Contains("Tiara", StringComparison.OrdinalIgnoreCase)) return false;
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        }.Where(value => !string.IsNullOrWhiteSpace(value));
        return roots.Any(root => IsUnder(directory, root));
    }

    private static bool IsUnder(string child, string parent)
    {
        if (string.IsNullOrWhiteSpace(child) || string.IsNullOrWhiteSpace(parent)) return false;
        var fullChild = Path.GetFullPath(child).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullParent = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return fullChild.StartsWith(fullParent, StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveOwnedDataDirectory(Environment.SpecialFolder folder)
    {
        var baseDirectory = Environment.GetFolderPath(folder);
        return string.IsNullOrWhiteSpace(baseDirectory)
            ? string.Empty
            : Path.GetFullPath(Path.Combine(baseDirectory, "LLATIA"));
    }

    private static bool PathsEqual(string left, string right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        return string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsUnderOrEqual(string child, string parent)
        => !string.IsNullOrWhiteSpace(parent) && IsUnder(child, parent);

    private static bool IsSafeCustomAgentHomeDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory)) return false;
        string fullPath;
        try
        {
            fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrWhiteSpace(root) || PathsEqual(fullPath, root)) return false;
        var protectedDirectories = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        };
        if (protectedDirectories.Any(path => !string.IsNullOrWhiteSpace(path) && PathsEqual(fullPath, path)))
            return false;

        var leaf = Path.GetFileName(fullPath);
        if (!leaf.Equals("AgentHome", StringComparison.OrdinalIgnoreCase)
            && !leaf.Contains("LLATIA", StringComparison.OrdinalIgnoreCase))
            return false;
        var relative = Path.GetRelativePath(root, fullPath);
        if (relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Length < 2)
            return false;
        if (Directory.Exists(fullPath)
            && (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
            return false;
        return true;
    }

    private static IReadOnlyList<LlatiaUpdateCommit> ParseCommits(string output)
    {
        var result = new List<LlatiaUpdateCommit>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split('\x1f');
            if (parts.Length < 4 || !long.TryParse(parts[2], out var seconds)) continue;
            result.Add(new LlatiaUpdateCommit(parts[0], parts[3], parts[1], DateTimeOffset.FromUnixTimeSeconds(seconds)));
        }
        return result;
    }

    private static LlatiaUpdateStatus UnsupportedUpdate(string message, DateTimeOffset now, string branch = "unknown")
        => new(false, false, branch, string.Empty, string.Empty, 0, true, message, string.Empty, now, []);

    private static LlatiaUpdateStatus FailedUpdate(string branch, string message, string error, DateTimeOffset now)
        => new(true, false, branch, string.Empty, string.Empty, 0, true, message, error.Trim(), now, []);

    private static string EscapePowerShell(string value) => value.Replace("'", "''", StringComparison.Ordinal);
    private static bool IsSafeGitBranchName(string value)
    {
        if (string.IsNullOrWhiteSpace(value)
            || value.Length > 255
            || value.StartsWith("-", StringComparison.Ordinal)
            || value.EndsWith("/", StringComparison.Ordinal)
            || value.EndsWith(".", StringComparison.Ordinal)
            || value.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)
            || value.Contains("..", StringComparison.Ordinal)
            || value.Contains("@{", StringComparison.Ordinal)
            || value.Any(character => char.IsControl(character)
                                      || char.IsWhiteSpace(character)
                                      || "~^:?*[\\".IndexOf(character) >= 0))
            return false;
        return value.Split('/').All(part => part.Length > 0 && part is not ".");
    }
    private static string NormalizeLocalChangesPolicy(object? value)
        => string.Equals(value?.ToString()?.Trim(), "discard", StringComparison.OrdinalIgnoreCase)
            ? "discard"
            : "stash";
    private sealed record ProcessResult(int ExitCode, string StdOut, string StdErr);
}
