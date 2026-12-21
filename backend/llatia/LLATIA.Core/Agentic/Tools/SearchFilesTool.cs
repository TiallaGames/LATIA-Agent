
using System;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Permissions;

namespace LLATIA.Core.Agentic.Tools;

public sealed class SearchFilesTool : IAgenticTool
{
    private readonly WorkspaceFileScanner _scanner;
    private readonly AgenticSearchOptions _options;
    private readonly IToolPermissionService? _permissions;

    public SearchFilesTool(WorkspaceFileScanner scanner, AgenticSearchOptions options, IToolPermissionService? permissions = null)
    {
        _scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _permissions = permissions;
    }

    public string Name => "search_files";

    public ToolDefinition Definition => new(
        Name,
        "Search the CONTENTS of workspace files for a string or regex. Returns matching lines as "
        + "'path:line: text' anchors (not whole files). Use this to locate exactly where something is "
        + "defined or mentioned, then read_file that location.",
        new[]
        {
            new ToolParameter("query", "string", "Text to find (substring by default, or a regex if 'regex' is true).", Required: true),
            new ToolParameter("glob", "string", "Limit to files matching this pattern, e.g. *.cs. Default: all files."),
            new ToolParameter("regex", "boolean", "Treat 'query' as a regular expression. Default false."),
            new ToolParameter("max_results", "integer", "Max matching lines to return (1-60). Default 30.")
        });

    public async Task<string> InvokeAsync(JsonElement args, CancellationToken ct = default)
    {
        if (!_scanner.IsAvailable)
            return "No workspace folder is configured, so file search is unavailable.";

        var query = ToolArgs.GetString(args, "query").Trim();
        if (query.Length == 0) return "search_files: 'query' is required.";

        var glob = ToolArgs.GetString(args, "glob").Trim();
        var isRegex = ToolArgs.GetBool(args, "regex", false);

        if (_permissions is not null)
        {
            var verdict = await _permissions.EvaluateAsync(ToolPermissionRequest.Create(
                ToolPermissionCategory.FileRead, "search_files", "Search file contents", "files",
                glob.Length == 0 ? "all files" : glob, ToolRiskLevel.Low,
                reason: "Search workspace file contents", insideWorkspace: true), ct).ConfigureAwait(false);
            if (!verdict.IsAllowed)
                return $"Permission denied: cannot search files. {verdict.Reason}";
        }

        var max = ToolArgs.GetIntClamped(args, "max_results", 30, 1, _options.MaxFileMatches);

        var matches = await _scanner
            .SearchAsync(query, string.IsNullOrEmpty(glob) ? null : glob, isRegex, max, ct)
            .ConfigureAwait(false);

        if (matches.Count == 0)
            return $"No matches for {(isRegex ? "regex" : "text")} \"{query}\"" + (glob.Length == 0 ? "." : $" in {glob}.");

        var sb = new StringBuilder($"{matches.Count} match(es):\n");
        foreach (var m in matches)
            sb.Append(m.RelativePath).Append(':').Append(m.LineNumber).Append(": ").Append(m.Line).Append('\n');
        return sb.ToString().TrimEnd();
    }
}
