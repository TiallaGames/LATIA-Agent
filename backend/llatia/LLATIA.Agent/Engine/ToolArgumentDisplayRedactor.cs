
using System.Text.Json.Nodes;
using SharedTrust = LLATIA.Trust;

namespace LLATIA.Agent.Engine;

internal static class ToolArgumentDisplayRedactor
{
    public static string Redact(
        string? toolName,
        JsonObject? arguments,
        string rawArguments)
    {
        if (toolName is null
            || !toolName.StartsWith("browser_", StringComparison.Ordinal))
        {
            return SharedTrust.SecretRedactor.Redact(rawArguments);
        }
        if (arguments is null)
        {
            return "{\"redacted\":true}";
        }

        var display = new JsonObject();
        switch (toolName)
        {
            case "browser_navigate":
                display["url"] = SafeOrigin(String(arguments, "url"));
                break;
            case "browser_snapshot":
                CopyBoolean(display, arguments, "full");
                break;
            case "browser_click":
                CopyString(display, arguments, "ref");
                break;
            case "browser_type":
                CopyString(display, arguments, "ref");
                display["text"] =
                    $"[redacted: {String(arguments, "text")?.Length ?? 0} chars]";
                break;
            case "browser_scroll":
                CopyString(display, arguments, "direction");
                break;
            case "browser_press":
                CopyString(display, arguments, "key");
                break;
            case "browser_dialog":
                CopyString(display, arguments, "action");
                CopyString(display, arguments, "dialog_id");
                if (arguments.ContainsKey("prompt_text"))
                {
                    display["prompt_text"] =
                    $"[redacted: {String(arguments, "prompt_text")?.Length ?? 0} chars]";
                }
                if (arguments.ContainsKey("files"))
                {
                    var count = arguments["files"] is JsonArray files ? files.Count : 0;
                    display["files"] = $"[redacted: {count} file(s)]";
                }
                break;
            case "browser_vision":
                display["question"] =
                    $"[redacted: {String(arguments, "question")?.Length ?? 0} chars]";
                CopyBoolean(display, arguments, "annotate");
                break;
            case "browser_back":
            case "browser_get_images":
                break;
            default:
                display["redacted"] = true;
                break;
        }
        return display.ToJsonString();
    }

    private static void CopyString(JsonObject target, JsonObject source, string property)
    {
        if (String(source, property) is { } value)
        {
            target[property] = value;
        }
    }

    private static void CopyBoolean(JsonObject target, JsonObject source, string property)
    {
        if (source[property] is JsonValue value && value.TryGetValue<bool>(out var boolean))
        {
            target[property] = boolean;
        }
    }

    private static string SafeOrigin(string? supplied)
    {
        if (string.IsNullOrWhiteSpace(supplied))
        {
            return "[invalid-or-redacted-url]";
        }
        var candidate = supplied.Trim();
        if (!candidate.Contains("://", StringComparison.Ordinal))
        {
            candidate = "https://" + candidate;
        }
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
        {
            return "[invalid-or-redacted-url]";
        }
        var builder = new UriBuilder(uri)
        {
            UserName = string.Empty,
            Password = string.Empty,
            Path = string.Empty,
            Query = string.Empty,
            Fragment = string.Empty,
        };
        return builder.Uri.GetLeftPart(UriPartial.Authority);
    }

    private static string? String(JsonObject source, string property) =>
        source[property] is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;
}
