
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Agentic;

public sealed record FileMatch(string RelativePath, int LineNumber, string Line);

public sealed record WorkspaceFileSafety(
    string? AbsolutePath,
    string RelativePath,
    bool Allowed,
    bool Sensitive,
    string Reason);

public sealed class WorkspaceFileScanner
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly AgenticSearchOptions _options;

    public string? Root { get; }

    public WorkspaceFileScanner(AgenticSearchOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        Root = NormalizeRoot(options.WorkspaceRoot);
    }

    public bool IsAvailable => Root is not null && Directory.Exists(Root);

    private static string? NormalizeRoot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root)) return null;
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            var driveRoot = Path.TrimEndingDirectorySeparator(Path.GetPathRoot(full) ?? "");
            return full.Equals(driveRoot, StringComparison.OrdinalIgnoreCase) ? null : full;
        }
        catch { return null; }
    }

    public WorkspaceFileSafety InspectPath(string? relativeOrAbsolute)
    {
        var abs = ResolveWithinRoot(relativeOrAbsolute);
        if (abs is null)
            return new WorkspaceFileSafety(null, relativeOrAbsolute ?? string.Empty, false, false, "outside workspace or invalid path");

        var rel = ToRelative(abs);
        if (IsTooDeep(rel))
            return new WorkspaceFileSafety(abs, rel, false, false, $"path exceeds max workspace depth ({_options.MaxDirectoryDepth})");

        if (HasReparsePointInPath(abs))
            return new WorkspaceFileSafety(abs, rel, false, false, "path crosses a symbolic link or junction");

        if (IsDenied(abs, rel, out var deniedReason))
            return new WorkspaceFileSafety(abs, rel, false, false, deniedReason);

        var sensitive = IsSensitive(rel, out var sensitiveReason);
        return new WorkspaceFileSafety(abs, rel, true, sensitive, sensitiveReason);
    }


    public string? ResolveWithinRoot(string? relativeOrAbsolute)
    {
        if (Root is null) return null;
        var rel = (relativeOrAbsolute ?? string.Empty).Trim().Replace('\\', '/').TrimStart('/');
        if (rel is "" or ".") return Root;

        string full;
        try { full = Path.GetFullPath(Path.Combine(Root, rel)); }
        catch { return null; }

        var rootWithSep = Root.EndsWith(Path.DirectorySeparatorChar) ? Root : Root + Path.DirectorySeparatorChar;
        var ok = full.Equals(Root, StringComparison.OrdinalIgnoreCase)
                 || full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase);
        return ok ? full : null;
    }

    private string ToRelative(string absolute)
    {
        if (Root is null) return absolute;
        var rel = Path.GetRelativePath(Root, absolute);
        return rel.Replace('\\', '/');
    }

    private bool IsTooDeep(string relativePath)
    {
        if (_options.MaxDirectoryDepth <= 0) return true;
        var rel = (relativePath ?? string.Empty).Replace('\\', '/').Trim('/');
        if (rel.Length == 0 || rel == ".") return false;
        var directoryDepth = rel.Split('/', StringSplitOptions.RemoveEmptyEntries).Length - 1;
        return directoryDepth > _options.MaxDirectoryDepth;
    }

    private bool IsDenied(string absolutePath, string relativePath, out string reason)
    {
        reason = "";
        var rel = (relativePath ?? string.Empty).Replace('\\', '/').Trim('/');
        var fileName = Path.GetFileName(absolutePath);

        var segments = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments.Take(Math.Max(0, segments.Length - 1)))
        {
            if (_options.DeniedDirectoryNames.Any(d => string.Equals(d, segment, StringComparison.OrdinalIgnoreCase)))
            {
                reason = $"directory '{segment}' is denied by workspace file policy";
                return true;
            }
        }

        foreach (var pattern in _options.DeniedFilePatterns)
        {
            if (WildcardMatch(fileName, pattern) || WildcardMatch(rel, pattern))
            {
                reason = $"file '{fileName}' is denied by workspace file policy";
                return true;
            }
        }
        return false;
    }

    private bool IsSensitive(string relativePath, out string reason)
    {
        reason = "";
        var rel = (relativePath ?? string.Empty).Replace('\\', '/').Trim('/');
        var fileName = Path.GetFileName(rel);
        foreach (var pattern in _options.SensitiveFilePatterns)
        {
            if (WildcardMatch(fileName, pattern) || WildcardMatch(rel, pattern))
            {
                reason = $"sensitive file pattern '{pattern}'";
                return true;
            }
        }
        return false;
    }

    private bool ShouldSkipForDiscovery(string absolutePath)
    {
        var rel = ToRelative(absolutePath);
        if (IsTooDeep(rel) || HasReparsePointInPath(absolutePath)) return true;
        if (IsDenied(absolutePath, rel, out _)) return true;
        if (IsSensitive(rel, out _)) return true;
        return false;
    }

    private bool HasReparsePointInPath(string absolutePath)
    {
        if (Root is null) return true;
        try
        {
            var full = Path.GetFullPath(absolutePath);
            if (!File.Exists(full) && !Directory.Exists(full))
                full = Path.GetDirectoryName(full) ?? full;
            while (!string.IsNullOrWhiteSpace(full) && !File.Exists(full) && !Directory.Exists(full))
                full = Path.GetDirectoryName(full) ?? "";
            var root = Root;
            while (!string.IsNullOrWhiteSpace(full)
                   && !full.Equals(root, StringComparison.OrdinalIgnoreCase)
                   && full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                    return true;
                full = Path.GetDirectoryName(full) ?? "";
            }
            return false;
        }
        catch { return true; }
    }

    private static bool WildcardMatch(string value, string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return false;
        value ??= string.Empty;
        var regex = "^" + Regex.Escape(pattern.Trim())
            .Replace("\\*", ".*", StringComparison.Ordinal)
            .Replace("\\?", ".", StringComparison.Ordinal) + "$";
        try { return Regex.IsMatch(value, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)); }
        catch { return false; }
    }


    public IReadOnlyList<(string RelativePath, long Bytes)> Enumerate(string? subDir, string? glob, int max)
    {
        var results = new List<(string, long)>();
        if (Root is null) return results;

        var start = ResolveWithinRoot(subDir);
        if (start is null || !Directory.Exists(start)) return results;

        var pattern = string.IsNullOrWhiteSpace(glob) ? "*" : glob.Trim();
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(start, pattern, new EnumerationOptions
            {
                RecurseSubdirectories = true,
                MaxRecursionDepth = Math.Max(0, _options.MaxDirectoryDepth),
                IgnoreInaccessible = true,
                MatchCasing = MatchCasing.CaseInsensitive,
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint
            });
        }
        catch { return results; }

        var scored = new List<(string Abs, long Bytes, DateTime Mtime)>();
        var scanned = 0;
        foreach (var f in files)
        {
            if (++scanned > _options.MaxFilesScanned) break;
            try
            {
                var fi = new FileInfo(f);
                if (ShouldSkipForDiscovery(f)) continue;
                scored.Add((f, fi.Length, fi.LastWriteTimeUtc));
            }
            catch {                              }
        }

        foreach (var item in scored.OrderByDescending(s => s.Mtime).Take(Math.Max(1, max)))
            results.Add((ToRelative(item.Abs), item.Bytes));
        return results;
    }


    public async Task<IReadOnlyList<FileMatch>> SearchAsync(
        string query, string? glob, bool isRegex, int maxMatches, CancellationToken ct)
    {
        var matches = new List<FileMatch>();
        if (Root is null || string.IsNullOrWhiteSpace(query)) return matches;

        Regex? rx = null;
        if (isRegex)
        {
            try { rx = new Regex(query, RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)); }
            catch { return matches; }
        }

        var pattern = string.IsNullOrWhiteSpace(glob) ? "*" : glob.Trim();
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(Root, pattern, new EnumerationOptions
            {
                RecurseSubdirectories = true,
                MaxRecursionDepth = Math.Max(0, _options.MaxDirectoryDepth),
                IgnoreInaccessible = true,
                MatchCasing = MatchCasing.CaseInsensitive,
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint
            });
        }
        catch { return matches; }

        var scanned = 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (matches.Count >= maxMatches) break;
            if (++scanned > _options.MaxFilesScanned) break;
            if (ShouldSkipForDiscovery(file)) continue;

            long len;
            try { len = new FileInfo(file).Length; } catch { continue; }
            if (len > _options.MaxFileBytes || LooksBinary(file)) continue;

            int lineNo = 0;
            try
            {
                using var reader = new StreamReader(file, Utf8, detectEncodingFromByteOrderMarks: false);
                string? line;
                while ((line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
                {
                    lineNo++;
                    var hit = rx is not null
                        ? rx.IsMatch(line)
                        : line.Contains(query, StringComparison.OrdinalIgnoreCase);
                    if (!hit) continue;

                    var text = line.Length > 240 ? line[..240] + " …" : line;
                    matches.Add(new FileMatch(ToRelative(file), lineNo, text.TrimEnd()));
                    if (matches.Count >= maxMatches) break;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch {                                           }
        }
        return matches;
    }


    public async Task<string> ReadSliceAsync(string relativePath, int startLine, int lineCount, CancellationToken ct, bool allowSensitive = false)
    {
        if (Root is null) return "No workspace is configured.";
        var safety = InspectPath(relativePath);
        var abs = safety.AbsolutePath;
        if (!safety.Allowed || abs is null) return $"Path '{relativePath}' was refused: {safety.Reason}.";
        if (safety.Sensitive && !allowSensitive)
            return $"File '{relativePath}' looks sensitive ({safety.Reason}) and requires explicit approval before reading.";
        if (!File.Exists(abs)) return $"File '{relativePath}' was not found.";

        long len;
        try { len = new FileInfo(abs).Length; } catch { return $"File '{relativePath}' could not be read."; }
        if (len > _options.MaxFileBytes) return $"File '{relativePath}' is too large to read ({len:n0} bytes).";

        var start = Math.Max(1, startLine);
        var take = Math.Clamp(lineCount <= 0 ? _options.MaxReadLines : lineCount, 1, _options.MaxReadLines);

        var sb = new StringBuilder();
        var current = 0;
        var emitted = 0;
        var more = false;
        try
        {
            using var reader = new StreamReader(abs, Utf8, detectEncodingFromByteOrderMarks: false);
            string? line;
            while ((line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
            {
                current++;
                if (current < start) continue;
                if (emitted >= take) { more = true; break; }
                sb.Append(current).Append(": ").Append(line).Append('\n');
                emitted++;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { return $"File '{relativePath}' could not be read (encoding or access error)."; }

        if (emitted == 0) return $"File '{relativePath}' has no content at line {start}.";

        var header = $"{relativePath} (lines {start}-{start + emitted - 1}{(more ? ", more follow — paginate with start_line" : ", end of range")}):\n";
        return header + sb.ToString().TrimEnd('\n');
    }

    private static bool LooksBinary(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            Span<byte> buf = stackalloc byte[8192];
            var read = fs.Read(buf);
            for (var i = 0; i < read; i++) if (buf[i] == 0) return true;
            return false;
        }
        catch { return true; }
    }
}
