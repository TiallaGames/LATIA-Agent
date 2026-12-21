
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

using LLama;
using LLama.Common;
using LLama.Native;
using LLama.Sampling;

namespace LLATIA.Core.Ai;

public sealed record LlamaEngineOptions
{
    public required string ModelPath { get; init; }

    public uint ContextSize { get; init; } = LocalModelDefaults.ContextLength;

    public int GpuLayerCount { get; init; } = 0;

    public int? Threads { get; init; }

    public int BatchSize { get; init; } = 512;

    public float KvResetThreshold { get; init; } = 0.85f;

    public string? LoraAdapterPath { get; init; }

    public float LoraScale { get; init; } = 1.0f;

    public Func<IEnumerable<ChatMessage>, string>? PromptFormatter { get; init; }

    public IReadOnlyList<string> AntiPrompts { get; init; } = new[] { "User:", "\nUser:", "<|user|>" };

    public int RollingWindowTokensToKeep { get; init; } = 4;


    public bool FlashAttention { get; init; } = true;

    public bool OffloadKvToGpu { get; init; } = true;

    public string? KvCacheType { get; init; }

    public string? KCacheType { get; init; }

    public string? VCacheType { get; init; }

    public uint UBatchSize { get; init; } = 512;

    public uint MaxConcurrentPredictions { get; init; } = 1;

    public bool UnifiedKvCache { get; init; } = true;

    public float? RopeFreqBase { get; init; }

    public float? RopeFreqScale { get; init; }

    public bool UseMemoryMap { get; init; } = true;

    public bool UseMemoryLock { get; init; } = true;

    public int MoeCpuLayers { get; init; } = 0;


    public string? RopeScalingType { get; init; }

    public float? YarnExtrapolationFactor { get; init; }

    public float? YarnAttentionFactor { get; init; }

    public float? YarnBetaFast { get; init; }

    public float? YarnBetaSlow { get; init; }

    public uint? YarnOriginalContext { get; init; }


    public float? DefragThreshold { get; init; }

    public string? AttentionType { get; init; }

    public string? PoolingType { get; init; }

    public bool? OpOffload { get; init; }

    public bool? SwaFull { get; init; }

    public uint RecurrentRollbackSnapshots { get; init; } = 0;

    public uint? OutputsMax { get; init; }

    public bool? NoPerf { get; init; }


    public string? SplitMode { get; init; }

    public int MainGpu { get; init; } = 0;

    public IReadOnlyList<float>? TensorSplits { get; init; }


    public bool CheckTensors { get; init; } = false;

    public bool? UseExtraBufferTypes { get; init; }

    public bool? NoHostBuffer { get; init; }

    public bool? NoAlloc { get; init; }

    public bool? LoadMtpLayers { get; init; }

    public IReadOnlyList<GgufMetadataOverride>? MetadataOverrides { get; init; }

    public IReadOnlyList<string>? Devices { get; init; }

    public IReadOnlyList<TensorPlacementRule>? TensorOverrides { get; init; }
}

public sealed record TensorPlacementRule(string Pattern, string BufferType);

public sealed record GgufMetadataOverride(string Key, string Value, string Kind);

public sealed class LlamaSharpEngine : IAiEngine
{
    private const int DefaultResponseReserveTokens = 512;
    private const int MinimumPromptBudgetTokens = 256;
    private const int ContextSafetyMarginTokens = 16;

    private readonly LlamaEngineOptions _options;
    private readonly SemaphoreSlim _inferLock = new(1, 1);
    private readonly int _kvHighWater;

    private ModelParams? _modelParams;
    private LLamaWeights? _weights;
    private LLamaContext? _context;
    private InteractiveExecutor? _executor;

    private readonly bool _ownsWeights = true;
    private readonly LLamaWeights? _sharedWeights;

    private readonly List<ChatMessage> _consumed = new();
    private bool _primed;
    private bool _needsReset;
    private int _tokensInContext;
    private volatile bool _initialized;
    private volatile AiFinishReason _lastFinishReason = AiFinishReason.Unknown;

    public LlamaSharpEngine(LlamaEngineOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _kvHighWater = (int)(_options.ContextSize * Math.Clamp(_options.KvResetThreshold, 0.1f, 0.99f));
    }

    public LlamaSharpEngine(LLamaWeights weights, LlamaEngineOptions options)
    {
        _sharedWeights = weights ?? throw new ArgumentNullException(nameof(weights));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _ownsWeights = false;
        _kvHighWater = (int)(_options.ContextSize * Math.Clamp(_options.KvResetThreshold, 0.1f, 0.99f));
    }

    public AiEngineKind Kind => AiEngineKind.Local;
    public string ModelId => Path.GetFileNameWithoutExtension(_options.ModelPath);
    public bool IsReady => _initialized && _executor is not null;
    public AiFinishReason LastFinishReason => _lastFinishReason;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized) return;
        if (_ownsWeights && !File.Exists(_options.ModelPath))
            throw new FileNotFoundException("GGUF model not found.", _options.ModelPath);

        await Task.Run(() =>
        {
            _modelParams = new ModelParams(_options.ModelPath)
            {
                GpuLayerCount = _options.GpuLayerCount,
                ContextSize   = _options.ContextSize,
                SeqMax        = Math.Max(1u, _options.MaxConcurrentPredictions),
                BatchSize     = (uint)Math.Max(1, _options.BatchSize),
                UBatchSize    = (uint)Math.Max(1, _options.UBatchSize),

                FlashAttention = _options.FlashAttention,
                NoKqvOffload   = !_options.OffloadKvToGpu,
                KVUnified      = _options.UnifiedKvCache,
                TypeK = _options.FlashAttention ? ParseKvCacheType(_options.KCacheType ?? _options.KvCacheType) : null,
                TypeV = _options.FlashAttention ? ParseKvCacheType(_options.VCacheType ?? _options.KvCacheType) : null,
                RopeFrequencyBase  = _options.RopeFreqBase,
                RopeFrequencyScale = _options.RopeFreqScale,

                UseMemoryLock = _options.UseMemoryLock,
                UseMemorymap  = _options.UseMemoryMap,

                YarnScalingType         = ParseRopeScalingType(_options.RopeScalingType),
                YarnExtrapolationFactor = _options.YarnExtrapolationFactor,
                YarnAttentionFactor     = _options.YarnAttentionFactor,
                YarnBetaFast            = _options.YarnBetaFast,
                YarnBetaSlow            = _options.YarnBetaSlow,
                YarnOriginalContext     = _options.YarnOriginalContext,

                DefragThreshold             = _options.DefragThreshold,
                AttentionType               = ParseAttentionType(_options.AttentionType),
                PoolingType                 = ParsePoolingType(_options.PoolingType),
                OpOffload                   = _options.OpOffload,
                SwaFull                     = _options.SwaFull,
                RecurrentRollbackSnapshots  = _options.RecurrentRollbackSnapshots,
                OutputsMax                  = _options.OutputsMax,
                NoPerf                      = _options.NoPerf,

                MainGpu             = _options.MainGpu,
                SplitMode           = ParseSplitMode(_options.SplitMode),
                CheckTensors        = _options.CheckTensors,
                UseExtraBufferTypes = _options.UseExtraBufferTypes,
                NoHostBuffer        = _options.NoHostBuffer,
                NoAlloc             = _options.NoAlloc,
                LoadMtpLayers       = _options.LoadMtpLayers,
            };

            foreach (var device in _options.Devices ?? Array.Empty<string>())
                if (!string.IsNullOrWhiteSpace(device))
                    _modelParams.Devices.Add(device.Trim());
            if (_options.Threads is { } threads)
            {
                _modelParams.Threads      = threads;
                _modelParams.BatchThreads = threads;
            }

            if (_options.TensorSplits is { Count: > 0 } splits)
            {
                var deviceCount = _modelParams.TensorSplits.Length;
                for (var i = 0; i < splits.Count && i < deviceCount; i++)
                    _modelParams.TensorSplits[i] = splits[i];
            }

            foreach (var over in _options.MetadataOverrides ?? Array.Empty<GgufMetadataOverride>())
            {
                if (TryBuildMetadataOverride(over, out var converted))
                    _modelParams.MetadataOverrides.Add(converted);
            }

            var expertOverrides = BuildExpertOverrides(_options);
            if (_ownsWeights)
            {
                foreach (var ov in expertOverrides) _modelParams.TensorBufferOverrides.Add(ov);

                foreach (var rule in _options.TensorOverrides ?? Array.Empty<TensorPlacementRule>())
                {
                    if (!string.IsNullOrWhiteSpace(rule.Pattern) && !string.IsNullOrWhiteSpace(rule.BufferType))
                        _modelParams.TensorBufferOverrides.Add(
                            new LLama.Abstractions.TensorBufferOverride(rule.Pattern.Trim(), rule.BufferType.Trim()));
                }
            }

            Console.WriteLine(
                $"[LlamaSharpEngine] Loading '{ModelId}': GpuLayerCount={_modelParams.GpuLayerCount} (n_gpu_layers), " +
                $"ContextSize={_modelParams.ContextSize}, BatchSize={_modelParams.BatchSize}, UBatch={_modelParams.UBatchSize}, SeqMax={_modelParams.SeqMax}, " +
                $"Threads={_modelParams.Threads?.ToString() ?? "auto"}, " +
                $"mlock={_modelParams.UseMemoryLock}, mmap={_modelParams.UseMemorymap}, " +
                $"FlashAttn={_modelParams.FlashAttention?.ToString() ?? "default"}, " +
                $"KvOnGpu={!_modelParams.NoKqvOffload}, KVUnified={_modelParams.KVUnified}, KType={_modelParams.TypeK?.ToString() ?? "F16(default)"}, " +
                $"VType={_modelParams.TypeV?.ToString() ?? "F16(default)"}" +
                (_options.MoeCpuLayers > 0 ? $", MoE experts->CPU (n_cpu_moe={_options.MoeCpuLayers}, {_modelParams.TensorBufferOverrides.Count} overrides{(_ownsWeights ? "" : "; applied on shared weights")})" : ""));


            _weights = _ownsWeights ? LLamaWeights.LoadFromFile(_modelParams) : _sharedWeights;
            RecreateContextCore();

            Console.WriteLine(
                $"[LlamaSharpEngine] '{ModelId}' weights loaded — GpuLayerCount passed to backend = {_modelParams.GpuLayerCount} " +
                (_modelParams.GpuLayerCount > 0 ? "(GPU/VRAM offload ACTIVE)." : "(0 — running on CPU/RAM)."));
        }, cancellationToken).ConfigureAwait(false);

        _initialized = true;
    }

    public async IAsyncEnumerable<string> InferStreamAsync(
        AiChatRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (!IsReady) throw new InvalidOperationException("Engine not initialized. Call InitializeAsync first.");

        _lastFinishReason = AiFinishReason.Unknown;

        var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(256)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait
        });

        var producer = Task.Run(() => ProduceAsync(request, channel.Writer, cancellationToken), cancellationToken);

        try
        {
            await foreach (var token in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                yield return token;
        }
        finally
        {
            try { await producer.ConfigureAwait(false); } catch {                            }
        }
    }

    private async Task ProduceAsync(AiChatRequest request, ChannelWriter<string> writer, CancellationToken ct)
    {
        Exception? failure = null;
        await _inferLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var prompt = PreparePromptAndContext(request);
            var promptTokens = CountTokens(prompt);
            var boundedSampling = BoundSamplingToRemainingContext(request.Sampling, promptTokens);
            var stops = BuildStopSequences(boundedSampling);
            var inferenceParams = BuildInferenceParams(boundedSampling, stops);

            _tokensInContext += promptTokens;

            int maxTokens = boundedSampling.MaxTokens;
            int generated = 0;
            int keep = stops.Count == 0 ? 16 : Math.Max(16, stops.Max(s => s?.Length ?? 0) + 4);
            var tail = new StringBuilder(keep + 16);

            using var abort = AbortOnCancellation(ct);

            await foreach (var token in _executor!.InferAsync(prompt, inferenceParams, ct).ConfigureAwait(false))
            {
                generated++;
                _tokensInContext++;
                tail.Append(token);
                if (tail.Length > keep) tail.Remove(0, tail.Length - keep);
                await writer.WriteAsync(token, ct).ConfigureAwait(false);
            }

            _lastFinishReason = ClassifyStop(generated, maxTokens, tail.ToString(), stops);

            if (_tokensInContext >= _kvHighWater) _needsReset = true;
        }
        catch (OperationCanceledException)
        {
            _lastFinishReason = AiFinishReason.Cancelled;
            _tokensInContext = ReadKvSequenceLength() ?? _tokensInContext;

            _needsReset = true;
        }
        catch (Exception ex)
        {
            _lastFinishReason = AiFinishReason.Error;
            failure = ex;
        }
        finally
        {
            _inferLock.Release();
            writer.TryComplete(failure);
        }
    }

    private IDisposable AbortOnCancellation(CancellationToken cancellationToken)
    {
        var handle = _context?.NativeHandle;
        if (handle is null || handle.IsInvalid)
            return NullScope.Instance;

        try
        {
            handle.SetAbortCallback(() => cancellationToken.IsCancellationRequested);
            return new AbortScope(handle);
        }
        catch
        {
            return NullScope.Instance;
        }
    }

    private sealed class AbortScope : IDisposable
    {
        private readonly LLama.Native.SafeLLamaContextHandle _handle;
        public AbortScope(LLama.Native.SafeLLamaContextHandle handle) => _handle = handle;
        public void Dispose()
        {
            try { if (!_handle.IsInvalid) _handle.SetAbortCallback(null); } catch {                               }
        }
    }

    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();
        public void Dispose() { }
    }

    private int? ReadKvSequenceLength()
    {
        try
        {
            var handle = _context?.NativeHandle;
            if (handle is null || handle.IsInvalid) return null;

            var max = handle.MemorySequenceMaxPosition(LLama.Native.LLamaSeqId.Zero);
            return max.Value < 0 ? 0 : max.Value + 1;
        }
        catch
        {
            return null;
        }
    }


    public sealed class ConversationSnapshot : IDisposable
    {
        internal LLamaContext.SequenceState Kv { get; init; } = null!;
        internal StatefulExecutorBase.ExecutorBaseState Executor { get; init; } = null!;
        internal List<ChatMessage> Consumed { get; init; } = new();
        internal int TokensInContext { get; init; }

        public long SizeInBytes { get; init; }

        public void Dispose() => Kv?.Dispose();
    }

    public ConversationSnapshot? TrySnapshotConversation()
    {
        if (!_primed || _needsReset || _context is null || _executor is null)
            return null;

        LLamaContext.SequenceState? kv = null;
        try
        {
            kv = _context.GetState(LLama.Native.LLamaSeqId.Zero);
            var snapshot = new ConversationSnapshot
            {
                Kv = kv,
                Executor = _executor.GetStateData(),
                Consumed = new List<ChatMessage>(_consumed),
                TokensInContext = _tokensInContext,
                SizeInBytes = (long)kv.Size,
            };
            kv = null;
            return snapshot;
        }
        catch
        {
            kv?.Dispose();
            return null;
        }
    }

    public bool TryRestoreConversation(ConversationSnapshot? snapshot)
    {
        if (snapshot is null || _context is null || _executor is null)
            return false;

        try
        {
            _context.NativeHandle.MemorySequenceRemove(LLama.Native.LLamaSeqId.Zero, 0, -1);
            _context.LoadState(snapshot.Kv, LLama.Native.LLamaSeqId.Zero);

            _executor.LoadState(snapshot.Executor).GetAwaiter().GetResult();

            _consumed.Clear();
            _consumed.AddRange(snapshot.Consumed);
            _tokensInContext = snapshot.TokensInContext;
            _primed = true;
            _needsReset = false;
            return true;
        }
        catch
        {
            _needsReset = true;
            return false;
        }
    }

    public bool TrySnapshotConversationToFile(string path)
    {
        if (!_primed || _needsReset || _context is null || string.IsNullOrWhiteSpace(path))
            return false;

        try
        {
            _context.SaveState(path, LLama.Native.LLamaSeqId.Zero);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool TryRestoreConversationFromFile(string path, IReadOnlyList<ChatMessage> consumed, int tokensInContext)
    {
        if (_context is null || string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return false;

        try
        {
            _context.NativeHandle.MemorySequenceRemove(LLama.Native.LLamaSeqId.Zero, 0, -1);
            _context.LoadState(path, LLama.Native.LLamaSeqId.Zero);

            _consumed.Clear();
            _consumed.AddRange(consumed);
            _tokensInContext = tokensInContext;
            _primed = true;
            _needsReset = false;
            return true;
        }
        catch
        {
            _needsReset = true;
            return false;
        }
    }

    private string PreparePromptAndContext(AiChatRequest request)
    {
        var messages = request.Messages;
        var promptBudget = PromptBudgetFor(request.Sampling);

        var mustReset =
            request.ResetConversation ||
            _needsReset ||
            !_primed ||
            messages.Count < _consumed.Count;

        if (!mustReset)
        {
            var delta = messages.Skip(_consumed.Count).ToList();
            var toFeed = delta.Where(m => m.Role != ChatRole.Assistant).ToList();
            var prompt = RenderPrompt(toFeed);
            var projectedTokens = _tokensInContext + CountTokens(prompt);

            if (projectedTokens <= promptBudget)
            {
                _consumed.AddRange(delta);
                return prompt;
            }

            mustReset = true;
        }

        if (mustReset)
        {
            RecreateContextCore();
            _consumed.Clear();
            _primed = true;
            _needsReset = false;

            _consumed.AddRange(messages);
            return RenderPromptWithinBudget(messages, request.SystemPrompt, promptBudget);
        }

        return RenderPrompt(Array.Empty<ChatMessage>());
    }

    private string RenderPromptWithinBudget(
        IReadOnlyList<ChatMessage> messages,
        string? systemPrompt,
        int promptBudgetTokens)
    {
        var working = messages.ToList();
        var prompt = RenderPrompt(working.WithSystemPrompt(systemPrompt));

        while (working.Count > 1 && CountTokens(prompt) > promptBudgetTokens)
        {
            working.RemoveAt(0);
            while (working.Count > 1 &&
                   (working[0].Role == ChatRole.Assistant || working[0].Role == ChatRole.Tool))
            {
                working.RemoveAt(0);
            }

            prompt = RenderPrompt(working.WithSystemPrompt(systemPrompt));
        }

        if (working.Count == 1 && CountTokens(prompt) > promptBudgetTokens)
        {
            working[0] = TrimMessageToFit(working[0], systemPrompt, promptBudgetTokens);
            prompt = RenderPrompt(working.WithSystemPrompt(systemPrompt));
        }

        return prompt;
    }

    private ChatMessage TrimMessageToFit(ChatMessage message, string? systemPrompt, int promptBudgetTokens)
    {
        var content = message.Content ?? string.Empty;
        const string marker = "\n[Earlier content was truncated to fit the active context window.]\n";

        while (content.Length > 256)
        {
            var keepChars = Math.Max(256, (int)(content.Length * 0.75));
            content = content[^keepChars..];
            var candidate = message with { Content = marker + content };
            var prompt = RenderPrompt(new[] { candidate }.WithSystemPrompt(systemPrompt));
            if (CountTokens(prompt) <= promptBudgetTokens)
                return candidate;
        }

        return message with { Content = marker + content };
    }

    private string RenderPrompt(IEnumerable<ChatMessage> messages)
    {
        if (_options.PromptFormatter is { } custom)
            return custom(messages);

        var sb = new StringBuilder();
        foreach (var m in messages)
        {
            var tag = m.Role switch
            {
                ChatRole.System => "System",
                ChatRole.User => "User",
                ChatRole.Assistant => "Assistant",
                ChatRole.Tool => "Tool",
                _ => "User"
            };
            sb.Append(tag).Append(": ").Append(m.Content).Append('\n');
        }
        sb.Append("Assistant: ");
        return sb.ToString();
    }

    private List<string> BuildStopSequences(AiSamplingOptions s)
    {
        var stops = new List<string>(_options.AntiPrompts);
        if (s.StopSequences is { Count: > 0 }) stops.AddRange(s.StopSequences);
        return stops;
    }

    private InferenceParams BuildInferenceParams(AiSamplingOptions s, List<string> antiPrompts)
    {
        return new InferenceParams
        {
            MaxTokens = s.MaxTokens,
            TokensKeep = Math.Max(0, _options.RollingWindowTokensToKeep),
            AntiPrompts = antiPrompts,
            SamplingPipeline = BuildSamplingPipeline(s)
        };
    }

    private int PromptBudgetFor(AiSamplingOptions sampling)
    {
        var contextSize = Math.Max(MinimumPromptBudgetTokens + ContextSafetyMarginTokens, (int)_options.ContextSize);
        var reserve = ResponseReserveFor(sampling);
        return Math.Max(MinimumPromptBudgetTokens, contextSize - reserve - ContextSafetyMarginTokens);
    }

    private int ResponseReserveFor(AiSamplingOptions sampling)
    {
        var contextSize = Math.Max(MinimumPromptBudgetTokens * 2, (int)_options.ContextSize);
        var maxReserve = Math.Max(128, contextSize / 2);
        var requested = sampling.MaxTokens > 0 ? sampling.MaxTokens : DefaultResponseReserveTokens;
        return Math.Clamp(requested, 128, maxReserve);
    }

    private AiSamplingOptions BoundSamplingToRemainingContext(AiSamplingOptions sampling, int promptTokens)
    {
        var used = _tokensInContext + Math.Max(0, promptTokens);
        var remaining = Math.Max(1, (int)_options.ContextSize - used - ContextSafetyMarginTokens);
        if (sampling.MaxTokens > 0 && sampling.MaxTokens <= remaining)
            return sampling;

        return sampling with { MaxTokens = remaining };
    }

    private static ISamplingPipeline BuildSamplingPipeline(AiSamplingOptions s)
    {
        if (s.UseMirostat)
            return new MirostatSamplingPipeline
            {
                Version       = s.MirostatVersion,
                Tau           = s.MirostatTau,
                Eta           = s.MirostatEta,
                Temperature   = s.Temperature,
                RepeatPenalty = s.RepeatPenalty,
                PenaltyCount  = s.PenaltyCount,
                Seed          = s.Seed ?? 0u
            };

        var pipeline = new DefaultSamplingPipeline
        {
            Temperature      = s.Temperature,
            TopP             = s.TopP,
            TopK             = s.TopK,
            MinP             = s.MinP,
            RepeatPenalty    = s.RepeatPenalty,
            PenaltyCount     = s.PenaltyCount,
            FrequencyPenalty = s.FrequencyPenalty,
            PresencePenalty  = s.PresencePenalty
        };
        if (s.Seed is { } seed) pipeline.Seed = seed;
        return pipeline;
    }

    private static AiFinishReason ClassifyStop(int generated, int maxTokens, string tail, IReadOnlyList<string> stops)
    {
        var trimmed = tail.TrimEnd();
        foreach (var s in stops)
            if (!string.IsNullOrEmpty(s) && trimmed.EndsWith(s, StringComparison.Ordinal))
                return AiFinishReason.StopSequence;

        if (maxTokens > 0 && generated >= maxTokens)
            return AiFinishReason.LengthLimit;

        return AiFinishReason.EndOfSequence;
    }

    private void RecreateContextCore()
    {
        _executor = null;
        _context?.Dispose();
        _context = _weights!.CreateContext(_modelParams!);
        _executor = new InteractiveExecutor(_context);
        _tokensInContext = 0;
    }

    private int EstimateTokens(string text)
    {
        return Math.Max(1, text.Length / 4);
    }

    public int CountTokens(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var ctx = _context;
        if (ctx is not null)
        {
            try { return ctx.Tokenize(text, addBos: false, special: false).Length; }
            catch {                                                           }
        }
        return Math.Max(1, text.Length / 4);
    }

    public int ContextSize => (int)_options.ContextSize;

    private static GGMLType? ParseKvCacheType(string? type) => type?.Trim().ToLowerInvariant() switch
    {
        "q8_0" => GGMLType.GGML_TYPE_Q8_0,
        "q4_0" => GGMLType.GGML_TYPE_Q4_0,
        "q5_1" => GGMLType.GGML_TYPE_Q5_1,
        "f16"  => GGMLType.GGML_TYPE_F16,
        _      => null
    };


    private static LLama.Native.RopeScalingType? ParseRopeScalingType(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "none"   => LLama.Native.RopeScalingType.None,
        "linear" => LLama.Native.RopeScalingType.Linear,
        "yarn"   => LLama.Native.RopeScalingType.Yarn,
        "longrope" => LLama.Native.RopeScalingType.LongRope,
        _        => null,
    };

    private static LLama.Native.LLamaAttentionType ParseAttentionType(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "causal"    => LLama.Native.LLamaAttentionType.Causal,
        "noncausal" or "non-causal" => LLama.Native.LLamaAttentionType.NonCausal,
        _           => LLama.Native.LLamaAttentionType.Unspecified,
    };

    private static LLama.Native.LLamaPoolingType ParsePoolingType(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "none" => LLama.Native.LLamaPoolingType.None,
        "mean" => LLama.Native.LLamaPoolingType.Mean,
        "cls"  => LLama.Native.LLamaPoolingType.CLS,
        "last" => LLama.Native.LLamaPoolingType.Last,
        "rank" => LLama.Native.LLamaPoolingType.Rank,
        _      => LLama.Native.LLamaPoolingType.Unspecified,
    };

    private static LLama.Native.GPUSplitMode? ParseSplitMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "none"  => LLama.Native.GPUSplitMode.None,
        "layer" => LLama.Native.GPUSplitMode.Layer,
        "row"   => LLama.Native.GPUSplitMode.Row,
        _       => null,
    };

    private static bool TryBuildMetadataOverride(
        GgufMetadataOverride source,
        out LLama.Abstractions.MetadataOverride converted)
    {
        converted = null!;
        if (source is null || string.IsNullOrWhiteSpace(source.Key))
            return false;

        var key = source.Key.Trim();
        var raw = source.Value ?? string.Empty;
        switch (source.Kind?.Trim().ToLowerInvariant())
        {
            case "int":
                if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) return false;
                converted = new LLama.Abstractions.MetadataOverride(key, i);
                return true;
            case "float":
                if (!float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var f)) return false;
                converted = new LLama.Abstractions.MetadataOverride(key, f);
                return true;
            case "bool":
                if (!bool.TryParse(raw, out var b)) return false;
                converted = new LLama.Abstractions.MetadataOverride(key, b);
                return true;
            case "str":
            case "string":
                converted = new LLama.Abstractions.MetadataOverride(key, raw);
                return true;
            default:
                return false;
        }
    }

    internal static List<LLama.Abstractions.TensorBufferOverride> BuildExpertOverrides(LlamaEngineOptions options)
    {
        var list = new List<LLama.Abstractions.TensorBufferOverride>();
        var n = options?.MoeCpuLayers ?? 0;
        if (n <= 0) return list;
        for (var i = 0; i < n; i++)
            list.Add(new LLama.Abstractions.TensorBufferOverride($@"blk\.{i}\.ffn_(up|down|gate|gate_up)_(ch|)exps", "CPU"));
        return list;
    }

    public async ValueTask DisposeAsync()
    {
        try { await _inferLock.WaitAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { return; }

        try
        {
            _executor = null;
            _context?.Dispose();
            _context = null;
            if (_ownsWeights) _weights?.Dispose();
            _weights = null;
            _initialized = false;
        }
        finally
        {
            _inferLock.Release();
            _inferLock.Dispose();
        }

        GC.SuppressFinalize(this);
    }
}
