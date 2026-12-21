
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Config;

namespace LLATIA.Services.Media
{
    public sealed class OpenAiImageGenerationClientOptions
    {
        public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromMinutes(15);
        public long MaximumResponseBytes { get; init; } = 96L * 1024 * 1024;
        public long MaximumImageBytes { get; init; } = 64L * 1024 * 1024;
    }

    public sealed class OpenAiImageGenerationClient : IOpenAiImageGenerationClient, IDisposable
    {
        private static readonly HashSet<string> Qualities = new(
            ["auto", "low", "medium", "high"],
            StringComparer.Ordinal);
        private static readonly HashSet<string> Backgrounds = new(
            ["auto", "opaque", "transparent"],
            StringComparer.Ordinal);
        private static readonly HashSet<string> Formats = new(
            ["png", "jpeg", "webp"],
            StringComparer.Ordinal);

        private readonly HttpClient _httpClient;
        private readonly IExternalMediaProviderRegistry _providers;
        private readonly OpenAiImageGenerationClientOptions _options;
        private readonly bool _ownsHttpClient;
        private int _disposed;

        public OpenAiImageGenerationClient(IExternalMediaProviderRegistry providers)
            : this(
                CreateHttpClient(),
                providers,
                Path.Combine(AgentHome.Resolve().Directory, "media", "images"),
                options: null,
                ownsHttpClient: true)
        {
        }

        public OpenAiImageGenerationClient(
            HttpClient httpClient,
            IExternalMediaProviderRegistry providers,
            string outputDirectory,
            OpenAiImageGenerationClientOptions? options = null)
            : this(httpClient, providers, outputDirectory, options, ownsHttpClient: false)
        {
        }

        private OpenAiImageGenerationClient(
            HttpClient httpClient,
            IExternalMediaProviderRegistry providers,
            string outputDirectory,
            OpenAiImageGenerationClientOptions? options,
            bool ownsHttpClient)
        {
            _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
            _providers = providers ?? throw new ArgumentNullException(nameof(providers));
            ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
            OutputDirectory = Path.GetFullPath(outputDirectory);
            _options = options ?? new OpenAiImageGenerationClientOptions();
            _ownsHttpClient = ownsHttpClient;
            ValidateOptions(_options);
        }

        public string OutputDirectory { get; }

        public async Task<OpenAiImageGenerationResult> GenerateImageAsync(
            OpenAiImageGenerationRequest request,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ValidateRequest(request);
            var provider = await _providers.ResolveAsync(
                ExternalMediaProviderIds.OpenAiImage,
                request.Model,
                cancellationToken).ConfigureAwait(false);
            var endpoint = ExternalMediaHttp.Endpoint(provider.BaseUri, "images/generations");
            var body = new JsonObject
            {
                ["model"] = provider.Model,
                ["prompt"] = request.Prompt.Trim(),
                ["n"] = 1,
                ["size"] = request.Size,
                ["quality"] = request.Quality,
                ["background"] = request.Background,
                ["output_format"] = request.OutputFormat,
            };
            using var message = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = JsonContent.Create(body),
            };
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", provider.Secret);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_options.RequestTimeout);
            using var response = await _httpClient.SendAsync(
                message,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new ExternalMediaProviderException(
                    "openai_image_http_error",
                    $"OpenAI image API returned HTTP {(int)response.StatusCode}.");
            }

            var responseBytes = await ExternalMediaHttp.ReadBytesAsync(
                response.Content,
                _options.MaximumResponseBytes,
                timeout.Token).ConfigureAwait(false);
            using var document = JsonDocument.Parse(responseBytes);
            var root = document.RootElement;
            if (!root.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Array
                || data.GetArrayLength() != 1
                || !data[0].TryGetProperty("b64_json", out var encodedNode)
                || encodedNode.ValueKind != JsonValueKind.String)
            {
                throw new ExternalMediaProviderException(
                    "openai_image_protocol",
                    "OpenAI image response did not contain exactly one base64 image.");
            }

            var encoded = encodedNode.GetString() ?? string.Empty;
            var maximumEncodedCharacters = checked((_options.MaximumImageBytes * 4 / 3) + 8);
            if (encoded.Length == 0 || encoded.Length > maximumEncodedCharacters)
            {
                throw new ExternalMediaProviderException(
                    "openai_image_too_large",
                    "OpenAI image response exceeded the configured media limit.");
            }

            byte[] imageBytes;
            try
            {
                imageBytes = Convert.FromBase64String(encoded);
            }
            catch (FormatException)
            {
                throw new ExternalMediaProviderException(
                    "openai_image_protocol",
                    "OpenAI image response contained invalid base64 data.");
            }

            if (imageBytes.LongLength > _options.MaximumImageBytes
                || !HasExpectedSignature(imageBytes, request.OutputFormat))
            {
                throw new ExternalMediaProviderException(
                    "openai_image_invalid_media",
                    "OpenAI image response was oversized or did not match its requested format.");
            }

            var filePath = await ExternalMediaHttp.WriteArtifactAsync(
                OutputDirectory,
                "gpt-image",
                "." + request.OutputFormat,
                imageBytes,
                timeout.Token).ConfigureAwait(false);
            var actualSize = request.Size;
            var actualQuality = request.Quality;
            var actualFormat = request.OutputFormat;
            await ExternalMediaHttp.WriteMetadataAsync(
                filePath,
                new JsonObject
                {
                    ["provider"] = "openai-gpt-image",
                    ["model"] = provider.Model,
                    ["prompt"] = request.Prompt.Trim(),
                    ["size"] = actualSize,
                    ["quality"] = actualQuality,
                    ["background"] = request.Background,
                    ["output_format"] = actualFormat,
                    ["byte_length"] = imageBytes.LongLength,
                    ["created_at_utc"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                },
                timeout.Token).ConfigureAwait(false);
            return new OpenAiImageGenerationResult(
                filePath,
                provider.Model,
                actualSize,
                actualQuality,
                actualFormat,
                imageBytes.LongLength);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            if (_ownsHttpClient)
                _httpClient.Dispose();
        }

        private static void ValidateRequest(OpenAiImageGenerationRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            var prompt = request.Prompt?.Trim() ?? string.Empty;
            if (prompt.Length is < 1 or > 32_000)
                throw new ArgumentException("OpenAI image prompt must contain 1–32,000 characters.", nameof(request));
            if (!Qualities.Contains(request.Quality))
                throw new ArgumentException("OpenAI image quality must be auto, low, medium, or high.", nameof(request));
            if (!Backgrounds.Contains(request.Background))
                throw new ArgumentException("OpenAI image background must be auto, opaque, or transparent.", nameof(request));
            if (!Formats.Contains(request.OutputFormat))
                throw new ArgumentException("OpenAI image format must be png, jpeg, or webp.", nameof(request));
            if (request.Background == "transparent" && request.OutputFormat == "jpeg")
                throw new ArgumentException("Transparent images require png or webp output.", nameof(request));
            if (!ValidSize(request.Size))
                throw new ArgumentException("OpenAI image size is invalid.", nameof(request));
        }

        private static bool ValidSize(string size)
        {
            if (string.Equals(size, "auto", StringComparison.Ordinal))
                return true;
            var separator = size.IndexOf('x', StringComparison.Ordinal);
            if (separator <= 0 || separator == size.Length - 1)
                return false;
            if (!int.TryParse(size.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var width)
                || !int.TryParse(size.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var height))
                return false;
            var ratio = width / (double)height;
            return width >= 256
                   && height >= 256
                   && Math.Max(width, height) <= 3840
                   && Math.Min(width, height) <= 2160
                   && width % 16 == 0
                   && height % 16 == 0
                   && ratio is >= (1d / 3d) and <= 3d;
        }

        private static bool HasExpectedSignature(ReadOnlySpan<byte> bytes, string format)
            => format switch
            {
                "png" => bytes.Length >= 8
                         && bytes[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }),
                "jpeg" => bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF,
                "webp" => bytes.Length >= 12
                          && bytes[..4].SequenceEqual("RIFF"u8)
                          && bytes.Slice(8, 4).SequenceEqual("WEBP"u8),
                _ => false,
            };

        private static HttpClient CreateHttpClient()
            => new(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = System.Net.DecompressionMethods.All,
            })
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };

        private static void ValidateOptions(OpenAiImageGenerationClientOptions options)
        {
            if (options.RequestTimeout <= TimeSpan.Zero
                || options.MaximumResponseBytes <= 0
                || options.MaximumImageBytes <= 0
                || options.MaximumResponseBytes < options.MaximumImageBytes)
            {
                throw new ArgumentOutOfRangeException(nameof(options));
            }
        }
    }

    internal static class ExternalMediaHttp
    {
        private const int BufferSize = 81_920;

        public static Uri Endpoint(Uri baseUri, string relativePath)
            => new(new Uri(baseUri.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute), relativePath);

        public static async Task<byte[]> ReadBytesAsync(
            HttpContent content,
            long maximumBytes,
            CancellationToken cancellationToken)
        {
            await using var source = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var target = new MemoryStream();
            var rented = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                while (true)
                {
                    var read = await source.ReadAsync(rented, cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                        break;
                    if (target.Length + read > maximumBytes)
                        throw new ExternalMediaProviderException("response_too_large", "External media response exceeded its configured limit.");
                    await target.WriteAsync(rented.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }

                return target.ToArray();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        public static async Task<string> WriteArtifactAsync(
            string outputDirectory,
            string prefix,
            string extension,
            ReadOnlyMemory<byte> bytes,
            CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(outputDirectory);
            var fileName = $"{prefix}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}{extension}";
            var finalPath = Path.Combine(outputDirectory, fileName);
            var temporaryPath = finalPath + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temporaryPath, bytes.ToArray(), cancellationToken).ConfigureAwait(false);
                File.Move(temporaryPath, finalPath);
                return finalPath;
            }
            finally
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
        }

        public static async Task WriteMetadataAsync(
            string artifactPath,
            JsonObject metadata,
            CancellationToken cancellationToken)
        {
            var finalPath = artifactPath + ".json";
            var temporaryPath = finalPath + ".tmp";
            try
            {
                await File.WriteAllTextAsync(
                    temporaryPath,
                    metadata.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
                    Encoding.UTF8,
                    cancellationToken).ConfigureAwait(false);
                File.Move(temporaryPath, finalPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
        }

    }
}
