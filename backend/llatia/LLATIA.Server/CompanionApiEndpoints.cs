using System;
using System.Globalization;
using System.Text.Json;
using System.Threading.Tasks;
using LLATIA.Core.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;

namespace LLATIA.Server;

public static class CompanionApiEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };
    private const int MaxBodyBytes = 256 * 1024;

    public static void MapCompanionApi(this IEndpointRouteBuilder endpoints,
        ICompanionAgentApi? api, ILocalApiSecurityGateway? gateway)
    {
        var group = endpoints.MapGroup("/api/companion/v1");
        group.MapGet("/status", (Func<HttpContext, Task<IResult>>)(http =>
            GuardAsync(http, api, gateway, async (agent, access) =>
                await agent.GetStatusAsync(access, http.RequestAborted).ConfigureAwait(false))));
        group.MapPost("/runs", (Func<HttpContext, Task<IResult>>)(http =>
            GuardAsync(http, api, gateway, async (agent, access) =>
                await agent.StartRunAsync(access, await ReadBodyAsync<CompanionRunRequest>(http),
                    http.RequestAborted).ConfigureAwait(false), StatusCodes.Status202Accepted)));
        group.MapGet("/runs/{runId}", (HttpContext http, string runId) =>
            GuardAsync(http, api, gateway, async (agent, access) =>
                await agent.GetRunAsync(access, runId, ReadCursor(http), http.RequestAborted).ConfigureAwait(false)));
        group.MapPost("/runs/{runId}/cancel", (HttpContext http, string runId) =>
            GuardAsync(http, api, gateway, async (agent, access) =>
                await agent.CancelRunAsync(access, runId, http.RequestAborted).ConfigureAwait(false)));
        group.MapPost("/runs/{runId}/approval", (HttpContext http, string runId) =>
            GuardAsync(http, api, gateway, async (agent, access) =>
                await agent.RespondAsync(access, runId, await ReadBodyAsync<CompanionApprovalRequest>(http),
                    http.RequestAborted).ConfigureAwait(false)));
        group.MapPost("/runs/{runId}/approval-mode", (HttpContext http, string runId) =>
            GuardAsync(http, api, gateway, async (agent, access) =>
                await agent.SetApprovalModeAsync(access, runId, await ReadBodyAsync<CompanionApprovalModeRequest>(http),
                    http.RequestAborted).ConfigureAwait(false)));
        group.MapGet("/runs/{runId}/events", (HttpContext http, string runId) =>
            StreamAsync(http, api, gateway, runId));
        group.MapGet("/memory/{playerId}", (HttpContext http, string playerId) =>
            GuardAsync(http, api, gateway, async (agent, access) =>
                await agent.GetMemoryAsync(access, playerId, http.RequestAborted).ConfigureAwait(false)));
        group.MapPost("/memory/{playerId}", (HttpContext http, string playerId) =>
            GuardAsync(http, api, gateway, async (agent, access) =>
                await agent.MutateMemoryAsync(access, playerId, await ReadBodyAsync<CompanionMemoryMutation>(http),
                    http.RequestAborted).ConfigureAwait(false)));
    }

    private static async Task<IResult> GuardAsync<T>(HttpContext http,
        ICompanionAgentApi? api, ILocalApiSecurityGateway? gateway,
        Func<ICompanionAgentApi, CompanionAccess, Task<T>> action, int status = StatusCodes.Status200OK)
    {
        try
        {
            http.Response.Headers.CacheControl = "no-store";
            var access = Authorize(http, api, gateway);
            var result = await action(api!, access).ConfigureAwait(false);
            return Results.Json(result, Json, statusCode: status);
        }
        catch (CompanionApiException ex) { return Error(ex.StatusCode, ex.Code, ex.Message); }
        catch (BadHttpRequestException ex) { return Error(ex.StatusCode, "invalid_request", "The companion request is invalid or too large."); }
        catch (JsonException) { return Error(400, "invalid_json", "Provide a valid JSON request."); }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested) { throw; }
        catch (Exception) { return Error(503, "agent_unavailable", "The companion Agent is temporarily unavailable."); }
    }

    private static CompanionAccess Authorize(HttpContext http, ICompanionAgentApi? api, ILocalApiSecurityGateway? gateway)
    {
        if (api is null || gateway is null)
            throw new CompanionApiException(503, "agent_unavailable", "The companion Agent is unavailable.");
        var auth = http.Request.Headers.Authorization.ToString();
        var request = new LocalApiRequestDescriptor
        {
            Endpoint = LocalApiEndpoint.Companion,
            PresentedKey = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..].Trim() : null,
            RemoteAddress = http.Connection.RemoteIpAddress?.ToString() ?? "",
            Origin = http.Request.Headers.Origin.ToString(),
        };
        var decision = gateway.Evaluate(request);
        if (!decision.Allowed || decision.Companion is null)
            throw new CompanionApiException(decision.Allowed ? 403 : decision.StatusCode, decision.ReasonCode,
                decision.Allowed ? "A companion pairing key is required." : decision.Message);
        gateway.RecordAccepted(decision, request, "companion");
        return new CompanionAccess(decision.KeyId, decision.Companion,
            () => gateway.IsCompanionKeyActive(decision.KeyId, decision.ClientId));
    }

    private static async Task<T> ReadBodyAsync<T>(HttpContext http)
    {
        if (!http.Request.HasJsonContentType())
            throw new CompanionApiException(415, "unsupported_content_type", "Use application/json for companion requests.");
        if (http.Request.ContentLength > MaxBodyBytes)
            throw new CompanionApiException(413, "body_too_large", "The companion request exceeds the size limit.");
        var feature = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false }) feature.MaxRequestBodySize = MaxBodyBytes;
        return await http.Request.ReadFromJsonAsync<T>(Json, http.RequestAborted).ConfigureAwait(false)
            ?? throw new CompanionApiException(400, "invalid_request", "A JSON body is required.");
    }

    private static long ReadCursor(HttpContext http)
    {
        var value = http.Request.Query["after"].ToString();
        if (string.IsNullOrEmpty(value)) value = http.Request.Headers["Last-Event-ID"].ToString();
        if (string.IsNullOrEmpty(value)) return 0;
        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var cursor))
            throw new CompanionApiException(400, "invalid_cursor", "The event cursor must be a nonnegative integer.");
        return cursor;
    }

    private static async Task StreamAsync(HttpContext http, ICompanionAgentApi? api,
        ILocalApiSecurityGateway? gateway, string runId)
    {
        try
        {
            var access = Authorize(http, api, gateway);
            var cursor = ReadCursor(http);
            var snapshot = await api!.GetRunAsync(access, runId, cursor, http.RequestAborted).ConfigureAwait(false);
            http.Response.ContentType = "text/event-stream";
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers["X-Accel-Buffering"] = "no";
            var first = true;
            var lastWrite = DateTimeOffset.UtcNow;
            while (!http.RequestAborted.IsCancellationRequested && access.IsAuthorized())
            {
                if (first || snapshot.Cursor != cursor || snapshot.Terminal || snapshot.Reset)
                {
                    var json = JsonSerializer.Serialize(snapshot, Json);
                    await http.Response.WriteAsync($"id: {snapshot.Cursor}\nevent: snapshot\ndata: {json}\n\n",
                        http.RequestAborted).ConfigureAwait(false);
                    await http.Response.Body.FlushAsync(http.RequestAborted).ConfigureAwait(false);
                    cursor = snapshot.Cursor;
                    first = false;
                    lastWrite = DateTimeOffset.UtcNow;
                }
                else if (DateTimeOffset.UtcNow - lastWrite >= TimeSpan.FromSeconds(10))
                {
                    await http.Response.WriteAsync(": keepalive\n\n", http.RequestAborted).ConfigureAwait(false);
                    await http.Response.Body.FlushAsync(http.RequestAborted).ConfigureAwait(false);
                    lastWrite = DateTimeOffset.UtcNow;
                }
                if (snapshot.Terminal) return;
                await Task.Delay(250, http.RequestAborted).ConfigureAwait(false);
                snapshot = await api.GetRunAsync(access, runId, cursor, http.RequestAborted).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested) { }
        catch (CompanionApiException ex)
        {
            if (!http.Response.HasStarted)
                await Error(ex.StatusCode, ex.Code, ex.Message).ExecuteAsync(http).ConfigureAwait(false);
        }
        catch (Exception)
        {
            if (!http.Response.HasStarted)
                await Error(503, "agent_unavailable", "The companion Agent is temporarily unavailable.").ExecuteAsync(http).ConfigureAwait(false);
        }
    }

    private static IResult Error(int status, string code, string message)
        => Results.Json(new { error = new { code, message } }, Json, statusCode: status);
}
