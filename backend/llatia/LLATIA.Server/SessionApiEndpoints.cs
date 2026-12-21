using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace LLATIA.Server;

public static class SessionApiEndpointRouteBuilderExtensions
{
    private const int MaximumSessionIdLength = 256;
    private const int MaximumMessagePageSize = 500;
    private const int DefaultMessagePageSize = 200;
    private static readonly TimeSpan SseKeepAliveInterval = TimeSpan.FromSeconds(15);

    private static readonly JsonSerializerOptions ResponseJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static IEndpointRouteBuilder MapLlatiaSessionApi(
        this IEndpointRouteBuilder endpoints,
        IAgentSessionApi? sessions,
        string? defaultModel = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapGet(
            "/api/sessions",
            (Func<HttpContext, Task<IResult>>)(http =>
                GuardAsync(() => ListSessionsAsync(http, sessions))));
        endpoints.MapPost(
            "/api/sessions",
            (Func<HttpContext, Task<IResult>>)(http =>
                GuardAsync(() => CreateSessionAsync(http, sessions, defaultModel))));
        endpoints.MapGet("/api/sessions/{sessionId}", (HttpContext http, string sessionId) =>
            GuardAsync(() => GetSessionAsync(http, sessions, sessionId)));
        endpoints.MapPatch("/api/sessions/{sessionId}", (HttpContext http, string sessionId) =>
            GuardAsync(() => PatchSessionAsync(http, sessions, sessionId)));
        endpoints.MapDelete("/api/sessions/{sessionId}", (HttpContext http, string sessionId) =>
            GuardAsync(() => DeleteSessionAsync(http, sessions, sessionId)));
        endpoints.MapGet("/api/sessions/{sessionId}/messages", (HttpContext http, string sessionId) =>
            GuardAsync(() => GetMessagesAsync(http, sessions, sessionId)));
        endpoints.MapPost("/api/sessions/{sessionId}/fork", (HttpContext http, string sessionId) =>
            GuardAsync(() => ForkSessionAsync(http, sessions, sessionId)));
        endpoints.MapPost("/api/sessions/{sessionId}/chat", (HttpContext http, string sessionId) =>
            GuardAsync(() => ChatAsync(http, sessions, sessionId)));
        endpoints.MapPost(
            "/api/sessions/{sessionId}/chat/stream",
            (HttpContext http, string sessionId) => StreamChatResponseAsync(http, sessions, sessionId));

        return endpoints;
    }

    private static async Task<IResult> ListSessionsAsync(HttpContext http, IAgentSessionApi? sessions)
    {
        var api = RequireApi(sessions);
        var limit = ParseNonnegativeInt(http.Request.Query["limit"], 50, 200);
        var offset = ParseNonnegativeInt(http.Request.Query["offset"], 0, 1_000_000);
        var source = EmptyToNull(http.Request.Query["source"]);
        var includeChildren = ParseBoolean(http.Request.Query["include_children"], false);
        var archived = EmptyToNull(http.Request.Query["archived"]) ?? "exclude";
        var order = EmptyToNull(http.Request.Query["order"]) ?? "recent";
        if (archived is not ("exclude" or "only" or "include") || order is not ("recent" or "created"))
            throw BadRequest("invalid_session_filter", "archived or order has an invalid value");
        var data = await api.ListSessionsAsync(
            new SessionApiListQuery(limit, offset, source, includeChildren, archived, order),
            http.RequestAborted).ConfigureAwait(false);

        return JsonResult(new Dictionary<string, object?>
        {
            ["object"] = "list",
            ["data"] = data,
            ["limit"] = limit,
            ["offset"] = offset,
            ["has_more"] = data.Count == limit,
        });
    }

    private static async Task<IResult> CreateSessionAsync(
        HttpContext http,
        IAgentSessionApi? sessions,
        string? defaultModel)
    {
        var api = RequireApi(sessions);
        var body = await ReadObjectAsync(http).ConfigureAwait(false);

        var rawId = FirstTruthyScalar(body, "id", "session_id");
        var sessionId = rawId is null
            ? $"api_{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}_{Guid.NewGuid().ToString("N")[..8]}"
            : rawId.Trim();
        ValidateSessionId(sessionId);

        var model = FirstTruthyScalar(body, "model") ?? defaultModel;
        string? systemPrompt = null;
        if (body.TryGetProperty("system_prompt", out var promptElement)
            && promptElement.ValueKind != JsonValueKind.Null)
        {
            if (promptElement.ValueKind != JsonValueKind.String)
            {
                throw BadRequest("invalid_system_prompt", "system_prompt must be a string");
            }

            systemPrompt = promptElement.GetString();
        }

        var hasTitle = body.TryGetProperty("title", out var titleElement)
            && titleElement.ValueKind != JsonValueKind.Null;
        var title = hasTitle ? ScalarToString(titleElement) : null;
        var session = await api.CreateSessionAsync(
            new SessionApiCreate(sessionId, model, systemPrompt, hasTitle, title),
            http.RequestAborted).ConfigureAwait(false);

        return SessionResult(session, StatusCodes.Status201Created);
    }

    private static async Task<IResult> GetSessionAsync(
        HttpContext http,
        IAgentSessionApi? sessions,
        string sessionId)
    {
        var session = await RequireApi(sessions)
            .GetSessionAsync(sessionId, http.RequestAborted).ConfigureAwait(false);
        return session is null ? NotFound(sessionId) : SessionResult(session);
    }

    private static async Task<IResult> PatchSessionAsync(
        HttpContext http,
        IAgentSessionApi? sessions,
        string sessionId)
    {
        var api = RequireApi(sessions);
        if (await api.GetSessionAsync(sessionId, http.RequestAborted).ConfigureAwait(false) is null)
        {
            return NotFound(sessionId);
        }

        var body = await ReadObjectAsync(http).ConfigureAwait(false);
        var unknown = body.EnumerateObject()
            .Select(property => property.Name)
            .Where(name => name is not ("title" or "end_reason" or "pinned" or "unread" or "archived" or "project_membership"))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        if (unknown.Length > 0)
        {
            throw BadRequest(
                "unsupported_session_field",
                $"Unsupported session fields: {string.Join(", ", unknown)}");
        }

        var hasTitle = body.TryGetProperty("title", out var titleElement);
        var title = hasTitle && titleElement.ValueKind != JsonValueKind.Null
            ? ScalarToString(titleElement)
            : null;
        string? endReason = null;
        if (body.TryGetProperty("end_reason", out var endReasonElement)
            && endReasonElement.ValueKind != JsonValueKind.Null)
        {
            endReason = ScalarToString(endReasonElement);
            if (string.IsNullOrEmpty(endReason))
            {
                endReason = null;
            }
        }

        bool? Flag(string key)
        {
            if (!body.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null) return null;
            if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw BadRequest("invalid_session_field", key + " must be a boolean");
            return value.GetBoolean();
        }

        var hasMembership = body.TryGetProperty("project_membership", out var membership);
        string? projectId = null;
        if (hasMembership)
        {
            if (membership.ValueKind != JsonValueKind.Object || !membership.TryGetProperty("state", out var state)
                || state.ValueKind != JsonValueKind.String)
                throw BadRequest("invalid_project_membership", "project_membership requires a state");
            projectId = state.GetString() switch
            {
                "auto" => null,
                "detached" => string.Empty,
                "assigned" when membership.TryGetProperty("project_id", out var id) && id.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(id.GetString()) => id.GetString(),
                _ => throw BadRequest("invalid_project_membership", "project_membership state or project_id is invalid"),
            };
        }

        var updated = await api.PatchSessionAsync(
            sessionId,
            new SessionApiPatch(hasTitle, title, endReason, Flag("pinned"), Flag("unread"), Flag("archived"), hasMembership, projectId),
            http.RequestAborted).ConfigureAwait(false);
        return updated is null ? NotFound(sessionId) : SessionResult(updated);
    }

    private static async Task<IResult> DeleteSessionAsync(
        HttpContext http,
        IAgentSessionApi? sessions,
        string sessionId)
    {
        var api = RequireApi(sessions);
        if (await api.GetSessionAsync(sessionId, http.RequestAborted).ConfigureAwait(false) is null)
        {
            return NotFound(sessionId);
        }

        var deleted = await api.DeleteSessionAsync(sessionId, http.RequestAborted).ConfigureAwait(false);
        return JsonResult(new Dictionary<string, object?>
        {
            ["object"] = "hermes.session.deleted",
            ["id"] = sessionId,
            ["deleted"] = deleted,
        });
    }

    private static async Task<IResult> GetMessagesAsync(
        HttpContext http,
        IAgentSessionApi? sessions,
        string sessionId)
    {
        var hasLimit = http.Request.Query.ContainsKey("limit");
        var hasCursor = http.Request.Query.ContainsKey("cursor");
        var isPaged = hasLimit || hasCursor;
        var limit = hasLimit
            ? ParsePositiveInt(
                http.Request.Query["limit"],
                MaximumMessagePageSize,
                "invalid_pagination",
                "limit must be a positive integer")
            : DefaultMessagePageSize;
        var cursor = hasCursor ? EmptyToNull(http.Request.Query["cursor"]) : null;
        var page = await RequireApi(sessions)
            .GetMessagesAsync(
                sessionId,
                new SessionApiMessageQuery(isPaged, limit, cursor),
                http.RequestAborted)
            .ConfigureAwait(false);
        if (page is null)
        {
            return NotFound(sessionId);
        }

        var payload = new Dictionary<string, object?>
        {
            ["object"] = "list",
            ["session_id"] = page.SessionId,
            ["data"] = page.Data,
        };
        if (page.Pagination is { } pagination)
        {
            payload["pagination"] = new Dictionary<string, object?>
            {
                ["limit"] = pagination.Limit,
                ["returned"] = pagination.Returned,
                ["has_more"] = pagination.HasMore,
                ["next_cursor"] = pagination.NextCursor,
            };
        }

        return JsonResult(payload);
    }

    private static async Task<IResult> ForkSessionAsync(
        HttpContext http,
        IAgentSessionApi? sessions,
        string sessionId)
    {
        var api = RequireApi(sessions);
        if (await api.GetSessionAsync(sessionId, http.RequestAborted).ConfigureAwait(false) is null)
        {
            return NotFound(sessionId);
        }

        var body = await ReadObjectAsync(http).ConfigureAwait(false);
        var rawId = FirstTruthyScalar(body, "id", "session_id");
        var forkId = rawId is null
            ? $"api_{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}_{Guid.NewGuid().ToString("N")[..8]}"
            : rawId.Trim();
        ValidateSessionId(forkId);

        var hasTitle = body.TryGetProperty("title", out var titleElement)
            && titleElement.ValueKind != JsonValueKind.Null;
        var title = hasTitle ? ScalarToString(titleElement) : null;
        var fork = await api.ForkSessionAsync(
            sessionId,
            new SessionApiFork(forkId, hasTitle, title),
            http.RequestAborted).ConfigureAwait(false);
        return fork is null ? NotFound(sessionId) : SessionResult(fork, StatusCodes.Status201Created);
    }

    private static async Task<IResult> ChatAsync(
        HttpContext http,
        IAgentSessionApi? sessions,
        string sessionId)
    {
        var api = RequireApi(sessions);
        if (await api.GetSessionAsync(sessionId, http.RequestAborted).ConfigureAwait(false) is null)
        {
            return NotFound(sessionId);
        }

        var body = await ReadObjectAsync(http).ConfigureAwait(false);
        var request = ParseChatRequest(body);
        var completion = await api.ChatAsync(sessionId, request, http.RequestAborted)
            .ConfigureAwait(false);
        if (completion is null)
        {
            return NotFound(sessionId);
        }

        http.Response.Headers["X-LLATIA-Session-Id"] = completion.SessionId;
        http.Response.Headers["X-Hermes-Session-Id"] = completion.SessionId;
        return JsonResult(new Dictionary<string, object?>
        {
            ["object"] = "hermes.session.chat.completion",
            ["session_id"] = completion.SessionId,
            ["message"] = new Dictionary<string, object?>
            {
                ["role"] = "assistant",
                ["content"] = completion.Content,
            },
            ["usage"] = completion.Usage,
        });
    }

    private static async Task StreamChatResponseAsync(
        HttpContext http,
        IAgentSessionApi? sessions,
        string sessionId)
    {
        try
        {
            var api = RequireApi(sessions);
            if (await api.GetSessionAsync(sessionId, http.RequestAborted).ConfigureAwait(false) is null)
            {
                await WriteErrorAsync(
                    http,
                    StatusCodes.Status404NotFound,
                    $"Session not found: {sessionId}",
                    "session_not_found").ConfigureAwait(false);
                return;
            }

            var body = await ReadObjectAsync(http).ConfigureAwait(false);
            var request = ParseChatRequest(body);
            http.Response.StatusCode = StatusCodes.Status200OK;
            http.Response.ContentType = "text/event-stream";
            http.Response.Headers.CacheControl = "no-cache";
            http.Response.Headers["X-Accel-Buffering"] = "no";
            http.Response.Headers["X-LLATIA-Session-Id"] = sessionId;
            http.Response.Headers["X-Hermes-Session-Id"] = sessionId;

            await using var enumerator = api
                .StreamChatAsync(sessionId, request, http.RequestAborted)
                .GetAsyncEnumerator(http.RequestAborted);
            while (true)
            {
                var moveNext = enumerator.MoveNextAsync().AsTask();
                while (!moveNext.IsCompleted)
                {
                    using var keepAliveCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                        http.RequestAborted);
                    var keepAlive = Task.Delay(SseKeepAliveInterval, keepAliveCancellation.Token);
                    if (await Task.WhenAny(moveNext, keepAlive).ConfigureAwait(false) == moveNext)
                    {
                        keepAliveCancellation.Cancel();
                        break;
                    }

                    await http.Response.WriteAsync(": keepalive\n\n", http.RequestAborted)
                        .ConfigureAwait(false);
                    await http.Response.Body.FlushAsync(http.RequestAborted).ConfigureAwait(false);
                }

                if (!await moveNext.ConfigureAwait(false))
                {
                    break;
                }

                await WriteSseEventAsync(http, enumerator.Current, http.RequestAborted)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
        }
        catch (SessionApiOperationException exception) when (!http.Response.HasStarted)
        {
            await WriteErrorAsync(http, exception.StatusCode, exception.Message, exception.Code)
                .ConfigureAwait(false);
        }
        catch when (!http.Response.HasStarted)
        {
            await WriteErrorAsync(
                http,
                StatusCodes.Status503ServiceUnavailable,
                "Session database unavailable",
                "session_db_unavailable").ConfigureAwait(false);
        }
        catch
        {
            var error = new SessionApiStreamEvent(
                "error",
                JsonSerializer.SerializeToElement(new { message = "Session chat stream failed" }));
            var done = new SessionApiStreamEvent(
                "done",
                JsonSerializer.SerializeToElement(new { }));
            try
            {
                await WriteSseEventAsync(http, error, CancellationToken.None).ConfigureAwait(false);
                await WriteSseEventAsync(http, done, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private static SessionApiChatRequest ParseChatRequest(JsonElement body)
    {
        JsonElement message = default;
        var found = false;
        foreach (var name in new[] { "message", "input" })
        {
            if (!body.TryGetProperty(name, out var candidate)
                || candidate.ValueKind is JsonValueKind.Null or JsonValueKind.False
                || (candidate.ValueKind == JsonValueKind.String
                    && string.IsNullOrWhiteSpace(candidate.GetString())))
            {
                continue;
            }

            message = candidate;
            found = true;
            break;
        }

        if (!found)
        {
            throw BadRequest("missing_message", "Missing 'message' field");
        }

        if (message.ValueKind != JsonValueKind.String)
        {
            throw BadRequest("invalid_message", "message must be a string");
        }

        foreach (var name in new[] { "system_message", "instructions" })
        {
            if (!body.TryGetProperty(name, out var systemMessage)
                || systemMessage.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            if (systemMessage.ValueKind != JsonValueKind.String)
            {
                throw BadRequest("invalid_system_message", "system_message must be a string");
            }

            if (!string.IsNullOrEmpty(systemMessage.GetString()))
            {
                throw BadRequest(
                    "unsupported_system_message",
                    "Per-turn system_message/instructions are not supported by this engine");
            }
        }

        return new SessionApiChatRequest(message.GetString()!);
    }

    private static async Task WriteSseEventAsync(
        HttpContext http,
        SessionApiStreamEvent streamEvent,
        CancellationToken cancellationToken)
    {
        var safeName = streamEvent.Name.Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal);
        await http.Response.WriteAsync($"event: {safeName}\n", cancellationToken).ConfigureAwait(false);
        await http.Response.WriteAsync(
            $"data: {streamEvent.Data.GetRawText()}\n\n",
            cancellationToken).ConfigureAwait(false);
        await http.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> GuardAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (SessionApiOperationException exception)
        {
            return Error(exception.StatusCode, exception.Message, exception.Code);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return Error(
                StatusCodes.Status503ServiceUnavailable,
                "Session database unavailable",
                "session_db_unavailable");
        }
    }

    private static IAgentSessionApi RequireApi(IAgentSessionApi? sessions)
        => sessions ?? throw new SessionApiOperationException(
            StatusCodes.Status503ServiceUnavailable,
            "session_db_unavailable",
            "Session database unavailable");

    private static async Task<JsonElement> ReadObjectAsync(HttpContext http)
    {
        try
        {
            using var document = await JsonDocument.ParseAsync(
                http.Request.Body,
                cancellationToken: http.RequestAborted).ConfigureAwait(false);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw BadRequest("invalid_request", "Request body must be a JSON object");
            }

            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw BadRequest("invalid_json", "Invalid JSON in request body");
        }
    }

    private static SessionApiOperationException BadRequest(string code, string message)
        => new(StatusCodes.Status400BadRequest, code, message);

    private static IResult NotFound(string sessionId)
        => Error(
            StatusCodes.Status404NotFound,
            $"Session not found: {sessionId}",
            "session_not_found");

    private static IResult SessionResult(
        SessionApiSession session,
        int statusCode = StatusCodes.Status200OK)
        => JsonResult(new Dictionary<string, object?>
        {
            ["object"] = "hermes.session",
            ["session"] = session,
        }, statusCode);

    private static IResult Error(int statusCode, string message, string? code)
        => JsonResult(ErrorPayload(message, code), statusCode);

    private static Dictionary<string, object?> ErrorPayload(string message, string? code)
        => new()
        {
            ["error"] = new Dictionary<string, object?>
            {
                ["message"] = message,
                ["type"] = "invalid_request_error",
                ["param"] = null,
                ["code"] = code,
            },
        };

    private static Task WriteErrorAsync(
        HttpContext http,
        int statusCode,
        string message,
        string? code)
    {
        http.Response.StatusCode = statusCode;
        return http.Response.WriteAsJsonAsync(
            ErrorPayload(message, code),
            ResponseJson,
            http.RequestAborted);
    }

    private static IResult JsonResult(object payload, int statusCode = StatusCodes.Status200OK)
        => Results.Json(payload, ResponseJson, statusCode: statusCode);

    private static int ParseNonnegativeInt(string? value, int fallback, int maximum)
        => int.TryParse(value, out var parsed) && parsed >= 0
            ? Math.Min(parsed, maximum)
            : fallback;

    private static int ParsePositiveInt(
        string? value,
        int maximum,
        string errorCode,
        string errorMessage)
    {
        if (!int.TryParse(value, out var parsed) || parsed <= 0)
        {
            throw BadRequest(errorCode, errorMessage);
        }

        return Math.Min(parsed, maximum);
    }

    private static bool ParseBoolean(string? value, bool fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "1" or "true" or "yes" or "on" => true,
            "0" or "false" or "no" or "off" => false,
            _ => fallback,
        };
    }

    private static string? EmptyToNull(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string? FirstTruthyScalar(JsonElement body, params string[] names)
    {
        foreach (var name in names)
        {
            if (!body.TryGetProperty(name, out var element)
                || element.ValueKind is JsonValueKind.Null or JsonValueKind.False)
            {
                continue;
            }

            var value = ScalarToString(element);
            var numericZero = element.ValueKind == JsonValueKind.Number
                && element.TryGetDouble(out var numeric)
                && numeric == 0;
            if (!string.IsNullOrEmpty(value) && !numericZero)
            {
                return value;
            }
        }

        return null;
    }

    private static string? ScalarToString(JsonElement element)
        => element.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => element.GetString(),
            _ => element.ToString(),
        };

    private static void ValidateSessionId(string sessionId)
    {
        var unsafePath = sessionId.Contains("..", StringComparison.Ordinal)
            || sessionId.Contains('/')
            || sessionId.Contains('\\')
            || (sessionId.Length >= 2 && char.IsLetter(sessionId[0]) && sessionId[1] == ':');
        if (string.IsNullOrWhiteSpace(sessionId)
            || sessionId.IndexOfAny(['\r', '\n', '\0']) >= 0
            || unsafePath
            || sessionId.Length > MaximumSessionIdLength)
        {
            throw BadRequest("invalid_session_id", "Invalid session ID");
        }
    }
}
