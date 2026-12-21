
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Approvals;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Events;
using LLATIA.Agent.Tools;
using LLATIA.Services.Media;

namespace LLATIA.Services.Agent;

public sealed class LocalMediaToolService
{
    public const string ImageToolName = "image_gen";
    public const string VideoToolName = "video_gen";
    public const string TtsToolName = "tts";

    private const string ComfyGpuServiceId = "comfy-gpu";
    private const string ComfyCpuServiceId = "comfy-cpu";
    private const string GptSovitsApiServiceId = "gpt-sovits-api";
    private const string CosyVoiceApiServiceId = "cosyvoice-api";
    private static readonly TimeSpan StartReceiptLifetime = TimeSpan.FromMinutes(1);

    private readonly IMediaServiceHost _services;
    private readonly IAgentEventBus _events;
    private readonly IComfyUiClient? _comfy;
    private readonly IVoiceSynthesisClient? _voice;
    private readonly IOpenAiImageGenerationClient? _cloudImage;
    private readonly ISeedanceVideoGenerationClient? _video;
    private readonly IApprovalPipeline? _approvals;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<StartReceipt, DateTimeOffset> _approvedStarts = new();

    public LocalMediaToolService(
        IMediaServiceHost services,
        IAgentEventBus events,
        IComfyUiClient? comfy = null,
        IVoiceSynthesisClient? voice = null,
        IApprovalPipeline? approvals = null,
        TimeProvider? timeProvider = null,
        IOpenAiImageGenerationClient? cloudImage = null,
        ISeedanceVideoGenerationClient? video = null)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _comfy = comfy;
        _voice = voice;
        _cloudImage = cloudImage;
        _video = video;
        _approvals = approvals;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public void Register(ToolRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        if (_comfy is not null || _cloudImage is not null)
        {
            registry.Register(new ToolEntry(
                ImageToolName,
                ImageToolName,
                ImageSchema(_comfy?.Presets ?? [], _cloudImage is not null),
                GenerateImageAsync,
                Check: _ => _cloudImage is not null
                            || HasConfiguredService(ComfyGpuServiceId, ComfyCpuServiceId),
                Description: "Generate an image through local ComfyUI or configured OpenAI GPT Image.",
                Emoji: "🎨",
                MaxResultSizeCharacters: 8_192,
                Preflight: PreflightAsync));
        }

        if (_video is not null)
        {
            registry.Register(new ToolEntry(
                VideoToolName,
                VideoToolName,
                VideoSchema(),
                GenerateVideoAsync,
                Check: _ => true,
                Description: "Generate and save a Seedance 2.0 video artifact.",
                Emoji: "🎬",
                MaxResultSizeCharacters: 8_192,
                Preflight: PreflightAsync));
        }

        if (_voice is not null)
        {
            registry.Register(new ToolEntry(
                TtsToolName,
                TtsToolName,
                TtsSchema(),
                GenerateVoiceAsync,
                Check: _ => HasConfiguredService(GptSovitsApiServiceId, CosyVoiceApiServiceId),
                Description: "Create a local WAV with GPT-SoVITS or CosyVoice without playing it.",
                Emoji: "🔊",
                MaxResultSizeCharacters: 8_192,
                Preflight: PreflightAsync));
        }
    }

    private async ValueTask<ToolResult?> PreflightAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var target = ResolveTarget(call, context);
        if (target.Error is not null)
            return target.Error;
        if (target.ServiceId is null)
            return null;

        MediaServiceSnapshot snapshot;
        try
        {
            snapshot = await _services.RefreshStatusAsync(target.ServiceId!, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return Failure(
                "service_probe_failed",
                $"Could not check local media service: {exception.GetType().Name}.",
                target.ServiceId);
        }

        var receipt = Receipt(call, context, target.ServiceId!);
        _approvedStarts.TryRemove(receipt, out _);
        if (snapshot.State == MediaServiceState.Ready || !target.StartIfNeeded)
            return null;
        if (snapshot.State == MediaServiceState.Disabled)
        {
            return Failure("service_disabled", snapshot.Message, target.ServiceId);
        }
        if (_approvals is null)
        {
            return Failure(
                "approval_unavailable",
                "Starting a local media service requires approval, but no approval pipeline is available.",
                target.ServiceId);
        }

        var decision = await _approvals.RequestAsync(
            new ApprovalRequest(
                context.SessionId,
                $"media.start:{target.ServiceId}",
                $"start local media service '{snapshot.DisplayName}'",
                $"{snapshot.DisplayName} · 127.0.0.1:{snapshot.Port}",
                IsCron: context.IsCron,
                AllowPermanent: true,
                ToolName: call.Name,
                ToolCallId: call.Id),
            cancellationToken).ConfigureAwait(false);
        if (!decision.Approved)
        {
            return Failure(
                "approval_denied",
                decision.Message ?? "Starting the local media service was not approved.",
                target.ServiceId);
        }

        PruneStartReceipts();
        _approvedStarts[receipt] = _timeProvider.GetUtcNow();
        return null;
    }

    private async ValueTask<ToolResult> GenerateImageAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var provider = Text(call.Arguments, "provider", "local").Trim().ToLowerInvariant();
        return provider switch
        {
            "local" => await GenerateLocalImageAsync(call, context, cancellationToken).ConfigureAwait(false),
            "openai" or "gpt-image" or "gpt_image" =>
                await GenerateCloudImageAsync(call, context, cancellationToken).ConfigureAwait(false),
            _ => Failure("unsupported_provider", "provider must be 'local' or 'openai'."),
        };
    }

    private async ValueTask<ToolResult> GenerateLocalImageAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (_comfy is null)
            return Failure("tool_unavailable", "The local ComfyUI client is unavailable.");
        if (!TryParseLocalImage(call.Arguments, out var input, out var error))
            return error!;

        var ready = await EnsureReadyAsync(
            call, context, input!.ServiceId, input.StartIfNeeded, cancellationToken).ConfigureAwait(false);
        if (ready.Error is not null)
            return ready.Error;

        await PublishGeneratingAsync(
            call,
            context,
            "image",
            "local-comfyui",
            $"Generating with {input.Preset.DisplayName}.",
            cancellationToken).ConfigureAwait(false);
        var progress = new InlineProgress<ComfyGenerationProgress>(value =>
            PublishProgressNoThrow(call, context, value.Stage, value.Message, value.Percent));
        try
        {
            var seed = input.Seed < 0
                ? RandomNumberGenerator.GetInt32(0, int.MaxValue)
                : input.Seed;
            var result = await _comfy.GenerateImageAsync(
                new ComfyImageGenerationRequest
                {
                    BaseUri = Loopback(ready.Snapshot!.Port),
                    Preset = input.Preset,
                    Prompt = input.Prompt,
                    NegativePrompt = input.NegativePrompt,
                    Width = input.Width,
                    Height = input.Height,
                    Steps = input.Steps,
                    Guidance = input.Guidance,
                    Seed = seed,
                    LoraName = input.LoraName,
                    LoraStrength = input.LoraStrength,
                },
                progress,
                cancellationToken).ConfigureAwait(false);
            return ImageResult(call, result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return Failure(
                "image_generation_failed",
                $"Local image generation failed: {exception.GetType().Name}: {SafeMessage(exception.Message)}",
                input.ServiceId);
        }
    }

    private async ValueTask<ToolResult> GenerateCloudImageAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (_cloudImage is null)
            return Failure("tool_unavailable", "The OpenAI image client is unavailable.");
        if (!TryParseCloudImage(call.Arguments, out var input, out var error))
            return error!;

        await PublishGeneratingAsync(
            call,
            context,
            "image",
            ExternalMediaProviderIds.OpenAiImage,
            "Generating an image with OpenAI GPT Image.",
            cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await _cloudImage.GenerateImageAsync(
                new OpenAiImageGenerationRequest
                {
                    Prompt = input!.Prompt,
                    Model = input.Model,
                    Size = input.Size,
                    Quality = input.Quality,
                    Background = input.Background,
                    OutputFormat = input.OutputFormat,
                },
                cancellationToken).ConfigureAwait(false);
            return CloudImageResult(call, result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ExternalMediaProviderException exception)
        {
            return Failure(exception.Code, exception.Message);
        }
        catch (Exception exception)
        {
            return Failure(
                "image_generation_failed",
                $"OpenAI image generation failed: {exception.GetType().Name}: {SafeMessage(exception.Message)}");
        }
    }

    private async ValueTask<ToolResult> GenerateVideoAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (_video is null)
            return Failure("tool_unavailable", "The Seedance video client is unavailable.");
        if (!TryParseVideo(call.Arguments, out var input, out var error))
            return error!;

        await PublishGeneratingAsync(
            call,
            context,
            "video",
            ExternalMediaProviderIds.Seedance,
            "Submitting a Seedance 2.0 generation task.",
            cancellationToken).ConfigureAwait(false);
        var progress = new InlineProgress<SeedanceGenerationProgress>(value =>
            PublishProgressNoThrow(call, context, value.Status, value.Message, value.Percent));
        try
        {
            var result = await _video.GenerateVideoAsync(
                new SeedanceVideoGenerationRequest
                {
                    Prompt = input!.Prompt,
                    Model = input.Model,
                    Ratio = input.Ratio,
                    DurationSeconds = input.DurationSeconds,
                    Resolution = input.Resolution,
                    GenerateAudio = input.GenerateAudio,
                    Watermark = input.Watermark,
                    Seed = input.Seed,
                },
                progress,
                cancellationToken).ConfigureAwait(false);
            return VideoResult(call, result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ExternalMediaProviderException exception)
        {
            return Failure(exception.Code, exception.Message);
        }
        catch (Exception exception)
        {
            return Failure(
                "video_generation_failed",
                $"Seedance video generation failed: {exception.GetType().Name}: {SafeMessage(exception.Message)}");
        }
    }

    private async ValueTask<ToolResult> GenerateVoiceAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (_voice is null)
            return Failure("tool_unavailable", "The local voice-synthesis client is unavailable.");
        if (!TryParseVoice(call.Arguments, context, out var input, out var error))
            return error!;

        var ready = await EnsureReadyAsync(
            call, context, input!.ServiceId, input.StartIfNeeded, cancellationToken).ConfigureAwait(false);
        if (ready.Error is not null)
            return ready.Error;

        var provider = input.Engine == LocalVoiceEngine.GptSovits
            ? "local-gpt-sovits"
            : "local-cosyvoice";
        await PublishGeneratingAsync(
            call,
            context,
            "audio",
            provider,
            "Synthesizing a local WAV artifact.",
            cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await _voice.SynthesizeAsync(
                new VoiceSynthesisRequest
                {
                    Engine = input.Engine,
                    BaseUri = Loopback(ready.Snapshot!.Port),
                    Text = input.Text,
                    ReferenceAudioPath = input.ReferenceAudioPath,
                    ReferenceText = input.ReferenceText,
                    TextLanguage = input.Engine == LocalVoiceEngine.GptSovits
                        ? input.TextLanguage
                        : "zh",
                    ReferenceLanguage = input.Engine == LocalVoiceEngine.GptSovits
                        ? input.ReferenceLanguage
                        : "zh",
                    Speed = input.Engine == LocalVoiceEngine.GptSovits ? input.Speed : 1.0,
                    Seed = input.Engine == LocalVoiceEngine.GptSovits ? input.Seed : -1,
                },
                cancellationToken).ConfigureAwait(false);
            return VoiceResult(call, result, provider);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return Failure(
                "voice_generation_failed",
                $"Local voice synthesis failed: {exception.GetType().Name}: {SafeMessage(exception.Message)}",
                input.ServiceId);
        }
    }

    private async Task<ReadyResult> EnsureReadyAsync(
        ToolCall call,
        ToolExecutionContext context,
        string serviceId,
        bool startIfNeeded,
        CancellationToken cancellationToken)
    {
        MediaServiceSnapshot snapshot;
        try
        {
            snapshot = await _services.RefreshStatusAsync(serviceId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return ReadyResult.Failed(Failure(
                "service_probe_failed",
                $"Could not check local media service: {exception.GetType().Name}.",
                serviceId));
        }

        var receipt = Receipt(call, context, serviceId);
        if (snapshot.State == MediaServiceState.Ready)
        {
            _approvedStarts.TryRemove(receipt, out _);
            return ReadyResult.Ready(snapshot);
        }
        if (!startIfNeeded)
        {
            return ReadyResult.Failed(Failure(
                "service_not_running",
                $"{snapshot.DisplayName} is not running. Start it in Media Center or call again with start_if_needed=true.",
                serviceId));
        }
        if (!_approvedStarts.TryRemove(receipt, out var approvedAt)
            || _timeProvider.GetUtcNow() - approvedAt > StartReceiptLifetime)
        {
            return ReadyResult.Failed(Failure(
                "approval_required",
                "The service became unavailable without a current approval receipt; it was not started.",
                serviceId));
        }

        try
        {
            snapshot = await _services.StartAsync(serviceId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return ReadyResult.Failed(Failure(
                "service_start_failed",
                $"Could not start local media service: {exception.GetType().Name}.",
                serviceId));
        }
        return snapshot.State == MediaServiceState.Ready
            ? ReadyResult.Ready(snapshot)
            : ReadyResult.Failed(Failure("service_start_failed", snapshot.Message, serviceId));
    }

    private TargetResolution ResolveTarget(ToolCall call, ToolExecutionContext context)
    {
        if (string.Equals(call.Name, ImageToolName, StringComparison.Ordinal))
        {
            var provider = Text(call.Arguments, "provider", "local").Trim().ToLowerInvariant();
            if (provider is "openai" or "gpt-image" or "gpt_image")
            {
                return TryParseCloudImage(call.Arguments, out _, out var cloudError)
                    ? new TargetResolution(null, false, null)
                    : new TargetResolution(null, false, cloudError);
            }

            return TryParseLocalImage(call.Arguments, out var image, out var error)
                ? new TargetResolution(image!.ServiceId, image.StartIfNeeded, null)
                : new TargetResolution(null, false, error);
        }
        if (string.Equals(call.Name, VideoToolName, StringComparison.Ordinal))
        {
            return TryParseVideo(call.Arguments, out _, out var error)
                ? new TargetResolution(null, false, null)
                : new TargetResolution(null, false, error);
        }
        if (string.Equals(call.Name, TtsToolName, StringComparison.Ordinal))
        {
            return TryParseVoice(call.Arguments, context, out var voice, out var error)
                ? new TargetResolution(voice!.ServiceId, voice.StartIfNeeded, null)
                : new TargetResolution(null, false, error);
        }
        return new TargetResolution(
            null,
            false,
            Failure("unknown_tool", $"Unsupported local media tool '{call.Name}'."));
    }

    private bool TryParseLocalImage(
        JsonObject arguments,
        out ImageInput? input,
        out ToolResult? error)
    {
        input = null;
        error = null;
        if (_comfy is null)
        {
            error = Failure("tool_unavailable", "The local ComfyUI client is unavailable.");
            return false;
        }
        if (!IsLocalProvider(arguments))
        {
            error = Failure("unsupported_provider", "provider must be 'local' or 'openai'.");
            return false;
        }

        var backend = Text(arguments, "backend", "gpu").ToLowerInvariant();
        var serviceId = backend switch
        {
            "gpu" => ComfyGpuServiceId,
            "cpu" or "cpu-ram" => ComfyCpuServiceId,
            _ => null,
        };
        if (serviceId is null)
        {
            error = Failure("invalid_arguments", "backend must be 'gpu' or 'cpu'.");
            return false;
        }

        var prompt = Text(arguments, "prompt").Trim();
        if (prompt.Length is < 1 or > 50_000)
        {
            error = Failure("invalid_arguments", "prompt must contain 1–50,000 characters.");
            return false;
        }
        var negative = Text(arguments, "negative_prompt");
        if (negative.Length > 50_000)
        {
            error = Failure("invalid_arguments", "negative_prompt exceeds 50,000 characters.");
            return false;
        }

        var presetId = Text(arguments, "preset", "animagine");
        var preset = _comfy.Presets.FirstOrDefault(item =>
            string.Equals(item.Id, presetId, StringComparison.OrdinalIgnoreCase));
        if (preset is null)
        {
            error = Failure(
                "invalid_arguments",
                $"Unknown preset. Choose one of: {string.Join(", ", _comfy.Presets.Select(item => item.Id))}.");
            return false;
        }

        var width = Integer(arguments, "width", preset.DefaultWidth);
        var height = Integer(arguments, "height", preset.DefaultHeight);
        var steps = Integer(arguments, "steps", preset.DefaultSteps);
        var guidance = Number(arguments, "guidance", preset.DefaultGuidance);
        var seed = LongInteger(arguments, "seed", -1);
        var loraStrength = Number(arguments, "lora_strength", 1.0);
        if (!ValidDimension(width) || !ValidDimension(height)
            || steps is < 1 or > 150
            || !double.IsFinite(guidance) || guidance is < 0 or > 30
            || seed < -1
            || !double.IsFinite(loraStrength) || loraStrength is < -2 or > 2)
        {
            error = Failure("invalid_arguments", "Image dimensions or sampling parameters are out of range.");
            return false;
        }

        var loraName = NullIfWhiteSpace(Text(arguments, "lora_name"));
        if (loraName is not null && !preset.SupportsLora)
        {
            error = Failure("invalid_arguments", "LoRA is supported only by SDXL presets.");
            return false;
        }
        input = new ImageInput(
            serviceId,
            Boolean(arguments, "start_if_needed", true),
            preset,
            prompt,
            negative,
            width,
            height,
            steps,
            guidance,
            seed,
            loraName,
            loraStrength);
        return true;
    }

    private bool TryParseCloudImage(
        JsonObject arguments,
        out CloudImageInput? input,
        out ToolResult? error)
    {
        input = null;
        error = null;
        if (_cloudImage is null)
        {
            error = Failure("tool_unavailable", "The OpenAI image client is unavailable.");
            return false;
        }

        var provider = Text(arguments, "provider", "openai").Trim().ToLowerInvariant();
        if (provider is not ("openai" or "gpt-image" or "gpt_image"))
        {
            error = Failure("unsupported_provider", "provider must be 'openai' for GPT Image.");
            return false;
        }

        var prompt = Text(arguments, "prompt").Trim();
        var model = NullIfWhiteSpace(Text(arguments, "model"));
        var size = Text(arguments, "size", "1024x1024").Trim().ToLowerInvariant();
        var quality = Text(arguments, "quality", "auto").Trim().ToLowerInvariant();
        var background = Text(arguments, "background", "auto").Trim().ToLowerInvariant();
        var outputFormat = Text(arguments, "output_format", "png").Trim().ToLowerInvariant();
        if (prompt.Length is < 1 or > 32_000)
        {
            error = Failure("invalid_arguments", "OpenAI image prompt must contain 1–32,000 characters.");
            return false;
        }
        if (model is { Length: > 256 }
            || model?.Any(character => char.IsControl(character) || char.IsWhiteSpace(character)) == true)
        {
            error = Failure("invalid_arguments", "OpenAI image model ID is invalid.");
            return false;
        }
        if (!ValidOpenAiSize(size)
            || quality is not ("auto" or "low" or "medium" or "high")
            || background is not ("auto" or "opaque" or "transparent")
            || outputFormat is not ("png" or "jpeg" or "webp")
            || (background == "transparent" && outputFormat == "jpeg"))
        {
            error = Failure("invalid_arguments", "OpenAI image size, quality, background, or output format is invalid.");
            return false;
        }

        input = new CloudImageInput(prompt, model, size, quality, background, outputFormat);
        return true;
    }

    private bool TryParseVideo(
        JsonObject arguments,
        out VideoInput? input,
        out ToolResult? error)
    {
        input = null;
        error = null;
        if (_video is null)
        {
            error = Failure("tool_unavailable", "The Seedance video client is unavailable.");
            return false;
        }

        var provider = Text(arguments, "provider", "seedance2").Trim().ToLowerInvariant();
        if (provider is not ("seedance2" or "seedance"))
        {
            error = Failure("unsupported_provider", "provider must be 'seedance2'.");
            return false;
        }

        var prompt = Text(arguments, "prompt").Trim();
        var model = NullIfWhiteSpace(Text(arguments, "model"));
        var ratio = Text(arguments, "ratio", "16:9").Trim().ToLowerInvariant();
        var duration = Integer(arguments, "duration", 5);
        var resolution = Text(arguments, "resolution", "720p").Trim().ToLowerInvariant();
        var seed = LongInteger(arguments, "seed", -1);
        if (prompt.Length is < 1 or > 50_000)
        {
            error = Failure("invalid_arguments", "Seedance prompt must contain 1–50,000 characters.");
            return false;
        }
        if (model is { Length: > 256 }
            || model?.Any(character => char.IsControl(character) || char.IsWhiteSpace(character)) == true)
        {
            error = Failure("invalid_arguments", "Seedance model ID is invalid.");
            return false;
        }
        if (ratio is not ("adaptive" or "16:9" or "4:3" or "1:1" or "3:4" or "9:16" or "21:9")
            || duration is < 4 or > 15
            || resolution is not ("480p" or "720p" or "1080p")
            || seed is < -1 or > uint.MaxValue)
        {
            error = Failure("invalid_arguments", "Seedance ratio, duration, resolution, or seed is invalid.");
            return false;
        }

        input = new VideoInput(
            prompt,
            model,
            ratio,
            duration,
            resolution,
            Boolean(arguments, "generate_audio", true),
            Boolean(arguments, "watermark", false),
            seed);
        return true;
    }

    private bool TryParseVoice(
        JsonObject arguments,
        ToolExecutionContext context,
        out VoiceInput? input,
        out ToolResult? error)
    {
        input = null;
        error = null;
        if (_voice is null)
        {
            error = Failure("tool_unavailable", "The local voice-synthesis client is unavailable.");
            return false;
        }
        if (!IsLocalProvider(arguments))
        {
            error = Failure("unsupported_provider", "P9b-4 tts supports provider='local' only.");
            return false;
        }

        var engineName = Text(arguments, "engine", "gpt-sovits").ToLowerInvariant();
        var (engine, serviceId) = engineName switch
        {
            "gpt-sovits" or "gpt_sovits" => (LocalVoiceEngine.GptSovits, GptSovitsApiServiceId),
            "cosyvoice" or "cosy-voice" => (LocalVoiceEngine.CosyVoice, CosyVoiceApiServiceId),
            _ => ((LocalVoiceEngine?)null, (string?)null),
        };
        if (engine is null || serviceId is null)
        {
            error = Failure("invalid_arguments", "engine must be 'gpt-sovits' or 'cosyvoice'.");
            return false;
        }

        var text = Text(arguments, "text").Trim();
        var referenceText = Text(arguments, "reference_text").Trim();
        var rawReference = Text(arguments, "reference_audio_path").Trim();
        if (text.Length is < 1 or > 50_000 || referenceText.Length is < 1 or > 50_000)
        {
            error = Failure("invalid_arguments", "text and reference_text must contain 1–50,000 characters.");
            return false;
        }
        if (rawReference.Length == 0)
        {
            error = Failure("invalid_arguments", "reference_audio_path is required.");
            return false;
        }

        string referencePath;
        try
        {
            referencePath = Path.GetFullPath(
                Path.IsPathFullyQualified(rawReference)
                    ? rawReference
                    : Path.Combine(context.WorkingDirectory, rawReference));
        }
        catch
        {
            error = Failure("invalid_arguments", "reference_audio_path is invalid.");
            return false;
        }
        if (!File.Exists(referencePath))
        {
            error = Failure("reference_missing", "The selected reference audio file does not exist.");
            return false;
        }

        var speed = Number(arguments, "speed", 1.0);
        var seed = LongInteger(arguments, "seed", -1);
        if (!double.IsFinite(speed) || speed is < 0.5 or > 2 || seed < -1)
        {
            error = Failure("invalid_arguments", "speed must be 0.5–2.0 and seed must be -1 or non-negative.");
            return false;
        }
        input = new VoiceInput(
            serviceId,
            Boolean(arguments, "start_if_needed", true),
            engine.Value,
            text,
            referencePath,
            referenceText,
            Text(arguments, "text_language", "zh"),
            Text(arguments, "reference_language", "zh"),
            speed,
            seed);
        return true;
    }

    private bool HasConfiguredService(params string[] serviceIds)
        => serviceIds.Any(serviceId =>
        {
            try
            {
                return _services.GetSnapshot(serviceId).State != MediaServiceState.Disabled;
            }
            catch
            {
                return false;
            }
        });

    private async Task PublishGeneratingAsync(
        ToolCall call,
        ToolExecutionContext context,
        string mediaKind,
        string provider,
        string message,
        CancellationToken cancellationToken)
    {
        var payload = CorrelatedPayload(call);
        payload["media_kind"] = mediaKind;
        payload["provider"] = provider;
        payload["status"] = "generating";
        payload["message"] = message;
        await _events.PublishAsync(
            new AgentEvent(AgentEventType.ToolGenerating, context.SessionId, ToElement(payload)),
            cancellationToken).ConfigureAwait(false);
    }

    private void PublishProgressNoThrow(
        ToolCall call,
        ToolExecutionContext context,
        string stage,
        string message,
        double percent)
    {
        try
        {
            var payload = CorrelatedPayload(call);
            payload["status"] = stage;
            payload["message"] = message;
            payload["percent"] = Math.Clamp(percent, 0, 100);
            _events.PublishAsync(
                new AgentEvent(AgentEventType.ToolProgress, context.SessionId, ToElement(payload)),
                CancellationToken.None).AsTask().GetAwaiter().GetResult();
        }
        catch
        {
        }
    }

    private static ToolResult ImageResult(ToolCall call, ComfyImageGenerationResult result)
    {
        var fileName = Path.GetFileName(result.FilePath);
        var mimeType = ImageMimeType(result.FilePath);
        var model = new JsonObject
        {
            ["ok"] = true,
            ["artifact_type"] = "GeneratedImage",
            ["provider"] = "local-comfyui",
            ["path"] = result.FilePath,
            ["file_name"] = fileName,
            ["mime_type"] = mimeType,
            ["prompt_id"] = result.PromptId,
            ["preset"] = result.PresetId,
            ["seed"] = result.Seed,
        };
        var media = new JsonObject
        {
            ["path"] = result.FilePath,
            ["file_name"] = fileName,
            ["mime_type"] = mimeType,
        };
        var eventPayload = CorrelatedPayload(call);
        eventPayload["artifact_type"] = "GeneratedImage";
        eventPayload["media_kind"] = "image";
        eventPayload["provider"] = "local-comfyui";
        eventPayload["artifact_path"] = result.FilePath;
        eventPayload["file_name"] = fileName;
        eventPayload["mime_type"] = mimeType;
        eventPayload["generated_image"] = media;
        eventPayload["summary"] = $"Generated image {fileName}.";
        return new ToolResult(model.ToJsonString(), EventPayload: eventPayload);
    }

    private static ToolResult CloudImageResult(
        ToolCall call,
        OpenAiImageGenerationResult result)
    {
        var fileName = Path.GetFileName(result.FilePath);
        var mimeType = ImageMimeType(result.FilePath);
        var model = new JsonObject
        {
            ["ok"] = true,
            ["artifact_type"] = "GeneratedImage",
            ["provider"] = ExternalMediaProviderIds.OpenAiImage,
            ["path"] = result.FilePath,
            ["file_name"] = fileName,
            ["mime_type"] = mimeType,
            ["model"] = result.Model,
            ["size"] = result.Size,
            ["quality"] = result.Quality,
            ["output_format"] = result.OutputFormat,
            ["byte_length"] = result.ByteLength,
        };
        var media = new JsonObject
        {
            ["path"] = result.FilePath,
            ["file_name"] = fileName,
            ["mime_type"] = mimeType,
        };
        var eventPayload = CorrelatedPayload(call);
        eventPayload["artifact_type"] = "GeneratedImage";
        eventPayload["media_kind"] = "image";
        eventPayload["provider"] = ExternalMediaProviderIds.OpenAiImage;
        eventPayload["artifact_path"] = result.FilePath;
        eventPayload["file_name"] = fileName;
        eventPayload["mime_type"] = mimeType;
        eventPayload["generated_image"] = media;
        eventPayload["summary"] = $"Generated image {fileName}.";
        return new ToolResult(model.ToJsonString(), EventPayload: eventPayload);
    }

    private static ToolResult VideoResult(
        ToolCall call,
        SeedanceVideoGenerationResult result)
    {
        var fileName = Path.GetFileName(result.FilePath);
        const string mimeType = "video/mp4";
        var model = new JsonObject
        {
            ["ok"] = true,
            ["artifact_type"] = "GeneratedVideo",
            ["provider"] = ExternalMediaProviderIds.Seedance,
            ["path"] = result.FilePath,
            ["file_name"] = fileName,
            ["mime_type"] = mimeType,
            ["task_id"] = result.TaskId,
            ["model"] = result.Model,
            ["ratio"] = result.Ratio,
            ["duration_seconds"] = result.DurationSeconds,
            ["resolution"] = result.Resolution,
            ["generate_audio"] = result.GenerateAudio,
            ["byte_length"] = result.ByteLength,
        };
        var media = new JsonObject
        {
            ["path"] = result.FilePath,
            ["file_name"] = fileName,
            ["mime_type"] = mimeType,
        };
        var eventPayload = CorrelatedPayload(call);
        eventPayload["artifact_type"] = "GeneratedVideo";
        eventPayload["media_kind"] = "video";
        eventPayload["provider"] = ExternalMediaProviderIds.Seedance;
        eventPayload["artifact_path"] = result.FilePath;
        eventPayload["file_name"] = fileName;
        eventPayload["mime_type"] = mimeType;
        eventPayload["generated_video"] = media;
        eventPayload["summary"] = $"Generated video {fileName}.";
        return new ToolResult(model.ToJsonString(), EventPayload: eventPayload);
    }

    private static ToolResult VoiceResult(
        ToolCall call,
        VoiceSynthesisResult result,
        string provider)
    {
        var fileName = Path.GetFileName(result.FilePath);
        var model = new JsonObject
        {
            ["ok"] = true,
            ["artifact_type"] = "GeneratedAudio",
            ["provider"] = provider,
            ["path"] = result.FilePath,
            ["file_name"] = fileName,
            ["mime_type"] = "audio/wav",
            ["sample_rate"] = result.SampleRate,
            ["byte_length"] = result.ByteLength,
        };
        var media = new JsonObject
        {
            ["path"] = result.FilePath,
            ["file_name"] = fileName,
            ["mime_type"] = "audio/wav",
        };
        var eventPayload = CorrelatedPayload(call);
        eventPayload["artifact_type"] = "GeneratedAudio";
        eventPayload["media_kind"] = "audio";
        eventPayload["provider"] = provider;
        eventPayload["artifact_path"] = result.FilePath;
        eventPayload["file_name"] = fileName;
        eventPayload["mime_type"] = "audio/wav";
        eventPayload["generated_audio"] = media;
        eventPayload["summary"] = $"Generated audio {fileName}.";
        return new ToolResult(model.ToJsonString(), EventPayload: eventPayload);
    }

    private static ToolResult Failure(string type, string message, string? serviceId = null)
    {
        var safe = SafeMessage(message);
        var payload = new JsonObject
        {
            ["ok"] = false,
            ["error_type"] = type,
            ["error"] = safe,
        };
        if (!string.IsNullOrWhiteSpace(serviceId))
            payload["service_id"] = serviceId;
        return new ToolResult(payload.ToJsonString(), IsError: true, EventPayload: payload);
    }

    private static JsonObject CorrelatedPayload(ToolCall call) => new()
    {
        ["tool_call_id"] = call.Id,
        ["tool_id"] = call.Id,
        ["name"] = call.Name,
    };

    private static JsonElement ToElement(JsonObject payload)
    {
        using var document = JsonDocument.Parse(payload.ToJsonString());
        return document.RootElement.Clone();
    }

    private static Uri Loopback(int port)
        => new($"http://127.0.0.1:{port}/", UriKind.Absolute);

    private StartReceipt Receipt(ToolCall call, ToolExecutionContext context, string serviceId)
        => new(
            context.SessionId,
            call.Id,
            call.Name,
            call.RawArguments,
            context.Iteration,
            serviceId);

    private void PruneStartReceipts()
    {
        var cutoff = _timeProvider.GetUtcNow() - StartReceiptLifetime;
        foreach (var pair in _approvedStarts.Where(pair => pair.Value < cutoff).ToArray())
            _approvedStarts.TryRemove(pair.Key, out _);
    }

    private static bool IsLocalProvider(JsonObject arguments)
        => string.Equals(Text(arguments, "provider", "local"), "local", StringComparison.OrdinalIgnoreCase);

    private static string Text(JsonObject arguments, string name, string fallback = "")
        => arguments[name] is JsonValue value && value.TryGetValue<string>(out var result)
            ? result ?? fallback
            : fallback;

    private static bool Boolean(JsonObject arguments, string name, bool fallback)
    {
        if (arguments[name] is not JsonValue value)
            return fallback;
        if (value.TryGetValue<bool>(out var boolean))
            return boolean;
        return value.TryGetValue<string>(out var text)
            && bool.TryParse(text, out boolean)
                ? boolean
                : fallback;
    }

    private static int Integer(JsonObject arguments, string name, int fallback)
    {
        var value = LongInteger(arguments, name, fallback);
        return value is >= int.MinValue and <= int.MaxValue ? (int)value : fallback;
    }

    private static long LongInteger(JsonObject arguments, string name, long fallback)
    {
        if (arguments[name] is not JsonValue value)
            return fallback;
        if (value.TryGetValue<long>(out var result))
            return result;
        if (value.TryGetValue<int>(out var integer))
            return integer;
        return value.TryGetValue<string>(out var text)
               && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out result)
            ? result
            : fallback;
    }

    private static double Number(JsonObject arguments, string name, double fallback)
    {
        if (arguments[name] is not JsonValue value)
            return fallback;
        if (value.TryGetValue<double>(out var result))
            return result;
        if (value.TryGetValue<decimal>(out var number))
            return (double)number;
        return value.TryGetValue<string>(out var text)
               && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out result)
            ? result
            : fallback;
    }

    private static string? NullIfWhiteSpace(string value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool ValidDimension(int value)
        => value is >= 64 and <= 4096 && value % 8 == 0;

    private static bool ValidOpenAiSize(string size)
    {
        if (string.Equals(size, "auto", StringComparison.Ordinal))
            return true;
        var separator = size.IndexOf('x', StringComparison.Ordinal);
        if (separator <= 0 || separator == size.Length - 1
            || !int.TryParse(size.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var width)
            || !int.TryParse(size.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var height))
        {
            return false;
        }

        var ratio = width / (double)height;
        return width >= 256
               && height >= 256
               && Math.Max(width, height) <= 3840
               && Math.Min(width, height) <= 2160
               && width % 16 == 0
               && height % 16 == 0
               && ratio is >= (1d / 3d) and <= 3d;
    }

    private static string SafeMessage(string message)
    {
        var safe = LLATIA.Trust.SecretRedactor.Redact(message ?? string.Empty)
            .Replace("<tool_response>", "[tool_response]", StringComparison.OrdinalIgnoreCase)
            .Replace("</tool_response>", "[/tool_response]", StringComparison.OrdinalIgnoreCase)
            .Replace("```", "'''", StringComparison.Ordinal);
        return safe.Length <= 500 ? safe : safe[..500];
    }

    private static string ImageMimeType(string path)
        => Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            _ => "image/png",
        };

    private static JsonObject ImageSchema(
        IReadOnlyList<ComfyImagePreset> presets,
        bool hasCloudProvider)
    {
        var hasLocalProvider = presets.Count > 0;
        var providers = hasLocalProvider && hasCloudProvider
            ? new[] { "local", "openai" }
            : hasLocalProvider
                ? new[] { "local" }
                : new[] { "openai" };
        return new JsonObject
        {
            ["description"] =
                "Generate one image with local ComfyUI or OpenAI GPT Image. The artifact is saved under " +
                "AgentHome/media/images. Local-only and OpenAI-only parameters are route-specific.",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["provider"] = EnumProperty(
                        providers,
                        hasLocalProvider ? "local" : "openai",
                        "Use local ComfyUI or the configured OpenAI GPT Image route."),
                    ["backend"] = EnumProperty(["gpu", "cpu"], "gpu", "ComfyUI GPU or CPU/RAM service."),
                    ["prompt"] = StringProperty("Positive image prompt.", 50_000),
                    ["negative_prompt"] = StringProperty("Negative image prompt.", 50_000, ""),
                    ["preset"] = EnumProperty(
                        presets.Select(item => item.Id).ToArray(),
                        "animagine",
                        "Installed deterministic workflow preset."),
                    ["width"] = IntegerProperty(64, 4096, "Output width, divisible by 8; omitted uses preset default."),
                    ["height"] = IntegerProperty(64, 4096, "Output height, divisible by 8; omitted uses preset default."),
                    ["steps"] = IntegerProperty(1, 150, "Sampling steps; omitted uses preset default."),
                    ["guidance"] = NumberProperty(0, 30, "Guidance; omitted uses preset default."),
                    ["seed"] = IntegerProperty(-1, long.MaxValue, "-1 chooses a random seed.", -1),
                    ["lora_name"] = StringProperty("Optional relative LoRA filename for SDXL presets.", 512),
                    ["lora_strength"] = NumberProperty(-2, 2, "Optional LoRA model/CLIP strength.", 1.0),
                    ["start_if_needed"] = BooleanProperty(
                        true,
                        "If stopped, request approval and start/attach the selected service."),
                    ["model"] = StringProperty("Optional GPT Image model override.", 256),
                    ["size"] = StringProperty(
                        "GPT Image size: auto or WIDTHxHEIGHT; dimensions must be divisible by 16.",
                        32,
                        "1024x1024"),
                    ["quality"] = EnumProperty(
                        ["auto", "low", "medium", "high"],
                        "auto",
                        "GPT Image quality."),
                    ["background"] = EnumProperty(
                        ["auto", "opaque", "transparent"],
                        "auto",
                        "GPT Image background mode; transparent requires PNG or WebP."),
                    ["output_format"] = EnumProperty(
                        ["png", "jpeg", "webp"],
                        "png",
                        "GPT Image output format."),
                },
                ["required"] = new JsonArray("prompt"),
                ["additionalProperties"] = false,
            },
        };
    }

    private static JsonObject VideoSchema()
        => new()
        {
            ["description"] =
                "Generate a Seedance 2.0 MP4 through the configured Ark content-generation task API. " +
                "The long-running task is polled and the validated artifact is saved under AgentHome/media/videos.",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["provider"] = EnumProperty(["seedance2"], "seedance2", "Configured Seedance 2.0 route."),
                    ["prompt"] = StringProperty("Text-only video prompt.", 50_000),
                    ["model"] = StringProperty("Optional Seedance model override.", 256),
                    ["ratio"] = EnumProperty(
                        ["adaptive", "16:9", "4:3", "1:1", "3:4", "9:16", "21:9"],
                        "16:9",
                        "Output aspect ratio."),
                    ["duration"] = IntegerProperty(4, 15, "Video duration in seconds.", 5),
                    ["resolution"] = EnumProperty(
                        ["480p", "720p", "1080p"],
                        "720p",
                        "Output resolution."),
                    ["generate_audio"] = BooleanProperty(true, "Ask Seedance to generate synchronized audio."),
                    ["watermark"] = BooleanProperty(false, "Include the provider watermark."),
                    ["seed"] = IntegerProperty(-1, uint.MaxValue, "-1 chooses a random seed.", -1),
                },
                ["required"] = new JsonArray("prompt"),
                ["additionalProperties"] = false,
            },
        };

    private static JsonObject TtsSchema()
        => new()
        {
            ["description"] =
                "Create a WAV with the LLATIA-managed local GPT-SoVITS or CosyVoice API. This tool never " +
                "plays audio or takes control of LLATIA Voice. Starting a stopped service requires approval.",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["provider"] = EnumProperty(["local"], "local", "Provider route; P9b-4 supports local only."),
                    ["engine"] = EnumProperty(
                        ["gpt-sovits", "cosyvoice"],
                        "gpt-sovits",
                        "Local synthesis engine."),
                    ["text"] = StringProperty("Text to synthesize.", 50_000),
                    ["reference_audio_path"] = StringProperty(
                        "Absolute path or workspace-relative path to a local reference recording.",
                        32_768),
                    ["reference_text"] = StringProperty("Exact transcript of the reference recording.", 50_000),
                    ["text_language"] = StringProperty("GPT-SoVITS text language code.", 16, "zh"),
                    ["reference_language"] = StringProperty("GPT-SoVITS reference language code.", 16, "zh"),
                    ["speed"] = NumberProperty(0.5, 2.0, "GPT-SoVITS speed factor; CosyVoice API ignores it.", 1.0),
                    ["seed"] = IntegerProperty(-1, long.MaxValue, "GPT-SoVITS seed; CosyVoice API ignores it.", -1),
                    ["start_if_needed"] = BooleanProperty(
                        true,
                        "If stopped, request approval and start/attach the selected API service."),
                },
                ["required"] = new JsonArray("text", "reference_audio_path", "reference_text"),
                ["additionalProperties"] = false,
            },
        };

    private static JsonObject EnumProperty(string[] values, string fallback, string description)
        => new()
        {
            ["type"] = "string",
            ["enum"] = new JsonArray(values.Select(value => (JsonNode?)value).ToArray()),
            ["default"] = fallback,
            ["description"] = description,
        };

    private static JsonObject StringProperty(
        string description,
        int maximumLength,
        string? fallback = null)
    {
        var result = new JsonObject
        {
            ["type"] = "string",
            ["maxLength"] = maximumLength,
            ["description"] = description,
        };
        if (fallback is not null)
            result["default"] = fallback;
        return result;
    }

    private static JsonObject IntegerProperty(
        long minimum,
        long maximum,
        string description,
        long? fallback = null)
    {
        var result = new JsonObject
        {
            ["type"] = "integer",
            ["minimum"] = minimum,
            ["maximum"] = maximum,
            ["description"] = description,
        };
        if (fallback is not null)
            result["default"] = fallback.Value;
        return result;
    }

    private static JsonObject NumberProperty(
        double minimum,
        double maximum,
        string description,
        double? fallback = null)
    {
        var result = new JsonObject
        {
            ["type"] = "number",
            ["minimum"] = minimum,
            ["maximum"] = maximum,
            ["description"] = description,
        };
        if (fallback is not null)
            result["default"] = fallback.Value;
        return result;
    }

    private static JsonObject BooleanProperty(bool fallback, string description)
        => new()
        {
            ["type"] = "boolean",
            ["default"] = fallback,
            ["description"] = description,
        };

    private sealed record ImageInput(
        string ServiceId,
        bool StartIfNeeded,
        ComfyImagePreset Preset,
        string Prompt,
        string NegativePrompt,
        int Width,
        int Height,
        int Steps,
        double Guidance,
        long Seed,
        string? LoraName,
        double LoraStrength);

    private sealed record CloudImageInput(
        string Prompt,
        string? Model,
        string Size,
        string Quality,
        string Background,
        string OutputFormat);

    private sealed record VideoInput(
        string Prompt,
        string? Model,
        string Ratio,
        int DurationSeconds,
        string Resolution,
        bool GenerateAudio,
        bool Watermark,
        long Seed);

    private sealed record VoiceInput(
        string ServiceId,
        bool StartIfNeeded,
        LocalVoiceEngine Engine,
        string Text,
        string ReferenceAudioPath,
        string ReferenceText,
        string TextLanguage,
        string ReferenceLanguage,
        double Speed,
        long Seed);

    private sealed record TargetResolution(string? ServiceId, bool StartIfNeeded, ToolResult? Error);

    private sealed record ReadyResult(MediaServiceSnapshot? Snapshot, ToolResult? Error)
    {
        public static ReadyResult Ready(MediaServiceSnapshot snapshot) => new(snapshot, null);
        public static ReadyResult Failed(ToolResult error) => new(null, error);
    }

    private sealed record StartReceipt(
        string SessionId,
        string CallId,
        string ToolName,
        string RawArguments,
        int Iteration,
        string ServiceId);

    private sealed class InlineProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }
}
