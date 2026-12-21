using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace LLATIA.Server;

public sealed class LocalBearerAuthMiddleware
{
    private const string Scheme = "Bearer ";
    private const string UnauthorizedJson = "{\"error\":\"Unauthorized. Invalid or missing Local API Key.\"}";

    private readonly RequestDelegate _next;
    private readonly Func<string?> _keyProvider;
    private readonly Func<bool> _usesGatewayKeys;

    public LocalBearerAuthMiddleware(RequestDelegate next, Func<string?> keyProvider, Func<bool> usesGatewayKeys)
    {
        _next = next;
        _keyProvider = keyProvider;
        _usesGatewayKeys = usesGatewayKeys;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if ((!context.Request.Path.StartsWithSegments("/v1")
            && !context.Request.Path.StartsWithSegments("/api/sessions")) || _usesGatewayKeys())
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var key = _keyProvider();
        if (string.IsNullOrWhiteSpace(key)
            || !IsAuthorized(context.Request.Headers.Authorization.ToString(), key))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(UnauthorizedJson).ConfigureAwait(false);
            return;
        }

        await _next(context).ConfigureAwait(false);
    }

    private static bool IsAuthorized(string? authorizationHeader, string key)
    {
        if (string.IsNullOrEmpty(authorizationHeader) ||
            !authorizationHeader.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase))
            return false;

        var presented = Encoding.UTF8.GetBytes(authorizationHeader[Scheme.Length..].Trim());
        var expected = Encoding.UTF8.GetBytes(key);

        return CryptographicOperations.FixedTimeEquals(presented, expected);
    }
}
