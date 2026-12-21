
using System;
using System.Collections.Generic;
using System.IO;

namespace LLATIA.Core.Configuration;

public static class ConfigurationPathSafety
{
    public static IReadOnlySet<string> ProtectedFileExtensions { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".db", ".sqlite", ".litedb", ".exe", ".dll", ".so", ".dylib", ".gguf", ".bin", ".safetensors",
        ".json", ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".ico", ".zip", ".7z",
    };

    public static bool HasTraversal(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        foreach (var seg in path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
            if (seg == "..") return true;
        return false;
    }

    public static bool LooksLikeFileNotFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var ext = Path.GetExtension(path);
            if (!string.IsNullOrEmpty(ext) && ProtectedFileExtensions.Contains(ext)) return true;
            return File.Exists(path);
        }
        catch { return false; }
    }
}
