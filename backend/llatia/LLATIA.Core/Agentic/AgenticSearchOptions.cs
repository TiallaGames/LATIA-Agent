
using System.Collections.Generic;

namespace LLATIA.Core.Agentic;

public sealed record AgenticSearchOptions
{
    public string ModelId { get; init; } = "tialla-agentic-search";

    public int MaxIterations { get; init; } = 3;

    public int MaxToolResultChars { get; init; } = 2400;

    public int StepMaxTokens { get; init; } = 512;

    public int FinalMaxTokens { get; init; } = 1024;

    public int QuickMaxIterations { get; init; } = 1;

    public int MaxDynamicIterations { get; init; } = 6;

    public int DeepMaxIterations { get; init; } = 5;

    public int QuickToolResultChars { get; init; } = 1200;

    public int DeepToolResultChars { get; init; } = 3600;

    public int QuickStepMaxTokens { get; init; } = 256;

    public int DeepStepMaxTokens { get; init; } = 640;

    public int QuickFinalMaxTokens { get; init; } = 512;

    public int DeepFinalMaxTokens { get; init; } = 1536;

    public int ToolCallParseRetryLimit { get; init; } = 1;

    public int MaxToolCallRepairEchoChars { get; init; } = 1200;


    public string WorkspaceRoot { get; init; } = "";

    public int MaxListResults { get; init; } = 100;

    public int MaxFileMatches { get; init; } = 40;

    public int MaxFilesScanned { get; init; } = 4000;

    public int MaxDirectoryDepth { get; init; } = 16;

    public int MaxReadLines { get; init; } = 200;

    public long MaxFileBytes { get; init; } = 2 * 1024 * 1024;

    public IReadOnlyList<string> DeniedDirectoryNames { get; init; } = new[]
    {
        ".git", ".hg", ".svn", ".vs", ".idea", ".vscode",
        "node_modules", "bin", "obj", "packages", "dist", "build", "target",
        "__pycache__", ".terraform"
    };

    public IReadOnlyList<string> DeniedFilePatterns { get; init; } = new[]
    {
        "*.db", "*.sqlite", "*.sqlite3", "*.ldb", "*.log.db",
        "*.dll", "*.exe", "*.so", "*.dylib", "*.bin",
        "*.gguf", "*.safetensors", "*.onnx", "*.pt", "*.pth",
        "*.zip", "*.7z", "*.rar", "*.tar", "*.gz", "*.bz2", "*.xz",
        "*.png", "*.jpg", "*.jpeg", "*.gif", "*.webp", "*.ico", "*.bmp",
        "*.mp3", "*.wav", "*.ogg", "*.mp4", "*.mov", "*.avi", "*.mkv"
    };

    public IReadOnlyList<string> SensitiveFilePatterns { get; init; } = new[]
    {
        ".env", ".env.*", "*.env", "secrets.json", "*secret*.json", "*credential*.json",
        "*password*.json", "*token*.json", "*.secret", "*.credentials", "*.pem", "*.key", "*.pfx", "*.p12", "*.kdbx",
        "id_rsa", "id_ed25519", "local.settings.json", "nuget.config", "*.pubxml",
        "service-account*.json", "google-services.json", "firebase*.json"
    };
}
