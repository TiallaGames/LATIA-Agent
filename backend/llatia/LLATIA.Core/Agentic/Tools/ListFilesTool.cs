
using System;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Permissions;

namespace LLATIA.Core.Agentic.Tools;

public sealed class ListFilesTool : IAgenticTool
{
    private readonly WorkspaceFileScanner _scanner;
    private readonly AgenticSearchOptions _options;
    private readonly IToolPermissionService? _permissions;

    public ListFilesTool(WorkspaceFileScanner scanner, AgenticSearchOptions options, IToolPermissionService? permissions = null)
    {
        _scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _permissions = permissions;
    }

    public string Name => "list_files";

    public ToolDefinition Definition => new(
        Name,
        "List files in the local workspace (relative paths and sizes only — no contents). Use to discover "
        + "what exists before searching or reading. Recurses into subfolders.",
        new[]
        {
            new ToolParameter("glob", "string", "Filename pattern, e.g. *.cs or *.md. Default: all files."),
            new ToolParameter("subdir", "string", "Restrict to this subfolder (relative to the workspace root)."),
            new ToolParameter("max", "integer", "Max entries to return (1-200). Default 100.")
        });

    public async Task<string> InvokeAsync(JsonElement args, CancellationToken ct = default)
    {
        if (!_scanner.IsAvailable)
            return "No workspace folder is configured, so file listing is unavailable.";

        var glob = ToolArgs.GetString(args, "glob").Trim();
        var subdir = ToolArgs.GetString(args, "subdir").Trim();

        if (_permissions is not null)
        {
            var scope = subdir.Length == 0 ? "/" : subdir;
            var verdict = await _permissions.EvaluateAsync(ToolPermissionRequest.Create(
                ToolPermissionCategory.FileRead, "list_files", "List files", "folder",
                PermissionText.ShortenPath(scope), ToolRiskLevel.Low,
                reason: "List workspace files", insideWorkspace: true), ct).ConfigureAwait(false);
            if (!verdict.IsAllowed)
                return $"Permission denied: cannot list files. {verdict.Reason}";
        }

        var max = ToolArgs.GetIntClamped(args, "max", 100, 1, _options.MaxListResults);

        var entries = _scanner.Enumerate(string.IsNullOrEmpty(subdir) ? null : subdir,
                                         string.IsNullOrEmpty(glob) ? null : glob, max);
        if (entries.Count == 0)
            return $"No files matched (glob='{(glob.Length == 0 ? "*" : glob)}', subdir='{(subdir.Length == 0 ? "/" : subdir)}').";

        var sb = new StringBuilder($"{entries.Count} file(s) (newest first):\n");
        foreach (var (path, bytes) in entries)
            sb.Append("- ").Append(path).Append("  (").Append(bytes).Append(" bytes)\n");
        return sb.ToString().TrimEnd();
    }
}
