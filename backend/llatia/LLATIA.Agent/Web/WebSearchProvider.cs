
using System.Text.Json.Nodes;

namespace LLATIA.Agent.Web;

public enum WebProviderCapability
{
    Search,
    Extract,
}

public sealed record WebSearchResult(
    string Title,
    string Url,
    string Description,
    int Position);

public sealed record WebSearchProviderResponse(
    bool Success,
    IReadOnlyList<WebSearchResult> Results,
    string? Error = null,
    bool IsCached = false)
{
    public static WebSearchProviderResponse Failure(string error) =>
        new(false, Array.Empty<WebSearchResult>(), error);
}

public sealed record WebExtractDocument(
    string Url,
    string Title,
    string Content,
    string RawContent,
    JsonObject? Metadata = null,
    string? Error = null,
    bool IsCached = false);

public sealed record WebExtractProviderResponse(
    bool Success,
    IReadOnlyList<WebExtractDocument> Documents,
    string? Error = null)
{
    public static WebExtractProviderResponse Failure(string error) =>
        new(false, Array.Empty<WebExtractDocument>(), error);
}

public abstract class WebSearchProvider
{
    public abstract string Name { get; }

    public virtual string DisplayName => Name;

    public abstract bool IsAvailable();

    public virtual bool SupportsSearch => true;

    public virtual bool SupportsExtract => false;

    public virtual Task<WebSearchProviderResponse> SearchAsync(
        string query,
        int limit,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(WebSearchProviderResponse.Failure(
            $"{Name} does not support search."));
    }

    public virtual Task<WebExtractProviderResponse> ExtractAsync(
        IReadOnlyList<string> urls,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(WebExtractProviderResponse.Failure(
            $"{Name} does not support extract."));
    }
}
