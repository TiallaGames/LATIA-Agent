using System.Globalization;
using System.Text;

namespace LLATIA.Agent.Engine;

internal static class StreamingToolCallPreview
{
    public const int MaximumBufferedArgumentCharacters = 64 * 1024;

    private const int MaximumDisplayedCharacters = 12 * 1024;
    private const int MaximumDisplayedLines = 12;

    public static ToolCallDraftDisplay Build(
        string? toolName,
        string bufferedArguments,
        int totalArgumentCharacters,
        bool bufferTruncated)
    {
        var normalizedName = toolName?.Trim() ?? string.Empty;
        if (IsWriteTool(normalizedName))
        {
            var path = FirstPartialString(bufferedArguments, "path", "file_path");
            var content = ExtractPartialStringField(bufferedArguments, "content");
            return new ToolCallDraftDisplay(
                "write_content",
                string.IsNullOrEmpty(content) ? null : FormatNumberedTail(content),
                path,
                BuildStatus(normalizedName, totalArgumentCharacters, bufferTruncated),
                bufferTruncated);
        }

        if (IsPatchTool(normalizedName))
        {
            var path = FirstPartialString(bufferedArguments, "path", "file_path");
            var patch = FirstPartialString(bufferedArguments, "patch", "new_string");
            return new ToolCallDraftDisplay(
                "patch",
                string.IsNullOrEmpty(patch) ? null : FormatTextTail(patch),
                path,
                BuildStatus(normalizedName, totalArgumentCharacters, bufferTruncated),
                bufferTruncated);
        }

        if (IsCommandTool(normalizedName))
        {
            var command = ExtractPartialStringField(bufferedArguments, "command");
            return new ToolCallDraftDisplay(
                "command",
                string.IsNullOrEmpty(command) ? null : FormatTextTail(command),
                null,
                BuildStatus(normalizedName, totalArgumentCharacters, bufferTruncated),
                bufferTruncated);
        }

        var safeArguments = IsSafeGenericPreviewTool(normalizedName)
            ? FormatTextHead(bufferedArguments)
            : null;
        return new ToolCallDraftDisplay(
            safeArguments is null ? "status" : "arguments",
            safeArguments,
            FirstPartialString(bufferedArguments, "path", "file_path"),
            BuildStatus(normalizedName, totalArgumentCharacters, bufferTruncated),
            bufferTruncated);
    }

    private static string BuildStatus(
        string toolName,
        int totalArgumentCharacters,
        bool bufferTruncated)
    {
        var name = string.IsNullOrWhiteSpace(toolName) ? "tool" : toolName;
        var size = totalArgumentCharacters.ToString("N0", CultureInfo.InvariantCulture);
        return bufferTruncated
            ? $"Generating {name} parameters · {size}+ characters"
            : $"Generating {name} parameters · {size} characters";
    }

    private static string? FirstPartialString(string text, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (ExtractPartialStringField(text, key) is { } value)
            {
                return value;
            }
        }

        return null;
    }

    private static string? ExtractPartialStringField(string text, string key)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var marker = $"\"{key}\"";
        var markerIndex = text.IndexOf(marker, StringComparison.Ordinal);
        while (markerIndex >= 0)
        {
            var cursor = markerIndex + marker.Length;
            SkipWhitespace(text, ref cursor);
            if (cursor >= text.Length || text[cursor] != ':')
            {
                markerIndex = text.IndexOf(marker, markerIndex + marker.Length, StringComparison.Ordinal);
                continue;
            }

            cursor++;
            SkipWhitespace(text, ref cursor);
            if (cursor >= text.Length || text[cursor] != '"')
            {
                markerIndex = text.IndexOf(marker, markerIndex + marker.Length, StringComparison.Ordinal);
                continue;
            }

            cursor++;
            var result = new StringBuilder(Math.Min(text.Length - cursor, MaximumDisplayedCharacters));
            while (cursor < text.Length)
            {
                var character = text[cursor++];
                if (character == '"')
                {
                    return result.ToString();
                }

                if (character != '\\')
                {
                    result.Append(character);
                    continue;
                }

                if (cursor >= text.Length)
                {
                    return result.ToString();
                }

                var escape = text[cursor++];
                switch (escape)
                {
                    case 'n':
                        result.Append('\n');
                        break;
                    case 'r':
                        result.Append('\r');
                        break;
                    case 't':
                        result.Append('\t');
                        break;
                    case 'b':
                        result.Append('\b');
                        break;
                    case 'f':
                        result.Append('\f');
                        break;
                    case '"':
                    case '\\':
                    case '/':
                        result.Append(escape);
                        break;
                    case 'u':
                        if (!TryAppendUnicodeEscape(text, ref cursor, result))
                        {
                            return result.ToString();
                        }
                        break;
                    default:
                        result.Append(escape);
                        break;
                }
            }

            return result.ToString();
        }

        return null;
    }

    private static bool TryAppendUnicodeEscape(
        string text,
        ref int cursor,
        StringBuilder result)
    {
        if (cursor + 4 > text.Length
            || !ushort.TryParse(
                text.AsSpan(cursor, 4),
                NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture,
                out var codeUnit))
        {
            return false;
        }

        cursor += 4;
        result.Append((char)codeUnit);
        return true;
    }

    private static void SkipWhitespace(string text, ref int cursor)
    {
        while (cursor < text.Length && char.IsWhiteSpace(text[cursor]))
        {
            cursor++;
        }
    }

    private static string FormatNumberedTail(string value)
    {
        var normalized = value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = normalized.Split('\n');
        var firstLine = Math.Max(0, lines.Length - MaximumDisplayedLines);
        var result = new StringBuilder(Math.Min(normalized.Length, MaximumDisplayedCharacters));
        if (firstLine > 0)
        {
            result.Append('…').Append(' ').Append(firstLine).AppendLine(" earlier lines");
        }

        for (var index = firstLine; index < lines.Length; index++)
        {
            var line = lines[index];
            if (line.Length > MaximumDisplayedCharacters / 2)
            {
                line = "…" + line[^((MaximumDisplayedCharacters / 2) - 1)..];
            }

            result
                .Append((index + 1).ToString(CultureInfo.InvariantCulture).PadLeft(4))
                .Append("  ")
                .AppendLine(line);
            if (result.Length >= MaximumDisplayedCharacters)
            {
                return "…\n" + result.ToString()[^MaximumDisplayedCharacters..];
            }
        }

        return result.ToString().TrimEnd('\r', '\n');
    }

    private static string FormatTextTail(string value)
        => value.Length <= MaximumDisplayedCharacters
            ? value
            : "…" + value[^((MaximumDisplayedCharacters) - 1)..];

    private static string? FormatTextHead(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Length <= MaximumDisplayedCharacters
            ? value
            : value[..(MaximumDisplayedCharacters - 1)] + "…";
    }

    private static bool IsWriteTool(string value)
        => value.Equals("write_file", StringComparison.OrdinalIgnoreCase)
           || value.Equals("write", StringComparison.OrdinalIgnoreCase)
           || value.Equals("WriteFile", StringComparison.OrdinalIgnoreCase);

    private static bool IsPatchTool(string value)
        => value.Equals("patch", StringComparison.OrdinalIgnoreCase)
           || value.Equals("edit_file", StringComparison.OrdinalIgnoreCase)
           || value.Equals("edit", StringComparison.OrdinalIgnoreCase);

    private static bool IsCommandTool(string value)
        => value.Equals("terminal", StringComparison.OrdinalIgnoreCase)
           || value.Equals("bash", StringComparison.OrdinalIgnoreCase)
           || value.Equals("shell", StringComparison.OrdinalIgnoreCase)
           || value.Equals("run_command", StringComparison.OrdinalIgnoreCase);

    private static bool IsSafeGenericPreviewTool(string value)
        => value.Equals("read_file", StringComparison.OrdinalIgnoreCase)
           || value.Equals("search_files", StringComparison.OrdinalIgnoreCase)
           || value.Equals("todo", StringComparison.OrdinalIgnoreCase)
           || value.Equals("web_search", StringComparison.OrdinalIgnoreCase);
}

internal sealed record ToolCallDraftDisplay(
    string Kind,
    string? Text,
    string? TargetPath,
    string Status,
    bool Truncated);
