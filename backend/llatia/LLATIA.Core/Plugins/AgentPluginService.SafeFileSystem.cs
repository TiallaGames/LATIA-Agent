using LLATIA.Core.Agents;

namespace LLATIA.Core.Plugins;

public sealed partial class AgentPluginService
{
    private enum ManagedDirectoryKind
    {
        LegacyPackage,
        DigestPackage,
        Staging,
        Trash,
        PluginSkills,
    }

    private string? MoveToTrash(string directory, string pluginId)
    {
        var destination = Path.Combine(
            _trashDir,
            "uninstall",
            $"{SafePathToken(pluginId)}-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}");
        return TryMoveManagedDirectory(directory, destination, out _) ? destination : null;
    }

    private string? MoveToRollback(string directory, string pluginId, string version)
    {
        var destination = Path.Combine(
            _trashDir,
            "rollback",
            $"{SafePathToken(pluginId)}-{SafePathToken(version)}-{Guid.NewGuid():N}");
        return TryMoveManagedDirectory(directory, destination, out _) ? destination : null;
    }

    private bool TryDeleteDir(string directory) =>
        TryDeleteDir(directory, out _);

    private bool TryDeleteDir(string directory, out string? error)
    {
        error = null;
        if (!TryClassifyManagedDirectory(directory, mustExist: true, out _, out var source, out error)
            || !ValidateTreeAndAncestors(source, out error))
        {
            return false;
        }

        var tombstone = Path.Combine(_trashDir, "delete", Guid.NewGuid().ToString("N"));
        if (!TryMoveManagedDirectory(source, tombstone, out error))
        {
            return false;
        }
        return TryDeleteTreeWithoutFollowingLinks(tombstone, out error);
    }

    private bool TryMoveManagedDirectory(string source, string destination, out string? error)
    {
        error = null;
        if (!TryClassifyManagedDirectory(source, mustExist: true, out _, out var sourceFull, out error)
            || !TryClassifyManagedDirectory(destination, mustExist: false, out _, out var destinationFull, out error))
        {
            return false;
        }
        if (Directory.Exists(destinationFull) || File.Exists(destinationFull))
        {
            error = "managed destination already exists";
            return false;
        }
        if (!string.Equals(Path.GetPathRoot(sourceFull), Path.GetPathRoot(destinationFull), StringComparison.OrdinalIgnoreCase))
        {
            error = "managed move must remain on the same volume";
            return false;
        }
        if (!ValidateTreeAndAncestors(sourceFull, out error)
            || !PrepareManagedDestinationParent(destinationFull, out error))
        {
            return false;
        }

        try
        {
            Directory.Move(sourceFull, destinationFull);
            if (!ValidateTreeAndAncestors(destinationFull, out error))
            {
                return false;
            }
            return true;
        }
        catch (Exception exception)
        {
            error = SecretRedactor.Redact(exception.GetType().Name);
            return false;
        }
    }

    private bool PrepareManagedCopyDestination(string destination, out string? error)
    {
        if (!TryClassifyManagedDirectory(destination, mustExist: false, out var kind, out var full, out error)
            || kind is not (ManagedDirectoryKind.Staging or ManagedDirectoryKind.PluginSkills))
        {
            error ??= "copy destination is outside a private managed root";
            return false;
        }
        if (!PrepareManagedDestinationParent(full, out error))
        {
            return false;
        }
        try
        {
            Directory.CreateDirectory(full);
            return ValidateTreeAndAncestors(full, out error);
        }
        catch (Exception exception)
        {
            error = SecretRedactor.Redact(exception.GetType().Name);
            return false;
        }
    }

    private bool PrepareManagedDestinationParent(string destination, out string? error)
    {
        error = null;
        var parent = Path.GetDirectoryName(destination);
        if (string.IsNullOrWhiteSpace(parent))
        {
            error = "managed destination has no parent";
            return false;
        }
        try
        {
            Directory.CreateDirectory(parent);
            return ValidateDirectoryChain(parent, out error);
        }
        catch (Exception exception)
        {
            error = SecretRedactor.Redact(exception.GetType().Name);
            return false;
        }
    }

    private bool TryClassifyManagedDirectory(
        string path,
        bool mustExist,
        out ManagedDirectoryKind kind,
        out string full,
        out string? error)
    {
        kind = default;
        full = string.Empty;
        error = null;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (mustExist && !Directory.Exists(full))
            {
                error = "managed directory does not exist";
                return false;
            }

            if (TryRelativeSegments(_packagesDir, full, out var packageParts)
                && packageParts.Length == 2
                && IsSafePathSegment(packageParts[0])
                && IsDigestAddressedLeaf(packageParts[1]))
            {
                kind = ManagedDirectoryKind.DigestPackage;
                return true;
            }
            if (TryRelativeSegments(_stagingDir, full, out var stagingParts)
                && stagingParts.Length == 1
                && IsSafePathSegment(stagingParts[0]))
            {
                kind = ManagedDirectoryKind.Staging;
                return true;
            }
            if (TryRelativeSegments(_trashDir, full, out var trashParts)
                && trashParts.Length is >= 1 and <= 4
                && trashParts.All(IsSafePathSegment))
            {
                kind = ManagedDirectoryKind.Trash;
                return true;
            }
            if (TryRelativeSegments(_pluginSkillsRoot, full, out var skillParts)
                && skillParts.Length == 1
                && IsSafePathSegment(skillParts[0]))
            {
                kind = ManagedDirectoryKind.PluginSkills;
                return true;
            }
            if (TryRelativeSegments(_managedDir, full, out var legacyParts)
                && legacyParts.Length == 1
                && !legacyParts[0].StartsWith(".", StringComparison.Ordinal)
                && IsSafePathSegment(legacyParts[0]))
            {
                kind = ManagedDirectoryKind.LegacyPackage;
                return true;
            }
        }
        catch (Exception exception)
        {
            error = SecretRedactor.Redact(exception.GetType().Name);
            return false;
        }
        error = "path is not an exact managed plugin directory";
        return false;
    }

    private bool ValidateTreeAndAncestors(string directory, out string? error)
    {
        error = null;
        if (!ValidateDirectoryChain(directory, out error))
        {
            return false;
        }
        try
        {
            var pending = new Stack<string>();
            pending.Push(directory);
            while (pending.Count > 0)
            {
                var current = pending.Pop();
                foreach (var entry in Directory.EnumerateFileSystemEntries(current, "*", SearchOption.TopDirectoryOnly))
                {
                    var attributes = File.GetAttributes(entry);
                    var info = (attributes & FileAttributes.Directory) != 0
                        ? (FileSystemInfo)new DirectoryInfo(entry)
                        : new FileInfo(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null)
                    {
                        error = "managed directory contains a link or reparse point";
                        return false;
                    }
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        pending.Push(entry);
                    }
                }
            }
            return true;
        }
        catch (Exception exception)
        {
            error = SecretRedactor.Redact(exception.GetType().Name);
            return false;
        }
    }

    private bool ValidateDirectoryChain(string directory, out string? error)
    {
        error = null;
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var roots = new[] { _packagesDir, _stagingDir, _trashDir, _pluginSkillsRoot, _managedDir }
            .Select(Path.GetFullPath)
            .OrderByDescending(root => root.Length);
        var root = roots.FirstOrDefault(candidate => IsUnder(candidate, full));
        if (root is null)
        {
            error = "managed path escaped all allowed roots";
            return false;
        }
        try
        {
            var current = Path.TrimEndingDirectorySeparator(root);
            PluginPackageSignatureVerifier.EnsureNoReparseAncestorChain(current);
            if (!IsDirectoryWithoutLinks(current))
            {
                error = "managed root is a link or reparse point";
                return false;
            }
            var relative = Path.GetRelativePath(current, full);
            if (relative == ".") return true;
            foreach (var segment in relative.Split(
                         new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                if (!IsSafePathSegment(segment))
                {
                    error = "managed path contains an unsafe segment";
                    return false;
                }
                current = Path.Combine(current, segment);
                if (Directory.Exists(current) && !IsDirectoryWithoutLinks(current))
                {
                    error = "managed path traverses a link or reparse point";
                    return false;
                }
            }
            return true;
        }
        catch (Exception exception)
        {
            error = SecretRedactor.Redact(exception.GetType().Name);
            return false;
        }
    }

    private bool TryDeleteTreeWithoutFollowingLinks(string directory, out string? error)
    {
        error = null;
        if (!TryClassifyManagedDirectory(directory, mustExist: true, out ManagedDirectoryKind kind, out var full, out error)
            || kind != ManagedDirectoryKind.Trash
            || !ValidateTreeAndAncestors(full, out error))
        {
            return false;
        }
        try
        {
            var files = new List<string>();
            var directories = new List<string>();
            var pending = new Stack<string>();
            pending.Push(full);
            while (pending.Count > 0)
            {
                var current = pending.Pop();
                directories.Add(current);
                foreach (var entry in Directory.EnumerateFileSystemEntries(current, "*", SearchOption.TopDirectoryOnly))
                {
                    var attributes = File.GetAttributes(entry);
                    var info = (attributes & FileAttributes.Directory) != 0
                        ? (FileSystemInfo)new DirectoryInfo(entry)
                        : new FileInfo(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null)
                    {
                        error = "delete tombstone contains a link or reparse point";
                        return false;
                    }
                    if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                    else files.Add(entry);
                }
            }
            foreach (var file in files)
            {
                File.SetAttributes(file, FileAttributes.Normal);
                File.Delete(file);
            }
            foreach (var item in directories.OrderByDescending(path => path.Length))
            {
                File.SetAttributes(item, FileAttributes.Directory);
                Directory.Delete(item, recursive: false);
            }
            return true;
        }
        catch (Exception exception)
        {
            error = SecretRedactor.Redact(exception.GetType().Name);
            return false;
        }
    }

    private void MarkPackageReadOnly(string directory)
    {
        if (!TryClassifyManagedDirectory(directory, mustExist: true, out ManagedDirectoryKind kind, out var full, out _)
            || kind != ManagedDirectoryKind.DigestPackage
            || !ValidateTreeAndAncestors(full, out _))
        {
            throw new InvalidDataException("Only a validated digest package can be marked read-only.");
        }
        var pending = new Stack<string>();
        pending.Push(full);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(current, "*", SearchOption.TopDirectoryOnly))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                else File.SetAttributes(entry, attributes | FileAttributes.ReadOnly);
            }
        }
    }

    private static bool TryRelativeSegments(string root, string path, out string[] segments)
    {
        segments = [];
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!IsUnder(rootFull, path) || string.Equals(rootFull, path, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var relative = Path.GetRelativePath(rootFull, path);
        segments = relative.Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);
        return segments.Length > 0 && segments.All(IsSafePathSegment);
    }

    private static bool IsSafePathSegment(string segment) =>
        !string.IsNullOrWhiteSpace(segment)
        && segment is not "." and not ".."
        && !segment.Contains(':', StringComparison.Ordinal)
        && segment.All(character => char.IsLetterOrDigit(character)
                                    || character is '.' or '-' or '_');

    private static bool IsDigestAddressedLeaf(string leaf)
    {
        var separator = leaf.LastIndexOf('-');
        return separator > 0
               && leaf.Length - separator - 1 == 16
               && leaf[(separator + 1)..].All(Uri.IsHexDigit)
               && IsSafePathSegment(leaf);
    }

    private static bool IsDirectoryWithoutLinks(string path)
    {
        var info = new DirectoryInfo(path);
        return info.Exists
               && (info.Attributes & FileAttributes.ReparsePoint) == 0
               && info.LinkTarget is null;
    }

    private static string SafePathToken(string value)
    {
        var token = string.Concat((value ?? string.Empty).Select(character =>
            char.IsLetterOrDigit(character) || character is '.' or '-' or '_' ? character : '-'));
        return string.IsNullOrWhiteSpace(token) ? "unknown" : token;
    }
}
