
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LLATIA.Agent.Context;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Tools;

namespace LLATIA.Agent.Web;

public sealed class WebExtractToolService : IContextReferenceUrlFetcher
{
    public const int MaximumUrls = 5;
    public const int DefaultExtractCharacters = 15_000;
    public const int MinimumExtractCharacters = 2_000;
    public const int MaximumExtractCharacters = 500_000;
    public const int MaximumStoredCharacters = 2_000_000;
    public const int MaximumResultCharacters = 100_000;
    public const int MaximumUrlCharacters = 8_192;
    public const int MaximumTitleCharacters = 2_000;
    public const int MaximumErrorCharacters = 2_000;

    private static readonly HashSet<string> SensitiveQueryNames = new(
        [
            "access_token", "api_key", "apikey", "auth_token", "authorization",
            "awsaccesskeyid", "client_secret", "credential", "credentials", "jwt",
            "password", "passwd", "secret", "session_id", "signature", "token",
            "x_amz_security_token", "x_amz_signature", "x-amz-security-token",
            "x-amz-signature",
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly Regex MarkdownBase64Image = new(
        @"!\[(?<alt>[^\]]*)\]\(\s*data:image/[^;]+;base64,[A-Za-z0-9+/=\s]+\)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex AnyBase64Image = new(
        @"\(?\s*data:image/[^;]+;base64,[A-Za-z0-9+/=\s]+\)?",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(250));

    private readonly WebSearchProviderRegistry _providers;
    private readonly string? _cacheDirectory;
    private readonly int _defaultExtractCharacters;
    private readonly Func<Uri, CancellationToken, ValueTask<bool>> _urlSafetyCheck;
    private readonly Func<bool> _isEnabled;
    private readonly WebResultCache? _resultCache;

    public WebExtractToolService(
        WebSearchProviderRegistry providers,
        string? cacheDirectory = null,
        int defaultExtractCharacters = DefaultExtractCharacters,
        Func<Uri, CancellationToken, ValueTask<bool>>? urlSafetyCheck = null,
        Func<bool>? isEnabled = null,
        WebResultCache? resultCache = null)
    {
        _providers = providers ?? throw new ArgumentNullException(nameof(providers));
        _cacheDirectory = string.IsNullOrWhiteSpace(cacheDirectory)
            ? null
            : Path.GetFullPath(cacheDirectory);
        _defaultExtractCharacters = ClampExtractCharacters(defaultExtractCharacters);
        _urlSafetyCheck = urlSafetyCheck ?? new WebUrlSafetyPolicy().IsSafeAsync;
        _isEnabled = isEnabled ?? (() => true);
        _resultCache = resultCache;
    }

    public void Register(ToolRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.Register(new ToolEntry(
            "web_extract",
            "web",
            CreateSchema(),
            HandleAsync,
            Check: _ => IsEnabled() && _providers.Resolve(WebProviderCapability.Extract) is not null,
            IsAsync: true,
            Description: "Extract readable content from web page URLs.",
            Emoji: "📄",
            MaxResultSizeCharacters: MaximumResultCharacters,
            Parallelism: ToolParallelismKind.ParallelSafe));
    }

    public async ValueTask<ContextReferenceUrlFetchResult> FetchAsync(
        string url,
        int characterLimit,
        CancellationToken cancellationToken = default)
    {
        if (!IsEnabled())
        {
            return ContextReferenceUrlFetchResult.Failure(
                "Web access is disabled by the AllowWebSearch setting.");
        }

        var supplied = url?.Trim() ?? string.Empty;
        if (supplied.Length == 0
            || supplied.Length > MaximumUrlCharacters
            || !Uri.TryCreate(supplied, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return ContextReferenceUrlFetchResult.Failure("Invalid URL item.");
        }
        if (ContainsCredential(uri, supplied, out var sensitiveName))
        {
            return ContextReferenceUrlFetchResult.Failure(sensitiveName switch
            {
                null => "Blocked: URL contains what appears to be an API key or token.",
                "userinfo" => "Blocked: URL contains embedded user information.",
                _ => $"Blocked: URL contains a credential-like query parameter ({sensitiveName}).",
            });
        }
        if (!await _urlSafetyCheck(uri, cancellationToken).ConfigureAwait(false))
        {
            return ContextReferenceUrlFetchResult.Failure(
                "Blocked: URL targets a private or internal network address.");
        }

        var provider = _providers.Resolve(WebProviderCapability.Extract);
        if (provider is null)
        {
            return ContextReferenceUrlFetchResult.Failure(
                "No web extract provider is configured.");
        }

        var document = _resultCache is null
            ? null
            : await _resultCache.TryGetExtractAsync(
                    provider.Name,
                    uri.AbsoluteUri,
                    cancellationToken)
                .ConfigureAwait(false);
        if (document is null)
        {
            var response = await provider.ExtractAsync([uri.AbsoluteUri], cancellationToken)
                .ConfigureAwait(false);
            if (!response.Success)
            {
                return ContextReferenceUrlFetchResult.Failure(
                    Clip(response.Error ?? "Web extraction failed.", MaximumErrorCharacters));
            }
            if (response.Documents.Count == 0)
            {
                return ContextReferenceUrlFetchResult.Failure(
                    "Extract backend returned no result for this URL.");
            }
            document = PrepareCacheDocument(response.Documents[0]);
            if (_resultCache is not null)
            {
                await _resultCache.StoreExtractAsync(
                        provider.Name,
                        uri.AbsoluteUri,
                        document,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        var processed = await ProcessAsync(
            document,
            ClampExtractCharacters(characterLimit),
            cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(processed.Error))
        {
            return ContextReferenceUrlFetchResult.Failure(processed.Error);
        }
        if (string.IsNullOrWhiteSpace(processed.Content))
        {
            return ContextReferenceUrlFetchResult.Failure("No content extracted.");
        }

        return new ContextReferenceUrlFetchResult(processed.Content);
    }

    internal static JsonObject CreateSchema() => new()
    {
        ["name"] = "web_extract",
        ["description"] = "Extract clean page content without LLM summarization. Up to five URLs are accepted. Pages over the character budget return a head/tail window and cache footer. The direct backend accepts HTML only; configured API backends may support additional document types.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["urls"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject
                    {
                        ["anyOf"] = new JsonArray
                        {
                            new JsonObject { ["type"] = "string" },
                            new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject
                                {
                                    ["url"] = new JsonObject { ["type"] = "string" },
                                    ["href"] = new JsonObject { ["type"] = "string" },
                                },
                                ["additionalProperties"] = true,
                            },
                        },
                    },
                    ["description"] = "List of URL strings or web-search result objects (maximum five).",
                    ["maxItems"] = MaximumUrls,
                },
                ["char_limit"] = new JsonObject
                {
                    ["type"] = "integer",
                    ["description"] = "Optional per-page character budget (default 15000).",
                    ["minimum"] = MinimumExtractCharacters,
                    ["maximum"] = MaximumExtractCharacters,
                },
            },
            ["required"] = new JsonArray("urls"),
        },
    };

    private async ValueTask<ToolResult> HandleAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        _ = context;
        if (!IsEnabled())
        {
            return Error("Web access is disabled by the AllowWebSearch setting.");
        }
        if (call.Arguments["urls"] is not JsonArray rawUrls)
        {
            return Error("An array of URLs is required.");
        }

        var slots = new List<InputSlot>();
        foreach (var raw in rawUrls.Take(MaximumUrls))
        {
            if (!TryReadUrl(raw, out var supplied)
                || !Uri.TryCreate(supplied, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                slots.Add(new InputSlot(null, Failed(string.Empty, "Invalid URL item.")));
                continue;
            }
            if (ContainsCredential(uri, supplied, out var sensitiveName))
            {
                return Error(sensitiveName switch
                {
                    null => "Blocked: URL contains what appears to be an API key or token.",
                    "userinfo" => "Blocked: URL contains embedded user information.",
                    _ => $"Blocked: URL contains a credential-like query parameter ({sensitiveName}).",
                });
            }
            slots.Add(new InputSlot(uri, null));
        }

        if (slots.Count == 0)
        {
            return Error("Content was inaccessible or not found.");
        }

        var safeUrls = new List<string>();
        foreach (var slot in slots)
        {
            if (slot.Uri is null || slot.ImmediateResult is not null)
            {
                continue;
            }
            if (!await _urlSafetyCheck(slot.Uri, cancellationToken).ConfigureAwait(false))
            {
                slot.ImmediateResult = Failed(
                    slot.Uri.AbsoluteUri,
                    "Blocked: URL targets a private or internal network address.");
                continue;
            }
            slot.ProviderIndex = safeUrls.Count;
            safeUrls.Add(slot.Uri.AbsoluteUri);
        }

        var provider = _providers.Resolve(WebProviderCapability.Extract);
        if (provider is null)
        {
            return Error("No web extract provider is configured.");
        }

        IReadOnlyList<WebExtractDocument> providerDocuments = Array.Empty<WebExtractDocument>();
        var cacheHits = 0;
        if (safeUrls.Count > 0)
        {
            var resolvedDocuments = new WebExtractDocument?[safeUrls.Count];
            var fetchUrls = new List<string>(safeUrls.Count);
            var fetchPositions = new List<int>(safeUrls.Count);
            for (var index = 0; index < safeUrls.Count; index++)
            {
                var cached = _resultCache is null
                    ? null
                    : await _resultCache.TryGetExtractAsync(
                            provider.Name,
                            safeUrls[index],
                            cancellationToken)
                        .ConfigureAwait(false);
                if (cached is not null)
                {
                    resolvedDocuments[index] = cached;
                    cacheHits++;
                }
                else
                {
                    fetchPositions.Add(index);
                    fetchUrls.Add(safeUrls[index]);
                }
            }

            if (fetchUrls.Count > 0)
            {
                var response = await provider.ExtractAsync(fetchUrls, cancellationToken)
                    .ConfigureAwait(false);
                if (!response.Success)
                {
                    return Error(Clip(response.Error ?? "Web extraction failed.", MaximumErrorCharacters));
                }
                for (var index = 0; index < fetchPositions.Count; index++)
                {
                    if (index >= response.Documents.Count)
                    {
                        break;
                    }
                    var requestPosition = fetchPositions[index];
                    var prepared = PrepareCacheDocument(response.Documents[index]);
                    resolvedDocuments[requestPosition] = prepared;
                    if (_resultCache is not null)
                    {
                        await _resultCache.StoreExtractAsync(
                                provider.Name,
                                safeUrls[requestPosition],
                                prepared,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
            }
            providerDocuments = resolvedDocuments
                .Select((document, index) => document ?? Failed(
                    safeUrls[index],
                    "Extract backend returned no result for this URL."))
                .ToArray();
        }

        var ordered = new List<WebExtractDocument>(slots.Count);
        foreach (var slot in slots)
        {
            if (slot.ImmediateResult is not null)
            {
                ordered.Add(slot.ImmediateResult);
            }
            else if (slot.ProviderIndex >= 0 && slot.ProviderIndex < providerDocuments.Count)
            {
                ordered.Add(providerDocuments[slot.ProviderIndex]);
            }
            else
            {
                ordered.Add(Failed(
                    slot.Uri?.AbsoluteUri ?? string.Empty,
                    "Extract backend returned no result for this URL."));
            }
        }

        var charLimit = ReadCharLimit(call.Arguments["char_limit"]);
        var processed = new List<ProcessedDocument>(ordered.Count);
        foreach (var document in ordered)
        {
            processed.Add(await ProcessAsync(document, charLimit, cancellationToken).ConfigureAwait(false));
        }

        var content = BoundResult(processed);
        var eventPayload = new JsonObject
        {
            ["provider"] = provider.Name,
            ["pages_extracted"] = processed.Count(item => item.Error is null),
            ["pages_truncated"] = processed.Count(item => item.Truncated),
            ["cache_hits"] = cacheHits,
            ["untrusted_source"] = true,
        };
        return new ToolResult(content, EventPayload: eventPayload);
    }

    private async Task<ProcessedDocument> ProcessAsync(
        WebExtractDocument document,
        int charLimit,
        CancellationToken cancellationToken)
    {
        var url = Clip(document.Url ?? string.Empty, MaximumUrlCharacters);
        var title = Clip(document.Title ?? string.Empty, MaximumTitleCharacters);
        if (!string.IsNullOrWhiteSpace(document.Error))
        {
            return new ProcessedDocument(
                url,
                title,
                string.Empty,
                string.Empty,
                Clip(document.Error, MaximumErrorCharacters),
                false,
                null,
                0,
                document.IsCached);
        }

        var raw = string.IsNullOrEmpty(document.RawContent)
            ? document.Content ?? string.Empty
            : document.RawContent;
        var clean = ConvertBase64ImagesToPlaceholders(raw);
        string? storedPath = null;
        if (clean.Length > charLimit)
        {
            storedPath = await StoreFullTextAsync(url, clean, cancellationToken).ConfigureAwait(false);
        }
        var (content, truncated) = TruncateWithFooter(clean, charLimit, storedPath);
        return new ProcessedDocument(
            url,
            title,
            clean,
            content,
            null,
            truncated,
            storedPath,
            Math.Min(clean.Length, charLimit),
            document.IsCached);
    }

    private static WebExtractDocument PrepareCacheDocument(WebExtractDocument document)
    {
        if (!string.IsNullOrWhiteSpace(document.Error))
        {
            return document;
        }
        var raw = string.IsNullOrEmpty(document.RawContent)
            ? document.Content ?? string.Empty
            : document.RawContent;
        return document with
        {
            Content = ConvertBase64ImagesToPlaceholders(raw),
            RawContent = string.Empty,
            Metadata = null,
        };
    }

    private string BoundResult(List<ProcessedDocument> documents)
    {
        var content = Serialize(documents);
        while (content.Length > MaximumResultCharacters)
        {
            var candidate = documents
                .Where(item => item.Error is null && item.CurrentLimit > MinimumExtractCharacters)
                .OrderByDescending(item => item.Content.Length)
                .FirstOrDefault();
            if (candidate is null)
            {
                break;
            }
            var overflow = content.Length - MaximumResultCharacters;
            var nextLimit = Math.Max(
                MinimumExtractCharacters,
                candidate.CurrentLimit - overflow - 512);
            if (nextLimit >= candidate.CurrentLimit)
            {
                break;
            }
            var (reduced, truncated) = TruncateWithFooter(
                candidate.CleanContent,
                nextLimit,
                candidate.StoredPath);
            candidate.Content = reduced;
            candidate.Truncated |= truncated;
            candidate.CurrentLimit = nextLimit;
            content = Serialize(documents);
        }

        if (content.Length <= MaximumResultCharacters)
        {
            return content;
        }

        for (var index = documents.Count - 1;
             index >= 0 && content.Length > MaximumResultCharacters;
             index--)
        {
            documents[index].Content = string.Empty;
            documents[index].Error ??= "Content omitted by the tool result size limit.";
            documents[index].Truncated = true;
            content = Serialize(documents);
        }
        return content.Length <= MaximumResultCharacters
            ? content
            : Error("Web extraction result exceeded the size limit.").Content;
    }

    private static string Serialize(IEnumerable<ProcessedDocument> documents)
    {
        var results = new JsonArray();
        foreach (var document in documents)
        {
            results.Add(new JsonObject
            {
                ["url"] = document.Url,
                ["title"] = document.Title,
                ["content"] = document.Content,
                ["error"] = document.Error,
            });
            if (document.IsCached)
            {
                ((JsonObject)results[^1]!)["cached"] = true;
            }
        }
        return new JsonObject { ["results"] = results }.ToJsonString();
    }

    private async Task<string?> StoreFullTextAsync(
        string url,
        string content,
        CancellationToken cancellationToken)
    {
        if (_cacheDirectory is null)
        {
            return null;
        }
        try
        {
            var host = Uri.TryCreate(url, UriKind.Absolute, out var uri)
                ? uri.IdnHost
                : "page";
            var slug = Regex.Replace(host, @"[^A-Za-z0-9._-]", "-").Trim('-');
            slug = (slug.Length == 0 ? "page" : slug)[..Math.Min(slug.Length == 0 ? 4 : slug.Length, 60)];
            var digest = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..10].ToLowerInvariant();
            var path = Path.Combine(_cacheDirectory, $"{slug}-{digest}.md");
            var stored = content.Length <= MaximumStoredCharacters
                ? content
                : content[..MaximumStoredCharacters]
                    + $"\n\n[... stored copy truncated at {MaximumStoredCharacters:N0} chars "
                    + $"of {content.Length:N0}; re-extract a more specific URL for the rest ...]";
            await SymlinkSafeSpillWriter.WriteTextAsync(
                    _cacheDirectory,
                    path,
                    stored,
                    cancellationToken)
                .ConfigureAwait(false);
            return Path.GetFullPath(path);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static (string Content, bool Truncated) TruncateWithFooter(
        string content,
        int charLimit,
        string? storedPath)
    {
        if (content.Length <= charLimit)
        {
            return (content, false);
        }
        var headBudget = (int)(charLimit * 0.75);
        var tailBudget = charLimit - headBudget;
        var head = content[..headBudget];
        var tail = content[^tailBudget..];
        var newline = head.LastIndexOf('\n');
        if (newline > headBudget * 0.5)
        {
            head = head[..newline];
        }
        newline = tail.IndexOf('\n');
        if (newline >= 0 && newline < tailBudget * 0.5)
        {
            tail = tail[(newline + 1)..];
        }

        var footer = new StringBuilder()
            .AppendLine()
            .AppendLine("-------- [TRUNCATED] --------")
            .Append("Showing ").Append(head.Length.ToString("N0", CultureInfo.InvariantCulture))
            .Append(" chars (head) + ")
            .Append(tail.Length.ToString("N0", CultureInfo.InvariantCulture))
            .Append(" chars (tail) of ")
            .Append(content.Length.ToString("N0", CultureInfo.InvariantCulture))
            .AppendLine(" total clean characters.");
        if (!string.IsNullOrWhiteSpace(storedPath))
        {
            var middleStartLine = head.Count(character => character == '\n') + 2;
            footer.Append("Full text saved to: ").AppendLine(storedPath)
                .Append("To read the omitted middle: read_file path=\"")
                .Append(storedPath).Append("\" offset=")
                .Append(middleStartLine.ToString(CultureInfo.InvariantCulture))
                .AppendLine(" limit=200");
        }
        else
        {
            footer.AppendLine("Full text could not be stored; re-run web_extract on a more specific URL.");
        }
        footer.Append("-----------------------------");
        return (
            head + "\n\n[... middle omitted - see footer ...]\n\n" + tail + "\n" + footer,
            true);
    }

    private static string ConvertBase64ImagesToPlaceholders(string content)
    {
        var converted = MarkdownBase64Image.Replace(
            content,
            match => string.IsNullOrWhiteSpace(match.Groups["alt"].Value)
                ? "[IMAGE]"
                : $"[IMAGE: {match.Groups["alt"].Value.Trim()}]");
        return AnyBase64Image.Replace(converted, "[IMAGE]");
    }

    private int ReadCharLimit(JsonNode? node)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<int>(out var integer))
            {
                return ClampExtractCharacters(integer);
            }
            if (value.TryGetValue<long>(out var longValue))
            {
                return (int)Math.Clamp(longValue, MinimumExtractCharacters, MaximumExtractCharacters);
            }
        }
        return _defaultExtractCharacters;
    }

    private static int ClampExtractCharacters(int value)
        => Math.Clamp(value, MinimumExtractCharacters, MaximumExtractCharacters);

    private static bool TryReadUrl(JsonNode? node, out string value)
    {
        value = string.Empty;
        if (node is JsonValue json && json.TryGetValue<string>(out var text))
        {
            value = text?.Trim() ?? string.Empty;
            return value.Length > 0;
        }
        if (node is JsonObject item)
        {
            return TryReadUrl(item["url"] ?? item["href"], out value);
        }
        return false;
    }

    private static bool ContainsCredential(Uri uri, string supplied, out string? queryName)
    {
        queryName = null;
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            queryName = "userinfo";
            return true;
        }
        string decoded;
        try
        {
            decoded = Uri.UnescapeDataString(supplied);
        }
        catch (UriFormatException)
        {
            decoded = supplied;
        }
        foreach (var component in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = component.IndexOf('=');
            if (separator <= 0 || separator == component.Length - 1)
            {
                continue;
            }
            var key = Uri.UnescapeDataString(component[..separator]);
            if (SensitiveQueryNames.Contains(key))
            {
                queryName = key;
                return true;
            }
        }
        return LLATIA.Trust.SecretRedactor.ContainsSecretShape(supplied)
            || LLATIA.Trust.SecretRedactor.ContainsSecretShape(decoded);
    }

    private static WebExtractDocument Failed(string url, string error)
        => new(url, string.Empty, string.Empty, string.Empty, Error: error);

    private static string Clip(string value, int maximum)
        => value.Length <= maximum ? value : value[..maximum];

    private static ToolResult Error(string message)
    {
        var payload = new JsonObject
        {
            ["success"] = false,
            ["error"] = LLATIA.Trust.SecretRedactor.Redact(message),
        };
        return new ToolResult(payload.ToJsonString(), IsError: true);
    }

    private bool IsEnabled()
    {
        try
        {
            return _isEnabled();
        }
        catch
        {
            return false;
        }
    }

    private sealed class InputSlot(Uri? uri, WebExtractDocument? immediateResult)
    {
        public Uri? Uri { get; } = uri;

        public WebExtractDocument? ImmediateResult { get; set; } = immediateResult;

        public int ProviderIndex { get; set; } = -1;
    }

    private sealed class ProcessedDocument(
        string url,
        string title,
        string cleanContent,
        string content,
        string? error,
        bool truncated,
        string? storedPath,
        int currentLimit,
        bool isCached)
    {
        public string Url { get; } = url;

        public string Title { get; } = title;

        public string CleanContent { get; } = cleanContent;

        public string Content { get; set; } = content;

        public string? Error { get; set; } = error;

        public bool Truncated { get; set; } = truncated;

        public string? StoredPath { get; } = storedPath;

        public int CurrentLimit { get; set; } = currentLimit;

        public bool IsCached { get; } = isCached;
    }
}
