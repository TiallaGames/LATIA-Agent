
using LLATIA.Agent.Config;

namespace LLATIA.Agent.Tools;

public sealed class FileSafetyPolicy
{
    public const string SafeRootsEnvironmentVariable = "LLATIA_AGENT_WRITE_SAFE_ROOT";

    private static readonly HashSet<string> ProtectedInstructionBasenames = new(
        ["agents.md", "claude.md", "soul.md", ".cursorrules"],
        StringComparer.OrdinalIgnoreCase);
    private static readonly string[] ProfileScopedAreas =
        ["skills", "plugins", "cron", "memories"];
    private static readonly HashSet<string> ProjectEnvironmentFiles = new(
        [
            ".env", ".env.local", ".env.development", ".env.production",
            ".env.test", ".env.staging", ".envrc",
        ],
        StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> WindowsDevices = new(
        [
            "con", "prn", "aux", "nul", "clock$",
            "com1", "com2", "com3", "com4", "com5", "com6", "com7", "com8", "com9",
            "lpt1", "lpt2", "lpt3", "lpt4", "lpt5", "lpt6", "lpt7", "lpt8", "lpt9",
        ],
        StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> PosixDevices = new(
        [
            "/dev/zero", "/dev/random", "/dev/urandom", "/dev/full",
            "/dev/stdin", "/dev/tty", "/dev/console", "/dev/stdout", "/dev/stderr",
            "/dev/fd/0", "/dev/fd/1", "/dev/fd/2",
        ],
        StringComparer.Ordinal);

    private readonly AgentHome _agentHome;
    private readonly string _userHome;
    private readonly string[] _agentHomes;
    private readonly string[] _readAgentCachePrefixes;
    private readonly HashSet<string> _readAgentCredentialPaths;
    private readonly string[] _readAgentTokenPrefixes;
    private readonly HashSet<string> _readUserExactPaths;
    private readonly string[] _readUserCredentialPrefixes;
    private readonly string[] _safeWriteRoots;
    private readonly bool _protectedInstructionFilesEnabled;
    private readonly string[] _protectedInstructionExtraPatterns;
    private readonly StringComparison _pathComparison;

    public FileSafetyPolicy(
        AgentHome agentHome,
        string? userHome = null,
        IEnumerable<string>? safeWriteRoots = null,
        bool protectedInstructionFilesEnabled = true,
        IEnumerable<string>? protectedInstructionExtraPatterns = null)
    {
        _agentHome = agentHome ?? throw new ArgumentNullException(nameof(agentHome));
        _pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        _userHome = CanonicalizeAbsolute(string.IsNullOrWhiteSpace(userHome)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userHome);
        _agentHomes = new[] { _agentHome.Directory, _agentHome.BaseDirectory }
            .Select(CanonicalizeAbsolute)
            .Distinct(PathComparer)
            .ToArray();
        _readAgentCachePrefixes = _agentHomes
            .Select(home => CanonicalizeAbsolute(Path.Combine(home, "skills", ".hub")))
            .ToArray();
        _readAgentCredentialPaths = _agentHomes
            .SelectMany(home => new[]
            {
                Path.Combine(home, "auth.json"),
                Path.Combine(home, "auth.lock"),
                Path.Combine(home, ".anthropic_oauth.json"),
                Path.Combine(home, ".env"),
                Path.Combine(home, "webhook_subscriptions.json"),
                Path.Combine(home, "auth", "google_oauth.json"),
                Path.Combine(home, "cache", "bws_cache.json"),
            })
            .Select(CanonicalizeAbsolute)
            .ToHashSet(PathComparer);
        _readAgentTokenPrefixes = _agentHomes
            .Select(home => CanonicalizeAbsolute(Path.Combine(home, "mcp-tokens")))
            .ToArray();
        _readUserExactPaths = new[]
            {
                Path.Combine(_userHome, ".ssh", "authorized_keys"),
                Path.Combine(_userHome, ".ssh", "id_rsa"),
                Path.Combine(_userHome, ".ssh", "id_ed25519"),
                Path.Combine(_userHome, ".ssh", "config"),
                Path.Combine(_userHome, ".bashrc"),
                Path.Combine(_userHome, ".zshrc"),
                Path.Combine(_userHome, ".profile"),
                Path.Combine(_userHome, ".bash_profile"),
                Path.Combine(_userHome, ".zprofile"),
                Path.Combine(_userHome, ".netrc"),
                Path.Combine(_userHome, ".pgpass"),
                Path.Combine(_userHome, ".npmrc"),
                Path.Combine(_userHome, ".pypirc"),
                Path.Combine(_userHome, ".git-credentials"),
                Path.Combine(_userHome, ".config", "powershell", "Microsoft.PowerShell_profile.ps1"),
                Path.Combine(_userHome, "Documents", "PowerShell", "Microsoft.PowerShell_profile.ps1"),
                Path.Combine(_userHome, "Documents", "WindowsPowerShell", "Microsoft.PowerShell_profile.ps1"),
            }
            .Select(CanonicalizeAbsolute)
            .ToHashSet(PathComparer);
        _readUserCredentialPrefixes = new[]
            {
                Path.Combine(_userHome, ".ssh"),
                Path.Combine(_userHome, ".aws"),
                Path.Combine(_userHome, ".gnupg"),
                Path.Combine(_userHome, ".kube"),
                Path.Combine(_userHome, ".docker"),
                Path.Combine(_userHome, ".azure"),
                Path.Combine(_userHome, ".config", "gh"),
                Path.Combine(_userHome, ".config", "gcloud"),
            }
            .Select(CanonicalizeAbsolute)
            .ToArray();
        _safeWriteRoots = (safeWriteRoots ?? ReadSafeRootsFromEnvironment())
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(CanonicalizeAbsolute)
            .Distinct(PathComparer)
            .ToArray();
        _protectedInstructionFilesEnabled = protectedInstructionFilesEnabled;
        _protectedInstructionExtraPatterns = (protectedInstructionExtraPatterns ?? [])
            .Where(IsValidProtectedInstructionPattern)
            .Select(pattern => pattern.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public AgentHome AgentHome => _agentHome;

    public bool ProtectedInstructionFilesEnabled => _protectedInstructionFilesEnabled;

    public string ResolvePath(string path, string workingDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        var expanded = ExpandPath(path);
        var absolute = Path.IsPathFullyQualified(expanded)
            ? Path.GetFullPath(expanded)
            : Path.GetFullPath(expanded, Path.GetFullPath(workingDirectory));
        return ResolveExistingLinkAncestor(absolute);
    }

    public string? GetReadBlockError(string originalPath, string resolvedPath)
    {
        if (IsBlockedDevice(originalPath) || IsBlockedDevice(resolvedPath))
        {
            return $"Cannot read '{originalPath}': this is a device file that would block or produce infinite output.";
        }

        var canonicalResolved = CanonicalizeAbsolute(resolvedPath);
        if (_readAgentCachePrefixes.Any(prefix => IsWithinCanonical(canonicalResolved, prefix)))
        {
            return $"Access denied: {originalPath} is an internal agent cache file and cannot be read directly to prevent prompt injection.";
        }

        if (_readAgentCredentialPaths.Contains(canonicalResolved))
        {
            return $"Access denied: {originalPath} is an agent credential store and cannot be read directly.";
        }

        if (_readAgentTokenPrefixes.Any(prefix => IsWithinCanonical(canonicalResolved, prefix)))
        {
            return $"Access denied: {originalPath} is an MCP token path and cannot be read directly.";
        }

        if (ProjectEnvironmentFiles.Contains(Path.GetFileName(canonicalResolved)))
        {
            return $"Access denied: {originalPath} is a secret-bearing environment file. Read .env.example instead.";
        }

        if (_readUserExactPaths.Contains(canonicalResolved))
        {
            return $"Access denied: {originalPath} is a sensitive credential or shell-profile file.";
        }

        if (_readUserCredentialPrefixes.Any(prefix => IsWithinCanonical(canonicalResolved, prefix)))
        {
            return $"Access denied: {originalPath} is inside a sensitive credential directory.";
        }

        return null;
    }

    public string? GetWriteBlockError(string originalPath, string resolvedPath)
    {
        foreach (var home in AgentHomes())
        {
            string[] exact =
            [
                Path.Combine(home, ".env"),
                Path.Combine(home, ".anthropic_oauth.json"),
                Path.Combine(home, "auth.json"),
                Path.Combine(home, "auth.lock"),
                Path.Combine(home, "config.yaml"),
            ];
            if (exact.Any(path => PathsEqual(resolvedPath, CanonicalizeAbsolute(path))))
            {
                return $"Write denied: '{originalPath}' is a protected agent credential or security-configuration file.";
            }

            if (IsWithin(resolvedPath, Path.Combine(home, "mcp-tokens"))
                || IsWithin(resolvedPath, Path.Combine(home, "pairing")))
            {
                return $"Write denied: '{originalPath}' is a protected credential path.";
            }
        }

        string[] exactUserFiles =
        [
            Path.Combine(_userHome, ".ssh", "authorized_keys"),
            Path.Combine(_userHome, ".ssh", "id_rsa"),
            Path.Combine(_userHome, ".ssh", "id_ed25519"),
            Path.Combine(_userHome, ".ssh", "config"),
            Path.Combine(_userHome, ".netrc"),
            Path.Combine(_userHome, ".pgpass"),
            Path.Combine(_userHome, ".npmrc"),
            Path.Combine(_userHome, ".pypirc"),
            Path.Combine(_userHome, ".git-credentials"),
        ];
        if (exactUserFiles.Any(path => PathsEqual(resolvedPath, CanonicalizeAbsolute(path))))
        {
            return $"Write denied: '{originalPath}' is a protected system/credential file.";
        }

        string[] userPrefixes =
        [
            Path.Combine(_userHome, ".ssh"),
            Path.Combine(_userHome, ".aws"),
            Path.Combine(_userHome, ".gnupg"),
            Path.Combine(_userHome, ".kube"),
            Path.Combine(_userHome, ".docker"),
            Path.Combine(_userHome, ".azure"),
            Path.Combine(_userHome, ".config", "gh"),
            Path.Combine(_userHome, ".config", "gcloud"),
        ];
        if (userPrefixes.Any(prefix => IsWithin(resolvedPath, prefix)))
        {
            return $"Write denied: '{originalPath}' is a protected system/credential path.";
        }

        if (IsSensitiveSystemPath(resolvedPath))
        {
            return $"Refusing to write to sensitive system path: {originalPath}. Use the approved terminal surface for system changes.";
        }

        if (_safeWriteRoots.Length > 0
            && !_safeWriteRoots.Any(root => IsWithin(resolvedPath, root)))
        {
            return $"Write denied: '{originalPath}' is outside {SafeRootsEnvironmentVariable} ({string.Join(Path.PathSeparator, _safeWriteRoots)}).";
        }

        return null;
    }

    public string? GetProtectedInstructionReason(
        string requestedPath,
        string resolvedPath,
        string? workingDirectory = null)
    {
        if (!_protectedInstructionFilesEnabled
            || string.IsNullOrWhiteSpace(requestedPath)
            || string.IsNullOrWhiteSpace(resolvedPath))
        {
            return null;
        }

        var requested = requestedPath.Trim();
        var canonicalResolved = CanonicalizeAbsolute(resolvedPath);
        foreach (var candidate in new[] { requested, canonicalResolved })
        {
            var basename = PortableBasename(candidate);
            if (MatchesProtectedInstructionBasename(basename))
            {
                return basename;
            }
        }

        foreach (var candidate in new[]
                 {
                     (Path: requested, BaseDirectory: workingDirectory),
                     (Path: canonicalResolved, BaseDirectory: (string?)null),
                 })
        {
            if (HasLegacyAgentHomeParent(candidate.Path)
                && !IsAuthoritativeAgentHomeFile(
                    candidate.Path,
                    candidate.BaseDirectory))
            {
                return $".hermes/{PortableBasename(candidate.Path)}";
            }
        }

        return null;
    }

    public string? GetSoftWriteGuardError(
        string originalPath,
        string resolvedPath,
        bool crossProfile)
    {
        if (crossProfile)
        {
            return null;
        }

        var crossProfileInfo = ClassifyCrossProfile(resolvedPath);
        if (crossProfileInfo is not null)
        {
            return $"Cross-profile write blocked by soft guard: {resolvedPath} belongs to profile '{crossProfileInfo.Value.TargetProfile}', but this agent is running under '{_agentHome.ProfileName}'. Confirm with the user, then retry with cross_profile=true.";
        }

        var normalizedSegments = SplitSegments(resolvedPath);
        for (var index = 0; index + 5 < normalizedSegments.Length; index++)
        {
            if (SegmentEquals(normalizedSegments[index], "sandboxes")
                && SegmentEquals(normalizedSegments[index + 3], "home")
                && SegmentEquals(normalizedSegments[index + 4], ".hermes"))
            {
                return $"Sandbox-mirror write blocked by soft guard: {originalPath} targets a per-task mirror, not authoritative profile state. Confirm with the user, then retry with cross_profile=true.";
            }
        }

        return null;
    }

    public bool IsBlockedDevice(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var slashNormalized = path.Replace('\\', '/').TrimEnd('/');
        if (PosixDevices.Contains(slashNormalized))
        {
            return true;
        }

        if (slashNormalized.StartsWith("/proc/", StringComparison.Ordinal)
            && (slashNormalized.EndsWith("/fd/0", StringComparison.Ordinal)
                || slashNormalized.EndsWith("/fd/1", StringComparison.Ordinal)
                || slashNormalized.EndsWith("/fd/2", StringComparison.Ordinal)
                || slashNormalized.EndsWith("/environ", StringComparison.Ordinal)
                || slashNormalized.EndsWith("/cmdline", StringComparison.Ordinal)
                || slashNormalized.EndsWith("/maps", StringComparison.Ordinal)
                || slashNormalized.EndsWith("/smaps", StringComparison.Ordinal)
                || slashNormalized.EndsWith("/smaps_rollup", StringComparison.Ordinal)
                || slashNormalized.EndsWith("/numa_maps", StringComparison.Ordinal)
                || slashNormalized.EndsWith("/mem", StringComparison.Ordinal)
                || slashNormalized.EndsWith("/auxv", StringComparison.Ordinal)
                || slashNormalized.EndsWith("/pagemap", StringComparison.Ordinal)))
        {
            return true;
        }

        var leaf = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var stem = leaf.Split('.', 2)[0];
        return WindowsDevices.Contains(stem);
    }

    private (string TargetProfile, string Area)? ClassifyCrossProfile(string resolvedPath)
    {
        var root = CanonicalizeAbsolute(_agentHome.BaseDirectory);
        if (!TryGetRelativeSegments(resolvedPath, root, out var parts) || parts.Length == 0)
        {
            return null;
        }

        string? targetProfile = null;
        string? area = null;
        if (ProfileScopedAreas.Any(candidate => SegmentEquals(parts[0], candidate)))
        {
            targetProfile = "default";
            area = parts[0];
        }
        else if (parts.Length >= 3
            && SegmentEquals(parts[0], "profiles")
            && ProfileScopedAreas.Any(candidate => SegmentEquals(parts[2], candidate)))
        {
            targetProfile = parts[1];
            area = parts[2];
        }

        return targetProfile is null || SegmentEquals(targetProfile, _agentHome.ProfileName)
            ? null
            : (targetProfile, area!);
    }

    private bool IsSensitiveSystemPath(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var roots = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            };
            return roots.Where(root => !string.IsNullOrWhiteSpace(root))
                .Any(root => IsWithin(path, root));
        }

        string[] prefixes = ["/etc", "/boot", "/usr/lib/systemd", "/private/etc", "/private/var"];
        return prefixes.Any(prefix => IsWithin(path, prefix))
            || PathsEqual(path, "/var/run/docker.sock")
            || PathsEqual(path, "/run/docker.sock");
    }

    private IEnumerable<string> AgentHomes() => _agentHomes;

    private bool MatchesProtectedInstructionBasename(string basename)
    {
        if (string.IsNullOrWhiteSpace(basename))
        {
            return false;
        }

        return ProtectedInstructionBasenames.Contains(basename)
               || _protectedInstructionExtraPatterns.Any(pattern =>
                   System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(
                       pattern,
                       basename,
                       ignoreCase: true));
    }

    private static bool IsValidProtectedInstructionPattern(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return false;
        }

        var trimmed = pattern.Trim();
        return trimmed.Length <= 255
               && !trimmed.Contains('/')
               && !trimmed.Contains('\\');
    }

    private static string PortableBasename(string path)
    {
        var normalized = path.Replace('\\', '/').TrimEnd('/');
        var separator = normalized.LastIndexOf('/');
        return separator >= 0 ? normalized[(separator + 1)..] : normalized;
    }

    private static bool HasLegacyAgentHomeParent(string path)
    {
        var normalized = path.Replace('\\', '/').TrimEnd('/');
        var separator = normalized.LastIndexOf('/');
        if (separator <= 0)
        {
            return false;
        }

        var parent = normalized[..separator].TrimEnd('/');
        return string.Equals(
            PortableBasename(parent),
            ".hermes",
            StringComparison.OrdinalIgnoreCase);
    }

    private bool IsAuthoritativeAgentHomeFile(string path, string? workingDirectory)
    {
        try
        {
            var expanded = ExpandPath(path);
            var absolute = Path.IsPathFullyQualified(expanded)
                ? Path.GetFullPath(expanded)
                : string.IsNullOrWhiteSpace(workingDirectory)
                    ? null
                    : Path.GetFullPath(expanded, Path.GetFullPath(workingDirectory));
            var parent = absolute is null ? null : Path.GetDirectoryName(absolute);
            return parent is not null
                   && _agentHomes.Any(home => string.Equals(
                       Path.TrimEndingDirectorySeparator(parent),
                       Path.TrimEndingDirectorySeparator(home),
                       _pathComparison));
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or IOException
                or NotSupportedException)
        {
            return false;
        }
    }

    private string ExpandPath(string path)
    {
        var expanded = Environment.ExpandEnvironmentVariables(path.Trim());
        if (expanded == "~")
        {
            return _userHome;
        }

        if (expanded.StartsWith("~/", StringComparison.Ordinal)
            || expanded.StartsWith("~\\", StringComparison.Ordinal))
        {
            return Path.Combine(_userHome, expanded[2..]);
        }

        return expanded;
    }

    private IEnumerable<string> ReadSafeRootsFromEnvironment()
    {
        return (Environment.GetEnvironmentVariable(SafeRootsEnvironmentVariable) ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private string ResolveExistingLinkAncestor(string absolutePath)
    {
        var full = Path.GetFullPath(absolutePath);
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root))
        {
            return full;
        }

        var cursor = root;
        var segments = full[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < segments.Length; index++)
        {
            cursor = Path.Combine(cursor, segments[index]);
            if (!File.Exists(cursor) && !Directory.Exists(cursor))
            {
                for (var remainder = index + 1; remainder < segments.Length; remainder++)
                {
                    cursor = Path.Combine(cursor, segments[remainder]);
                }

                break;
            }

            try
            {
                FileSystemInfo info = Directory.Exists(cursor)
                    ? new DirectoryInfo(cursor)
                    : new FileInfo(cursor);
                cursor = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName
                    ?? info.FullName;
            }
            catch (IOException)
            {
                cursor = Path.GetFullPath(cursor);
            }
        }

        return Path.GetFullPath(cursor);
    }

    private string CanonicalizeAbsolute(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("A non-empty absolute path is required.", nameof(path));
        }

        var expanded = Environment.ExpandEnvironmentVariables(path);
        return ResolveExistingLinkAncestor(Path.GetFullPath(expanded));
    }

    private bool IsWithin(string path, string prefix)
    {
        var canonicalPath = CanonicalizeAbsolute(path).TrimEnd(Path.DirectorySeparatorChar);
        var canonicalPrefix = CanonicalizeAbsolute(prefix).TrimEnd(Path.DirectorySeparatorChar);
        return IsWithinCanonical(canonicalPath, canonicalPrefix);
    }

    private bool IsWithinCanonical(string canonicalPath, string canonicalPrefix)
    {
        canonicalPath = canonicalPath.TrimEnd(Path.DirectorySeparatorChar);
        canonicalPrefix = canonicalPrefix.TrimEnd(Path.DirectorySeparatorChar);
        return string.Equals(canonicalPath, canonicalPrefix, _pathComparison)
            || canonicalPath.StartsWith(canonicalPrefix + Path.DirectorySeparatorChar, _pathComparison);
    }

    private bool PathsEqual(string left, string right)
    {
        return string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar),
            _pathComparison);
    }

    private bool TryGetRelativeSegments(string path, string root, out string[] segments)
    {
        if (!IsWithin(path, root))
        {
            segments = [];
            return false;
        }

        var relative = Path.GetRelativePath(root, path);
        segments = SplitSegments(relative);
        return true;
    }

    private static string[] SplitSegments(string path)
    {
        return path.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private bool SegmentEquals(string left, string right) =>
        string.Equals(left, right, _pathComparison);

    private IEqualityComparer<string> PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
}
