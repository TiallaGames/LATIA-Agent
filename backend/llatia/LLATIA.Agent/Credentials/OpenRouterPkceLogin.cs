using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LLATIA.Agent.Credentials;

public sealed class OpenRouterPkceLogin : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly string _state = Base64Url(RandomNumberGenerator.GetBytes(32));
    private readonly string _verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
    private readonly Uri _callback;
    public Uri AuthorizationUri { get; }

    public OpenRouterPkceLogin()
    {
        _listener.Start(4);
        _callback = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/oauth/openrouter");
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(_verifier)));
        AuthorizationUri = new Uri("https://openrouter.ai/auth?callback_url=" + Uri.EscapeDataString(_callback.AbsoluteUri)
            + "&state=" + _state + "&code_challenge_method=S256&code_challenge=" + challenge);
    }

    public async Task<string> CompleteAsync(HttpClient client, CancellationToken cancellationToken)
    {
        while (true)
        {
            using var socket = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            if (socket.Client.RemoteEndPoint is not IPEndPoint remote || !IPAddress.IsLoopback(remote.Address)) continue;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            var stream = socket.GetStream();
            Dictionary<string, string>? query;
            try { query = await ReadCallbackAsync(stream, timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { continue; }
            catch (IOException) { continue; }
            if (query is null)
            {
                await RespondAsync(stream, false, timeout.Token).ConfigureAwait(false);
                continue;
            }
            await RespondAsync(stream, true, timeout.Token).ConfigureAwait(false);
            _listener.Stop();
            if (query.ContainsKey("error") || !query.TryGetValue("code", out var code) || string.IsNullOrWhiteSpace(code))
                throw new InvalidOperationException("OpenRouter authorization was declined or cancelled.");
            using var response = await client.PostAsJsonAsync("https://openrouter.ai/api/v1/auth/keys",
                new { code, code_verifier = _verifier, code_challenge_method = "S256" }, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"OpenRouter authorization exchange failed (HTTP {(int)response.StatusCode}).");
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!json.RootElement.TryGetProperty("key", out var key) || key.ValueKind != JsonValueKind.String
                || key.GetString() is not { Length: > 12 } secret || !secret.StartsWith("sk-or-", StringComparison.Ordinal))
                throw new InvalidOperationException("OpenRouter did not issue a usable account key.");
            return secret;
        }
    }

    private async Task<Dictionary<string, string>?> ReadCallbackAsync(NetworkStream stream, CancellationToken token)
    {
        var bytes = new byte[8192];
        var length = 0;
        while (length < bytes.Length)
        {
            var count = await stream.ReadAsync(bytes.AsMemory(length), token).ConfigureAwait(false);
            if (count == 0) return null;
            length += count;
            var header = Encoding.ASCII.GetString(bytes, 0, length);
            if (!header.Contains("\r\n\r\n", StringComparison.Ordinal)) continue;
            var lines = header.Split("\r\n");
            var request = lines[0].Split(' ');
            if (request.Length != 3 || request[0] != "GET" || request[2] != "HTTP/1.1"
                || !request[1].StartsWith("/oauth/openrouter?", StringComparison.Ordinal)) return null;
            var hosts = lines.Where(line => line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (hosts.Length != 1 || hosts[0][5..].Trim() != _callback.Authority) return null;
            var query = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var part in request[1][(request[1].IndexOf('?') + 1)..].Split('&'))
            {
                var pair = part.Split('=', 2);
                if (!query.TryAdd(WebUtility.UrlDecode(pair[0]), pair.Length == 2 ? WebUtility.UrlDecode(pair[1]) : "")) return null;
            }
            return query.TryGetValue("state", out var state) && state == _state ? query : null;
        }
        return null;
    }

    private static async Task RespondAsync(NetworkStream stream, bool accepted, CancellationToken token)
    {
        var body = Encoding.UTF8.GetBytes(accepted
            ? "<!doctype html><meta charset=utf-8><title>LATIA Agent</title><p>Return to LATIA Agent to check your OpenRouter connection.</p>"
            : "<!doctype html><title>LATIA Agent</title><p>Invalid callback. Continue from the authorization page opened by LATIA Agent.</p>");
        var header = Encoding.ASCII.GetBytes($"HTTP/1.1 {(accepted ? "200 OK" : "400 Bad Request")}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nContent-Security-Policy: default-src 'none'; frame-ancestors 'none'\r\nConnection: close\r\n\r\n");
        try
        {
            await stream.WriteAsync(header, token).ConfigureAwait(false);
            await stream.WriteAsync(body, token).ConfigureAwait(false);
        }
        catch (IOException) { }
    }

    private static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    public void Dispose() => _listener.Stop();
}
