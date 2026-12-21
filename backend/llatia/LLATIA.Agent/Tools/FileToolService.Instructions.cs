using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Sandbox;
using LLATIA.Agent.Security;

namespace LLATIA.Agent.Tools;

public sealed partial class FileToolService
{
    private const int MaximumDiscoveredInstructionCharacters = 32_000;
    private const int MaximumInstructionSessions = 512;
    private const int MaximumInstructionFilesPerSession = 128;
    private static readonly string[] InstructionNames = [".llatia.md", "LLATIA.md", "AGENTS.md", "agents.md", ".hermes.md", "HERMES.md", "CLAUDE.md", "claude.md"];
    private readonly object _instructionGate = new();
    private readonly Dictionary<string, HashSet<string>> _discoveredInstructions = new(StringComparer.Ordinal);
    private readonly Queue<string> _instructionSessions = new();

    private async Task<JsonArray?> DiscoverInstructionsAsync(string file, ToolExecutionContext context, SandboxLease lease, CancellationToken ct)
    {
        var root = _safety.ResolvePath(context.SandboxRoot, context.WorkingDirectory);
        var target = _safety.ResolvePath(file, context.WorkingDirectory);
        var directory = Path.GetDirectoryName(target);
        if (directory is null || !IsWithinInstructionRoot(root, directory)) return null;
        var directories = new Stack<string>();
        var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var broadRoot = PathComparer.Equals(root, Path.GetPathRoot(root))
                        || (!string.IsNullOrWhiteSpace(userHome) && IsWithinInstructionRoot(root, userHome));
        while (!PathComparer.Equals(directory, root))
        {
            directories.Push(directory);
            if (broadRoot || directories.Count >= 32) break;
            directory = Path.GetDirectoryName(directory);
            if (directory is null || !IsWithinInstructionRoot(root, directory)) break;
        }
        var result = new JsonArray();
        var remaining = MaximumDiscoveredInstructionCharacters;
        foreach (var candidateDirectory in directories)
        {
            foreach (var name in InstructionNames)
            {
                ct.ThrowIfCancellationRequested();
                var candidate = Path.Combine(candidateDirectory, name);
                try
                {
                    if (!File.Exists(candidate) || File.GetAttributes(candidate).HasFlag(FileAttributes.ReparsePoint)) continue;
                    var resolved = _safety.ResolvePath(candidate, context.WorkingDirectory);
                    if (!IsWithinInstructionRoot(root, resolved) || _safety.GetReadBlockError(candidate, resolved) is not null) continue;
                    resolved = AuthorizeFilePath(context, resolved, ExecutionPathAccess.Read, lease);
                    using var guard = SafePathOperationGuard.OpenExistingFile(lease, resolved, FileAccess.Read);
                    using var reader = new StreamReader(guard.Stream, StrictUtf8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                    var buffer = new char[remaining + 1];
                    var length = await reader.ReadBlockAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                    var content = new string(buffer, 0, Math.Min(length, remaining)).Trim();
                    if (content.Length == 0) continue;
                    var findings = PromptThreatScanner.Scan(content, PromptThreatScope.Context);
                    if (findings.Count > 0) content = $"[BLOCKED: {name} contained potential prompt injection ({string.Join(", ", findings)}). Content not loaded.]";
                    else if (length > remaining) content += "\n[Directory instructions truncated; use read_file to inspect the complete file.]";
                    var identity = resolved + ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
                    if (RememberInstructions(context.SessionId + "\n" + root, identity))
                    {
                        result.Add(new JsonObject { ["path"] = Path.GetRelativePath(root, resolved), ["scope"] = Path.GetRelativePath(root, candidateDirectory), ["content"] = content });
                        remaining -= Math.Min(remaining, content.Length);
                    }
                    break;
                }
                catch (Exception error) when (IsExpectedFileException(error) || error is DecoderFallbackException)
                {
                }
            }
            if (remaining <= 0) break;
        }
        return result.Count == 0 ? null : result;
    }

    private bool RememberInstructions(string session, string identity)
    {
        lock (_instructionGate)
        {
            if (!_discoveredInstructions.TryGetValue(session, out var files))
            {
                if (_discoveredInstructions.Count >= MaximumInstructionSessions)
                    _discoveredInstructions.Remove(_instructionSessions.Dequeue());
                _discoveredInstructions[session] = files = new HashSet<string>(StringComparer.Ordinal);
                _instructionSessions.Enqueue(session);
            }
            return files.Count < MaximumInstructionFilesPerSession && files.Add(identity);
        }
    }

    private static bool IsWithinInstructionRoot(string root, string target)
    {
        var relative = Path.GetRelativePath(root, target);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }
}
