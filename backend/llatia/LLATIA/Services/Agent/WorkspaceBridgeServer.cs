using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Identity;
using LLATIA.Trust;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LLATIA.Services.Agent;

public sealed class WorkspaceBridgeServer(WorkspaceBackendOptions options, WorkspaceRpc rpc, IHostApplicationLifetime lifetime) : IHostedService, IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private WebApplication? _server;
    private Task? _observer;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = [],
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Listen(IPAddress.Loopback, 0);
            kestrel.Limits.MaxRequestBodySize = 1024 * 1024;
        });
        var app = builder.Build();
        app.Use(async (http, next) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!IsAuthorized(http))
            {
                http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            await next(http).ConfigureAwait(false);
        });
        app.MapGet("/health", () => Results.Json(new { ready = true, protocol = 1 }));
        app.MapPost("/rpc", (Func<HttpContext, Task<IResult>>)HandleRpcAsync);
        app.MapGet("/events", StreamEventsAsync);
        app.MapPost("/shutdown", (HttpContext http) =>
        {
            http.Response.OnCompleted(() => { lifetime.StopApplication(); return Task.CompletedTask; });
            return Results.Json(new { accepted = true });
        });
        _server = app;
        _observer = rpc.ObserveAsync(_stop.Token);
        await app.StartAsync(cancellationToken).ConfigureAwait(false);
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()
            ?? throw new InvalidOperationException("Workspace address unavailable.");
        var address = new Uri(System.Linq.Enumerable.Single(addresses.Addresses));
        var temporary = options.ReadyFile + ".tmp";
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(new { port = address.Port, pid = Environment.ProcessId, protocol = 1 }), cancellationToken).ConfigureAwait(false);
        File.Move(temporary, options.ReadyFile, overwrite: true);
        _ = WatchParentAsync(_stop.Token);
    }

    private bool IsAuthorized(HttpContext http)
    {
        if (http.Connection.RemoteIpAddress is not { } ip || !IPAddress.IsLoopback(ip) || http.Request.Headers.ContainsKey("Origin")) return false;
        if (!http.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.Ordinal)) return false;
        var supplied = http.Request.Headers.Authorization.ToString()[7..];
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(supplied), Encoding.UTF8.GetBytes(options.Token));
    }

    private async Task<IResult> HandleRpcAsync(HttpContext http)
    {
        try
        {
            var request = await http.Request.ReadFromJsonAsync<RpcRequest>(WorkspaceRpc.Json, http.RequestAborted).ConfigureAwait(false);
            if (request is null || string.IsNullOrWhiteSpace(request.Method)) return Results.BadRequest(new { error = "A workspace method is required." });
            var result = await rpc.InvokeAsync(request.Method, request.Params, http.RequestAborted).ConfigureAwait(false);
            return Results.Json(new { result }, WorkspaceRpc.Json);
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested) { throw; }
        catch (TiallaAccountException ex) { return Results.Json(new { error = ex.Message, code = ex.Code }, statusCode: 400); }
        catch (Exception ex) when (ex is ArgumentException or JsonException or FormatException or InvalidOperationException or NotSupportedException)
        {
            return Results.Json(new { error = SecretRedactor.Redact(ex.Message) ?? "The workspace request failed." }, statusCode: 400);
        }
        catch (HttpRequestException ex)
        {
            // Only a status/category crosses the local RPC boundary, never URLs, headers or bodies.
            var category = ex.StatusCode is { } status ? $"HTTP {(int)status}" : "network transport";
            if (ex.Data["relayValidation"] is string code && System.Text.RegularExpressions.Regex.IsMatch(code, "^[A-Z_]{1,40}$"))
                category += "; " + code;
            return Results.Json(new { error = $"The model service request failed ({category}).", code = "UPSTREAM_HTTP_FAILED" }, statusCode: 503);
        }
        catch (Exception ex) { return Results.Json(new { error = "The workspace service could not complete this operation.", code = ex.GetType().Name }, statusCode: 503); }
    }

    private async Task StreamEventsAsync(HttpContext http)
    {
        var after = long.TryParse(http.Request.Query["after"], out var sequence) ? Math.Max(0, sequence) : 0;
        http.Response.ContentType = "text/event-stream";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, _stop.Token);
        var ct = linked.Token;
        await http.Response.StartAsync(ct).ConfigureAwait(false);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var items = await rpc.ReadEventsAsync(after, ct).ConfigureAwait(false);
                if (items.Count == 0) await http.Response.WriteAsync(": heartbeat\n\n", ct).ConfigureAwait(false);
                foreach (var item in items)
                {
                    await http.Response.WriteAsync($"id: {item.Sequence}\ndata: {JsonSerializer.Serialize(item, WorkspaceRpc.Json)}\n\n", ct).ConfigureAwait(false);
                    after = item.Sequence;
                }
                await http.Response.Body.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task WatchParentAsync(CancellationToken ct)
    {
        try
        {
            using var parent = Process.GetProcessById(options.ParentPid);
            await parent.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (ArgumentException) { }
        if (!ct.IsCancellationRequested) lifetime.StopApplication();
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stop.Cancel();
        if (_server is not null) await _server.StopAsync(cancellationToken).ConfigureAwait(false);
        if (_observer is not null)
        {
            try { await _observer.WaitAsync(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if (_server is not null) await _server.DisposeAsync().ConfigureAwait(false);
        _stop.Dispose();
    }

    private sealed record RpcRequest(string Method, JsonElement Params);
}
