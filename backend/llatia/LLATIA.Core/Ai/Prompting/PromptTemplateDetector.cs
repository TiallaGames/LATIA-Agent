using System;
using System.Collections.Generic;
using System.Linq;

namespace LLATIA.Core.Ai.Prompting
{
    public sealed class PromptTemplateDetector : IPromptTemplateDetector
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, string> _metadataCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly Func<string>? _overrideProvider;
        private PromptTemplateDetectionResult? _current;

        public PromptTemplateDetector(Func<string>? overrideProvider = null) => _overrideProvider = overrideProvider;

        public event Action? Changed;

        public PromptTemplateDetectionResult? Current { get { lock (_gate) return _current; } }

        public IReadOnlyList<PromptTemplateDescriptor> Catalog { get; } = new List<PromptTemplateDescriptor>
        {
            new(PromptTemplateKind.Auto, "Auto (detected / default)", RendererSupported: true, ""),
            new(PromptTemplateKind.ChatML, "ChatML (Qwen, Hermes, Yi…)", RendererSupported: true, "<|im_start|> <|im_end|>"),
            new(PromptTemplateKind.Llama3, "Llama-3 (3 / 3.1 / 3.2)", RendererSupported: true, "<|start_header_id|> <|eot_id|>"),
            new(PromptTemplateKind.Gemma, "Gemma / Gemma-2", RendererSupported: true, "<start_of_turn> <end_of_turn>"),
            new(PromptTemplateKind.Llama2, "Llama-2 [INST] + <<SYS>>", RendererSupported: false, "[INST] <<SYS>>"),
            new(PromptTemplateKind.MistralInstruct, "Mistral Instruct [INST]", RendererSupported: false, "[INST] [/INST]"),
            new(PromptTemplateKind.DeepSeek, "DeepSeek chat", RendererSupported: false, "<｜User｜> / User:"),
            new(PromptTemplateKind.Qwen, "Qwen (ChatML)", RendererSupported: true, "<|im_start|>"),
            new(PromptTemplateKind.Alpaca, "Alpaca instruction", RendererSupported: false, "### Instruction:"),
            new(PromptTemplateKind.OpenAiCompatible, "OpenAI-compatible endpoint", RendererSupported: true, "(server-side template)"),
            new(PromptTemplateKind.PlainCompletion, "Plain completion", RendererSupported: false, ""),
        };


        public PromptTemplateDetectionResult Detect(PromptTemplateDetectionRequest request)
        {
            try { return DetectCore(request); }
            catch (Exception ex)
            {
                return new PromptTemplateDetectionResult(PromptTemplateKind.Unknown, PromptTemplateConfidence.Low,
                    PromptTemplateSource.FallbackDefault, $"Detection failed ({ex.GetType().Name}) — keeping the configured default.")
                { EffectiveKind = PromptTemplateKind.Auto };
            }
        }

        private PromptTemplateDetectionResult DetectCore(PromptTemplateDetectionRequest request)
        {
            var overrideKind = ReadOverride();
            var name = ModelNameOf(request?.ModelPathOrName);

            PromptTemplateKind kind; PromptTemplateConfidence confidence; PromptTemplateSource source; string reason; string summary = "";
            var embedded = request?.EmbeddedChatTemplate;
            if (string.IsNullOrWhiteSpace(embedded) && request?.ModelPathOrName is { } p)
                lock (_gate) _metadataCache.TryGetValue(p, out embedded);

            if (!string.IsNullOrWhiteSpace(embedded))
            {
                (kind, var markers) = ClassifyTemplate(embedded!);
                confidence = kind == PromptTemplateKind.Unknown ? PromptTemplateConfidence.Low : PromptTemplateConfidence.High;
                source = PromptTemplateSource.GgufMetadata;
                reason = kind == PromptTemplateKind.Unknown
                    ? "The GGUF embeds a chat template, but it matches no known format."
                    : $"The GGUF's embedded chat template contains {markers}.";
                summary = Bound(embedded!, markers);
            }
            else if (!string.IsNullOrWhiteSpace(request?.ProviderHint))
            {
                kind = PromptTemplateKind.OpenAiCompatible; confidence = PromptTemplateConfidence.High;
                source = PromptTemplateSource.ProviderDescriptor;
                reason = "Provider endpoints apply their own template server-side.";
            }
            else if (ClassifyName(name) is { } byName)
            {
                (kind, reason) = byName; confidence = PromptTemplateConfidence.Medium;
                source = PromptTemplateSource.ModelNameHeuristic;
            }
            else
            {
                kind = PromptTemplateKind.Unknown; confidence = PromptTemplateConfidence.Low;
                source = PromptTemplateSource.FallbackDefault;
                reason = "No embedded template and no recognizable model-name pattern.";
            }

            var rendererSupported = Catalog.FirstOrDefault(d => d.Kind == kind)?.RendererSupported ?? false;
            var warnings = new List<string>();
            PromptTemplateKind effective;
            if (overrideKind != PromptTemplateKind.Auto)
            {
                effective = overrideKind;
                if (kind != PromptTemplateKind.Unknown && kind != overrideKind
                    && confidence == PromptTemplateConfidence.High && kind != PromptTemplateKind.OpenAiCompatible)
                    warnings.Add($"The model's embedded template looks like {kind}, but the override forces {overrideKind}.");
            }
            else if (confidence == PromptTemplateConfidence.High && rendererSupported && kind != PromptTemplateKind.OpenAiCompatible)
            {
                effective = kind;
            }
            else
            {
                effective = PromptTemplateKind.Auto;
                if (confidence == PromptTemplateConfidence.Low)
                    warnings.Add("Detection is low-confidence — the configured default template stays in effect. Set an explicit override if replies look malformed.");
                else if (!rendererSupported && kind != PromptTemplateKind.OpenAiCompatible)
                    warnings.Add($"Detected {kind}, which the local renderer does not implement — the configured default stays in effect (replies may be degraded).");
            }

            return new PromptTemplateDetectionResult(kind, confidence, source, reason)
            {
                MetadataSummary = summary,
                OverrideActive = overrideKind != PromptTemplateKind.Auto,
                EffectiveKind = effective,
                Validation = new PromptTemplateValidationResult(rendererSupported, warnings),
                ModelName = name,
            };
        }

        public ChatTemplateKind EffectiveRenderKind(string? modelPathOrName)
        {
            var result = Detect(new PromptTemplateDetectionRequest(modelPathOrName));
            lock (_gate) _current = result;
            try { Changed?.Invoke(); } catch { }
            return MapToRenderer(result.EffectiveKind);
        }

        public void ReportLoadedModel(string modelPath, string? embeddedChatTemplate)
        {
            if (string.IsNullOrWhiteSpace(modelPath)) return;
            lock (_gate)
            {
                if (!string.IsNullOrWhiteSpace(embeddedChatTemplate))
                    _metadataCache[modelPath] = embeddedChatTemplate!;
            }
            var result = Detect(new PromptTemplateDetectionRequest(modelPath) { EmbeddedChatTemplate = embeddedChatTemplate });
            lock (_gate) _current = result;
            try { Changed?.Invoke(); } catch { }
        }


        public static ChatTemplateKind MapToRenderer(PromptTemplateKind kind) => kind switch
        {
            PromptTemplateKind.ChatML or PromptTemplateKind.Qwen => ChatTemplateKind.ChatML,
            PromptTemplateKind.Llama3 => ChatTemplateKind.Llama3,
            PromptTemplateKind.Gemma => ChatTemplateKind.Gemma,
            _ => ChatTemplateKind.Auto,
        };

        private PromptTemplateKind ReadOverride()
        {
            try
            {
                var raw = _overrideProvider?.Invoke();
                return Enum.TryParse<PromptTemplateKind>(raw, ignoreCase: true, out var k) ? k : PromptTemplateKind.Auto;
            }
            catch { return PromptTemplateKind.Auto; }
        }

        private static (PromptTemplateKind Kind, string Markers) ClassifyTemplate(string template)
        {
            if (template.Contains("<|im_start|>", StringComparison.Ordinal)) return (PromptTemplateKind.ChatML, "<|im_start|>/<|im_end|>");
            if (template.Contains("start_header_id", StringComparison.Ordinal)) return (PromptTemplateKind.Llama3, "<|start_header_id|>/<|eot_id|>");
            if (template.Contains("start_of_turn", StringComparison.Ordinal)) return (PromptTemplateKind.Gemma, "<start_of_turn>/<end_of_turn>");
            if (template.Contains("<<SYS>>", StringComparison.Ordinal)) return (PromptTemplateKind.Llama2, "[INST]/<<SYS>>");
            if (template.Contains("[INST]", StringComparison.Ordinal)) return (PromptTemplateKind.MistralInstruct, "[INST]/[/INST]");
            if (template.Contains("### Instruction", StringComparison.Ordinal)) return (PromptTemplateKind.Alpaca, "### Instruction:");
            if (template.Contains("<｜User｜>", StringComparison.Ordinal) || template.Contains("deepseek", StringComparison.OrdinalIgnoreCase))
                return (PromptTemplateKind.DeepSeek, "DeepSeek role markers");
            return (PromptTemplateKind.Unknown, "");
        }

        private static (PromptTemplateKind, string)? ClassifyName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            var n = name!.ToLowerInvariant();
            if (n.Contains("qwen") || n.Contains("hermes") || n.Contains("yi-")) return (PromptTemplateKind.ChatML, $"Model name \"{name}\" suggests a ChatML family.");
            if (n.Contains("llama-3") || n.Contains("llama3")) return (PromptTemplateKind.Llama3, $"Model name \"{name}\" suggests Llama-3.");
            if (n.Contains("llama-2") || n.Contains("llama2")) return (PromptTemplateKind.Llama2, $"Model name \"{name}\" suggests Llama-2.");
            if (n.Contains("gemma")) return (PromptTemplateKind.Gemma, $"Model name \"{name}\" suggests Gemma.");
            if (n.Contains("mistral") || n.Contains("mixtral")) return (PromptTemplateKind.MistralInstruct, $"Model name \"{name}\" suggests Mistral Instruct.");
            if (n.Contains("deepseek")) return (PromptTemplateKind.DeepSeek, $"Model name \"{name}\" suggests DeepSeek.");
            return null;
        }

        private static string ModelNameOf(string? pathOrName)
        {
            if (string.IsNullOrWhiteSpace(pathOrName)) return "";
            try { return System.IO.Path.GetFileName(pathOrName!); }
            catch { return pathOrName!; }
        }

        private static string Bound(string template, string markers)
        {
            var head = template.Length <= 160 ? template : template[..160] + "…";
            head = Agents.SecretRedactor.Redact(head) ?? head;
            head = head.Replace('\n', ' ').Replace('\r', ' ');
            return string.IsNullOrEmpty(markers) ? head : $"markers: {markers} · head: {head}";
        }
    }
}
