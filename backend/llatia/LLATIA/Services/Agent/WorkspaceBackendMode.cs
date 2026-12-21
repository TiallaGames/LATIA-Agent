using System;
using System.IO;

namespace LLATIA.Services.Agent;

public sealed record WorkspaceBackendOptions(string Token, string ReadyFile, int ParentPid);

public static class WorkspaceBackendMode
{
    public static bool Requested { get; } = Array.Exists(Environment.GetCommandLineArgs(),
        value => string.Equals(value, "--workspace-backend", StringComparison.OrdinalIgnoreCase));

    public static WorkspaceBackendOptions? ReadOptions()
    {
        if (!Requested) return null;
        var token = Environment.GetEnvironmentVariable("LLATIA_WORKSPACE_TOKEN");
        Environment.SetEnvironmentVariable("LLATIA_WORKSPACE_TOKEN", null);
        var readyFile = Environment.GetEnvironmentVariable("LLATIA_WORKSPACE_READY_FILE");
        if (token is not { Length: >= 32 } || string.IsNullOrWhiteSpace(readyFile)
            || !Path.IsPathFullyQualified(readyFile)
            || !int.TryParse(Environment.GetEnvironmentVariable("LLATIA_WORKSPACE_PARENT"), out var parent)
            || parent <= 0 || parent == Environment.ProcessId)
            return null;
        return new WorkspaceBackendOptions(token, Path.GetFullPath(readyFile), parent);
    }
}
