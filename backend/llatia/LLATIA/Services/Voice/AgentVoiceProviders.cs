using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Config;
using LLATIA.Agent.Providers;
using LLATIA.Core.Text;
using LLATIA.Core.Voice;
using NAudio.Wave;

namespace LLATIA.Services.Voice;

public sealed class AgentTextToSpeechProvider : ITtsProvider
{
    private static readonly HttpClient Http = CreateHttpClient();
    private readonly AgentHome _home;
    private readonly Func<AgentConfigSnapshot, ProviderResolver> _resolverFactory;
    private readonly object _playbackGate = new();
    private WaveOutEvent? _activePlayback;

    public AgentTextToSpeechProvider(
        AgentHome home,
        Func<AgentConfigSnapshot, ProviderResolver> resolverFactory)
    {
        _home = home ?? throw new ArgumentNullException(nameof(home));
        _resolverFactory = resolverFactory ?? throw new ArgumentNullException(nameof(resolverFactory));
    }

    public VoiceProviderKind Kind => VoiceProviderKind.OpenAiCompatible;
    public string ProviderId => "llatia-configured-tts";
    public VoiceCapability Capabilities => VoiceCapability.TextToSpeech | VoiceCapability.AudioPlayback;
    public bool IsAvailable => true;

    public async Task<TtsResult> SynthesizeAsync(TtsRequest request, CancellationToken ct = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Text))
            return TtsResult.Fail("Nothing to speak.", ProviderId);

        var started = Stopwatch.StartNew();
        string? outputPath = null;
        try
        {
            var config = await AgentConfigSnapshot.LoadAsync(_home, cancellationToken: ct).ConfigureAwait(false);
            var provider = VoiceConfig.Text(config, "tts.provider", "edge").ToLowerInvariant();
            var extension = provider is "gemini" or "piper" or "kittentts" or "neutts" ? ".wav" : ".mp3";
            var outputDirectory = Path.Combine(_home.Directory, "cache", "audio");
            Directory.CreateDirectory(outputDirectory);
            outputPath = Path.Combine(outputDirectory, $"tts-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}{extension}");

            switch (provider)
            {
                case "edge":
                    await SynthesizeEdgeAsync(config, request, outputPath, ct).ConfigureAwait(false);
                    break;
                case "openai":
                    await SynthesizeOpenAiAsync(config, request, outputPath, ct).ConfigureAwait(false);
                    break;
                case "elevenlabs":
                    await SynthesizeElevenLabsAsync(config, request, outputPath, ct).ConfigureAwait(false);
                    break;
                case "xai":
                    await SynthesizeXaiAsync(config, request, outputPath, ct).ConfigureAwait(false);
                    break;
                case "minimax":
                    await SynthesizeMiniMaxAsync(config, request, outputPath, ct).ConfigureAwait(false);
                    break;
                case "mistral":
                    await SynthesizeMistralAsync(config, request, outputPath, ct).ConfigureAwait(false);
                    break;
                case "gemini":
                    await SynthesizeGeminiAsync(config, request, outputPath, ct).ConfigureAwait(false);
                    break;
                case "deepinfra":
                    await SynthesizeDeepInfraAsync(config, request, outputPath, ct).ConfigureAwait(false);
                    break;
                case "piper":
                    await SynthesizePiperAsync(config, request, outputPath, ct).ConfigureAwait(false);
                    break;
                case "kittentts":
                    await SynthesizeKittenAsync(config, request, outputPath, ct).ConfigureAwait(false);
                    break;
                case "neutts":
                    await SynthesizeNeuTtsAsync(config, request, outputPath, ct).ConfigureAwait(false);
                    break;
                default:
                    return TtsResult.Fail($"Unknown TTS provider '{provider}'.", provider);
            }

            if (!File.Exists(outputPath) || new FileInfo(outputPath).Length == 0)
                return TtsResult.Fail($"{provider} produced no audio.", provider);

            if (request.Output == TtsOutputMode.Play)
            {
                await PlayAsync(outputPath, ct).ConfigureAwait(false);
                TryDelete(outputPath);
                outputPath = null;
            }

            return TtsResult.Ok(
                provider,
                Math.Max(1, started.ElapsedMilliseconds),
                request.Output == TtsOutputMode.Artifact ? outputPath : null,
                modelId: VoiceConfig.Text(config, $"tts.{provider}.model", string.Empty));
        }
        catch (OperationCanceledException)
        {
            if (outputPath is not null) TryDelete(outputPath);
            return TtsResult.Fail("Cancelled.", ProviderId);
        }
        catch (Exception exception)
        {
            if (outputPath is not null) TryDelete(outputPath);
            return TtsResult.Fail(VoiceConfig.SafeError(exception), ProviderId);
        }
    }

    private async Task SynthesizeEdgeAsync(
        AgentConfigSnapshot config,
        TtsRequest request,
        string outputPath,
        CancellationToken ct)
    {
        var voice = VoiceConfig.Text(config, "tts.edge.voice", request.Voice?.VoiceId ?? "en-US-AriaNeural");
        var speed = request.Rate ?? VoiceConfig.Number(config, "tts.edge.speed", 1.0);
        var rate = $"{Math.Round((Math.Clamp(speed, 0.5, 2.0) - 1.0) * 100, MidpointRounding.AwayFromZero):+0;-0;+0}%";
        var textPath = await WriteTemporaryTextAsync(request.Text, ct).ConfigureAwait(false);
        try
        {
            const string script = "import asyncio,sys\ntry:\n import edge_tts\nexcept ImportError:\n raise SystemExit('edge-tts is not installed; run: python -m pip install edge-tts')\ntext=open(sys.argv[1],encoding='utf-8').read()\nasyncio.run(edge_tts.Communicate(text,voice=sys.argv[3],rate=sys.argv[4]).save(sys.argv[2]))";
            await RunPythonAsync(script, [textPath, outputPath, voice, rate], TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
        }
        finally
        {
            TryDelete(textPath);
        }
    }

    private static async Task SynthesizeOpenAiAsync(
        AgentConfigSnapshot config,
        TtsRequest request,
        string outputPath,
        CancellationToken ct)
    {
        var key = VoiceConfig.Secret(config, "VOICE_TOOLS_OPENAI_KEY", "OPENAI_API_KEY");
        if (key.Length == 0)
            throw new InvalidOperationException("VOICE_TOOLS_OPENAI_KEY or OPENAI_API_KEY is required for OpenAI speech.");
        var baseUrl = VoiceConfig.Text(config, "tts.openai.base_url",
            VoiceConfig.Environment(config, "OPENAI_BASE_URL", "https://api.openai.com/v1"));
        var model = VoiceConfig.Text(config, "tts.openai.model", "gpt-4o-mini-tts");
        var voice = VoiceConfig.Text(config, "tts.openai.voice", request.Voice?.VoiceId ?? "alloy");
        var payload = new JsonObject
        {
            ["model"] = model,
            ["voice"] = voice,
            ["input"] = request.Text,
            ["response_format"] = "mp3",
        };
        var speed = request.Rate ?? VoiceConfig.Number(config, "tts.openai.speed", 1.0);
        if (Math.Abs(speed - 1.0) > 0.001) payload["speed"] = Math.Clamp(speed, 0.25, 4.0);
        await PostAudioJsonAsync(VoiceConfig.Join(baseUrl, "audio/speech"), key, payload, outputPath, ct)
            .ConfigureAwait(false);
    }

    private static async Task SynthesizeDeepInfraAsync(
        AgentConfigSnapshot config,
        TtsRequest request,
        string outputPath,
        CancellationToken ct)
    {
        var key = VoiceConfig.Secret(config, "DEEPINFRA_API_KEY");
        if (key.Length == 0) throw new InvalidOperationException("DEEPINFRA_API_KEY is required for DeepInfra speech.");
        var baseUrl = VoiceConfig.Text(config, "tts.deepinfra.base_url", "https://api.deepinfra.com/v1/openai");
        var model = VoiceConfig.Text(config, "tts.deepinfra.model", "hexgrad/Kokoro-82M");
        var voice = VoiceConfig.Text(config, "tts.deepinfra.voice", request.Voice?.VoiceId ?? "af_bella");
        var payload = new JsonObject
        {
            ["model"] = model,
            ["voice"] = voice,
            ["input"] = request.Text,
            ["response_format"] = "mp3",
        };
        await PostAudioJsonAsync(VoiceConfig.Join(baseUrl, "audio/speech"), key, payload, outputPath, ct)
            .ConfigureAwait(false);
    }

    private static async Task SynthesizeElevenLabsAsync(
        AgentConfigSnapshot config,
        TtsRequest request,
        string outputPath,
        CancellationToken ct)
    {
        var key = VoiceConfig.Secret(config, "ELEVENLABS_API_KEY");
        if (key.Length == 0) throw new InvalidOperationException("ELEVENLABS_API_KEY is required for ElevenLabs speech.");
        var voice = VoiceConfig.Text(config, "tts.elevenlabs.voice_id", request.Voice?.VoiceId ?? "pNInz6obpgDQGcFmaJgB");
        var model = VoiceConfig.Text(config, "tts.elevenlabs.model_id", "eleven_multilingual_v2");
        var baseUrl = VoiceConfig.Text(config, "tts.elevenlabs.base_url", "https://api.elevenlabs.io/v1");
        using var message = new HttpRequestMessage(
            HttpMethod.Post,
            $"{baseUrl.TrimEnd('/')}/text-to-speech/{Uri.EscapeDataString(voice)}?output_format=mp3_44100_128");
        message.Headers.TryAddWithoutValidation("xi-api-key", key);
        message.Content = VoiceConfig.JsonContent(new JsonObject { ["text"] = request.Text, ["model_id"] = model });
        await SendAudioAsync(message, outputPath, ct).ConfigureAwait(false);
    }

    private async Task SynthesizeXaiAsync(
        AgentConfigSnapshot config,
        TtsRequest request,
        string outputPath,
        CancellationToken ct)
    {
        var resolved = await _resolverFactory(config).ResolveAsync(
            new ProviderResolutionRequest { Provider = "xai" }, ct).ConfigureAwait(false);
        if (resolved.Credential is null)
            throw new InvalidOperationException("Connect xAI OAuth or configure XAI_API_KEY first.");
        var baseUrl = VoiceConfig.Text(config, "tts.xai.base_url", resolved.BaseUrl);
        var payload = new JsonObject
        {
            ["text"] = request.Text,
            ["voice_id"] = VoiceConfig.Text(config, "tts.xai.voice_id", request.Voice?.VoiceId ?? "eve"),
            ["language"] = VoiceConfig.Text(config, "tts.xai.language", request.Language ?? "en"),
        };
        var speed = request.Rate ?? VoiceConfig.Number(config, "tts.xai.speed", 1.0);
        if (Math.Abs(speed - 1.0) > 0.001) payload["speed"] = Math.Clamp(speed, 0.7, 1.5);
        await resolved.Credential.UseAsync(
            async (material, leaseToken) =>
            {
                await PostAudioJsonAsync(
                    VoiceConfig.Join(baseUrl, "tts"),
                    new string(material.Span),
                    payload,
                    outputPath,
                    leaseToken).ConfigureAwait(false);
                return true;
            },
            ct).ConfigureAwait(false);
    }

    private static async Task SynthesizeMiniMaxAsync(
        AgentConfigSnapshot config,
        TtsRequest request,
        string outputPath,
        CancellationToken ct)
    {
        var key = VoiceConfig.Secret(config, "MINIMAX_API_KEY");
        if (key.Length == 0) throw new InvalidOperationException("MINIMAX_API_KEY is required for MiniMax speech.");
        var baseUrl = VoiceConfig.Text(config, "tts.minimax.base_url", "https://api.minimax.io/v1/t2a_v2");
        var groupId = VoiceConfig.Environment(config, "MINIMAX_GROUP_ID", string.Empty);
        if (groupId.Length > 0 && !baseUrl.Contains("GroupId=", StringComparison.OrdinalIgnoreCase))
            baseUrl += (baseUrl.Contains('?') ? "&" : "?") + "GroupId=" + Uri.EscapeDataString(groupId);
        var payload = new JsonObject
        {
            ["model"] = VoiceConfig.Text(config, "tts.minimax.model", "speech-02-hd"),
            ["text"] = request.Text,
            ["voice_setting"] = new JsonObject
            {
                ["voice_id"] = VoiceConfig.Text(config, "tts.minimax.voice_id", request.Voice?.VoiceId ?? "English_expressive_narrator"),
                ["speed"] = Math.Clamp(request.Rate ?? VoiceConfig.Number(config, "tts.minimax.speed", 1.0), 0.5, 2.0),
                ["vol"] = 1.0,
                ["pitch"] = 0,
                ["emotion"] = "neutral",
            },
            ["audio_setting"] = new JsonObject
            {
                ["sample_rate"] = 32000,
                ["bitrate"] = 128000,
                ["format"] = "mp3",
                ["channel"] = 1,
            },
        };
        using var message = VoiceConfig.BearerJson(HttpMethod.Post, baseUrl, key, payload);
        using var response = await Http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw VoiceConfig.HttpFailure("MiniMax TTS", response, bytes);
        if (response.Content.Headers.ContentType?.MediaType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true)
        {
            await File.WriteAllBytesAsync(outputPath, bytes, ct).ConfigureAwait(false);
            return;
        }
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        if (root.TryGetProperty("base_resp", out var baseResponse)
            && baseResponse.TryGetProperty("status_code", out var code)
            && code.GetInt32() != 0)
            throw new InvalidOperationException("MiniMax TTS rejected the request: " + VoiceConfig.JsonText(baseResponse, "status_msg"));
        var hex = root.GetProperty("data").GetProperty("audio").GetString() ?? string.Empty;
        if (hex.Length == 0) throw new InvalidOperationException("MiniMax TTS returned empty audio data.");
        await File.WriteAllBytesAsync(outputPath, Convert.FromHexString(hex), ct).ConfigureAwait(false);
    }

    private static async Task SynthesizeMistralAsync(
        AgentConfigSnapshot config,
        TtsRequest request,
        string outputPath,
        CancellationToken ct)
    {
        var key = VoiceConfig.Secret(config, "MISTRAL_API_KEY");
        if (key.Length == 0) throw new InvalidOperationException("MISTRAL_API_KEY is required for Mistral speech.");
        var baseUrl = VoiceConfig.Text(config, "tts.mistral.base_url", "https://api.mistral.ai/v1");
        var payload = new JsonObject
        {
            ["model"] = VoiceConfig.Text(config, "tts.mistral.model", "voxtral-mini-tts-2603"),
            ["input"] = request.Text,
            ["voice_id"] = VoiceConfig.Text(config, "tts.mistral.voice_id", request.Voice?.VoiceId ?? "c69964a6-ab8b-4f8a-9465-ec0925096ec8"),
            ["response_format"] = "mp3",
        };
        using var message = VoiceConfig.BearerJson(HttpMethod.Post, VoiceConfig.Join(baseUrl, "audio/speech"), key, payload);
        using var response = await Http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw VoiceConfig.HttpFailure("Mistral TTS", response, bytes);
        if (response.Content.Headers.ContentType?.MediaType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true)
        {
            await File.WriteAllBytesAsync(outputPath, bytes, ct).ConfigureAwait(false);
            return;
        }
        using var document = JsonDocument.Parse(bytes);
        var encoded = VoiceConfig.JsonText(document.RootElement, "audio_data");
        if (encoded.Length == 0) throw new InvalidOperationException("Mistral TTS returned empty audio data.");
        await File.WriteAllBytesAsync(outputPath, Convert.FromBase64String(encoded), ct).ConfigureAwait(false);
    }

    private static async Task SynthesizeGeminiAsync(
        AgentConfigSnapshot config,
        TtsRequest request,
        string outputPath,
        CancellationToken ct)
    {
        var key = VoiceConfig.Secret(config, "GEMINI_API_KEY", "GOOGLE_API_KEY");
        if (key.Length == 0) throw new InvalidOperationException("GEMINI_API_KEY or GOOGLE_API_KEY is required for Gemini speech.");
        var baseUrl = VoiceConfig.Text(config, "tts.gemini.base_url", "https://generativelanguage.googleapis.com/v1beta");
        var model = VoiceConfig.Text(config, "tts.gemini.model", "gemini-2.5-flash-preview-tts");
        var voice = VoiceConfig.Text(config, "tts.gemini.voice", request.Voice?.VoiceId ?? "Kore");
        var payload = new JsonObject
        {
            ["contents"] = new JsonArray(new JsonObject
            {
                ["parts"] = new JsonArray(new JsonObject { ["text"] = request.Text }),
            }),
            ["generationConfig"] = new JsonObject
            {
                ["responseModalities"] = new JsonArray("AUDIO"),
                ["speechConfig"] = new JsonObject
                {
                    ["voiceConfig"] = new JsonObject
                    {
                        ["prebuiltVoiceConfig"] = new JsonObject { ["voiceName"] = voice },
                    },
                },
            },
        };
        var endpoint = $"{baseUrl.TrimEnd('/')}/models/{Uri.EscapeDataString(model)}:generateContent?key={Uri.EscapeDataString(key)}";
        using var message = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = VoiceConfig.JsonContent(payload) };
        using var response = await Http.SendAsync(message, ct).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw VoiceConfig.HttpFailure("Gemini TTS", response, bytes);
        using var document = JsonDocument.Parse(bytes);
        var parts = document.RootElement.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts");
        string encoded = string.Empty;
        foreach (var part in parts.EnumerateArray())
        {
            if ((part.TryGetProperty("inlineData", out var inline) || part.TryGetProperty("inline_data", out inline))
                && inline.TryGetProperty("data", out var data))
            {
                encoded = data.GetString() ?? string.Empty;
                break;
            }
        }
        if (encoded.Length == 0) throw new InvalidOperationException("Gemini TTS response contained no audio data.");
        await File.WriteAllBytesAsync(outputPath, VoiceConfig.WrapPcmAsWav(Convert.FromBase64String(encoded), 24000), ct)
            .ConfigureAwait(false);
    }

    private async Task SynthesizePiperAsync(
        AgentConfigSnapshot config,
        TtsRequest request,
        string outputPath,
        CancellationToken ct)
    {
        var voice = VoiceConfig.Text(config, "tts.piper.voice", "en_US-lessac-medium");
        var voicesDirectory = Path.Combine(_home.Directory, "cache", "piper-voices");
        Directory.CreateDirectory(voicesDirectory);
        var modelPath = voice.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase) && File.Exists(voice)
            ? Path.GetFullPath(voice)
            : Path.Combine(voicesDirectory, voice + ".onnx");
        if (!File.Exists(modelPath))
        {
            await RunPythonModuleAsync(
                "piper.download_voices",
                [voice, "--download-dir", voicesDirectory],
                TimeSpan.FromMinutes(6),
                ct).ConfigureAwait(false);
        }
        if (!File.Exists(modelPath)) throw new InvalidOperationException($"Piper voice model was not found after download: {modelPath}");
        var textPath = await WriteTemporaryTextAsync(request.Text, ct).ConfigureAwait(false);
        try
        {
            const string script = "import sys,wave\ntry:\n from piper import PiperVoice\nexcept ImportError:\n raise SystemExit('piper-tts is not installed; run: python -m pip install piper-tts')\nv=PiperVoice.load(sys.argv[1])\nt=open(sys.argv[2],encoding='utf-8').read()\nwith wave.open(sys.argv[3],'wb') as f: v.synthesize_wav(t,f)";
            await RunPythonAsync(script, [modelPath, textPath, outputPath], TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
        }
        finally { TryDelete(textPath); }
    }

    private static async Task SynthesizeKittenAsync(
        AgentConfigSnapshot config,
        TtsRequest request,
        string outputPath,
        CancellationToken ct)
    {
        var model = VoiceConfig.Text(config, "tts.kittentts.model", "KittenML/kitten-tts-nano-0.8-int8");
        var voice = VoiceConfig.Text(config, "tts.kittentts.voice", request.Voice?.VoiceId ?? "Jasper");
        var textPath = await WriteTemporaryTextAsync(request.Text, ct).ConfigureAwait(false);
        try
        {
            const string script = "import sys\ntry:\n from kittentts import KittenTTS\n import soundfile as sf\nexcept ImportError:\n raise SystemExit('KittenTTS dependencies are missing; run: python -m pip install kittentts soundfile')\nm=KittenTTS(sys.argv[1]); t=open(sys.argv[3],encoding='utf-8').read(); a=m.generate(t,voice=sys.argv[2]); sf.write(sys.argv[4],a,24000)";
            await RunPythonAsync(script, [model, voice, textPath, outputPath], TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
        }
        finally { TryDelete(textPath); }
    }

    private static async Task SynthesizeNeuTtsAsync(
        AgentConfigSnapshot config,
        TtsRequest request,
        string outputPath,
        CancellationToken ct)
    {
        var refAudio = VoiceConfig.Text(config, "tts.neutts.ref_audio", string.Empty);
        var refText = VoiceConfig.Text(config, "tts.neutts.ref_text", string.Empty);
        if (!File.Exists(refAudio) || !File.Exists(refText))
            throw new InvalidOperationException("NeuTTS requires existing tts.neutts.ref_audio and tts.neutts.ref_text files.");
        var model = VoiceConfig.Text(config, "tts.neutts.model", "neuphonic/neutts-air-q4-gguf");
        var device = VoiceConfig.Text(config, "tts.neutts.device", "cpu");
        var textPath = await WriteTemporaryTextAsync(request.Text, ct).ConfigureAwait(false);
        try
        {
            const string script = "import sys,numpy as np,wave\ntry:\n from neutts import NeuTTS\nexcept ImportError:\n raise SystemExit('NeuTTS is not installed; run: python -m pip install -U neutts[all]')\nt=open(sys.argv[1],encoding='utf-8').read(); rt=open(sys.argv[3],encoding='utf-8').read().strip(); m=NeuTTS(backbone_repo=sys.argv[4],backbone_device=sys.argv[5],codec_repo='neuphonic/neucodec',codec_device=sys.argv[5]); w=np.asarray(m.infer(t,m.encode_reference(sys.argv[2]),rt),dtype=np.float32).flatten(); p=(np.clip(w,-1,1)*32767).astype(np.int16); f=wave.open(sys.argv[6],'wb'); f.setnchannels(1); f.setsampwidth(2); f.setframerate(24000); f.writeframes(p.tobytes()); f.close()";
            await RunPythonAsync(script, [textPath, refAudio, refText, model, device, outputPath], TimeSpan.FromMinutes(6), ct).ConfigureAwait(false);
        }
        finally { TryDelete(textPath); }
    }

    private async Task PlayAsync(string path, CancellationToken ct)
    {
        using var reader = new AudioFileReader(path);
        using var output = new WaveOutEvent();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        output.PlaybackStopped += (_, eventArgs) =>
        {
            if (eventArgs.Exception is not null) completion.TrySetException(eventArgs.Exception);
            else completion.TrySetResult();
        };
        lock (_playbackGate)
        {
            _activePlayback?.Stop();
            _activePlayback = output;
        }
        using var registration = ct.Register(static state => ((WaveOutEvent)state!).Stop(), output);
        try
        {
            output.Init(reader);
            output.Play();
            await completion.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_playbackGate)
            {
                if (ReferenceEquals(_activePlayback, output)) _activePlayback = null;
            }
        }
    }

    private static async Task PostAudioJsonAsync(
        string endpoint,
        string bearer,
        JsonNode payload,
        string outputPath,
        CancellationToken ct)
    {
        using var message = VoiceConfig.BearerJson(HttpMethod.Post, endpoint, bearer, payload);
        await SendAudioAsync(message, outputPath, ct).ConfigureAwait(false);
    }

    private static async Task SendAudioAsync(HttpRequestMessage message, string outputPath, CancellationToken ct)
    {
        using var response = await Http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw VoiceConfig.HttpFailure("Speech provider", response, bytes);
        await File.WriteAllBytesAsync(outputPath, bytes, ct).ConfigureAwait(false);
    }

    private static async Task<string> WriteTemporaryTextAsync(string text, CancellationToken ct)
    {
        var path = Path.Combine(Path.GetTempPath(), $"llatia-voice-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(path, text, new UTF8Encoding(false), ct).ConfigureAwait(false);
        return path;
    }

    private static Task RunPythonAsync(
        string script,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken ct)
        => VoiceConfig.RunPythonAsync(["-c", script, .. arguments], timeout, ct);

    private static Task RunPythonModuleAsync(
        string module,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken ct)
        => VoiceConfig.RunPythonAsync(["-m", module, .. arguments], timeout, ct);

    private static HttpClient CreateHttpClient() => new() { Timeout = TimeSpan.FromMinutes(3) };

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }
}

public sealed class AgentSpeechToTextProvider : ISpeechToTextProvider
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(3) };
    private readonly AgentHome _home;
    private readonly Func<AgentConfigSnapshot, ProviderResolver> _resolverFactory;

    public AgentSpeechToTextProvider(
        AgentHome home,
        Func<AgentConfigSnapshot, ProviderResolver> resolverFactory)
    {
        _home = home ?? throw new ArgumentNullException(nameof(home));
        _resolverFactory = resolverFactory ?? throw new ArgumentNullException(nameof(resolverFactory));
    }

    public VoiceProviderKind Kind => VoiceProviderKind.OpenAiCompatible;
    public string ProviderId => "llatia-configured-stt";
    public VoiceCapability Capabilities => VoiceCapability.SpeechToText;
    public bool IsAvailable => true;

    public async Task<SpeechRecognitionResult> TranscribeAsync(VoiceInputRequest request, CancellationToken ct = default)
    {
        var started = Stopwatch.StartNew();
        try
        {
            if (request.Source != VoiceInputSource.AudioFile || string.IsNullOrWhiteSpace(request.FilePath))
                return SpeechRecognitionResult.Fail("A recorded audio file is required.", ProviderId);
            var path = Path.GetFullPath(request.FilePath);
            if (!File.Exists(path)) return SpeechRecognitionResult.Fail("The recorded audio file was not found.", ProviderId);
            var config = await AgentConfigSnapshot.LoadAsync(_home, cancellationToken: ct).ConfigureAwait(false);
            if (!VoiceConfig.Boolean(config, "stt.enabled", true))
                return SpeechRecognitionResult.Unavailable("Speech-to-text is disabled in Settings.");
            var provider = VoiceConfig.Text(config, "stt.provider", "local").ToLowerInvariant();
            var (text, language, model) = provider switch
            {
                "local" => await TranscribeLocalAsync(config, path, request.Language, ct).ConfigureAwait(false),
                "groq" => await TranscribeOpenAiCompatibleAsync(
                    config, path, "GROQ_API_KEY", "https://api.groq.com/openai/v1",
                    VoiceConfig.Text(config, "stt.groq.model", "whisper-large-v3-turbo"), provider, ct).ConfigureAwait(false),
                "openai" => await TranscribeOpenAiCompatibleAsync(
                    config, path, "VOICE_TOOLS_OPENAI_KEY|OPENAI_API_KEY",
                    VoiceConfig.Text(config, "stt.openai.base_url", VoiceConfig.Environment(config, "STT_OPENAI_BASE_URL", "https://api.openai.com/v1")),
                    VoiceConfig.Text(config, "stt.openai.model", "whisper-1"), provider, ct).ConfigureAwait(false),
                "deepinfra" => await TranscribeOpenAiCompatibleAsync(
                    config, path, "DEEPINFRA_API_KEY",
                    VoiceConfig.Text(config, "stt.deepinfra.base_url", "https://api.deepinfra.com/v1/openai"),
                    VoiceConfig.Text(config, "stt.deepinfra.model", "openai/whisper-large-v3"), provider, ct).ConfigureAwait(false),
                "mistral" => await TranscribeMistralAsync(config, path, ct).ConfigureAwait(false),
                "xai" => await TranscribeXaiAsync(config, path, request.Language, ct).ConfigureAwait(false),
                "elevenlabs" => await TranscribeElevenLabsAsync(config, path, ct).ConfigureAwait(false),
                _ => throw new InvalidOperationException($"Unknown STT provider '{provider}'."),
            };
            if (string.IsNullOrWhiteSpace(text))
                return SpeechRecognitionResult.Fail($"{provider} returned an empty transcript.", provider);
            return SpeechRecognitionResult.Ok(text.Trim(), provider, started.ElapsedMilliseconds, language: language, modelId: model);
        }
        catch (OperationCanceledException)
        {
            return SpeechRecognitionResult.Fail("Cancelled.", ProviderId);
        }
        catch (Exception exception)
        {
            return SpeechRecognitionResult.Fail(VoiceConfig.SafeError(exception), ProviderId);
        }
    }

    private static async Task<(string Text, string Language, string Model)> TranscribeLocalAsync(
        AgentConfigSnapshot config,
        string path,
        string? requestedLanguage,
        CancellationToken ct)
    {
        var model = VoiceConfig.Text(config, "stt.local.model", "base");
        var language = requestedLanguage ?? VoiceConfig.Text(config, "stt.local.language", string.Empty);
        const string script = "import json,sys\ntry:\n from faster_whisper import WhisperModel\nexcept ImportError:\n raise SystemExit('faster-whisper is not installed; run: python -m pip install faster-whisper')\nm=WhisperModel(sys.argv[2],device='auto',compute_type='int8'); seg,info=m.transcribe(sys.argv[1],language=(sys.argv[3] or None)); print(json.dumps({'text':' '.join(s.text.strip() for s in seg).strip(),'language':getattr(info,'language',sys.argv[3] or '')},ensure_ascii=False))";
        var stdout = await VoiceConfig.RunPythonAsync(["-c", script, path, model, language], TimeSpan.FromMinutes(10), ct)
            .ConfigureAwait(false);
        using var document = JsonDocument.Parse(stdout);
        return (
            VoiceConfig.JsonText(document.RootElement, "text"),
            VoiceConfig.JsonText(document.RootElement, "language"),
            model);
    }

    private static async Task<(string Text, string Language, string Model)> TranscribeOpenAiCompatibleAsync(
        AgentConfigSnapshot config,
        string path,
        string keyNames,
        string baseUrl,
        string model,
        string provider,
        CancellationToken ct)
    {
        var key = VoiceConfig.Secret(config, keyNames.Split('|', StringSplitOptions.RemoveEmptyEntries));
        if (key.Length == 0) throw new InvalidOperationException($"{keyNames.Replace('|', ' ')} is required for {provider} transcription.");
        using var multipart = new MultipartFormDataContent();
        await using var stream = File.OpenRead(path);
        var file = new StreamContent(stream);
        file.Headers.ContentType = new MediaTypeHeaderValue(VoiceConfig.AudioContentType(path));
        multipart.Add(file, "file", Path.GetFileName(path));
        multipart.Add(new StringContent(model), "model");
        multipart.Add(new StringContent(model == "whisper-1" || provider == "groq" ? "text" : "json"), "response_format");
        using var request = new HttpRequestMessage(HttpMethod.Post, VoiceConfig.Join(baseUrl, "audio/transcriptions"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Content = multipart;
        using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw VoiceConfig.HttpFailure($"{provider} STT", response, bytes);
        var body = Encoding.UTF8.GetString(bytes).Trim();
        var text = VoiceConfig.ExtractTranscript(body);
        return (text, string.Empty, model);
    }

    private static async Task<(string Text, string Language, string Model)> TranscribeMistralAsync(
        AgentConfigSnapshot config,
        string path,
        CancellationToken ct)
    {
        var key = VoiceConfig.Secret(config, "MISTRAL_API_KEY");
        if (key.Length == 0) throw new InvalidOperationException("MISTRAL_API_KEY is required for Mistral transcription.");
        var model = VoiceConfig.Text(config, "stt.mistral.model", "voxtral-mini-latest");
        var baseUrl = VoiceConfig.Text(config, "stt.mistral.base_url", "https://api.mistral.ai/v1");
        var body = await VoiceConfig.PostMultipartAsync(
            VoiceConfig.Join(baseUrl, "audio/transcriptions"), key, path,
            new Dictionary<string, string> { ["model"] = model }, null, ct).ConfigureAwait(false);
        return (VoiceConfig.ExtractTranscript(body), string.Empty, model);
    }

    private async Task<(string Text, string Language, string Model)> TranscribeXaiAsync(
        AgentConfigSnapshot config,
        string path,
        string? requestedLanguage,
        CancellationToken ct)
    {
        var resolved = await _resolverFactory(config).ResolveAsync(
            new ProviderResolutionRequest { Provider = "xai" }, ct).ConfigureAwait(false);
        if (resolved.Credential is null)
            throw new InvalidOperationException("Connect xAI OAuth or configure XAI_API_KEY first.");
        var baseUrl = VoiceConfig.Text(config, "stt.xai.base_url",
            VoiceConfig.Environment(config, "XAI_STT_BASE_URL", resolved.BaseUrl));
        var language = requestedLanguage ?? VoiceConfig.Text(config, "stt.xai.language", string.Empty);
        var values = new Dictionary<string, string> { ["format"] = "true" };
        if (language.Length > 0) values["language"] = language;
        if (VoiceConfig.Boolean(config, "stt.xai.diarize", false)) values["diarize"] = "true";
        var body = await resolved.Credential.UseAsync(
            async (material, leaseToken) => await VoiceConfig.PostMultipartAsync(
                VoiceConfig.Join(baseUrl, "stt"),
                new string(material.Span),
                path,
                values,
                null,
                leaseToken).ConfigureAwait(false),
            ct).ConfigureAwait(false);
        using var document = JsonDocument.Parse(body);
        return (VoiceConfig.JsonText(document.RootElement, "text"), VoiceConfig.JsonText(document.RootElement, "language"), "grok-stt");
    }

    private static async Task<(string Text, string Language, string Model)> TranscribeElevenLabsAsync(
        AgentConfigSnapshot config,
        string path,
        CancellationToken ct)
    {
        var key = VoiceConfig.Secret(config, "ELEVENLABS_API_KEY");
        if (key.Length == 0) throw new InvalidOperationException("ELEVENLABS_API_KEY is required for ElevenLabs transcription.");
        var model = VoiceConfig.Text(config, "stt.elevenlabs.model_id", "scribe_v2");
        var baseUrl = VoiceConfig.Text(config, "stt.elevenlabs.base_url", "https://api.elevenlabs.io/v1");
        var values = new Dictionary<string, string>
        {
            ["model_id"] = model,
            ["tag_audio_events"] = VoiceConfig.Boolean(config, "stt.elevenlabs.tag_audio_events", false) ? "true" : "false",
            ["diarize"] = VoiceConfig.Boolean(config, "stt.elevenlabs.diarize", false) ? "true" : "false",
        };
        var language = VoiceConfig.Text(config, "stt.elevenlabs.language_code", string.Empty);
        if (language.Length > 0) values["language_code"] = language;
        var body = await VoiceConfig.PostMultipartAsync(
            VoiceConfig.Join(baseUrl, "speech-to-text"), null, path, values,
            new Dictionary<string, string> { ["xi-api-key"] = key }, ct).ConfigureAwait(false);
        return (VoiceConfig.ExtractTranscript(body), language, model);
    }
}

internal static class VoiceConfig
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(3) };

    public static string Text(AgentConfigSnapshot config, string key, string fallback)
    {
        var value = Convert.ToString(config.Resolve(key), CultureInfo.InvariantCulture)?.Trim();
        return string.IsNullOrWhiteSpace(value) ? fallback : value;
    }

    public static bool Boolean(AgentConfigSnapshot config, string key, bool fallback)
    {
        var value = config.Resolve(key);
        return value switch
        {
            bool flag => flag,
            string text when bool.TryParse(text, out var flag) => flag,
            int number => number != 0,
            long number => number != 0,
            _ => fallback,
        };
    }

    public static double Number(AgentConfigSnapshot config, string key, double fallback)
        => double.TryParse(Convert.ToString(config.Resolve(key), CultureInfo.InvariantCulture),
            NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : fallback;

    public static string Environment(AgentConfigSnapshot config, string key, string fallback)
        => config.Environment.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : fallback;

    public static string Secret(AgentConfigSnapshot config, params string[] names)
    {
        foreach (var name in names)
        {
            if (config.Environment.TryGetValue(name, out var value)
                && ProviderCredential.IsUsableSecret(value)) return value.Trim();
        }
        return string.Empty;
    }

    public static string Join(string baseUrl, string suffix)
        => baseUrl.TrimEnd('/') + "/" + suffix.TrimStart('/');

    public static StringContent JsonContent(JsonNode payload)
        => new(payload.ToJsonString(), Encoding.UTF8, "application/json");

    public static HttpRequestMessage BearerJson(HttpMethod method, string endpoint, string bearer, JsonNode payload)
    {
        var message = new HttpRequestMessage(method, endpoint) { Content = JsonContent(payload) };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return message;
    }

    public static Exception HttpFailure(string provider, HttpResponseMessage response, byte[] bytes)
    {
        var body = Encoding.UTF8.GetString(bytes);
        if (body.Length > 500) body = body[..500];
        body = LLATIA.Trust.SecretRedactor.Redact(body) ?? string.Empty;
        return new InvalidOperationException($"{provider} failed (HTTP {(int)response.StatusCode}): {body}");
    }

    public static string JsonText(JsonElement element, string name)
        => element.TryGetProperty(name, out var value)
            ? value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : value.ToString()
            : string.Empty;

    public static string ExtractTranscript(string body)
    {
        var trimmed = body.Trim();
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('[')) return trimmed;
        using var document = JsonDocument.Parse(trimmed);
        var root = document.RootElement;
        foreach (var key in new[] { "text", "transcript", "content" })
        {
            var text = JsonText(root, key);
            if (text.Length > 0) return text;
        }
        return string.Empty;
    }

    public static string SafeError(Exception exception)
    {
        var message = LLATIA.Trust.SecretRedactor.Redact(exception.Message) ?? exception.GetType().Name;
        return message.Length <= 500 ? message : message[..500] + "…";
    }

    public static string AudioContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".wav" => "audio/wav",
        ".mp3" => "audio/mpeg",
        ".m4a" => "audio/mp4",
        ".ogg" or ".opus" => "audio/ogg",
        ".flac" => "audio/flac",
        _ => "application/octet-stream",
    };

    public static async Task<string> PostMultipartAsync(
        string endpoint,
        string? bearer,
        string filePath,
        IReadOnlyDictionary<string, string> values,
        IReadOnlyDictionary<string, string>? headers,
        CancellationToken ct)
    {
        using var multipart = new MultipartFormDataContent();
        await using var stream = File.OpenRead(filePath);
        var file = new StreamContent(stream);
        file.Headers.ContentType = new MediaTypeHeaderValue(AudioContentType(filePath));
        multipart.Add(file, "file", Path.GetFileName(filePath));
        foreach (var pair in values) multipart.Add(new StringContent(pair.Value), pair.Key);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = multipart };
        if (!string.IsNullOrWhiteSpace(bearer)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (headers is not null)
            foreach (var pair in headers) request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
        using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw HttpFailure("Speech-to-text provider", response, bytes);
        return Encoding.UTF8.GetString(bytes);
    }

    public static byte[] WrapPcmAsWav(byte[] pcm, int sampleRate)
    {
        using var stream = new MemoryStream(44 + pcm.Length);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + pcm.Length);
        writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(sampleRate);
        writer.Write(sampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(pcm.Length);
        writer.Write(pcm);
        writer.Flush();
        return stream.ToArray();
    }

    public static async Task<string> RunPythonAsync(
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken ct)
    {
        Exception? last = null;
        foreach (var candidate in new[] { (File: "python", Prefix: Array.Empty<string>()), (File: "py", Prefix: new[] { "-3" }) })
        {
            try
            {
                using var process = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = candidate.File,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    },
                };
                Utf8Text.ConfigureRedirectedStandardStreams(process.StartInfo);
                process.StartInfo.Environment["PYTHONUTF8"] = "1";
                process.StartInfo.Environment["PYTHONIOENCODING"] = "utf-8";
                foreach (var value in candidate.Prefix) process.StartInfo.ArgumentList.Add(value);
                foreach (var value in arguments) process.StartInfo.ArgumentList.Add(value);
                if (!process.Start()) continue;
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(timeout);
                var stdout = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                var stderr = process.StandardError.ReadToEndAsync(timeoutCts.Token);
                try
                {
                    await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                    throw;
                }
                var output = await stdout.ConfigureAwait(false);
                var error = await stderr.ConfigureAwait(false);
                if (process.ExitCode != 0)
                    throw new InvalidOperationException(error.Trim().Length > 0 ? error.Trim() : $"Python exited with code {process.ExitCode}.");
                return output.Trim();
            }
            catch (System.ComponentModel.Win32Exception exception)
            {
                last = exception;
            }
        }
        throw new InvalidOperationException("Python 3 was not found. Install Python or select a cloud speech provider.", last);
    }
}
