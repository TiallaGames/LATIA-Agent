namespace LLATIA.Agent.Providers;

internal readonly record struct ResponsesRouteFlags(
    bool IsCodexBackend,
    bool IsDirectOpenAiApi);

internal static class ResponsesRouteClassifier
{
    private const string CodexPath = "/backend-api/codex";

    public static ResponsesRouteFlags Classify(Uri endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        return new ResponsesRouteFlags(
            IsCodexBackend: HostMatches(endpoint.Host, "chatgpt.com")
                            && PathMatches(endpoint.AbsolutePath, CodexPath),
            IsDirectOpenAiApi: endpoint.Host.Equals(
                "api.openai.com",
                StringComparison.OrdinalIgnoreCase));
    }

    public static bool TryClassify(
        string? endpoint,
        out ResponsesRouteFlags route)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
        {
            route = default;
            return false;
        }

        route = Classify(uri);
        return true;
    }

    private static bool HostMatches(string host, string domain)
        => host.Equals(domain, StringComparison.OrdinalIgnoreCase)
           || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);

    private static bool PathMatches(string path, string root)
    {
        var normalized = path.TrimEnd('/');
        return normalized.Equals(root, StringComparison.OrdinalIgnoreCase)
               || normalized.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);
    }
}
