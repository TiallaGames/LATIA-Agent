using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using LLATIA.Agent.SafetyTwin;

namespace LLATIA.Agent.Network;

public static class BrokeredHttpRequestOptions
{
    private static readonly HttpRequestOptionsKey<bool> NormalizeCallerCancellationKey =
        new("LLATIA.Agent.Network.NormalizeCallerCancellation");

    public static void NormalizeCallerCancellation(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Options.Set(NormalizeCallerCancellationKey, true);
    }

    internal static bool ShouldNormalizeCallerCancellation(HttpRequestMessage request)
        => request.Options.TryGetValue(NormalizeCallerCancellationKey, out bool enabled)
           && enabled;

    internal static void CopyCallerCancellationHandling(
        HttpRequestMessage source,
        HttpRequestMessage destination)
    {
        if (ShouldNormalizeCallerCancellation(source))
        {
            NormalizeCallerCancellation(destination);
        }
    }
}

public sealed class BrokeredHttpClientFactory : IBrokeredHttpClientFactory
{
    private readonly INetworkPolicyBroker _broker;
    private readonly ConcurrentBag<HttpClient> _clients = [];
    private bool _disposed;

    public BrokeredHttpClientFactory(INetworkPolicyBroker broker)
    {
        _broker = broker ?? throw new ArgumentNullException(nameof(broker));
    }

    public HttpClient CreateClient(NetworkClientDescriptor descriptor)
        => CreateClient(descriptor, configureTransport: null);

    public HttpClient CreateClient(
        NetworkClientDescriptor descriptor,
        Action<SocketsHttpHandler>? configureTransport)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(descriptor);
        var handler = new BrokeredHttpMessageHandler(_broker, descriptor, configureTransport);
        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _clients.Add(client);
        return client;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        while (_clients.TryTake(out var client))
        {
            client.Dispose();
        }
    }
}

public sealed class BrokeredHttpMessageHandler : HttpMessageHandler
{
    private const int AbsoluteMaximumRedirects = 8;
    private static readonly TimeSpan AddressAttemptDelay = TimeSpan.FromMilliseconds(250);
    private readonly INetworkPolicyBroker _broker;
    private readonly NetworkClientDescriptor _descriptor;
    private readonly DestinationPinStore _pins = new();
    private readonly HttpMessageInvoker _transport;

    public BrokeredHttpMessageHandler(
        INetworkPolicyBroker broker,
        NetworkClientDescriptor descriptor,
        Action<SocketsHttpHandler>? configureTransport = null)
    {
        _broker = broker ?? throw new ArgumentNullException(nameof(broker));
        _descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        var sockets = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip
                                     | DecompressionMethods.Deflate
                                     | DecompressionMethods.Brotli,
            UseCookies = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 16,
            EnableMultipleHttp2Connections = true,
            ConnectCallback = ConnectPinnedAsync,
        };
        configureTransport?.Invoke(sockets);
        sockets.AllowAutoRedirect = false;
        sockets.UseProxy = false;
        sockets.ConnectCallback = ConnectPinnedAsync;
        _transport = new HttpMessageInvoker(sockets, disposeHandler: true);
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.RequestUri is null)
        {
            throw new HttpRequestException("Network request has no URI.");
        }

        var current = request;
        string? previousHost = null;
        for (var hop = 0; hop <= Math.Min(_descriptor.MaximumRedirectHops, AbsoluteMaximumRedirects); hop++)
        {
            var uri = current.RequestUri
                ?? throw new HttpRequestException("Network request has no URI.");
            if (IsMutationMethod(current.Method)
                && SafetyTwinRuntime.TryGetIdempotencyKey(out var idempotencyKey)
                && !current.Headers.Contains("Idempotency-Key"))
            {
                current.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
            }
            var context = new NetworkRequestContext
            {
                Uri = uri,
                Method = current.Method.Method,
                Purpose = _descriptor.Purpose,
                ExecutionProfileId = _descriptor.ExecutionProfileId,
                ToolName = _descriptor.ToolName,
                RedirectHop = hop,
                PreviousOriginHost = previousHost,
                DataClassification = _descriptor.DataClassification,
                RequestedMaximumUploadBytes = _descriptor.MaximumUploadBytes,
                RequestedMaximumDownloadBytes = _descriptor.MaximumDownloadBytes,
                AcceptedMimeTypes = _descriptor.AcceptedMimeTypes,
            };
            var decision = await _broker.AuthorizeAsync(context, cancellationToken)
                .ConfigureAwait(false);
            if (!decision.Allowed || decision.Constraints is null)
            {
                throw new NetworkPolicyException(decision);
            }

            var port = uri.IsDefaultPort
                ? uri.Scheme == Uri.UriSchemeHttps ? 443 : 80
                : uri.Port;
            _pins.Authorize(uri.IdnHost, port, decision.ResolvedAddresses);
            await BufferAndLimitRequestContentAsync(
                current,
                decision.Constraints.MaximumUploadBytes,
                cancellationToken).ConfigureAwait(false);

            SafetyTwinRuntime.MarkExternalAttemptIfPlanned();
            HttpResponseMessage response;
            try
            {
                response = await _transport.SendAsync(current, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (
                ShouldNormalizeCallerCancellation(current, cancellationToken))
            {
                return CreateCallerCancelledResponse(current);
            }
            catch (HttpRequestException) when (
                ShouldNormalizeCallerCancellation(current, cancellationToken))
            {
                return CreateCallerCancelledResponse(current);
            }
            catch (IOException) when (
                ShouldNormalizeCallerCancellation(current, cancellationToken))
            {
                return CreateCallerCancelledResponse(current);
            }
            SafetyTwinRuntime.CommitNetwork(context);
            if (!IsRedirect(response.StatusCode) || response.Headers.Location is null)
            {
                await EnforceResponsePolicyAsync(
                    current,
                    response,
                    decision.Constraints,
                    cancellationToken)
                    .ConfigureAwait(false);
                return response;
            }

            if (hop >= decision.Constraints.MaximumRedirectHops
                || hop >= _descriptor.MaximumRedirectHops
                || hop >= AbsoluteMaximumRedirects)
            {
                response.Dispose();
                throw new HttpRequestException("Network redirect limit exceeded.");
            }

            var nextUri = response.Headers.Location.IsAbsoluteUri
                ? response.Headers.Location
                : new Uri(uri, response.Headers.Location);
            if (uri.Scheme == Uri.UriSchemeHttps && nextUri.Scheme == Uri.UriSchemeHttp)
            {
                response.Dispose();
                throw new HttpRequestException("HTTPS-to-HTTP redirect downgrade is denied.");
            }
            var nextMethod = RedirectMethod(current.Method, response.StatusCode);
            if (nextMethod == current.Method && current.Content is not null)
            {
                response.Dispose();
                throw new HttpRequestException("Redirect replay of a request body is denied.");
            }

            var crossOrigin = !SameOrigin(uri, nextUri);
            var redirected = CloneForRedirect(current, nextUri, nextMethod, crossOrigin);
            previousHost = uri.IdnHost;
            response.Dispose();
            if (!ReferenceEquals(current, request))
            {
                current.Dispose();
            }
            current = redirected;
        }

        throw new HttpRequestException("Network redirect limit exceeded.");
    }

    private static bool IsMutationMethod(HttpMethod method) =>
        method != HttpMethod.Get
        && method != HttpMethod.Head
        && method != HttpMethod.Options
        && method != HttpMethod.Trace;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _transport.Dispose();
        }
        base.Dispose(disposing);
    }

    private async ValueTask<Stream> ConnectPinnedAsync(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        var addresses = _pins.Get(context.DnsEndPoint.Host, context.DnsEndPoint.Port);
        if (addresses.Count == 0)
        {
            throw new HttpRequestException("Destination was not authorized before connect.");
        }

        var raceCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        var attempts = InterleaveAddressFamilies(addresses)
            .Select((address, index) => ConnectAddressAsync(
                address,
                context.DnsEndPoint.Port,
                TimeSpan.FromMilliseconds(AddressAttemptDelay.TotalMilliseconds * index),
                raceCancellation.Token))
            .ToList();
        Exception? last = null;
        try
        {
            while (attempts.Count > 0)
            {
                var completed = await Task.WhenAny(attempts).ConfigureAwait(false);
                attempts.Remove(completed);
                try
                {
                    var socket = await completed.ConfigureAwait(false);
                    raceCancellation.Cancel();
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception) when (
                    exception is SocketException
                        or IOException
                        or OperationCanceledException
                        or ObjectDisposedException)
                {
                    last = exception;
                }
            }
        }
        finally
        {
            raceCancellation.Cancel();
            ObserveAndDisposeConnectionAttempts(attempts, raceCancellation);
        }

        throw new HttpRequestException("Unable to connect to an authorized destination.", last);
    }

    private static async Task<Socket> ConnectAddressAsync(
        IPAddress address,
        int port,
        TimeSpan delay,
        CancellationToken cancellationToken)
    {
        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }

        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
        };
        try
        {
            await socket.ConnectAsync(
                new IPEndPoint(address, port),
                cancellationToken).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static IReadOnlyList<IPAddress> InterleaveAddressFamilies(
        IReadOnlyList<IPAddress> addresses)
    {
        if (addresses.Count < 2)
        {
            return addresses;
        }

        var preferredFamily = addresses[0].AddressFamily;
        var preferred = new Queue<IPAddress>(
            addresses.Where(address => address.AddressFamily == preferredFamily));
        var alternate = new Queue<IPAddress>(
            addresses.Where(address => address.AddressFamily != preferredFamily));
        if (alternate.Count == 0)
        {
            return addresses;
        }

        var interleaved = new List<IPAddress>(addresses.Count);
        while (preferred.Count > 0 || alternate.Count > 0)
        {
            if (preferred.TryDequeue(out var preferredAddress))
            {
                interleaved.Add(preferredAddress);
            }
            if (alternate.TryDequeue(out var alternateAddress))
            {
                interleaved.Add(alternateAddress);
            }
        }
        return interleaved;
    }

    private static void ObserveAndDisposeConnectionAttempts(
        IEnumerable<Task<Socket>> attempts,
        CancellationTokenSource raceCancellation)
    {
        var pending = attempts.ToArray();
        if (pending.Length == 0)
        {
            raceCancellation.Dispose();
            return;
        }

        _ = Task.WhenAll(pending).ContinueWith(
            completed =>
            {
                _ = completed.Exception;
                foreach (var attempt in pending)
                {
                    if (attempt.Status == TaskStatus.RanToCompletion)
                    {
                        attempt.Result.Dispose();
                    }
                    else if (attempt.IsFaulted)
                    {
                        _ = attempt.Exception;
                    }
                }
                raceCancellation.Dispose();
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static async Task BufferAndLimitRequestContentAsync(
        HttpRequestMessage request,
        long maximumBytes,
        CancellationToken cancellationToken)
    {
        if (request.Content is null)
        {
            return;
        }
        if (request.Content.Headers.ContentLength is > 0 and var declared
            && declared > maximumBytes)
        {
            throw new HttpRequestException("Network request body exceeds policy limit.");
        }

        var bytes = await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (bytes.LongLength > maximumBytes)
        {
            throw new HttpRequestException("Network request body exceeds policy limit.");
        }

        var replacement = new ByteArrayContent(bytes);
        CopyHeaders(request.Content.Headers, replacement.Headers);
        request.Content = replacement;
    }

    private static async Task EnforceResponsePolicyAsync(
        HttpRequestMessage request,
        HttpResponseMessage response,
        NetworkPolicyConstraints constraints,
        CancellationToken cancellationToken)
    {
        if (response.Content is null)
        {
            return;
        }
        if (response.Content.Headers.ContentLength is > 0 and var declared
            && declared > constraints.MaximumDownloadBytes)
        {
            response.Dispose();
            throw new HttpRequestException("Network response exceeds policy limit.");
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (string.IsNullOrWhiteSpace(mediaType))
        {
            mediaType = TryInferMissingMediaType(request, constraints);
            if (!string.IsNullOrWhiteSpace(mediaType))
            {
                response.Content.Headers.ContentType =
                    new MediaTypeHeaderValue(mediaType);
            }
        }
        if (constraints.AllowedMimeTypes.Count > 0
            && response.StatusCode is not (HttpStatusCode.NoContent or HttpStatusCode.NotModified)
            && response.Content.Headers.ContentLength != 0
            && string.IsNullOrWhiteSpace(mediaType))
        {
            if (!response.IsSuccessStatusCode)
            {
                ReplaceRejectedErrorContent(response, mediaType);
                return;
            }
            response.Dispose();
            throw new HttpRequestException("Network response omitted the policy-required MIME type.");
        }
        if (constraints.AllowedMimeTypes.Count > 0
            && !string.IsNullOrWhiteSpace(mediaType)
            && !constraints.AllowedMimeTypes.Any(pattern =>
                DefaultNetworkPolicyBroker.MimeMatches(pattern, mediaType)))
        {
            if (!response.IsSuccessStatusCode)
            {
                ReplaceRejectedErrorContent(response, mediaType);
                return;
            }
            response.Dispose();
            throw new HttpRequestException("Network response MIME type is denied by policy.");
        }

        var original = response.Content;
        var stream = await original.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var limited = new LengthLimitedReadStream(stream, constraints.MaximumDownloadBytes);
        var replacement = new StreamContent(limited);
        CopyHeaders(original.Headers, replacement.Headers);
        response.Content = replacement;
    }

    private static void ReplaceRejectedErrorContent(
        HttpResponseMessage response,
        string? mediaType)
    {
        var description = string.IsNullOrWhiteSpace(mediaType)
            ? "without a MIME type"
            : $"with MIME type '{mediaType}'";
        var replacement = new StringContent(
            $"Remote server returned HTTP {(int)response.StatusCode} {description}; " +
            "the incompatible error body was discarded by network policy.");
        response.Content.Dispose();
        response.Content = replacement;
    }

    private static string? TryInferMissingMediaType(
        HttpRequestMessage request,
        NetworkPolicyConstraints constraints)
    {
        if (constraints.AllowedMimeTypes.Count == 0)
        {
            return null;
        }

        var accepted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in request.Headers.Accept)
        {
            if (value.Quality is <= 0
                || string.IsNullOrWhiteSpace(value.MediaType)
                || value.MediaType.Contains('*', StringComparison.Ordinal))
            {
                return null;
            }

            accepted.Add(value.MediaType.Trim());
        }

        if (accepted.Count != 1)
        {
            return null;
        }

        var mediaType = accepted.Single();
        return constraints.AllowedMimeTypes.Any(pattern =>
            DefaultNetworkPolicyBroker.MimeMatches(pattern, mediaType))
            ? mediaType
            : null;
    }

    private static HttpRequestMessage CloneForRedirect(
        HttpRequestMessage source,
        Uri destination,
        HttpMethod method,
        bool stripCredentials)
    {
        var clone = new HttpRequestMessage(method, destination)
        {
            Version = source.Version,
            VersionPolicy = source.VersionPolicy,
        };
        foreach (var header in source.Headers)
        {
            if (stripCredentials && IsCredentialHeader(header.Key))
            {
                continue;
            }
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        BrokeredHttpRequestOptions.CopyCallerCancellationHandling(source, clone);
        clone.Headers.Host = null;
        return clone;
    }

    private static bool ShouldNormalizeCallerCancellation(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
        => cancellationToken.IsCancellationRequested
           && BrokeredHttpRequestOptions.ShouldNormalizeCallerCancellation(request);

    private static HttpResponseMessage CreateCallerCancelledResponse(HttpRequestMessage request)
        => new((HttpStatusCode)499)
        {
            RequestMessage = request,
            ReasonPhrase = "Client Closed Request",
            Content = new ByteArrayContent([]),
        };

    private static bool IsCredentialHeader(string name)
        => name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
           || name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase)
           || name.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
           || name.Contains("api-key", StringComparison.OrdinalIgnoreCase)
           || name.Contains("token", StringComparison.OrdinalIgnoreCase)
           || name.Contains("secret", StringComparison.OrdinalIgnoreCase);

    private static HttpMethod RedirectMethod(HttpMethod current, HttpStatusCode status)
        => status == HttpStatusCode.SeeOther
           || ((status is HttpStatusCode.Moved or HttpStatusCode.Redirect)
               && current == HttpMethod.Post)
            ? HttpMethod.Get
            : current;

    private static bool SameOrigin(Uri left, Uri right)
        => string.Equals(left.Scheme, right.Scheme, StringComparison.OrdinalIgnoreCase)
           && string.Equals(left.IdnHost, right.IdnHost, StringComparison.OrdinalIgnoreCase)
           && EffectivePort(left) == EffectivePort(right);

    private static int EffectivePort(Uri uri)
        => uri.IsDefaultPort ? uri.Scheme == Uri.UriSchemeHttps ? 443 : 80 : uri.Port;

    private static bool IsRedirect(HttpStatusCode status)
        => status is HttpStatusCode.Moved
            or HttpStatusCode.Redirect
            or HttpStatusCode.RedirectMethod
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static void CopyHeaders(HttpHeaders source, HttpHeaders destination)
    {
        foreach (var header in source)
        {
            destination.TryAddWithoutValidation(header.Key, header.Value);
        }
    }

    private sealed class DestinationPinStore
    {
        private readonly ConcurrentDictionary<string, Pin> _pins = new(StringComparer.OrdinalIgnoreCase);

        public void Authorize(string host, int port, IReadOnlyList<IPAddress> addresses)
            => _pins[Key(host, port)] = new Pin(addresses.ToArray(), DateTimeOffset.UtcNow.AddMinutes(2));

        public IReadOnlyList<IPAddress> Get(string host, int port)
        {
            if (!_pins.TryGetValue(Key(host, port), out var pin)
                || pin.ExpiresUtc < DateTimeOffset.UtcNow)
            {
                return [];
            }
            return pin.Addresses;
        }

        private static string Key(string host, int port) => $"{host.TrimEnd('.')}:{port}";

        private sealed record Pin(IReadOnlyList<IPAddress> Addresses, DateTimeOffset ExpiresUtc);
    }

    private sealed class LengthLimitedReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _maximumBytes;
        private long _read;

        public LengthLimitedReadStream(Stream inner, long maximumBytes)
        {
            _inner = inner;
            _maximumBytes = maximumBytes;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => _read;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, count);
            Count(read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            Count(read);
            return read;
        }

        public override async Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
        {
            var read = await _inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken)
                .ConfigureAwait(false);
            Count(read);
            return read;
        }

        private void Count(int read)
        {
            _read += read;
            if (_read > _maximumBytes)
            {
                throw new HttpRequestException("Network response exceeded policy limit while streaming.");
            }
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }
            base.Dispose(disposing);
        }
        public override async ValueTask DisposeAsync()
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
