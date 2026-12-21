using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace LLATIA.Services.Media
{
    public enum ComfyWorkflowEngine
    {
        Sdxl,
        QwenImage,
        ZImageBase,
        ZImageTurbo
    }

    public sealed record ComfyImagePreset(
        string Id,
        string DisplayName,
        ComfyWorkflowEngine Engine,
        string ModelFile,
        string? TextEncoderFile,
        string VaeFile,
        int DefaultWidth,
        int DefaultHeight,
        int DefaultSteps,
        double DefaultGuidance,
        double SamplingShift,
        string Sampler,
        string Scheduler,
        string DefaultPrompt,
        string DefaultNegativePrompt)
    {
        public bool SupportsLora => Engine == ComfyWorkflowEngine.Sdxl;
    }

    public static class ComfyImagePresetCatalog
    {
        public static IReadOnlyList<ComfyImagePreset> All { get; } =
        [
            new(
                "pony",
                "Pony Diffusion V6 XL",
                ComfyWorkflowEngine.Sdxl,
                "ponyDiffusionV6XL_v6StartWithThisOne.safetensors",
                null,
                "sdxl_vae.safetensors",
                832,
                1216,
                30,
                7.0,
                0,
                "dpmpp_2m_sde",
                "karras",
                "score_9, score_8_up, score_7_up, anime character design sheet, full body, front view, clean line art, detailed outfit",
                "score_4, score_5, score_6, low quality, worst quality, blurry, bad anatomy, bad hands, extra fingers, missing fingers, text, watermark"),
            new(
                "animagine",
                "Animagine XL 4.0 Opt",
                ComfyWorkflowEngine.Sdxl,
                "animagine-xl-4.0-opt.safetensors",
                null,
                "sdxl_vae.safetensors",
                832,
                1216,
                28,
                6.5,
                0,
                "dpmpp_2m_sde",
                "karras",
                "masterpiece, best quality, anime standing character illustration, 1girl, full body, clean background, soft studio lighting",
                "low quality, worst quality, bad anatomy, bad hands, extra fingers, missing fingers, blurry, text, watermark"),
            new(
                "illustrious",
                "Illustrious XL v2.0",
                ComfyWorkflowEngine.Sdxl,
                "Illustrious-XL-v2.0.safetensors",
                null,
                "sdxl_vae.safetensors",
                1024,
                1024,
                32,
                6.0,
                0,
                "dpmpp_2m_sde",
                "karras",
                "masterpiece, best quality, detailed anime illustration, original character, polished composition",
                "low quality, worst quality, bad anatomy, bad hands, blurry, messy composition, text, watermark"),
            new(
                "qwen-image-2512",
                "Qwen-Image-2512 BF16",
                ComfyWorkflowEngine.QwenImage,
                "qwen_image_2512_bf16.safetensors",
                "qwen_2.5_vl_7b.safetensors",
                "qwen_image_vae.safetensors",
                1328,
                1328,
                50,
                4.0,
                3.1,
                "euler",
                "simple",
                "A polished anime fantasy illustration with coherent composition, expressive lighting and detailed props",
                "low resolution, low quality, malformed limbs, malformed fingers, oversaturated, waxy face, chaotic composition, AI artifacts"),
            new(
                "z-image-base",
                "Z-Image Base BF16",
                ComfyWorkflowEngine.ZImageBase,
                "z_image_bf16.safetensors",
                "qwen_3_4b.safetensors",
                "z_image_ae.safetensors",
                1024,
                1024,
                25,
                4.0,
                3.0,
                "res_multistep",
                "simple",
                "A richly stylized fantasy scene, layered detail, painterly but clean composition",
                "low quality, blurry, distorted geometry, unreadable text, artifacts"),
            new(
                "z-image-turbo",
                "Z-Image Turbo BF16",
                ComfyWorkflowEngine.ZImageTurbo,
                "z_image_turbo_bf16.safetensors",
                "qwen_3_4b.safetensors",
                "z_image_ae.safetensors",
                1024,
                1024,
                8,
                1.0,
                3.0,
                "res_multistep",
                "simple",
                "A polished stylized anime scene concept, vivid props, expressive lighting, clean composition",
                string.Empty)
        ];
    }

    public sealed record ComfyImageGenerationRequest
    {
        public required Uri BaseUri { get; init; }
        public required ComfyImagePreset Preset { get; init; }
        public required string Prompt { get; init; }
        public string NegativePrompt { get; init; } = string.Empty;
        public int Width { get; init; }
        public int Height { get; init; }
        public int Steps { get; init; }
        public double Guidance { get; init; }
        public long Seed { get; init; }
        public string? LoraName { get; init; }
        public double LoraStrength { get; init; } = 1.0;
    }

    public sealed record ComfyGenerationProgress(
        string Stage,
        double Percent,
        string Message,
        string? PromptId = null,
        int? Value = null,
        int? Maximum = null);

    public sealed record ComfyImageGenerationResult(
        string PromptId,
        string FilePath,
        string ServerFileName,
        string ServerSubfolder,
        string ServerFileType,
        long Seed,
        string PresetId);

    public static class ComfyWorkflowBuilder
    {
        public static JsonObject Build(ComfyImageGenerationRequest request)
        {
            Validate(request);
            return request.Preset.Engine switch
            {
                ComfyWorkflowEngine.Sdxl => BuildSdxl(request),
                ComfyWorkflowEngine.QwenImage => BuildQwen(request),
                ComfyWorkflowEngine.ZImageBase => BuildZImage(request, turbo: false),
                ComfyWorkflowEngine.ZImageTurbo => BuildZImage(request, turbo: true),
                _ => throw new NotSupportedException(
                    $"Unsupported ComfyUI workflow engine '{request.Preset.Engine}'.")
            };
        }

        public static void Validate(ComfyImageGenerationRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(request.BaseUri);
            ArgumentNullException.ThrowIfNull(request.Preset);

            if (!request.BaseUri.IsAbsoluteUri
                || !string.Equals(request.BaseUri.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal)
                || !string.Equals(request.BaseUri.Host, "127.0.0.1", StringComparison.Ordinal)
                || !string.IsNullOrEmpty(request.BaseUri.UserInfo)
                || request.BaseUri.Port is < 1 or > 65535)
            {
                throw new ArgumentException(
                    "ComfyUI generation requires an exact http://127.0.0.1:<port> endpoint.",
                    nameof(request));
            }

            if (string.IsNullOrWhiteSpace(request.Prompt) || request.Prompt.Length > 50_000)
                throw new ArgumentException("The image prompt must contain 1–50,000 characters.", nameof(request));
            if (request.NegativePrompt.Length > 50_000)
                throw new ArgumentException("The negative prompt exceeds 50,000 characters.", nameof(request));
            ValidateDimension(request.Width, nameof(request.Width));
            ValidateDimension(request.Height, nameof(request.Height));
            if (request.Steps is < 1 or > 150)
                throw new ArgumentOutOfRangeException(nameof(request), "Steps must be between 1 and 150.");
            if (!double.IsFinite(request.Guidance) || request.Guidance is < 0 or > 30)
                throw new ArgumentOutOfRangeException(nameof(request), "Guidance must be between 0 and 30.");
            if (request.Seed < 0)
                throw new ArgumentOutOfRangeException(nameof(request), "Seed must be non-negative.");
            if (!double.IsFinite(request.LoraStrength) || request.LoraStrength is < -2 or > 2)
                throw new ArgumentOutOfRangeException(nameof(request), "LoRA strength must be between -2 and 2.");

            if (!string.IsNullOrWhiteSpace(request.LoraName))
            {
                if (!request.Preset.SupportsLora)
                    throw new ArgumentException("LoRA is supported only by the SDXL presets.", nameof(request));
                var normalized = request.LoraName.Trim().Replace('\\', '/');
                if (normalized.StartsWith("/", StringComparison.Ordinal)
                    || normalized.Contains("../", StringComparison.Ordinal)
                    || normalized.Equals("..", StringComparison.Ordinal))
                {
                    throw new ArgumentException("LoRA name must be relative to ComfyUI/models/loras.", nameof(request));
                }
            }
        }

        private static JsonObject BuildSdxl(ComfyImageGenerationRequest request)
        {
            var graph = new JsonObject
            {
                ["1"] = Node("CheckpointLoaderSimple", new JsonObject
                {
                    ["ckpt_name"] = request.Preset.ModelFile
                }),
                ["4"] = Node("EmptyLatentImage", new JsonObject
                {
                    ["width"] = request.Width,
                    ["height"] = request.Height,
                    ["batch_size"] = 1
                }),
                ["6"] = Node("VAELoader", new JsonObject
                {
                    ["vae_name"] = request.Preset.VaeFile
                }),
                ["7"] = Node("VAEDecode", new JsonObject
                {
                    ["samples"] = Link("5", 0),
                    ["vae"] = Link("6", 0)
                }),
                ["8"] = SaveNode("7", request.Preset.Id)
            };

            var modelNode = "1";
            var modelOutput = 0;
            var clipNode = "1";
            var clipOutput = 1;
            if (!string.IsNullOrWhiteSpace(request.LoraName))
            {
                graph["9"] = Node("LoraLoader", new JsonObject
                {
                    ["model"] = Link(modelNode, modelOutput),
                    ["clip"] = Link(clipNode, clipOutput),
                    ["lora_name"] = request.LoraName.Trim().Replace('\\', '/'),
                    ["strength_model"] = request.LoraStrength,
                    ["strength_clip"] = request.LoraStrength
                });
                modelNode = "9";
                clipNode = "9";
            }

            graph["2"] = TextEncode(request.Prompt, clipNode, clipOutput);
            graph["3"] = TextEncode(request.NegativePrompt, clipNode, clipOutput);
            graph["5"] = Sampler(
                request,
                modelNode,
                modelOutput,
                positiveNode: "2",
                negativeNode: "3",
                latentNode: "4");
            return graph;
        }

        private static JsonObject BuildQwen(ComfyImageGenerationRequest request)
        {
            return new JsonObject
            {
                ["1"] = Node("UNETLoader", new JsonObject
                {
                    ["unet_name"] = request.Preset.ModelFile,
                    ["weight_dtype"] = "default"
                }),
                ["2"] = Node("ModelSamplingAuraFlow", new JsonObject
                {
                    ["model"] = Link("1", 0),
                    ["shift"] = request.Preset.SamplingShift
                }),
                ["3"] = Node("CLIPLoader", new JsonObject
                {
                    ["clip_name"] = request.Preset.TextEncoderFile,
                    ["type"] = "qwen_image",
                    ["device"] = "default"
                }),
                ["4"] = TextEncode(request.Prompt, "3", 0),
                ["5"] = TextEncode(request.NegativePrompt, "3", 0),
                ["6"] = Node("EmptySD3LatentImage", new JsonObject
                {
                    ["width"] = request.Width,
                    ["height"] = request.Height,
                    ["batch_size"] = 1
                }),
                ["7"] = Sampler(request, "2", 0, "4", "5", "6"),
                ["8"] = Node("VAELoader", new JsonObject
                {
                    ["vae_name"] = request.Preset.VaeFile
                }),
                ["9"] = Node("VAEDecode", new JsonObject
                {
                    ["samples"] = Link("7", 0),
                    ["vae"] = Link("8", 0)
                }),
                ["10"] = SaveNode("9", request.Preset.Id)
            };
        }

        private static JsonObject BuildZImage(ComfyImageGenerationRequest request, bool turbo)
        {
            var graph = new JsonObject
            {
                ["1"] = Node("UNETLoader", new JsonObject
                {
                    ["unet_name"] = request.Preset.ModelFile,
                    ["weight_dtype"] = "default"
                }),
                ["2"] = Node("ModelSamplingAuraFlow", new JsonObject
                {
                    ["model"] = Link("1", 0),
                    ["shift"] = request.Preset.SamplingShift
                }),
                ["3"] = Node("CLIPLoader", new JsonObject
                {
                    ["clip_name"] = request.Preset.TextEncoderFile,
                    ["type"] = "lumina2",
                    ["device"] = "default"
                }),
                ["4"] = TextEncode(request.Prompt, "3", 0),
                ["6"] = Node("EmptySD3LatentImage", new JsonObject
                {
                    ["width"] = request.Width,
                    ["height"] = request.Height,
                    ["batch_size"] = 1
                }),
                ["7"] = Sampler(request, "2", 0, "4", "5", "6"),
                ["8"] = Node("VAELoader", new JsonObject
                {
                    ["vae_name"] = request.Preset.VaeFile
                }),
                ["9"] = Node("VAEDecode", new JsonObject
                {
                    ["samples"] = Link("7", 0),
                    ["vae"] = Link("8", 0)
                }),
                ["10"] = SaveNode("9", request.Preset.Id)
            };

            graph["5"] = turbo
                ? Node("ConditioningZeroOut", new JsonObject { ["conditioning"] = Link("4", 0) })
                : TextEncode(request.NegativePrompt, "3", 0);
            return graph;
        }

        private static JsonObject Sampler(
            ComfyImageGenerationRequest request,
            string modelNode,
            int modelOutput,
            string positiveNode,
            string negativeNode,
            string latentNode)
        {
            return Node("KSampler", new JsonObject
            {
                ["model"] = Link(modelNode, modelOutput),
                ["seed"] = request.Seed,
                ["steps"] = request.Steps,
                ["cfg"] = request.Guidance,
                ["sampler_name"] = request.Preset.Sampler,
                ["scheduler"] = request.Preset.Scheduler,
                ["positive"] = Link(positiveNode, 0),
                ["negative"] = Link(negativeNode, 0),
                ["latent_image"] = Link(latentNode, 0),
                ["denoise"] = 1.0
            });
        }

        private static JsonObject TextEncode(string text, string clipNode, int clipOutput)
            => Node("CLIPTextEncode", new JsonObject
            {
                ["text"] = text,
                ["clip"] = Link(clipNode, clipOutput)
            });

        private static JsonObject SaveNode(string imageNode, string presetId)
            => Node("SaveImage", new JsonObject
            {
                ["filename_prefix"] = $"LLATIA/{presetId}",
                ["images"] = Link(imageNode, 0)
            });

        private static JsonObject Node(string classType, JsonObject inputs)
            => new()
            {
                ["class_type"] = classType,
                ["inputs"] = inputs
            };

        private static JsonArray Link(string nodeId, int outputIndex)
            => [nodeId, outputIndex];

        private static void ValidateDimension(int value, string name)
        {
            if (value is < 64 or > 4096 || value % 8 != 0)
                throw new ArgumentOutOfRangeException(name, "Image dimensions must be 64–4096 and divisible by 8.");
        }
    }
}
