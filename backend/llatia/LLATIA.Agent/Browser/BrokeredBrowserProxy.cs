using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using LLATIA.Agent.Network;

namespace LLATIA.Agent.Browser;

internal sealed record BrowserProxyEndpoint(string Server, string Username, string Password);

internal sealed class BrokeredBrowserProxy : IAsyncDisposable
{
    private const int MaximumHeaderBytes = 64 * 1024;
    private readonly INetworkPolicyBroker _broker;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<long, Task> _connections = new();
    private readonly string _username = "llatia";
    private readonly string _password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private Task? _acceptLoop;
    private long _connectionSequence;
    private bool _started;

    public BrokeredBrowserProxy(INetworkPolicyBroker broker)
    {
        _broker = broker ?? throw new ArgumentNullException(nameof(broker));
    }

    public BrowserProxyEndpoint Start()
    {
        if (_started)
        {
            throw new InvalidOperationException("Browser policy proxy is already running.");
        }
        _listener.Start(32);
        _started = true;
        var endpoint = (IPEndPoint)_listener.LocalEndpoint;
        _acceptLoop = AcceptLoopAsync(_stop.Token);
        return new BrowserProxyEndpoint(
            $"http://127.0.0.1:{endpoint.Port}",
            _username,
            _password);
    }

    public async ValueTask DisposeAsync()
    {
        if (!_started)
        {
            _stop.Dispose();
            return;
        }
        _stop.Cancel();
        _listener.Stop();
        if (_acceptLoop is not null)
        {
            try
            {
                await _acceptLoop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
        var active = _connections.Values.ToArray();
        if (active.Length > 0)
        {
            try
            {
                await Task.WhenAll(active).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception exception) when (
                exception is TimeoutException or OperationCanceledException or IOException or SocketException)
            {
            }
        }
        _stop.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (
                exception is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                break;
            }
            var id = Interlocked.Increment(ref _connectionSequence);
            var task = HandleAsync(client, cancellationToken);
            _connections[id] = task;
            _ = task.ContinueWith(
                _completed => _connections.TryRemove(id, out _),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            client.NoDelay = true;
            var browser = client.GetStream();
            var headerBytes = await ReadHeadersAsync(browser, cancellationToken).ConfigureAwait(false);
            if (headerBytes is null)
            {
                return;
            }
            var headerText = Encoding.ASCII.GetString(headerBytes);
            var lines = headerText.Split("\r\n", StringSplitOptions.None);
            var requestParts = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (requestParts.Length != 3 || !HasValidCredentials(lines))
            {
                await WriteErrorAsync(browser, 407, "Proxy Authentication Required", cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            var method = requestParts[0].ToUpperInvariant();
            if (method == "CONNECT")
            {
                if (!TryParseAuthority(requestParts[1], out var host, out var port))
                {
                    await WriteErrorAsync(browser, 400, "Bad Request", cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }
                var uri = new UriBuilder(Uri.UriSchemeHttps, host, port).Uri;
                var decision = await AuthorizeAsync(uri, "CONNECT", cancellationToken)
                    .ConfigureAwait(false);
                if (!decision.Allowed)
                {
                    await WriteErrorAsync(browser, 403, "Forbidden", cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }
                using var remote = await ConnectAsync(host, port, decision, cancellationToken)
                    .ConfigureAwait(false);
                var remoteStream = remote.GetStream();
                await browser.WriteAsync(
                    "HTTP/1.1 200 Connection Established\r\nConnection: keep-alive\r\n\r\n"u8.ToArray(),
                    cancellationToken).ConfigureAwait(false);
                await PumpAsync(browser, remoteStream, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!Uri.TryCreate(requestParts[1], UriKind.Absolute, out var destination)
                || destination.Scheme is not ("http" or "https"))
            {
                await WriteErrorAsync(browser, 400, "Bad Request", cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
            var httpDecision = await AuthorizeAsync(destination, method, cancellationToken)
                .ConfigureAwait(false);
            if (!httpDecision.Allowed)
            {
                await WriteErrorAsync(browser, 403, "Forbidden", cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
            var destinationPort = destination.IsDefaultPort
                ? destination.Scheme == Uri.UriSchemeHttps ? 443 : 80
                : destination.Port;
            using var upstream = await ConnectAsync(
                    destination.IdnHost,
                    destinationPort,
                    httpDecision,
                    cancellationToken)
                .ConfigureAwait(false);
            var upstreamStream = upstream.GetStream();
            var rewritten = RewriteProxyRequest(lines, destination, method, requestParts[2]);
            await upstreamStream.WriteAsync(rewritten, cancellationToken).ConfigureAwait(false);
            await PumpAsync(browser, upstreamStream, cancellationToken).ConfigureAwait(false);
        }
    }

    private ValueTask<NetworkDecision> AuthorizeAsync(
        Uri uri,
        string method,
        CancellationToken cancellationToken)
        => _broker.AuthorizeAsync(
            new NetworkRequestContext
            {
                Uri = uri,
                Method = method,
                Purpose = NetworkPurpose.Browser,
                ToolName = "browser_proxy",
                DataClassification = NetworkDataClassification.Internal,
                RequestedMaximumUploadBytes = 8L * 1024 * 1024,
                RequestedMaximumDownloadBytes = 32L * 1024 * 1024,
                AcceptedMimeTypes = ["*/*"],
            },
            cancellationToken);

    private static async Task<TcpClient> ConnectAsync(
        string host,
        int port,
        NetworkDecision decision,
        CancellationToken cancellationToken)
    {
        Exception? last = null;
        foreach (var address in decision.ResolvedAddresses)
        {
            var client = new TcpClient(address.AddressFamily) { NoDelay = true };
            try
            {
                await client.ConnectAsync(address, port, cancellationToken).ConfigureAwait(false);
                return client;
            }
            catch (Exception exception) when (exception is SocketException or IOException)
            {
                last = exception;
                client.Dispose();
            }
        }
        throw new HttpRequestException($"Browser proxy could not connect to authorized host '{host}'.", last);
    }

    private bool HasValidCredentials(IReadOnlyList<string> lines)
    {
        var expected = "Basic " + Convert.ToBase64String(
            Encoding.UTF8.GetBytes(_username + ":" + _password));
        foreach (var line in lines.Skip(1))
        {
            var separator = line.IndexOf(':');
            if (separator > 0
                && line[..separator].Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase))
            {
                return CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(line[(separator + 1)..].Trim()),
                    Encoding.ASCII.GetBytes(expected));
            }
        }
        return false;
    }

    private static byte[] RewriteProxyRequest(
        IReadOnlyList<string> lines,
        Uri destination,
        string method,
        string version)
    {
        var builder = new StringBuilder();
        builder.Append(method).Append(' ')
            .Append(string.IsNullOrEmpty(destination.PathAndQuery) ? "/" : destination.PathAndQuery)
            .Append(' ').Append(version).Append("\r\n");
        foreach (var line in lines.Skip(1))
        {
            if (line.Length == 0)
            {
                continue;
            }
            var separator = line.IndexOf(':');
            if (separator <= 0)
            {
                continue;
            }
            var name = line[..separator];
            if (name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            builder.Append(line).Append("\r\n");
        }
        builder.Append("\r\n");
        return Encoding.ASCII.GetBytes(builder.ToString());
    }

    private static async Task<byte[]?> ReadHeadersAsync(
        NetworkStream stream,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var one = new byte[1];
        var matched = 0;
        byte[] terminator = "\r\n\r\n"u8.ToArray();
        while (buffer.Length < MaximumHeaderBytes)
        {
            var read = await stream.ReadAsync(one, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }
            buffer.WriteByte(one[0]);
            matched = one[0] == terminator[matched]
                ? matched + 1
                : one[0] == terminator[0] ? 1 : 0;
            if (matched == terminator.Length)
            {
                return buffer.ToArray();
            }
        }
        return null;
    }

    private static async Task PumpAsync(
        Stream browser,
        Stream remote,
        CancellationToken cancellationToken)
    {
        var outbound = CopyWithLimitAsync(
            browser,
            remote,
            8L * 1024 * 1024,
            cancellationToken);
        var inbound = CopyWithLimitAsync(
            remote,
            browser,
            32L * 1024 * 1024,
            cancellationToken);
        await Task.WhenAny(outbound, inbound).ConfigureAwait(false);
    }

    private static async Task CopyWithLimitAsync(
        Stream source,
        Stream destination,
        long maximumBytes,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        long total = 0;
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return;
            }
            total += read;
            if (total > maximumBytes)
            {
                throw new IOException("Browser proxy transfer exceeded the policy byte limit.");
            }
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static bool TryParseAuthority(string authority, out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        if (!Uri.TryCreate("https://" + authority, UriKind.Absolute, out var parsed)
            || string.IsNullOrWhiteSpace(parsed.Host)
            || parsed.Port is <= 0 or > 65535)
        {
            return false;
        }
        host = parsed.IdnHost;
        port = parsed.Port;
        return true;
    }

    private static async Task WriteErrorAsync(
        Stream stream,
        int status,
        string reason,
        CancellationToken cancellationToken)
    {
        var authentication = status == 407
            ? "Proxy-Authenticate: Basic realm=\"LLATIA\"\r\n"
            : string.Empty;
        var bytes = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {reason}\r\n{authentication}Connection: close\r\nContent-Length: 0\r\n\r\n");
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
    }
}
