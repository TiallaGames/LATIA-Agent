using System;
using System.IO;

namespace LLATIA.Services;

public static class BackendStoragePaths
{
    private static string? OverrideRoot
    {
        get
        {
            var value = Environment.GetEnvironmentVariable("LLATIA_DATA_ROOT");
            if (string.IsNullOrWhiteSpace(value)) return null;
            if (!Path.IsPathFullyQualified(value)) throw new InvalidOperationException("LLATIA_DATA_ROOT must be an absolute directory.");
            return Path.GetFullPath(value);
        }
    }

    public static bool IsIsolated => OverrideRoot is not null;
    public static string DocumentsDirectory => OverrideRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "LLATIA");
    public static string ApplicationDirectory => OverrideRoot is { } root ? Path.Combine(root, "application") : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LLATIA");
}
