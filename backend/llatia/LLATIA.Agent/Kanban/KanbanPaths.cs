using System.Text.RegularExpressions;
using LLATIA.Agent.Config;

namespace LLATIA.Agent.Kanban;

internal sealed class KanbanPaths
{
    private static readonly Regex BoardSlugPattern = new(
        "^[a-z0-9][a-z0-9_-]{0,63}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex TaskIdPattern = new(
        "^[A-Za-z0-9][A-Za-z0-9_-]{0,127}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public KanbanPaths(AgentHome home)
    {
        ArgumentNullException.ThrowIfNull(home);
        Root = Path.GetFullPath(home.BaseDirectory);
    }

    public string Root { get; }

    public string KanbanDirectory => Path.Combine(Root, "kanban");

    public string BoardsRoot => Path.Combine(KanbanDirectory, "boards");

    public string CurrentBoardPath => Path.Combine(KanbanDirectory, "current");

    public string NormalizeBoardSlug(string? board, bool defaultWhenBlank = true)
    {
        var normalized = board?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(normalized))
        {
            if (defaultWhenBlank)
            {
                return KanbanConstants.DefaultBoard;
            }

            throw new ArgumentException("Board slug is required.", nameof(board));
        }

        if (!BoardSlugPattern.IsMatch(normalized))
        {
            throw new ArgumentException(
                "Board slugs must match [a-z0-9][a-z0-9_-]{0,63}.",
                nameof(board));
        }

        return normalized;
    }

    public string ValidateTaskId(string taskId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        var normalized = taskId.Trim();
        if (!TaskIdPattern.IsMatch(normalized))
        {
            throw new ArgumentException(
                "Task ids may contain only letters, digits, underscores, and hyphens.",
                nameof(taskId));
        }

        return normalized;
    }

    public string BoardDirectory(string board)
        => Path.Combine(BoardsRoot, NormalizeBoardSlug(board));

    public string BoardMetadataPath(string board)
        => Path.Combine(BoardDirectory(board), "board.json");

    public string DatabasePath(string board)
    {
        var slug = NormalizeBoardSlug(board);
        return slug == KanbanConstants.DefaultBoard
            ? Path.Combine(Root, "kanban.db")
            : Path.Combine(BoardDirectory(slug), "kanban.db");
    }

    public string WorkspacesRoot(string board)
    {
        var slug = NormalizeBoardSlug(board);
        return slug == KanbanConstants.DefaultBoard
            ? Path.Combine(KanbanDirectory, "workspaces")
            : Path.Combine(BoardDirectory(slug), "workspaces");
    }

    public string AttachmentsRoot(string board)
    {
        var slug = NormalizeBoardSlug(board);
        return slug == KanbanConstants.DefaultBoard
            ? Path.Combine(KanbanDirectory, "attachments")
            : Path.Combine(BoardDirectory(slug), "attachments");
    }

    public string TaskAttachmentsDirectory(string board, string taskId)
        => Path.Combine(AttachmentsRoot(board), ValidateTaskId(taskId));

    public bool BoardExists(string board)
    {
        var slug = NormalizeBoardSlug(board);
        if (slug == KanbanConstants.DefaultBoard)
        {
            return true;
        }

        var directory = BoardDirectory(slug);
        return File.Exists(Path.Combine(directory, "board.json"))
            || File.Exists(Path.Combine(directory, "kanban.db"));
    }

    public bool IsManagedAttachmentPath(string board, string taskId, string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        var expectedRoot = EnsureTrailingSeparator(Path.GetFullPath(
            TaskAttachmentsDirectory(board, taskId)));
        var fullCandidate = Path.GetFullPath(candidate);
        return fullCandidate.StartsWith(expectedRoot, PathComparison)
            && !string.Equals(
                fullCandidate,
                expectedRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                PathComparison);
    }

    public static string DefaultDisplayName(string slug)
    {
        var words = slug
            .Replace('_', '-')
            .Split('-', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(word => char.ToUpperInvariant(word[0]) + word[1..]);
        var display = string.Join(' ', words);
        return display.Length == 0 ? slug : display;
    }

    private static StringComparison PathComparison
        => OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    private static string EnsureTrailingSeparator(string path)
        => path.EndsWith(Path.DirectorySeparatorChar)
            ? path
            : path + Path.DirectorySeparatorChar;
}
