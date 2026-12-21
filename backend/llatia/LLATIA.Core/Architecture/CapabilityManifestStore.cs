
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LLATIA.Core.Architecture;

public sealed record ManifestLoadResult(CapabilityManifest Manifest, string? ResolvedPath, IReadOnlyList<string> Errors)
{
    public bool Loaded => ResolvedPath is not null && Errors.Count == 0;
}

public static class CapabilityManifestStore
{
    public const string RelativePath = "config/architecture/capability-manifest.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static ManifestLoadResult Parse(string json, string? sourcePath = null)
    {
        try
        {
            var manifest = JsonSerializer.Deserialize<CapabilityManifest>(json, JsonOptions);
            return manifest is null
                ? new ManifestLoadResult(new CapabilityManifest(), sourcePath, new[] { "manifest deserialized to null" })
                : new ManifestLoadResult(manifest, sourcePath, Array.Empty<string>());
        }
        catch (Exception ex)
        {
            return new ManifestLoadResult(new CapabilityManifest(), sourcePath,
                new[] { $"manifest parse failed: {ex.GetType().Name}" });
        }
    }

    public static ManifestLoadResult LoadFile(string path)
    {
        try
        {
            if (!File.Exists(path))
                return new ManifestLoadResult(new CapabilityManifest(), null, new[] { "manifest file not found" });
            return Parse(File.ReadAllText(path), Path.GetFullPath(path));
        }
        catch (Exception ex)
        {
            return new ManifestLoadResult(new CapabilityManifest(), null,
                new[] { $"manifest read failed: {ex.GetType().Name}" });
        }
    }

    public static ManifestLoadResult LoadDefault(string? baseDirectory = null)
    {
        var path = ResolvePath(baseDirectory);
        return path is null
            ? new ManifestLoadResult(new CapabilityManifest(), null, new[] { "manifest not found near base directory" })
            : LoadFile(path);
    }

    public static string? ResolvePath(string? baseDirectory = null)
    {
        try
        {
            var dir = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
            var current = new DirectoryInfo(dir);
            var relative = RelativePath.Replace('/', Path.DirectorySeparatorChar);
            for (var i = 0; i < 7 && current is not null; i++, current = current.Parent)
            {
                var candidate = Path.Combine(current.FullName, relative);
                if (File.Exists(candidate)) return candidate;
            }
        }
        catch {                                 }
        return null;
    }

    public static string Serialize(CapabilityManifest manifest)
        => JsonSerializer.Serialize(manifest, new JsonSerializerOptions(JsonOptions) { WriteIndented = true });

    public static string? ResolveDocFile(string repoRelativeFile, string? baseDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(repoRelativeFile)) return null;
        try
        {
            var dir = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
            var current = new DirectoryInfo(dir);
            var relative = repoRelativeFile.Replace('/', Path.DirectorySeparatorChar);
            for (var i = 0; i < 7 && current is not null; i++, current = current.Parent)
            {
                var candidate = Path.Combine(current.FullName, relative);
                if (File.Exists(candidate)) return candidate;
            }
        }
        catch { }
        return null;
    }
}
