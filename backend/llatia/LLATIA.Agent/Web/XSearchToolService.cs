
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LLATIA.Agent.Config;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Providers;
using LLATIA.Agent.Tools;

namespace LLATIA.Agent.Web;

public sealed partial class XSearchToolService
{
    public const string ToolName = "x_search";
    public const string DefaultModel = "grok-4.5";
    public const int MaximumHandles = 10;
    public const int MaximumQueryCharacters = 8_000;
    public const int MaximumResponseBytes = 4 * 1024 * 1024;
    public const int MaximumResultCharacters = 100_000;

    private static readonly HashSet<string> ReasoningEfforts = new(
        ["low", "medium", "high", "xhigh"],
        StringComparer.Ordinal);

    private readonly HttpClient _httpClient;
    private readonly AgentHome _home;
    private readonly Func<bool> _credentialHint;
    private readonly Func<AgentConfigSnapshot, ProviderResolver> _resolverFactory;

    public XSearchToolService(
        HttpClient httpClient,
        AgentHome home,
        Func<bool> credentialHint,
        Func<AgentConfigSnapshot, ProviderResolver>? resolverFactory = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _home = home ?? throw new ArgumentNullException(nameof(home));
        _credentialHint = credentialHint ?? throw new ArgumentNullException(nameof(credentialHint));
        _resolverFactory = resolverFactory
            ?? throw new ArgumentNullException(
                nameof(resolverFactory),
                "X Search requires the Desktop secret-backed provider resolver.");
    }

    public void Register(ToolRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.Register(new ToolEntry(
            ToolName,
            "x_search",
            Schema(),
            SearchAsync,
            Check: _ => SafeCredentialHint(),
            IsAsync: true,
            RequiresEnvironment: ["XAI_API_KEY"],
            Description: "Search current X posts and threads through xAI's citation-aware X Search.",
            Emoji: "𝕏",
            MaxResultSizeCharacters: MaximumResultCharacters,
            Parallelism: ToolParallelismKind.ParallelSafe));
    }

    private async ValueTask<ToolResult> SearchAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        _ = context;
        var validation = Validate(call.Arguments);
        if (validation.Error is not null)
        {
            return validation.Error;
        }

        try
        {
            var configuration = await AgentConfigSnapshot.LoadAsync(
                _home,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var model = ReadString(configuration.Resolve("x_search.model"));
            if (model.Length == 0)
            {
                model = DefaultModel;
            }

            var resolved = await _resolverFactory(configuration).ResolveAsync(
                new ProviderResolutionRequest
                {
                    Provider = "xai",
                    Model = model,
                },
                cancellationToken).ConfigureAwait(false);
            if (resolved.Credential is null)
            {
                return Error(
                    "missing_xai_credential",
                    "Configure an xAI credential in Accounts or XAI_API_KEY before using X Search.");
            }

            if (!Uri.TryCreate(resolved.BaseUrl.TrimEnd('/') + "/responses", UriKind.Absolute, out var endpoint)
                || (!endpoint.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                    && !endpoint.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
            {
                return Error("invalid_xai_endpoint", "The configured xAI endpoint is invalid.");
            }

            var reasoning = ReadString(configuration.Resolve("x_search.reasoning_effort"))
                .ToLowerInvariant();
            if (reasoning.Length > 0 && !ReasoningEfforts.Contains(reasoning))
            {
                return Error(
                    "invalid_x_search_configuration",
                    "x_search.reasoning_effort must be low, medium, high, or xhigh.");
            }

            var timeoutSeconds = ReadInteger(
                configuration.Resolve("x_search.timeout_seconds"),
                180,
                30,
                600);
            var retries = ReadInteger(
                configuration.Resolve("x_search.retries"),
                2,
                0,
                5);
            var tool = new JsonObject { ["type"] = "x_search" };
            AddArray(tool, "allowed_x_handles", validation.AllowedHandles);
            AddArray(tool, "excluded_x_handles", validation.ExcludedHandles);
            if (validation.FromDate is not null)
            {
                tool["from_date"] = validation.FromDate;
            }

            if (validation.ToDate is not null)
            {
                tool["to_date"] = validation.ToDate;
            }

            if (validation.EnableImageUnderstanding)
            {
                tool["enable_image_understanding"] = true;
            }

            if (validation.EnableVideoUnderstanding)
            {
                tool["enable_video_understanding"] = true;
            }

            var payload = new JsonObject
            {
                ["model"] = model,
                ["input"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["role"] = "user",
                        ["content"] = validation.Query,
                    },
                },
                ["tools"] = new JsonArray(tool),
                ["store"] = false,
            };
            if (reasoning.Length > 0)
            {
                payload["reasoning"] = new JsonObject { ["effort"] = reasoning };
            }

            var response = await resolved.Credential.UseAsync(
                async (material, leaseToken) => await SendWithRetryAsync(
                    endpoint,
                    new string(material.Span),
                    payload,
                    timeoutSeconds,
                    retries,
                    leaseToken).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
            var answer = ExtractResponseText(response);
            var citations = response["citations"] is JsonArray topLevel
                ? (JsonArray)topLevel.DeepClone()
                : new JsonArray();
            var inlineCitations = ExtractInlineCitations(response);
            var activeFilters = new JsonArray();
            if (validation.AllowedHandles.Count > 0) activeFilters.Add("allowed_x_handles");
            if (validation.ExcludedHandles.Count > 0) activeFilters.Add("excluded_x_handles");
            if (validation.FromDate is not null) activeFilters.Add("from_date");
            if (validation.ToDate is not null) activeFilters.Add("to_date");
            var degraded = activeFilters.Count > 0
                           && citations.Count == 0
                           && inlineCitations.Count == 0;

            return Json(new JsonObject
            {
                ["success"] = true,
                ["provider"] = "xai",
                ["model"] = model,
                ["query"] = validation.Query,
                ["answer"] = answer,
                ["citations"] = citations,
                ["inline_citations"] = inlineCitations,
                ["degraded"] = degraded,
                ["degraded_reason"] = degraded
                    ? "No citations were returned for the active X Search filters."
                    : null,
            });
        }
        catch (ProviderResolutionException exception) when (
            exception.Code == ProviderResolutionErrorCode.MissingCredential)
        {
            return Error(
                "missing_xai_credential",
                "Configure an xAI credential in Accounts or XAI_API_KEY before using X Search.");
        }
        catch (ProviderResolutionException exception)
        {
            return Error(
                "xai_provider_unavailable",
                $"The xAI provider is unavailable ({exception.Code.ToString().ToLowerInvariant()}).");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Error("x_search_timeout", "xAI X Search timed out.");
        }
        catch (XSearchHttpException exception)
        {
            return Error(
                "x_search_http_error",
                $"xAI X Search returned HTTP {(int)exception.StatusCode}: {exception.SafeMessage}");
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException)
        {
            return Error("x_search_failed", "xAI X Search could not return a valid response.");
        }
    }

    private async Task<JsonObject> SendWithRetryAsync(
        Uri endpoint,
        string credential,
        JsonObject payload,
        int timeoutSeconds,
        int retries,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await SendAsync(
                    endpoint,
                    credential,
                    payload,
                    timeoutSeconds,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (XSearchHttpException exception) when (
                attempt < retries && (int)exception.StatusCode >= 500)
            {
                await Task.Delay(
                    TimeSpan.FromMilliseconds(Math.Min(5_000, 1_500 * (attempt + 1))),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException) when (attempt < retries)
            {
                await Task.Delay(
                    TimeSpan.FromMilliseconds(Math.Min(5_000, 1_500 * (attempt + 1))),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (
                !cancellationToken.IsCancellationRequested && attempt < retries)
            {
                await Task.Delay(
                    TimeSpan.FromMilliseconds(Math.Min(5_000, 1_500 * (attempt + 1))),
                    cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<JsonObject> SendAsync(
        Uri endpoint,
        string credential,
        JsonObject payload,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.UserAgent.ParseAdd("LLATIA-X-Search/1.0");
        request.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            timeout.Token).ConfigureAwait(false);
        var bytes = await ReadBoundedAsync(response.Content, timeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new XSearchHttpException(response.StatusCode, ExtractError(bytes));
        }

        return JsonNode.Parse(bytes) as JsonObject
               ?? throw new JsonException("Expected an xAI response object.");
    }

    private static async Task<byte[]> ReadBoundedAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > MaximumResponseBytes)
        {
            throw new IOException("xAI response exceeded the limit.");
        }

        await using var input = await content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = await input.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (output.Length + read > MaximumResponseBytes)
            {
                throw new IOException("xAI response exceeded the limit.");
            }

            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        return output.ToArray();
    }

    private static ValidationResult Validate(JsonObject arguments)
    {
        if (arguments.Any(pair => pair.Key is not (
                "query" or "allowed_x_handles" or "excluded_x_handles" or
                "from_date" or "to_date" or "enable_image_understanding" or
                "enable_video_understanding")))
        {
            return ValidationResult.Fail(Error(
                "invalid_arguments",
                "x_search contains an unsupported argument."));
        }

        var query = String(arguments, "query")?.Trim();
        if (string.IsNullOrWhiteSpace(query) || query.Length > MaximumQueryCharacters)
        {
            return ValidationResult.Fail(Error(
                "invalid_arguments",
                $"query must contain 1 to {MaximumQueryCharacters} characters."));
        }

        var allowed = Handles(arguments["allowed_x_handles"], "allowed_x_handles", out var error);
        if (error is not null) return ValidationResult.Fail(error);
        var excluded = Handles(arguments["excluded_x_handles"], "excluded_x_handles", out error);
        if (error is not null) return ValidationResult.Fail(error);
        if (allowed.Count > 0 && excluded.Count > 0)
        {
            return ValidationResult.Fail(Error(
                "invalid_arguments",
                "allowed_x_handles and excluded_x_handles cannot be used together."));
        }

        var fromDate = String(arguments, "from_date")?.Trim();
        var toDate = String(arguments, "to_date")?.Trim();
        if (!TryDate(fromDate, "from_date", out var parsedFrom, out error)
            || !TryDate(toDate, "to_date", out var parsedTo, out error))
        {
            return ValidationResult.Fail(error!);
        }

        if (parsedFrom is not null && parsedTo is not null && parsedFrom > parsedTo)
        {
            return ValidationResult.Fail(Error(
                "invalid_arguments",
                "from_date must be on or before to_date."));
        }

        if (parsedFrom is not null && parsedFrom > DateOnly.FromDateTime(DateTime.UtcNow))
        {
            return ValidationResult.Fail(Error(
                "invalid_arguments",
                "from_date cannot be in the future."));
        }

        return new ValidationResult(
            query,
            allowed,
            excluded,
            parsedFrom?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            parsedTo?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            Boolean(arguments, "enable_image_understanding"),
            Boolean(arguments, "enable_video_understanding"),
            null);
    }

    private static IReadOnlyList<string> Handles(
        JsonNode? node,
        string field,
        out ToolResult? error)
    {
        error = null;
        if (node is null)
        {
            return Array.Empty<string>();
        }

        if (node is not JsonArray array)
        {
            error = Error("invalid_arguments", $"{field} must be an array of X handles.");
            return Array.Empty<string>();
        }

        var result = new List<string>();
        foreach (var item in array)
        {
            if (item is not JsonValue value || !value.TryGetValue<string>(out var raw))
            {
                error = Error("invalid_arguments", $"{field} must contain only strings.");
                return Array.Empty<string>();
            }

            var handle = raw.Trim().TrimStart('@');
            if (!HandleRegex().IsMatch(handle))
            {
                error = Error("invalid_arguments", $"{field} contains an invalid X handle.");
                return Array.Empty<string>();
            }

            if (!result.Contains(handle, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(handle);
            }
        }

        if (result.Count > MaximumHandles)
        {
            error = Error(
                "invalid_arguments",
                $"{field} supports at most {MaximumHandles} handles.");
            return Array.Empty<string>();
        }

        return result;
    }

    private static bool TryDate(
        string? value,
        string field,
        out DateOnly? date,
        out ToolResult? error)
    {
        date = null;
        error = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        if (!DateOnly.TryParseExact(
                value,
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var parsed))
        {
            error = Error("invalid_arguments", $"{field} must use YYYY-MM-DD format.");
            return false;
        }

        date = parsed;
        return true;
    }

    private static string ExtractResponseText(JsonObject response)
    {
        var outputText = String(response, "output_text")?.Trim();
        if (!string.IsNullOrWhiteSpace(outputText))
        {
            return outputText;
        }

        var parts = new List<string>();
        if (response["output"] is JsonArray output)
        {
            foreach (var item in output.OfType<JsonObject>())
            {
                if (!string.Equals(String(item, "type"), "message", StringComparison.Ordinal)
                    || item["content"] is not JsonArray content)
                {
                    continue;
                }

                foreach (var part in content.OfType<JsonObject>())
                {
                    if (String(part, "type") is "output_text" or "text"
                        && String(part, "text")?.Trim() is { Length: > 0 } text)
                    {
                        parts.Add(text);
                    }
                }
            }
        }

        return string.Join("\n\n", parts);
    }

    private static JsonArray ExtractInlineCitations(JsonObject response)
    {
        var result = new JsonArray();
        if (response["output"] is not JsonArray output)
        {
            return result;
        }

        foreach (var item in output.OfType<JsonObject>())
        {
            if (item["content"] is not JsonArray content)
            {
                continue;
            }

            foreach (var part in content.OfType<JsonObject>())
            {
                if (part["annotations"] is not JsonArray annotations)
                {
                    continue;
                }

                foreach (var annotation in annotations.OfType<JsonObject>())
                {
                    if (string.Equals(
                            String(annotation, "type"),
                            "url_citation",
                            StringComparison.Ordinal))
                    {
                        result.Add(new JsonObject
                        {
                            ["url"] = String(annotation, "url") ?? string.Empty,
                            ["title"] = String(annotation, "title") ?? string.Empty,
                            ["start_index"] = annotation["start_index"]?.DeepClone(),
                            ["end_index"] = annotation["end_index"]?.DeepClone(),
                        });
                    }
                }
            }
        }

        return result;
    }

    private static string ExtractError(byte[] bytes)
    {
        try
        {
            var root = JsonNode.Parse(bytes) as JsonObject;
            var error = root?["error"];
            var message = error is JsonObject objectError
                ? String(objectError, "message") ?? String(objectError, "code")
                : error is JsonValue value && value.TryGetValue<string>(out var text)
                    ? text
                    : root is null ? null : String(root, "message");
            return SafeText(message);
        }
        catch (JsonException)
        {
            return "upstream request failed";
        }
    }

    private bool SafeCredentialHint()
    {
        try
        {
            return _credentialHint();
        }
        catch
        {
            return false;
        }
    }

    private static void AddArray(JsonObject target, string name, IReadOnlyList<string> values)
    {
        if (values.Count > 0)
        {
            target[name] = new JsonArray(values.Select(value => (JsonNode)value).ToArray());
        }
    }

    private static string ReadString(object? value) =>
        Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;

    private static int ReadInteger(object? value, int fallback, int minimum, int maximum) =>
        int.TryParse(ReadString(value), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Clamp(parsed, minimum, maximum)
            : fallback;

    private static string? String(JsonObject values, string name) =>
        values[name] is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;

    private static bool Boolean(JsonObject values, string name) =>
        values[name] is JsonValue value
        && (value.TryGetValue<bool>(out var flag) && flag
            || value.TryGetValue<string>(out var text) && bool.TryParse(text, out flag) && flag);

    private static string SafeText(string? value)
    {
        var text = string.IsNullOrWhiteSpace(value)
            ? "upstream request failed"
            : value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length <= 500 ? text : text[..500] + "…";
    }

    private static JsonObject Schema() => new()
    {
        ["name"] = ToolName,
        ["description"] =
            "Search current X posts, profiles, and threads with xAI's built-in X Search. " +
            "Use this for discussion or claims on X rather than general web pages.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["query"] = new JsonObject { ["type"] = "string", ["maxLength"] = MaximumQueryCharacters },
                ["allowed_x_handles"] = HandleArraySchema("Only include these X handles (max 10)."),
                ["excluded_x_handles"] = HandleArraySchema("Exclude these X handles (max 10)."),
                ["from_date"] = new JsonObject { ["type"] = "string", ["description"] = "Start date, YYYY-MM-DD." },
                ["to_date"] = new JsonObject { ["type"] = "string", ["description"] = "End date, YYYY-MM-DD." },
                ["enable_image_understanding"] = new JsonObject { ["type"] = "boolean", ["default"] = false },
                ["enable_video_understanding"] = new JsonObject { ["type"] = "boolean", ["default"] = false },
            },
            ["required"] = new JsonArray("query"),
            ["additionalProperties"] = false,
        },
    };

    private static JsonObject HandleArraySchema(string description) => new()
    {
        ["type"] = "array",
        ["maxItems"] = MaximumHandles,
        ["items"] = new JsonObject { ["type"] = "string" },
        ["description"] = description,
    };

    private static ToolResult Json(JsonObject payload) => new(payload.ToJsonString());

    private static ToolResult Error(string code, string message) => new(
        new JsonObject
        {
            ["success"] = false,
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message,
            },
        }.ToJsonString(),
        IsError: true);

    [GeneratedRegex("^[A-Za-z0-9_]{1,15}$", RegexOptions.CultureInvariant)]
    private static partial Regex HandleRegex();

    private sealed record ValidationResult(
        string? Query,
        IReadOnlyList<string> AllowedHandles,
        IReadOnlyList<string> ExcludedHandles,
        string? FromDate,
        string? ToDate,
        bool EnableImageUnderstanding,
        bool EnableVideoUnderstanding,
        ToolResult? Error)
    {
        public static ValidationResult Fail(ToolResult error) => new(
            null,
            Array.Empty<string>(),
            Array.Empty<string>(),
            null,
            null,
            false,
            false,
            error);
    }

    private sealed class XSearchHttpException(HttpStatusCode statusCode, string safeMessage)
        : Exception(safeMessage)
    {
        public HttpStatusCode StatusCode { get; } = statusCode;

        public string SafeMessage { get; } = safeMessage;
    }
}
