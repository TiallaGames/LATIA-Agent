
using System.Security.Cryptography;
using System.Text;

namespace LLATIA.Agent.Skills;

public sealed record BundledSkillSeedResult(
    IReadOnlyList<string> Copied,
    IReadOnlyList<string> Updated,
    int Skipped,
    IReadOnlyList<string> UserModified,
    IReadOnlyList<string> ExistingConflicts,
    IReadOnlyList<string> ShadowedByExternal,
    IReadOnlyList<string> Cleaned,
    int DescriptionFilesCopied,
    int TotalBundled,
    int TotalOptional,
    bool SkippedOptOut)
{
    public static BundledSkillSeedResult Empty(bool skippedOptOut = false)
        => new([], [], 0, [], [], [], [], 0, 0, 0, skippedOptOut);
}

public sealed class BundledSkillSeeder
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> SeedLocks = new(StringComparer.OrdinalIgnoreCase);
    public const string ManifestFileName = ".bundled_manifest";
    public const string OptOutFileName = ".no-bundled-skills";

    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private readonly string _agentHomeDirectory;
    private readonly string _skillsDirectory;

    public BundledSkillSeeder(
        string agentHomeDirectory,
        string? assetRoot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentHomeDirectory);
        _agentHomeDirectory = Path.GetFullPath(agentHomeDirectory);
        _skillsDirectory = Path.Combine(_agentHomeDirectory, "skills");
        AssetRoot = Path.GetFullPath(assetRoot ?? DefaultAssetRoot);
        BundledSourceDirectory = Path.Combine(AssetRoot, "bundled");
        OptionalSourceDirectory = Path.Combine(AssetRoot, "optional");
        ManifestPath = Path.Combine(_skillsDirectory, ManifestFileName);
    }

    public static string DefaultAssetRoot => Path.Combine(
        AppContext.BaseDirectory,
        "Assets",
        "skills");

    public string AssetRoot { get; }

    public string BundledSourceDirectory { get; }

    public string OptionalSourceDirectory { get; }

    public string ManifestPath { get; }

    public void SeedIfChanged(IEnumerable<string>? externalDirectories = null)
    {
        var generationFile = Path.Combine(AssetRoot, ".catalog-generation");
        var installedGeneration = ManifestPath + ".generation";
        lock (SeedLocks.GetOrAdd(_agentHomeDirectory, static _ => new object()))
        {
            if (!File.Exists(generationFile))
            {
                if (!File.Exists(ManifestPath)) Seed(externalDirectories);
                return;
            }
            var generation = File.ReadAllText(generationFile, Encoding.UTF8).Trim();
            if (File.Exists(installedGeneration) && File.ReadAllText(installedGeneration, Encoding.UTF8).Trim() == generation) return;
            var result = Seed(externalDirectories);
            if (!result.SkippedOptOut && result.TotalBundled > 0) WriteTextAtomic(installedGeneration, generation);
        }
    }

    public BundledSkillSeedResult Seed(
        IEnumerable<string>? externalDirectories = null)
    {
        if (File.Exists(Path.Combine(_agentHomeDirectory, OptOutFileName)))
        {
            return BundledSkillSeedResult.Empty(skippedOptOut: true);
        }

        if (!Directory.Exists(BundledSourceDirectory))
        {
            return BundledSkillSeedResult.Empty();
        }

        Directory.CreateDirectory(_skillsDirectory);
        var manifest = ReadManifest();
        var existingSkills = DiscoverSkills(_skillsDirectory).GroupBy(skill => skill.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var bundled = DiscoverSkills(BundledSourceDirectory);
        var optionalCount = Directory.Exists(OptionalSourceDirectory)
            ? DiscoverSkills(OptionalSourceDirectory).Count
            : 0;
        var bundledNames = new HashSet<string>(
            bundled.Select(skill => skill.Name),
            StringComparer.Ordinal);
        var externalNames = DiscoverExternalNames(externalDirectories);
        var copied = new List<string>();
        var updated = new List<string>();
        var userModified = new List<string>();
        var conflicts = new List<string>();
        var shadowed = new List<string>();
        var skipped = 0;

        foreach (var skill in bundled)
        {
            var destination = ResolveDestination(skill.RelativeDirectory);
            var bundledHash = DirectoryHash(skill.Directory);
            if (externalNames.Contains(skill.Name))
            {
                shadowed.Add(skill.Name);
                skipped++;
                if (Directory.Exists(destination)
                    && manifest.ContainsKey(skill.Name)
                    && string.Equals(
                        DirectoryHash(destination),
                        manifest[skill.Name],
                        StringComparison.Ordinal))
                {
                    SafeDeleteTree(destination);
                    manifest.Remove(skill.Name);
                }

                continue;
            }

            if (!manifest.TryGetValue(skill.Name, out var originHash))
            {
                if (Directory.Exists(destination))
                {
                    skipped++;
                    var existingHash = DirectoryHash(destination);
                    if (string.Equals(existingHash, bundledHash, StringComparison.Ordinal))
                    {
                        manifest[skill.Name] = bundledHash;
                    }
                    else
                    {
                        conflicts.Add(skill.Name);
                    }
                }
                else
                {
                    if (existingSkills.ContainsKey(skill.Name))
                    {
                        conflicts.Add(skill.Name);
                        skipped++;
                        continue;
                    }
                    CopyDirectory(skill.Directory, destination);
                    copied.Add(skill.Name);
                    manifest[skill.Name] = bundledHash;
                }

                continue;
            }

            if (!Directory.Exists(destination))
            {
                existingSkills.TryGetValue(skill.Name, out var previous);
                if (previous is not null)
                {
                    if (!string.Equals(DirectoryHash(previous.Directory), originHash, StringComparison.Ordinal))
                    {
                        userModified.Add(skill.Name);
                        continue;
                    }
                    CopyDirectory(skill.Directory, destination);
                    SafeDeleteTree(previous.Directory);
                    manifest[skill.Name] = bundledHash;
                    updated.Add(skill.Name);
                    continue;
                }
                skipped++;
                continue;
            }

            var userHash = DirectoryHash(destination);
            if (originHash.Length == 0)
            {
                manifest[skill.Name] = userHash;
                skipped++;
                continue;
            }

            if (!string.Equals(userHash, originHash, StringComparison.Ordinal))
            {
                userModified.Add(skill.Name);
                continue;
            }

            if (string.Equals(bundledHash, originHash, StringComparison.Ordinal))
            {
                skipped++;
                continue;
            }

            ReplaceDirectory(skill.Directory, destination);
            manifest[skill.Name] = bundledHash;
            updated.Add(skill.Name);
        }

        var cleaned = manifest.Keys
            .Where(name => !bundledNames.Contains(name))
            .Order(StringComparer.Ordinal)
            .ToArray();
        foreach (var name in cleaned)
        {
            manifest.Remove(name);
        }

        var descriptions = CopyMissingDescriptions();
        WriteManifest(manifest);
        return new BundledSkillSeedResult(
            copied,
            updated,
            skipped,
            userModified,
            conflicts,
            shadowed,
            cleaned,
            descriptions,
            bundled.Count,
            optionalCount,
            SkippedOptOut: false);
    }

    public static IReadOnlyList<string> DiscoverNames(string sourceDirectory)
        => Directory.Exists(sourceDirectory)
            ? DiscoverSkills(Path.GetFullPath(sourceDirectory))
                .Select(skill => skill.Name)
                .ToArray()
            : [];

    private static IReadOnlyList<SeedSkill> DiscoverSkills(string sourceRoot)
    {
        var result = new List<SeedSkill>();
        foreach (var skillFile in EnumerateFilesSafe(sourceRoot)
                     .Where(path => string.Equals(
                         Path.GetFileName(path),
                         "SKILL.md",
                         StringComparison.Ordinal))
                     .Order(PathComparer))
        {
            var skillDirectory = Path.GetDirectoryName(skillFile)!;
            var relative = Path.GetRelativePath(sourceRoot, skillDirectory);
            if (relative == "." || !IsStrictlyWithin(skillDirectory, sourceRoot))
            {
                continue;
            }

            result.Add(new SeedSkill(
                ReadSkillName(skillFile, Path.GetFileName(skillDirectory)),
                skillDirectory,
                relative));
        }

        return result
            .OrderBy(skill => skill.Name, StringComparer.Ordinal)
            .ThenBy(skill => skill.RelativeDirectory, StringComparer.Ordinal)
            .ToArray();
    }

    private static HashSet<string> DiscoverExternalNames(
        IEnumerable<string>? externalDirectories)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rootValue in externalDirectories ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(rootValue))
            {
                continue;
            }

            var root = Path.GetFullPath(rootValue);
            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (var skill in DiscoverSkills(root))
            {
                result.Add(skill.Name);
                result.Add(Path.GetFileName(skill.Directory));
            }
        }

        return result;
    }

    private Dictionary<string, string> ReadManifest()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(ManifestPath))
        {
            return result;
        }

        try
        {
            foreach (var rawLine in File.ReadAllLines(ManifestPath, Encoding.UTF8))
            {
                var line = rawLine.Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                var separator = line.IndexOf(':');
                if (separator < 0)
                {
                    result[line] = string.Empty;
                    continue;
                }

                var name = line[..separator].Trim();
                if (name.Length > 0)
                {
                    result[name] = line[(separator + 1)..].Trim();
                }
            }
        }
        catch (IOException)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        return result;
    }

    private void WriteManifest(IReadOnlyDictionary<string, string> manifest)
    {
        var content = string.Join(
            '\n',
            manifest.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => $"{pair.Key}:{pair.Value}")) + "\n";
        WriteTextAtomic(ManifestPath, content);
    }

    private int CopyMissingDescriptions()
    {
        var copied = 0;
        foreach (var source in EnumerateFilesSafe(BundledSourceDirectory)
                     .Where(path => string.Equals(
                         Path.GetFileName(path),
                         "DESCRIPTION.md",
                         StringComparison.Ordinal))
                     .Order(PathComparer))
        {
            var relative = Path.GetRelativePath(BundledSourceDirectory, source);
            var destination = ResolveDestination(relative);
            if (File.Exists(destination))
            {
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source, destination, overwrite: false);
            copied++;
        }

        return copied;
    }

    private string ResolveDestination(string relativePath)
    {
        if (Path.IsPathRooted(relativePath)
            || relativePath.Split(
                    [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                    StringSplitOptions.RemoveEmptyEntries)
                .Any(segment => segment == ".."))
        {
            throw new InvalidDataException($"Unsafe bundled skill path: {relativePath}");
        }

        var destination = Path.GetFullPath(Path.Combine(_skillsDirectory, relativePath));
        if (!IsStrictlyWithin(destination, _skillsDirectory))
        {
            throw new InvalidDataException($"Bundled skill path escapes AgentHome/skills: {relativePath}");
        }

        return destination;
    }

    private void ReplaceDirectory(string source, string destination)
    {
        var parent = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(parent);
        var staging = destination + $".seed.{Guid.NewGuid():N}";
        var backup = destination + ".bak";
        if (Directory.Exists(staging))
        {
            SafeDeleteTree(staging);
        }

        CopyDirectory(source, staging);
        if (Directory.Exists(backup))
        {
            SafeDeleteTree(backup);
        }

        Directory.Move(destination, backup);
        try
        {
            Directory.Move(staging, destination);
        }
        catch
        {
            if (Directory.Exists(staging))
            {
                SafeDeleteTree(staging);
            }

            if (!Directory.Exists(destination) && Directory.Exists(backup))
            {
                Directory.Move(backup, destination);
            }

            throw;
        }

        try
        {
            SafeDeleteTree(backup);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        var fullSource = Path.GetFullPath(source);
        var fullDestination = Path.GetFullPath(destination);
        if (Directory.Exists(fullDestination))
        {
            throw new IOException($"Destination already exists: {fullDestination}");
        }

        Directory.CreateDirectory(fullDestination);
        var pending = new Stack<(DirectoryInfo Source, string Destination)>();
        pending.Push((new DirectoryInfo(fullSource), fullDestination));
        try
        {
            while (pending.TryPop(out var item))
            {
                foreach (var entry in item.Source.GetFileSystemInfos()
                             .OrderBy(value => value.Name, StringComparer.Ordinal))
                {
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        throw new InvalidDataException(
                            $"Bundled skill assets must not contain links: {entry.FullName}");
                    }

                    var target = Path.Combine(item.Destination, entry.Name);
                    if (entry is DirectoryInfo child)
                    {
                        Directory.CreateDirectory(target);
                        pending.Push((child, target));
                    }
                    else if (entry is FileInfo file)
                    {
                        File.Copy(file.FullName, target, overwrite: false);
                    }
                }
            }
        }
        catch
        {
            if (Directory.Exists(fullDestination))
            {
                DeleteTreeUnchecked(fullDestination);
            }

            throw;
        }
    }

    private void SafeDeleteTree(string path)
    {
        var target = Path.GetFullPath(path);
        if (!IsStrictlyWithin(target, _skillsDirectory))
        {
            throw new InvalidOperationException(
                $"Refusing to delete '{target}': not strictly under '{_skillsDirectory}'.");
        }

        DeleteTreeUnchecked(target);
    }

    private static void DeleteTreeUnchecked(string root)
    {
        if (!Directory.Exists(root))
        {
            return;
        }

        var directory = new DirectoryInfo(root);
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            directory.Delete();
            return;
        }

        foreach (var entry in directory.GetFileSystemInfos())
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                entry.Delete();
            }
            else if (entry is DirectoryInfo child)
            {
                DeleteTreeUnchecked(child.FullName);
            }
            else
            {
                entry.Attributes &= ~FileAttributes.ReadOnly;
                entry.Delete();
            }
        }

        directory.Attributes &= ~FileAttributes.ReadOnly;
        directory.Delete();
    }

    private static string DirectoryHash(string directory)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        foreach (var file in EnumerateFilesSafe(directory).Order(PathComparer))
        {
            var relative = Path.GetRelativePath(directory, file);
            hash.AppendData(Encoding.UTF8.GetBytes(relative));
            using var stream = new FileStream(
                file,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                81920,
                FileOptions.SequentialScan);
            var buffer = new byte[81920];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                hash.AppendData(buffer.AsSpan(0, read));
            }
        }

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static IReadOnlyList<string> EnumerateFilesSafe(string root)
    {
        var result = new List<string>();
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(Path.GetFullPath(root)));
        while (pending.TryPop(out var directory))
        {
            foreach (var entry in directory.GetFileSystemInfos()
                         .OrderBy(value => value.Name, StringComparer.Ordinal))
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    continue;
                }

                if (entry is DirectoryInfo child)
                {
                    pending.Push(child);
                }
                else if (entry is FileInfo file)
                {
                    result.Add(file.FullName);
                }
            }
        }

        return result;
    }

    private static string ReadSkillName(string skillFile, string fallback)
    {
        try
        {
            using var reader = new StreamReader(skillFile, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var inFrontmatter = false;
            var characters = 0;
            while (reader.ReadLine() is { } line && characters < 4000)
            {
                characters += line.Length + 1;
                var trimmed = line.Trim();
                if (trimmed == "---")
                {
                    if (inFrontmatter)
                    {
                        break;
                    }

                    inFrontmatter = true;
                    continue;
                }

                if (inFrontmatter && trimmed.StartsWith("name:", StringComparison.Ordinal))
                {
                    var value = trimmed[5..].Trim().Trim('\'', '"');
                    return value.Length == 0 ? fallback : value;
                }
            }
        }
        catch (IOException)
        {
        }

        return fallback;
    }

    private static void WriteTextAtomic(string path, string content)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(
            directory,
            $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(
                       temporary,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       4096,
                       FileOptions.WriteThrough))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true))
            {
                writer.Write(content);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private static bool IsStrictlyWithin(string path, string root)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
        return relative != "."
            && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !Path.IsPathRooted(relative);
    }

    private sealed record SeedSkill(
        string Name,
        string Directory,
        string RelativeDirectory);
}
