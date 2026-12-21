
using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Config;

namespace LLATIA.Services.Media
{
    public enum LocalVoiceEngine
    {
        GptSovits,
        CosyVoice
    }

    public sealed record VoiceSynthesisRequest
    {
        public required LocalVoiceEngine Engine { get; init; }
        public required Uri BaseUri { get; init; }
        public required string Text { get; init; }
        public required string ReferenceAudioPath { get; init; }
        public required string ReferenceText { get; init; }
        public string TextLanguage { get; init; } = "zh";
        public string ReferenceLanguage { get; init; } = "zh";
        public double Speed { get; init; } = 1.0;
        public long Seed { get; init; } = -1;
    }

    public sealed record VoiceSynthesisResult(
        string FilePath,
        string EngineId,
        long ByteLength,
        int SampleRate);

    public sealed class VoiceSynthesisClientOptions
    {
        public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromMinutes(30);
        public long MaximumReferenceBytes { get; init; } = 100L * 1024 * 1024;
        public long MaximumOutputBytes { get; init; } = 256L * 1024 * 1024;
        public int MaximumErrorCharacters { get; init; } = 16 * 1024;
    }

    public interface IVoiceSynthesisClient
    {
        string OutputDirectory { get; }

        Task<VoiceSynthesisResult> SynthesizeAsync(
            VoiceSynthesisRequest request,
            CancellationToken cancellationToken = default);
    }

    public sealed class VoiceSynthesisClient : IVoiceSynthesisClient, IDisposable
    {
        private static readonly string[] SupportedReferenceExtensions =
            [".wav", ".mp3", ".flac", ".ogg", ".m4a", ".aac"];

        private readonly HttpClient _httpClient;
        private readonly VoiceSynthesisClientOptions _options;
        private readonly bool _ownsHttpClient;
        private int _disposed;

        public VoiceSynthesisClient()
            : this(
                new HttpClient { Timeout = Timeout.InfiniteTimeSpan },
                Path.Combine(AgentHome.Resolve().Directory, "media", "audio"),
                options: null,
                ownsHttpClient: true)
        {
        }

        public VoiceSynthesisClient(
            HttpClient httpClient,
            string outputDirectory,
            VoiceSynthesisClientOptions? options = null)
            : this(httpClient, outputDirectory, options, ownsHttpClient: false)
        {
        }

        private VoiceSynthesisClient(
            HttpClient httpClient,
            string outputDirectory,
            VoiceSynthesisClientOptions? options,
            bool ownsHttpClient)
        {
            _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
            ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
            OutputDirectory = Path.GetFullPath(outputDirectory);
            _options = options ?? new VoiceSynthesisClientOptions();
            _ownsHttpClient = ownsHttpClient;
            ValidateOptions(_options);
        }

        public string OutputDirectory { get; }

        public async Task<VoiceSynthesisResult> SynthesizeAsync(
            VoiceSynthesisRequest request,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ValidateRequest(request);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_options.RequestTimeout);
            try
            {
                var audio = request.Engine switch
                {
                    LocalVoiceEngine.GptSovits => await SynthesizeGptSovitsAsync(
                        request, timeout.Token).ConfigureAwait(false),
                    LocalVoiceEngine.CosyVoice => await SynthesizeCosyVoiceAsync(
                        request, timeout.Token).ConfigureAwait(false),
                    _ => throw new NotSupportedException($"Unsupported voice engine '{request.Engine}'.")
                };

                return await PersistAsync(request, audio.Bytes, audio.SampleRate, timeout.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException exception)
                when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"Voice synthesis exceeded {_options.RequestTimeout.TotalMinutes:0} minutes.",
                    exception);
            }
        }

        public void ValidateRequest(VoiceSynthesisRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (!request.BaseUri.IsAbsoluteUri
                || !string.Equals(request.BaseUri.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal)
                || !string.Equals(request.BaseUri.Host, "127.0.0.1", StringComparison.Ordinal)
                || !string.IsNullOrEmpty(request.BaseUri.UserInfo)
                || request.BaseUri.Port is < 1 or > 65535)
            {
                throw new ArgumentException(
                    "Voice synthesis requires an exact http://127.0.0.1:<port> endpoint.",
                    nameof(request));
            }

            if (string.IsNullOrWhiteSpace(request.Text) || request.Text.Length > 50_000)
                throw new ArgumentException("Synthesis text must contain 1–50,000 characters.", nameof(request));
            if (string.IsNullOrWhiteSpace(request.ReferenceText) || request.ReferenceText.Length > 50_000)
                throw new ArgumentException("Reference text must contain 1–50,000 characters.", nameof(request));
            if (!IsLanguageCode(request.TextLanguage) || !IsLanguageCode(request.ReferenceLanguage))
                throw new ArgumentException("Voice language codes must contain only letters, digits, '_' or '-'.", nameof(request));
            if (!double.IsFinite(request.Speed) || request.Speed is < 0.5 or > 2.0)
                throw new ArgumentOutOfRangeException(nameof(request), "Voice speed must be between 0.5 and 2.0.");
            if (request.Seed < -1)
                throw new ArgumentOutOfRangeException(nameof(request), "Voice seed must be -1 or non-negative.");

            var reference = Path.GetFullPath(request.ReferenceAudioPath);
            if (!File.Exists(reference))
                throw new FileNotFoundException("The selected reference audio file does not exist.", reference);
            if (!SupportedReferenceExtensions.Contains(Path.GetExtension(reference), StringComparer.OrdinalIgnoreCase))
                throw new ArgumentException("Reference audio must be WAV, MP3, FLAC, OGG, M4A or AAC.", nameof(request));
            var info = new FileInfo(reference);
            if (info.Length <= 0 || info.Length > _options.MaximumReferenceBytes)
                throw new ArgumentException("Reference audio must contain 1 byte–100 MiB.", nameof(request));
        }

        private async Task<(byte[] Bytes, int SampleRate)> SynthesizeGptSovitsAsync(
            VoiceSynthesisRequest generation,
            CancellationToken cancellationToken)
        {
            var payload = new
            {
                text = generation.Text,
                text_lang = generation.TextLanguage,
                ref_audio_path = Path.GetFullPath(generation.ReferenceAudioPath),
                prompt_text = generation.ReferenceText,
                prompt_lang = generation.ReferenceLanguage,
                text_split_method = "cut5",
                batch_size = 1,
                speed_factor = generation.Speed,
                seed = generation.Seed,
                media_type = "wav",
                streaming_mode = false
            };
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                BuildUri(generation.BaseUri, "tts"))
            {
                Content = JsonContent.Create(payload)
            };
            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw await CreateProtocolExceptionAsync("GPT-SoVITS", response, cancellationToken)
                    .ConfigureAwait(false);

            var bytes = await ReadBoundedAsync(response, cancellationToken).ConfigureAwait(false);
            if (!IsWave(bytes))
                throw new InvalidOperationException("GPT-SoVITS returned data that is not a WAV file.");
            return (bytes, ReadWaveSampleRate(bytes));
        }

        private async Task<(byte[] Bytes, int SampleRate)> SynthesizeCosyVoiceAsync(
            VoiceSynthesisRequest generation,
            CancellationToken cancellationToken)
        {
            await using var reference = new FileStream(
                Path.GetFullPath(generation.ReferenceAudioPath),
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read);
            using var multipart = new MultipartFormDataContent();
            multipart.Add(new StringContent(generation.Text, Encoding.UTF8), "tts_text");
            multipart.Add(new StringContent(generation.ReferenceText, Encoding.UTF8), "prompt_text");
            var fileContent = new StreamContent(reference);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            multipart.Add(fileContent, "prompt_wav", Path.GetFileName(reference.Name));

            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                BuildUri(generation.BaseUri, "inference_zero_shot"))
            {
                Content = multipart
            };
            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw await CreateProtocolExceptionAsync("CosyVoice", response, cancellationToken)
                    .ConfigureAwait(false);

            var rawPcm = await ReadBoundedAsync(response, cancellationToken).ConfigureAwait(false);
            if (rawPcm.Length == 0 || rawPcm.Length % 2 != 0)
                throw new InvalidOperationException("CosyVoice returned invalid 16-bit PCM audio.");
            return (WrapPcmAsWave(rawPcm, sampleRate: 24_000), 24_000);
        }

        private async Task<byte[]> ReadBoundedAsync(
            HttpResponseMessage response,
            CancellationToken cancellationToken)
        {
            if (response.Content.Headers.ContentLength is long contentLength
                && contentLength > _options.MaximumOutputBytes)
            {
                throw new InvalidOperationException("Voice service returned audio larger than 256 MiB.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[81_920];
            while (true)
            {
                var read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    break;
                if (buffer.Length + read > _options.MaximumOutputBytes)
                    throw new InvalidOperationException("Voice service returned audio larger than 256 MiB.");
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        }

        private async Task<VoiceSynthesisResult> PersistAsync(
            VoiceSynthesisRequest generation,
            byte[] bytes,
            int sampleRate,
            CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(OutputDirectory);
            var engineId = generation.Engine == LocalVoiceEngine.GptSovits
                ? "gpt-sovits"
                : "cosyvoice";
            var stem = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{engineId}-{Guid.NewGuid():N}";
            var target = Path.Combine(OutputDirectory, stem + ".wav");
            var temporary = target + ".tmp";
            var metadataPath = Path.ChangeExtension(target, ".json");
            var metadataTemporary = metadataPath + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temporary, bytes, cancellationToken).ConfigureAwait(false);
                var metadata = new
                {
                    engine = engineId,
                    generation.Text,
                    reference_audio = Path.GetFileName(generation.ReferenceAudioPath),
                    reference_text = generation.ReferenceText,
                    text_language = generation.TextLanguage,
                    reference_language = generation.ReferenceLanguage,
                    generation.Speed,
                    generation.Seed,
                    sample_rate = sampleRate,
                    created_utc = DateTimeOffset.UtcNow
                };
                await File.WriteAllTextAsync(
                    metadataTemporary,
                    JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true }),
                    Encoding.UTF8,
                    cancellationToken).ConfigureAwait(false);
                File.Move(temporary, target, overwrite: false);
                File.Move(metadataTemporary, metadataPath, overwrite: false);
                return new VoiceSynthesisResult(target, engineId, bytes.LongLength, sampleRate);
            }
            finally
            {
                TryDelete(temporary);
                TryDelete(metadataTemporary);
            }
        }

        internal static byte[] WrapPcmAsWave(byte[] pcm, int sampleRate)
        {
            ArgumentNullException.ThrowIfNull(pcm);
            if (pcm.Length == 0 || pcm.Length % 2 != 0)
                throw new ArgumentException("PCM must contain complete 16-bit samples.", nameof(pcm));
            if (sampleRate is < 8_000 or > 384_000)
                throw new ArgumentOutOfRangeException(nameof(sampleRate));

            var result = new byte[checked(44 + pcm.Length)];
            Encoding.ASCII.GetBytes("RIFF").CopyTo(result, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4, 4), checked((uint)(36 + pcm.Length)));
            Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(result, 8);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(16, 4), 16);
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(20, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(22, 2), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(24, 4), checked((uint)sampleRate));
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(28, 4), checked((uint)(sampleRate * 2)));
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(32, 2), 2);
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(34, 2), 16);
            Encoding.ASCII.GetBytes("data").CopyTo(result, 36);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(40, 4), checked((uint)pcm.Length));
            pcm.CopyTo(result, 44);
            return result;
        }

        private async Task<Exception> CreateProtocolExceptionAsync(
            string engine,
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
                using var json = JsonDocument.Parse(safe);
                detail = json.RootElement.TryGetProperty("message", out var message)
                    ? message.GetString() ?? "request_failed"
                    : response.ReasonPhrase ?? "request_failed";
            }
            catch
            {
                detail = response.ReasonPhrase ?? "request_failed";
            }
            return new InvalidOperationException(
                $"{engine} synthesis failed ({(int)response.StatusCode}, {detail}).");
        }

        private static Uri BuildUri(Uri baseUri, string relative)
            => new($"http://127.0.0.1:{baseUri.Port}/{relative.TrimStart('/')}", UriKind.Absolute);

        private static bool IsWave(byte[] bytes)
            => bytes.Length >= 44
               && bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8)
               && bytes.AsSpan(8, 4).SequenceEqual("WAVE"u8);

        private static int ReadWaveSampleRate(byte[] bytes)
            => bytes.Length >= 28
                ? checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(24, 4)))
                : 0;

        private static bool IsLanguageCode(string value)
            => !string.IsNullOrWhiteSpace(value)
               && value.Length <= 16
               && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');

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

        private static void ValidateOptions(VoiceSynthesisClientOptions options)
        {
            if (options.RequestTimeout <= TimeSpan.Zero
                || options.MaximumReferenceBytes <= 0
                || options.MaximumOutputBytes <= 0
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
    }
}
