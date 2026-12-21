
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Config;

namespace LLATIA.Services.Media
{
    public sealed class SeedanceVideoGenerationClientOptions
    {
        public TimeSpan GenerationTimeout { get; init; } = TimeSpan.FromMinutes(45);
        public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(10);
        public TimeSpan CancellationRequestTimeout { get; init; } = TimeSpan.FromSeconds(5);
        public long MaximumProtocolBytes { get; init; } = 1L * 1024 * 1024;
        public long MaximumVideoBytes { get; init; } = 1L * 1024 * 1024 * 1024;
        public int MaximumRedirects { get; init; } = 3;
    }

    public sealed class SeedanceVideoGenerationClient : ISeedanceVideoGenerationClient, IDisposable
    {
        private static readonly HashSet<string> Ratios = new(
            ["adaptive", "16:9", "4:3", "1:1", "3:4", "9:16", "21:9"],
            StringComparer.Ordinal);
        private static readonly HashSet<string> Resolutions = new(
            ["480p", "720p", "1080p"],
            StringComparer.Ordinal);

        private readonly HttpClient _apiClient;
        private readonly HttpClient _downloadClient;
        private readonly IExternalMediaProviderRegistry _providers;
        private readonly Func<Uri, CancellationToken, ValueTask<bool>> _downloadPolicy;
        private readonly SeedanceVideoGenerationClientOptions _options;
        private readonly bool _ownsClients;
        private int _disposed;

        public SeedanceVideoGenerationClient(IExternalMediaProviderRegistry providers)
            : this(
                CreateHttpClient(),
                CreateHttpClient(),
                providers,
                Path.Combine(AgentHome.Resolve().Directory, "media", "videos"),
                options: null,
                downloadPolicy: null,
                ownsClients: true)
        {
        }

        public SeedanceVideoGenerationClient(
            HttpClient apiClient,
            HttpClient downloadClient,
            IExternalMediaProviderRegistry providers,
            string outputDirectory,
            SeedanceVideoGenerationClientOptions? options = null,
            Func<Uri, CancellationToken, ValueTask<bool>>? downloadPolicy = null)
            : this(
                apiClient,
                downloadClient,
                providers,
                outputDirectory,
                options,
                downloadPolicy,
                ownsClients: false)
        {
        }

        private SeedanceVideoGenerationClient(
            HttpClient apiClient,
            HttpClient downloadClient,
            IExternalMediaProviderRegistry providers,
            string outputDirectory,
            SeedanceVideoGenerationClientOptions? options,
            Func<Uri, CancellationToken, ValueTask<bool>>? downloadPolicy,
            bool ownsClients)
        {
            _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
            _downloadClient = downloadClient ?? throw new ArgumentNullException(nameof(downloadClient));
            _providers = providers ?? throw new ArgumentNullException(nameof(providers));
            ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
            OutputDirectory = Path.GetFullPath(outputDirectory);
            _options = options ?? new SeedanceVideoGenerationClientOptions();
            _downloadPolicy = downloadPolicy ?? PublicDownloadUrlPolicy.IsAllowedAsync;
            _ownsClients = ownsClients;
            ValidateOptions(_options);
        }

        public string OutputDirectory { get; }

        public async Task<SeedanceVideoGenerationResult> GenerateVideoAsync(
            SeedanceVideoGenerationRequest request,
            IProgress<SeedanceGenerationProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ValidateRequest(request);
            var provider = await _providers.ResolveAsync(
                ExternalMediaProviderIds.Seedance,
                request.Model,
                cancellationToken).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_options.GenerationTimeout);

            string? taskId = null;
            var lastStatus = "creating";
            try
            {
                taskId = await CreateTaskAsync(provider, request, timeout.Token).ConfigureAwait(false);
                lastStatus = "queued";
                progress?.Report(new SeedanceGenerationProgress(
                    "queued",
                    5,
                    "Seedance task is queued.",
                    taskId));

                SeedanceTaskSnapshot completed;
                while (true)
                {
                    await Task.Delay(_options.PollInterval, timeout.Token).ConfigureAwait(false);
                    var snapshot = await GetTaskAsync(provider, taskId, timeout.Token).ConfigureAwait(false);
                    lastStatus = snapshot.Status;
                    switch (snapshot.Status)
                    {
                        case "queued":
                            progress?.Report(new SeedanceGenerationProgress(
                                "queued", 10, "Seedance task is still queued.", taskId));
                            break;
                        case "running":
                            progress?.Report(new SeedanceGenerationProgress(
                                "running", 50, "Seedance is generating the video.", taskId));
                            break;
                        case "succeeded":
                            completed = snapshot;
                            goto Complete;
                        case "failed":
                        case "cancelled":
                        case "expired":
                            throw new ExternalMediaProviderException(
                                "seedance_task_failed",
                                $"Seedance task ended as {snapshot.Status}.");
                        default:
                            throw new ExternalMediaProviderException(
                                "seedance_protocol",
                                "Seedance returned an unknown task state.");
                    }
                }

            Complete:
                if (completed.VideoUrl is null)
                {
                    throw new ExternalMediaProviderException(
                        "seedance_protocol",
                        "Seedance succeeded without a video URL.");
                }

                progress?.Report(new SeedanceGenerationProgress(
                    "downloading", 95, "Downloading the completed Seedance video.", taskId));
                var (filePath, byteLength) = await DownloadVideoAsync(
                    completed.VideoUrl,
                    timeout.Token).ConfigureAwait(false);
                var actualModel = provider.Model;
                var actualRatio = request.Ratio;
                var actualDuration = request.DurationSeconds;
                var actualResolution = request.Resolution;
                var actualAudio = request.GenerateAudio;
                await ExternalMediaHttp.WriteMetadataAsync(
                    filePath,
                    new JsonObject
                    {
                        ["provider"] = "seedance2",
                        ["task_id"] = taskId,
                        ["model"] = actualModel,
                        ["prompt"] = request.Prompt.Trim(),
                        ["ratio"] = actualRatio,
                        ["duration_seconds"] = actualDuration,
                        ["resolution"] = actualResolution,
                        ["generate_audio"] = actualAudio,
                        ["watermark"] = request.Watermark,
                        ["seed"] = request.Seed,
                        ["byte_length"] = byteLength,
                        ["created_at_utc"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    },
                    timeout.Token).ConfigureAwait(false);
                progress?.Report(new SeedanceGenerationProgress(
                    "complete", 100, "Seedance video saved.", taskId));
                return new SeedanceVideoGenerationResult(
                    taskId,
                    filePath,
                    actualModel,
                    actualRatio,
                    actualDuration,
                    actualResolution,
                    actualAudio,
                    byteLength);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                if (taskId is not null && string.Equals(lastStatus, "queued", StringComparison.Ordinal))
                    await TryCancelQueuedTaskAsync(provider, taskId).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested)
                    throw;
                throw new ExternalMediaProviderException(
                    "seedance_timeout",
                    "Seedance generation exceeded the configured timeout.");
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            if (_ownsClients)
            {
                _apiClient.Dispose();
                _downloadClient.Dispose();
            }
        }

        private async Task<string> CreateTaskAsync(
            ResolvedExternalMediaProvider provider,
            SeedanceVideoGenerationRequest request,
            CancellationToken cancellationToken)
        {
            var body = new JsonObject
            {
                ["model"] = provider.Model,
                ["content"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = request.Prompt.Trim(),
                    },
                },
                ["ratio"] = request.Ratio,
                ["duration"] = request.DurationSeconds,
                ["resolution"] = request.Resolution,
                ["generate_audio"] = request.GenerateAudio,
                ["watermark"] = request.Watermark,
                ["seed"] = request.Seed,
            };
            var endpoint = ExternalMediaHttp.Endpoint(provider.BaseUri, "contents/generations/tasks");
            using var message = Authorized(HttpMethod.Post, endpoint, provider.Secret);
            message.Content = JsonContent.Create(body);
            using var response = await _apiClient.SendAsync(
                message,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            var root = await ReadProtocolAsync(response, "create", cancellationToken).ConfigureAwait(false);
            var id = String(root, "id")?.Trim();
            if (string.IsNullOrWhiteSpace(id) || id.Length > 256)
            {
                throw new ExternalMediaProviderException(
                    "seedance_protocol",
                    "Seedance create response did not include a valid task id.");
            }

            return id;
        }

        private async Task<SeedanceTaskSnapshot> GetTaskAsync(
            ResolvedExternalMediaProvider provider,
            string taskId,
            CancellationToken cancellationToken)
        {
            var endpoint = ExternalMediaHttp.Endpoint(
                provider.BaseUri,
                "contents/generations/tasks/" + Uri.EscapeDataString(taskId));
            using var message = Authorized(HttpMethod.Get, endpoint, provider.Secret);
            using var response = await _apiClient.SendAsync(
                message,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            var root = await ReadProtocolAsync(response, "query", cancellationToken).ConfigureAwait(false);
            var status = String(root, "status")?.Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(status))
                throw new ExternalMediaProviderException("seedance_protocol", "Seedance query response omitted status.");
            Uri? videoUrl = null;
            if (root.TryGetProperty("content", out var content)
                && content.ValueKind == JsonValueKind.Object
                && content.TryGetProperty("video_url", out var urlNode)
                && urlNode.ValueKind == JsonValueKind.String
                && Uri.TryCreate(urlNode.GetString(), UriKind.Absolute, out var parsed))
            {
                videoUrl = parsed;
            }

            return new SeedanceTaskSnapshot(
                status,
                videoUrl);
        }

        private async Task<JsonElement> ReadProtocolAsync(
            HttpResponseMessage response,
            string operation,
            CancellationToken cancellationToken)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new ExternalMediaProviderException(
                    "seedance_http_error",
                    $"Seedance {operation} returned HTTP {(int)response.StatusCode}.");
            }

            var bytes = await ExternalMediaHttp.ReadBytesAsync(
                response.Content,
                _options.MaximumProtocolBytes,
                cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(bytes);
            return document.RootElement.Clone();
        }

        private async Task<(string FilePath, long ByteLength)> DownloadVideoAsync(
            Uri initialUri,
            CancellationToken cancellationToken)
        {
            var current = initialUri;
            for (var redirect = 0; redirect <= _options.MaximumRedirects; redirect++)
            {
                if (!await _downloadPolicy(current, cancellationToken).ConfigureAwait(false))
                {
                    throw new ExternalMediaProviderException(
                        "seedance_download_blocked",
                        "Seedance returned a video URL that failed the public-network safety policy.");
                }

                using var message = new HttpRequestMessage(HttpMethod.Get, current);
                using var response = await _downloadClient.SendAsync(
                    message,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken).ConfigureAwait(false);
                if (IsRedirect(response.StatusCode))
                {
                    if (redirect == _options.MaximumRedirects || response.Headers.Location is null)
                    {
                        throw new ExternalMediaProviderException(
                            "seedance_download_redirect",
                            "Seedance video download exceeded the redirect limit.");
                    }

                    current = response.Headers.Location.IsAbsoluteUri
                        ? response.Headers.Location
                        : new Uri(current, response.Headers.Location);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw new ExternalMediaProviderException(
                        "seedance_download_http_error",
                        $"Seedance video download returned HTTP {(int)response.StatusCode}.");
                }
                if (response.Content.Headers.ContentLength is > 0
                    && response.Content.Headers.ContentLength > _options.MaximumVideoBytes)
                {
                    throw new ExternalMediaProviderException(
                        "seedance_video_too_large",
                        "Seedance video exceeded the configured media limit.");
                }

                return await WriteVideoAsync(response.Content, cancellationToken).ConfigureAwait(false);
            }

            throw new ExternalMediaProviderException("seedance_download_redirect", "Seedance redirect handling failed.");
        }

        private async Task<(string FilePath, long ByteLength)> WriteVideoAsync(
            HttpContent content,
            CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(OutputDirectory);
            var finalPath = Path.Combine(
                OutputDirectory,
                $"seedance-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.mp4");
            var temporaryPath = finalPath + ".tmp";
            var header = new byte[12];
            var headerLength = 0;
            long total = 0;
            var buffer = ArrayPool<byte>.Shared.Rent(81_920);
            try
            {
                await using var source = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using (var target = new FileStream(
                                 temporaryPath,
                                 FileMode.CreateNew,
                                 FileAccess.Write,
                                 FileShare.None,
                                 bufferSize: 81_920,
                                 useAsync: true))
                {
                    while (true)
                    {
                        var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                        if (read == 0)
                            break;
                        total += read;
                        if (total > _options.MaximumVideoBytes)
                            throw new ExternalMediaProviderException("seedance_video_too_large", "Seedance video exceeded the configured media limit.");
                        if (headerLength < header.Length)
                        {
                            var copy = Math.Min(header.Length - headerLength, read);
                            buffer.AsSpan(0, copy).CopyTo(header.AsSpan(headerLength));
                            headerLength += copy;
                        }
                        await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    }

                    await target.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                if (total < 12
                    || !header.AsSpan(4, 4).SequenceEqual("ftyp"u8))
                {
                    throw new ExternalMediaProviderException(
                        "seedance_invalid_media",
                        "Seedance download was not an MP4/ISO-BMFF video.");
                }

                File.Move(temporaryPath, finalPath);
                return (finalPath, total);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
        }

        private async Task TryCancelQueuedTaskAsync(
            ResolvedExternalMediaProvider provider,
            string taskId)
        {
            try
            {
                using var cancellation = new CancellationTokenSource(_options.CancellationRequestTimeout);
                var endpoint = ExternalMediaHttp.Endpoint(
                    provider.BaseUri,
                    "contents/generations/tasks/" + Uri.EscapeDataString(taskId));
                using var message = Authorized(HttpMethod.Delete, endpoint, provider.Secret);
                using var response = await _apiClient.SendAsync(
                    message,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellation.Token).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        private static HttpRequestMessage Authorized(HttpMethod method, Uri uri, string secret)
        {
            var message = new HttpRequestMessage(method, uri);
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            return message;
        }

        private static bool IsRedirect(HttpStatusCode statusCode)
            => statusCode is HttpStatusCode.Moved
                or HttpStatusCode.Redirect
                or HttpStatusCode.RedirectMethod
                or HttpStatusCode.TemporaryRedirect
                or HttpStatusCode.PermanentRedirect;

        private static string? String(JsonElement root, string name)
            => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

        private static void ValidateRequest(SeedanceVideoGenerationRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            var prompt = request.Prompt?.Trim() ?? string.Empty;
            if (prompt.Length is < 1 or > 50_000)
                throw new ArgumentException("Seedance prompt must contain 1–50,000 characters.", nameof(request));
            if (!Ratios.Contains(request.Ratio))
                throw new ArgumentException("Seedance ratio is invalid.", nameof(request));
            if (request.DurationSeconds is < 4 or > 15)
                throw new ArgumentException("Seedance 2.0 duration must be 4–15 seconds.", nameof(request));
            if (!Resolutions.Contains(request.Resolution))
                throw new ArgumentException("Seedance resolution must be 480p, 720p, or 1080p.", nameof(request));
            if (request.Seed is < -1 or > uint.MaxValue)
                throw new ArgumentException("Seedance seed must be -1 or an unsigned 32-bit integer.", nameof(request));
        }

        private static HttpClient CreateHttpClient()
            => new(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.All,
            })
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };

        private static void ValidateOptions(SeedanceVideoGenerationClientOptions options)
        {
            if (options.GenerationTimeout <= TimeSpan.Zero
                || options.PollInterval <= TimeSpan.Zero
                || options.CancellationRequestTimeout <= TimeSpan.Zero
                || options.MaximumProtocolBytes <= 0
                || options.MaximumVideoBytes <= 0
                || options.MaximumRedirects < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(options));
            }
        }

        private sealed record SeedanceTaskSnapshot(
            string Status,
            Uri? VideoUrl);
    }

    internal static class PublicDownloadUrlPolicy
    {
        public static async ValueTask<bool> IsAllowedAsync(
            Uri uri,
            CancellationToken cancellationToken)
        {
            if (!uri.IsAbsoluteUri
                || !string.IsNullOrEmpty(uri.UserInfo)
                || !string.IsNullOrEmpty(uri.Fragment)
                || !(string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                     || (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                         && string.Equals(uri.Host, "127.0.0.1", StringComparison.Ordinal))))
            {
                return false;
            }

            if (string.Equals(uri.Host, "127.0.0.1", StringComparison.Ordinal))
                return true;

            IPAddress[] addresses;
            try
            {
                addresses = await Dns.GetHostAddressesAsync(uri.Host, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is SocketException or ArgumentException)
            {
                return false;
            }

            return addresses.Length > 0 && addresses.All(IsPublicAddress);
        }

        private static bool IsPublicAddress(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6)
                address = address.MapToIPv4();

            if (IPAddress.IsLoopback(address)
                || address.Equals(IPAddress.Any)
                || address.Equals(IPAddress.None)
                || address.Equals(IPAddress.IPv6Any)
                || address.Equals(IPAddress.IPv6None)
                || address.IsIPv6LinkLocal
                || address.IsIPv6SiteLocal
                || address.IsIPv6Multicast)
            {
                return false;
            }

            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                var ipv6 = address.GetAddressBytes();
                return (ipv6[0] & 0xFE) != 0xFC
                       && !(ipv6[0] == 0x20
                            && ipv6[1] == 0x01
                            && ipv6[2] == 0x0D
                            && ipv6[3] == 0xB8);
            }
            if (address.AddressFamily != AddressFamily.InterNetwork)
                return false;
            var bytes = address.GetAddressBytes();
            return bytes[0] != 10
                   && !(bytes[0] == 100 && bytes[1] is >= 64 and <= 127)
                   && bytes[0] != 127
                   && !(bytes[0] == 169 && bytes[1] == 254)
                   && !(bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
                   && !(bytes[0] == 192 && bytes[1] == 168)
                   && !(bytes[0] == 192 && bytes[1] == 0 && bytes[2] is 0 or 2)
                   && !(bytes[0] == 198 && bytes[1] is 18 or 19)
                   && !(bytes[0] == 198 && bytes[1] == 51 && bytes[2] == 100)
                   && !(bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113)
                   && !(bytes[0] == 0)
                   && bytes[0] < 224;
        }
    }
}
