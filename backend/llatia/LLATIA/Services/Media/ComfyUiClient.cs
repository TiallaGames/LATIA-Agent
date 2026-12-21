
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Config;

namespace LLATIA.Services.Media
{
    public sealed class ComfyUiClientOptions
    {
        public TimeSpan GenerationTimeout { get; init; } = TimeSpan.FromMinutes(45);
        public TimeSpan HistoryPollInterval { get; init; } = TimeSpan.FromSeconds(1);
        public long MaximumImageBytes { get; init; } = 64L * 1024 * 1024;
        public int MaximumProtocolMessageBytes { get; init; } = 1 * 1024 * 1024;
        public int MaximumErrorCharacters { get; init; } = 16 * 1024;
    }

    public interface IComfyUiClient
    {
        IReadOnlyList<ComfyImagePreset> Presets { get; }
        string OutputDirectory { get; }

        Task<ComfyImageGenerationResult> GenerateImageAsync(
            ComfyImageGenerationRequest request,
            IProgress<ComfyGenerationProgress>? progress = null,
            CancellationToken cancellationToken = default);
    }

    public sealed record ComfyHistoryImage(string FileName, string Subfolder, string Type);

    public sealed record ComfyHistorySnapshot(
        bool IsTerminal,
        bool IsSuccess,
        string Status,
        IReadOnlyList<ComfyHistoryImage> Images);

    public static class ComfyUiHistoryParser
    {
        public static ComfyHistorySnapshot? Parse(JsonNode? root, string promptId)
        {
            if (root is not JsonObject document
                || document[promptId] is not JsonObject entry)
            {
                return null;
            }

            var status = entry["status"]?["status_str"]?.GetValue<string>()?.Trim()
                         ?? "unknown";
            var success = string.Equals(status, "success", StringComparison.OrdinalIgnoreCase);
            var images = new List<ComfyHistoryImage>();
            if (entry["outputs"] is JsonObject outputs)
            {
                foreach (var output in outputs)
                {
                    if (output.Value?["images"] is not JsonArray outputImages)
                        continue;

                    foreach (var image in outputImages.OfType<JsonObject>())
                    {
                        var fileName = image["filename"]?.GetValue<string>()?.Trim();
                        if (string.IsNullOrWhiteSpace(fileName))
                            continue;

                        images.Add(new ComfyHistoryImage(
                            fileName,
                            image["subfolder"]?.GetValue<string>()?.Trim() ?? string.Empty,
                            image["type"]?.GetValue<string>()?.Trim() ?? "output"));
                    }
                }
            }

            return new ComfyHistorySnapshot(true, success, status, images);
        }
    }

    public static class ComfyUiProtocol
    {
        public static bool TryReadProgress(
            JsonNode? message,
            string promptId,
            out ComfyGenerationProgress? progress,
            out bool completed,
            out string? failure)
        {
            progress = null;
            completed = false;
            failure = null;
            if (message is not JsonObject root)
                return false;

            var type = root["type"]?.GetValue<string>();
            var data = root["data"] as JsonObject;
            if (string.IsNullOrWhiteSpace(type) || data is null)
                return false;

            var eventPromptId = data["prompt_id"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(eventPromptId)
                && !string.Equals(eventPromptId, promptId, StringComparison.Ordinal))
            {
                return false;
            }

            switch (type)
            {
                case "progress":
                {
                    var value = ReadInt(data["value"]);
                    var maximum = ReadInt(data["max"]);
                    if (value is null || maximum is null || maximum <= 0)
                        return false;
                    var percent = Math.Clamp(value.Value * 100d / maximum.Value, 0, 100);
                    progress = new ComfyGenerationProgress(
                        "sampling", percent,
                        $"Sampling {value}/{maximum}", promptId, value, maximum);
                    return true;
                }
                case "progress_state":
                {
                    if (data["nodes"] is not JsonObject nodes)
                        return false;
                    foreach (var node in nodes.Reverse())
                    {
                        if (node.Value is not JsonObject state)
                            continue;
                        var value = ReadInt(state["value"]);
                        var maximum = ReadInt(state["max"]);
                        if (value is null || maximum is null || maximum <= 0)
                            continue;
                        var percent = Math.Clamp(value.Value * 100d / maximum.Value, 0, 100);
                        progress = new ComfyGenerationProgress(
                            "sampling", percent,
                            $"Sampling {value}/{maximum}", promptId, value, maximum);
                        return true;
                    }
                    return false;
                }
                case "execution_start":
                    progress = new ComfyGenerationProgress(
                        "executing", 1, "ComfyUI started the workflow.", promptId);
                    return true;
                case "executing":
                    if (data["node"] is null)
                    {
                        completed = true;
                        progress = new ComfyGenerationProgress(
                            "finalizing", 98, "Finalizing the generated image.", promptId);
                    }
                    else
                    {
                        progress = new ComfyGenerationProgress(
                            "executing", 5, "Executing the workflow.", promptId);
                    }
                    return true;
                case "execution_success":
                    completed = true;
                    progress = new ComfyGenerationProgress(
                        "finalizing", 98, "Finalizing the generated image.", promptId);
                    return true;
                case "execution_interrupted":
                    failure = "ComfyUI interrupted this generation.";
                    return true;
                case "execution_error":
                {
                    var node = data["node_id"]?.GetValue<string>() ?? "unknown";
                    var kind = data["exception_type"]?.GetValue<string>() ?? "execution_error";
                    failure = $"ComfyUI failed at node {node} ({kind}).";
                    return true;
                }
                default:
                    return false;
            }
        }

        private static int? ReadInt(JsonNode? node)
        {
            if (node is not JsonValue value)
                return null;
            if (value.TryGetValue<int>(out var integer))
                return integer;
            if (value.TryGetValue<long>(out var wide)
                && wide is >= int.MinValue and <= int.MaxValue)
                return (int)wide;
            return null;
        }
    }

    public sealed class ComfyUiClient : IComfyUiClient, IDisposable
    {
        private readonly HttpClient _httpClient;
        private readonly ComfyUiClientOptions _options;
        private readonly bool _ownsHttpClient;
        private int _disposed;

        public ComfyUiClient()
            : this(
                new HttpClient { Timeout = Timeout.InfiniteTimeSpan },
                Path.Combine(AgentHome.Resolve().Directory, "media", "images"),
                options: null,
                ownsHttpClient: true)
        {
        }

        public ComfyUiClient(
            HttpClient httpClient,
            string outputDirectory,
            ComfyUiClientOptions? options = null)
            : this(httpClient, outputDirectory, options, ownsHttpClient: false)
        {
        }

        private ComfyUiClient(
            HttpClient httpClient,
            string outputDirectory,
            ComfyUiClientOptions? options,
            bool ownsHttpClient)
        {
            _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
            ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
            OutputDirectory = Path.GetFullPath(outputDirectory);
            _options = options ?? new ComfyUiClientOptions();
            _ownsHttpClient = ownsHttpClient;
            ValidateOptions(_options);
        }

        public IReadOnlyList<ComfyImagePreset> Presets => ComfyImagePresetCatalog.All;

        public string OutputDirectory { get; }

        public async Task<ComfyImageGenerationResult> GenerateImageAsync(
            ComfyImageGenerationRequest request,
            IProgress<ComfyGenerationProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ComfyWorkflowBuilder.Validate(request);

            var workflow = ComfyWorkflowBuilder.Build(request);
            var clientId = Guid.NewGuid().ToString("D", CultureInfo.InvariantCulture);
            var promptId = Guid.NewGuid().ToString("D", CultureInfo.InvariantCulture);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(_options.GenerationTimeout);
            using var socket = new ClientWebSocket();

            progress?.Report(new ComfyGenerationProgress(
                "connecting", 0, "Connecting to the local ComfyUI service.", promptId));

            try
            {
                await socket.ConnectAsync(BuildWebSocketUri(request.BaseUri, clientId), deadline.Token)
                    .ConfigureAwait(false);
                await SubmitAsync(request.BaseUri, workflow, clientId, promptId, deadline.Token)
                    .ConfigureAwait(false);
                progress?.Report(new ComfyGenerationProgress(
                    "queued", 0, "Workflow queued in ComfyUI.", promptId));

                var history = await WaitForTerminalHistoryAsync(
                    request.BaseUri,
                    socket,
                    promptId,
                    progress,
                    deadline.Token).ConfigureAwait(false);
                if (!history.IsSuccess)
                    throw new InvalidOperationException($"ComfyUI finished with status '{history.Status}'.");
                if (history.Images.Count == 0)
                    throw new InvalidOperationException("ComfyUI completed without an image output.");

                var selected = history.Images[0];
                progress?.Report(new ComfyGenerationProgress(
                    "downloading", 99, "Copying the generated image into AgentHome.", promptId));
                var bytes = await DownloadImageAsync(request.BaseUri, selected, deadline.Token)
                    .ConfigureAwait(false);
                var path = await PersistImageAsync(
                    bytes,
                    selected,
                    request,
                    promptId,
                    deadline.Token).ConfigureAwait(false);

                progress?.Report(new ComfyGenerationProgress(
                    "complete", 100, "Image generated and saved.", promptId));
                return new ComfyImageGenerationResult(
                    promptId,
                    path,
                    selected.FileName,
                    selected.Subfolder,
                    selected.Type,
                    request.Seed,
                    request.Preset.Id);
            }
            catch (OperationCanceledException exception)
            {
                await TryCancelJobAsync(request.BaseUri, promptId).ConfigureAwait(false);
                if (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        $"ComfyUI generation exceeded {_options.GenerationTimeout.TotalMinutes:0} minutes.",
                        exception);
                }
                throw;
            }
        }

        private async Task SubmitAsync(
            Uri baseUri,
            JsonObject workflow,
            string clientId,
            string promptId,
            CancellationToken cancellationToken)
        {
            var payload = new JsonObject
            {
                ["client_id"] = clientId,
                ["prompt_id"] = promptId,
                ["prompt"] = workflow
            };
            using var request = new HttpRequestMessage(HttpMethod.Post, BuildHttpUri(baseUri, "prompt"))
            {
                Content = JsonContent.Create(payload)
            };
            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw await CreateProtocolExceptionAsync("submit", response, cancellationToken).ConfigureAwait(false);

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var root = JsonNode.Parse(body) as JsonObject;
            var returnedId = root?["prompt_id"]?.GetValue<string>();
            if (!string.Equals(returnedId, promptId, StringComparison.Ordinal))
                throw new InvalidOperationException("ComfyUI returned an unexpected prompt id.");
        }

        private async Task<ComfyHistorySnapshot> WaitForTerminalHistoryAsync(
            Uri baseUri,
            ClientWebSocket socket,
            string promptId,
            IProgress<ComfyGenerationProgress>? progress,
            CancellationToken cancellationToken)
        {
            Task<string?>? receive = null;
            while (true)
            {
                receive ??= ReceiveTextMessageAsync(socket, cancellationToken);
                var poll = Task.Delay(_options.HistoryPollInterval, cancellationToken);
                var completed = await Task.WhenAny(receive, poll).ConfigureAwait(false);
                if (completed == poll)
                {
                    var history = await TryGetHistoryAsync(baseUri, promptId, cancellationToken)
                        .ConfigureAwait(false);
                    if (history is { IsTerminal: true })
                        return history;
                    continue;
                }

                var text = await receive.ConfigureAwait(false);
                receive = null;
                if (text is null)
                {
                    while (true)
                    {
                        var history = await TryGetHistoryAsync(baseUri, promptId, cancellationToken)
                            .ConfigureAwait(false);
                        if (history is { IsTerminal: true })
                            return history;
                        await Task.Delay(_options.HistoryPollInterval, cancellationToken).ConfigureAwait(false);
                    }
                }

                JsonNode? message;
                try
                {
                    message = JsonNode.Parse(text);
                }
                catch (JsonException)
                {
                    continue;
                }

                if (!ComfyUiProtocol.TryReadProgress(
                        message,
                        promptId,
                        out var update,
                        out var executionCompleted,
                        out var failure))
                {
                    continue;
                }

                if (update is not null)
                    progress?.Report(update);
                if (failure is not null)
                    throw new InvalidOperationException(failure);
                if (!executionCompleted)
                    continue;

                for (var attempt = 0; ; attempt++)
                {
                    var history = await TryGetHistoryAsync(baseUri, promptId, cancellationToken)
                        .ConfigureAwait(false);
                    if (history is { IsTerminal: true })
                        return history;
                    if (attempt >= 20)
                        throw new InvalidOperationException("ComfyUI completed but did not publish history.");
                    await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
                }
            }
        }

        private async Task<ComfyHistorySnapshot?> TryGetHistoryAsync(
            Uri baseUri,
            string promptId,
            CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                BuildHttpUri(baseUri, $"history/{Uri.EscapeDataString(promptId)}"));
            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return null;
            if (!response.IsSuccessStatusCode)
                throw await CreateProtocolExceptionAsync("history", response, cancellationToken).ConfigureAwait(false);

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ComfyUiHistoryParser.Parse(JsonNode.Parse(body), promptId);
        }

        private async Task<byte[]> DownloadImageAsync(
            Uri baseUri,
            ComfyHistoryImage image,
            CancellationToken cancellationToken)
        {
            var query = "view?filename=" + Uri.EscapeDataString(image.FileName)
                        + "&subfolder=" + Uri.EscapeDataString(image.Subfolder)
                        + "&type=" + Uri.EscapeDataString(image.Type);
            using var request = new HttpRequestMessage(HttpMethod.Get, BuildHttpUri(baseUri, query));
            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw await CreateProtocolExceptionAsync("image", response, cancellationToken).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength is > 0 and var length
                && length > _options.MaximumImageBytes)
            {
                throw new InvalidOperationException("ComfyUI returned an image larger than the 64 MiB limit.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[81_920];
            while (true)
            {
                var read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    break;
                if (buffer.Length + read > _options.MaximumImageBytes)
                    throw new InvalidOperationException("ComfyUI returned an image larger than the 64 MiB limit.");
                buffer.Write(chunk, 0, read);
            }

            var bytes = buffer.ToArray();
            if (!LooksLikeImage(bytes))
                throw new InvalidOperationException("ComfyUI returned data that is not a supported image.");
            return bytes;
        }

        private async Task<string> PersistImageAsync(
            byte[] bytes,
            ComfyHistoryImage serverImage,
            ComfyImageGenerationRequest generation,
            string promptId,
            CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(OutputDirectory);
            var extension = NormalizeImageExtension(serverImage.FileName, bytes);
            var stem = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{generation.Preset.Id}-{promptId[..8]}";
            var target = Path.Combine(OutputDirectory, stem + extension);
            var temporary = target + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temporary, bytes, cancellationToken).ConfigureAwait(false);
                File.Move(temporary, target, overwrite: false);

                var metadata = new
                {
                    prompt_id = promptId,
                    preset = generation.Preset.Id,
                    generation.Prompt,
                    negative_prompt = generation.NegativePrompt,
                    generation.Width,
                    generation.Height,
                    generation.Steps,
                    guidance = generation.Guidance,
                    generation.Seed,
                    lora = string.IsNullOrWhiteSpace(generation.LoraName) ? null : generation.LoraName,
                    lora_strength = generation.LoraStrength,
                    created_utc = DateTimeOffset.UtcNow
                };
                var metadataPath = Path.ChangeExtension(target, ".json");
                var metadataTemporary = metadataPath + ".tmp";
                await File.WriteAllTextAsync(
                    metadataTemporary,
                    JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true }),
                    Encoding.UTF8,
                    cancellationToken).ConfigureAwait(false);
                File.Move(metadataTemporary, metadataPath, overwrite: false);
                return target;
            }
            finally
            {
                TryDelete(temporary);
            }
        }

        private async Task TryCancelJobAsync(Uri baseUri, string promptId)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                using var currentRequest = new HttpRequestMessage(
                    HttpMethod.Post,
                    BuildHttpUri(baseUri, $"api/jobs/{Uri.EscapeDataString(promptId)}/cancel"))
                {
                    Content = JsonContent.Create(new JsonObject())
                };
                using var currentResponse = await _httpClient.SendAsync(currentRequest, timeout.Token)
                    .ConfigureAwait(false);
                if (currentResponse.StatusCode != HttpStatusCode.NotFound)
                    return;

                using var compatibilityRequest = new HttpRequestMessage(
                    HttpMethod.Post,
                    BuildHttpUri(baseUri, "interrupt"))
                {
                    Content = JsonContent.Create(new JsonObject { ["prompt_id"] = promptId })
                };
                using var _ = await _httpClient.SendAsync(compatibilityRequest, timeout.Token)
                    .ConfigureAwait(false);
            }
            catch
            {
            }
        }

        private async Task<string?> ReceiveTextMessageAsync(
            ClientWebSocket socket,
            CancellationToken cancellationToken)
        {
            var chunk = new byte[16 * 1024];
            using var message = new MemoryStream();
            WebSocketMessageType? type = null;
            while (true)
            {
                var result = await socket.ReceiveAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                    return null;
                type ??= result.MessageType;
                if (type == WebSocketMessageType.Text)
                {
                    if (message.Length + result.Count > _options.MaximumProtocolMessageBytes)
                        throw new InvalidOperationException("ComfyUI sent an oversized protocol message.");
                    message.Write(chunk, 0, result.Count);
                }
                if (!result.EndOfMessage)
                    continue;
                return type == WebSocketMessageType.Text
                    ? Encoding.UTF8.GetString(message.GetBuffer(), 0, checked((int)message.Length))
                    : string.Empty;
            }
        }

        private async Task<Exception> CreateProtocolExceptionAsync(
            string operation,
            HttpResponseMessage response,
            CancellationToken cancellationToken)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var safe = body.Length > _options.MaximumErrorCharacters
                ? body[.._options.MaximumErrorCharacters]
                : body;
            string detail;
            try
            {
                var root = JsonNode.Parse(safe);
                detail = root?["error"]?["type"]?.GetValue<string>()
                         ?? root?["error"]?.GetValue<string>()
                         ?? response.ReasonPhrase
                         ?? "request_failed";
            }
            catch
            {
                detail = response.ReasonPhrase ?? "request_failed";
            }
            return new InvalidOperationException(
                $"ComfyUI {operation} failed ({(int)response.StatusCode}, {detail}).");
        }

        private static Uri BuildHttpUri(Uri baseUri, string relative)
            => new($"http://127.0.0.1:{baseUri.Port}/{relative.TrimStart('/')}", UriKind.Absolute);

        private static Uri BuildWebSocketUri(Uri baseUri, string clientId)
            => new($"ws://127.0.0.1:{baseUri.Port}/ws?clientId={Uri.EscapeDataString(clientId)}", UriKind.Absolute);

        private static string NormalizeImageExtension(string serverFileName, byte[] bytes)
        {
            var extension = Path.GetExtension(Path.GetFileName(serverFileName)).ToLowerInvariant();
            if (extension is ".png" or ".jpg" or ".jpeg" or ".webp")
                return extension == ".jpeg" ? ".jpg" : extension;
            if (bytes.Length >= 8 && bytes.AsSpan(0, 8).SequenceEqual(PngSignature))
                return ".png";
            if (bytes.Length >= 3 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff)
                return ".jpg";
            return ".webp";
        }

        private static bool LooksLikeImage(byte[] bytes)
        {
            if (bytes.Length >= 8 && bytes.AsSpan(0, 8).SequenceEqual(PngSignature))
                return true;
            if (bytes.Length >= 3 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff)
                return true;
            return bytes.Length >= 12
                   && bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8)
                   && bytes.AsSpan(8, 4).SequenceEqual("WEBP"u8);
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
            }
        }

        private static void ValidateOptions(ComfyUiClientOptions options)
        {
            if (options.GenerationTimeout <= TimeSpan.Zero
                || options.HistoryPollInterval <= TimeSpan.Zero
                || options.MaximumImageBytes <= 0
                || options.MaximumProtocolMessageBytes <= 0
                || options.MaximumErrorCharacters <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(options));
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            if (_ownsHttpClient)
                _httpClient.Dispose();
        }

        private static ReadOnlySpan<byte> PngSignature
            => [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];
    }
}
