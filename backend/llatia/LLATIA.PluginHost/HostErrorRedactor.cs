namespace LLATIA.PluginHost;

internal static class HostErrorRedactor
{
    public static string TypeOnly(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception.GetType().Name;
    }

    public static string SafeMessage(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var message = exception.Message ?? string.Empty;
        foreach (var marker in new[] { "token", "secret", "password", "api_key", "authorization", "cookie" })
        {
            if (message.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return $"{exception.GetType().Name}: [redacted]";
            }
        }

        message = message
            .Replace("<tool_response>", "[tool_response]", StringComparison.OrdinalIgnoreCase)
            .Replace("</tool_response>", "[/tool_response]", StringComparison.OrdinalIgnoreCase)
            .Replace("```", "'''", StringComparison.Ordinal);
        if (message.Length > 240)
        {
            message = message[..240];
        }
        return string.IsNullOrWhiteSpace(message)
            ? exception.GetType().Name
            : $"{exception.GetType().Name}: {message}";
    }
}
