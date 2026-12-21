using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace LLATIA.Services.Messaging.Platforms;

public static partial class MessageContentPipeline
{
    public static IReadOnlyList<string> Chunk(
        string? content,
        int maximumCharacters,
        int maximumChunks)
    {
        maximumCharacters = Math.Clamp(maximumCharacters, 64, 50_000);
        maximumChunks = Math.Clamp(maximumChunks, 1, 100);
        var remaining = Normalize(content);
        if (remaining.Length == 0)
        {
            return ["(empty response)"];
        }

        var chunks = new List<string>(Math.Min(maximumChunks, 8));
        while (remaining.Length > 0 && chunks.Count < maximumChunks)
        {
            if (remaining.Length <= maximumCharacters)
            {
                chunks.Add(remaining);
                remaining = string.Empty;
                break;
            }

            var split = FindSplit(remaining, maximumCharacters);
            chunks.Add(remaining[..split].TrimEnd());
            remaining = remaining[split..].TrimStart();
        }

        if (remaining.Length > 0)
        {
            var suffix = "\n\n… response truncated by the external-message safety limit";
            var last = chunks[^1];
            var keep = Math.Max(1, maximumCharacters - suffix.Length);
            if (last.Length > keep)
            {
                last = last[..SafeBoundary(last, keep)].TrimEnd();
            }

            chunks[^1] = last + suffix;
        }

        return chunks;
    }

    public static string BuildInboundPrompt(
        string text,
        IReadOnlyList<PlatformAttachment> attachments,
        int maximumCharacters)
    {
        var normalized = Normalize(text);
        if (normalized.Length > maximumCharacters)
        {
            normalized = normalized[..SafeBoundary(normalized, maximumCharacters)].TrimEnd();
        }

        if (attachments.Count == 0)
        {
            return normalized;
        }

        var builder = new StringBuilder(normalized);
        builder.AppendLine();
        builder.AppendLine();
        builder.AppendLine("<external_attachments trust=\"untrusted-metadata-only\">");
        foreach (var attachment in attachments.Take(20))
        {
            builder.Append("- name=")
                .Append(SanitizeMetadata(attachment.FileName, 160))
                .Append("; type=")
                .Append(SanitizeMetadata(attachment.MediaType, 80));
            if (attachment.Size is { } size)
            {
                builder.Append("; bytes=").Append(Math.Max(0, size));
            }

            builder.AppendLine();
        }

        builder.Append("</external_attachments>");
        return builder.ToString();
    }

    public static string ToTelegramHtml(string markdown)
    {
        var encoded = WebUtility.HtmlEncode(Normalize(markdown));
        encoded = BoldMarkdown().Replace(encoded, "<b>$1</b>");
        encoded = StrikeMarkdown().Replace(encoded, "<s>$1</s>");
        encoded = InlineCodeMarkdown().Replace(encoded, "<code>$1</code>");
        return encoded;
    }

    public static bool TryParseApprovalAction(
        string? actionValue,
        string? text,
        out string requestId,
        out string choice)
    {
        var action = actionValue?.Trim() ?? string.Empty;
        if (action.StartsWith("llatia:a:", StringComparison.Ordinal))
        {
            var parts = action.Split(':', 4, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 4 && IsRequestId(parts[2]) && IsChoice(parts[3]))
            {
                requestId = parts[2];
                choice = parts[3];
                return true;
            }
        }

        var match = ApprovalText().Match(text?.Trim() ?? string.Empty);
        if (match.Success && IsRequestId(match.Groups[2].Value))
        {
            requestId = match.Groups[2].Value;
            choice = match.Groups[1].Value.Equals("approve", StringComparison.OrdinalIgnoreCase)
                ? "once"
                : "deny";
            return true;
        }

        requestId = string.Empty;
        choice = string.Empty;
        return false;
    }

    public static string ApprovalActionValue(string requestId, string choice)
        => $"llatia:a:{requestId}:{choice}";

    private static int FindSplit(string value, int maximum)
    {
        var safeMaximum = SafeBoundary(value, maximum);
        var paragraph = value.LastIndexOf("\n\n", safeMaximum - 1, safeMaximum, StringComparison.Ordinal);
        if (paragraph >= maximum / 2)
        {
            return paragraph + 2;
        }

        var line = value.LastIndexOf('\n', safeMaximum - 1, safeMaximum);
        if (line >= maximum / 2)
        {
            return line + 1;
        }

        var whitespace = value.LastIndexOfAny([' ', '\t'], safeMaximum - 1, safeMaximum);
        return whitespace >= maximum / 2 ? whitespace + 1 : safeMaximum;
    }

    private static int SafeBoundary(string value, int proposed)
    {
        var boundary = Math.Clamp(proposed, 1, value.Length);
        if (boundary < value.Length && char.IsLowSurrogate(value[boundary])
                                    && char.IsHighSurrogate(value[boundary - 1]))
        {
            boundary--;
        }

        return Math.Max(1, boundary);
    }

    private static string Normalize(string? value)
        => (value ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Trim();

    private static string SanitizeMetadata(string? value, int maximum)
    {
        var normalized = Normalize(value).Replace('\n', ' ');
        if (normalized.Length > maximum)
        {
            normalized = normalized[..SafeBoundary(normalized, maximum)];
        }

        return normalized.Replace('<', '‹').Replace('>', '›');
    }

    private static bool IsChoice(string value) => value is "once" or "deny";

    private static bool IsRequestId(string value)
        => value.Length is >= 8 and <= 64
           && value.All(character => char.IsAsciiLetterOrDigit(character)
                                     || character is '-' or '_');

    [GeneratedRegex(@"\*\*(.+?)\*\*", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex BoldMarkdown();

    [GeneratedRegex(@"~~(.+?)~~", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex StrikeMarkdown();

    [GeneratedRegex(@"`([^`\r\n]+)`", RegexOptions.CultureInvariant)]
    private static partial Regex InlineCodeMarkdown();

    [GeneratedRegex(@"^/?(approve|deny)\s+([A-Za-z0-9_-]{8,64})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ApprovalText();
}
