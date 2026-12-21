
using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Permissions;

namespace LLATIA.Core.Agentic.Tools;

public sealed class ReadFileTool : IAgenticTool
{
    private readonly WorkspaceFileScanner _scanner;
    private readonly AgenticSearchOptions _options;
    private readonly IToolPermissionService? _permissions;

    public ReadFileTool(WorkspaceFileScanner scanner, AgenticSearchOptions options, IToolPermissionService? permissions = null)
    {
        _scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _permissions = permissions;
    }

    public string Name => "read_file";

    public ToolDefinition Definition => new(
        Name,
        "Read a bounded, line-numbered window of one workspace file. Reads from start_line for up to "
        + "line_count lines (capped). For more, call again with a higher start_line. Prefer search_files "
        + "first to find the exact location, then read just that window.",
        new[]
        {
            new ToolParameter("path", "string", "Workspace-relative file path (as returned by list_files/search_files).", Required: true),
            new ToolParameter("start_line", "integer", "1-based line to start at. Default 1."),
            new ToolParameter("line_count", "integer", $"Lines to read (1-{_options.MaxReadLines}). Default {_options.MaxReadLines}.")
        });

    public async Task<string> InvokeAsync(JsonElement args, CancellationToken ct = default)
    {
        if (!_scanner.IsAvailable)
            return "No workspace folder is configured, so reading files is unavailable.";

        var path = ToolArgs.GetString(args, "path").Trim();
        if (path.Length == 0) return "read_file: 'path' is required.";

        var safety = _scanner.InspectPath(path);
        if (!safety.Allowed)
            return $"Path '{path}' was refused: {safety.Reason}.";

        var allowSensitive = false;
        if (_permissions is not null)
        {
            var verdict = await _permissions.EvaluateAsync(ToolPermissionRequest.Create(
                ToolPermissionCategory.FileRead, "read_file", safety.Sensitive ? "Read sensitive file" : "Read file",
                safety.Sensitive ? "sensitive file" : "file",
                PermissionText.ShortenPath(safety.RelativePath),
                safety.Sensitive ? ToolRiskLevel.Critical : ToolRiskLevel.Low,
                reason: safety.Sensitive ? $"Read a sensitive workspace file ({safety.Reason})" : "Read a workspace file",
                insideWorkspace: true), ct).ConfigureAwait(false);
            if (!verdict.IsAllowed)
                return $"Permission denied: cannot read '{path}'. {verdict.Reason}";
            allowSensitive = safety.Sensitive;
        }
        else if (safety.Sensitive)
        {
            return $"File '{path}' looks sensitive ({safety.Reason}) and cannot be read without the permission service.";
        }

        var startLine = ToolArgs.GetInt(args, "start_line", 1);
        var lineCount = ToolArgs.GetIntClamped(args, "line_count", _options.MaxReadLines, 1, _options.MaxReadLines);

        return await _scanner.ReadSliceAsync(path, startLine, lineCount, ct, allowSensitive).ConfigureAwait(false);
    }
}
