using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Ai;
using LLATIA.Core.Ai.Routing;
using LLATIA.Core.Persona;

using LLATIA.Models;

namespace LLATIA.Services
{
    public enum EngineState
    {
        Unloaded,
        Loading,
        Ready,
        Inferring
    }

    public sealed class InferenceResult
    {
        public AiFinishReason FinishReason { get; internal set; } = AiFinishReason.Unknown;
    }

    public sealed class LlamaEngineManager
    {
        private readonly AiEngineFactory _factory;

        private readonly PromptPipelineInterceptor _chat;

        private readonly SharedModelHost? _sharedHost;

        private readonly IModelRouter? _router;

        private readonly LLATIA.Core.Ai.Scheduling.IInferenceScheduler? _scheduler;

        private readonly SemaphoreSlim _inferenceGate = new(1, 1);

        private AiSamplingOptions _sampling = AiSamplingOptions.Default;

        private readonly Dictionary<Guid, int> _lastSentCount = new();
        private Guid _warmConversationId = Guid.Empty;

        private readonly LLATIA.Core.Ai.Prompting.IPromptTemplateDetector? _templates;

        private readonly LLATIA.Core.Ai.Loading.IModelLoadFallbackService? _loadFallback;

        private (string Path, LlamaConfigModel Config)? _lastLoadRequest;

        private readonly LLATIA.Core.Ai.Resources.IInteractiveInferenceGate? _interactive;

        private readonly LLATIA.Core.Hardware.IVramProbe? _vramProbe;
        private readonly AppSettings? _appSettings;

        private readonly PerformanceMemoryService? _perfMemory;
        private readonly DesktopResourceGovernor? _resourceGovernor;

        private readonly LLATIA.Services.Agent.WorkspaceApprovalBroker? _approvalBroker;

        public LlamaEngineManager(AiEngineFactory factory, PromptPipelineInterceptor chatEngine, SharedModelHost? sharedHost = null, IModelRouter? router = null,
            LLATIA.Core.Ai.Scheduling.IInferenceScheduler? scheduler = null,
            LLATIA.Core.Ai.Prompting.IPromptTemplateDetector? templates = null,
            LLATIA.Core.Ai.Loading.IModelLoadFallbackService? loadFallback = null,
            LLATIA.Core.Ai.Resources.IInteractiveInferenceGate? interactive = null,
            LLATIA.Core.Hardware.IVramProbe? vramProbe = null,
            AppSettings? appSettings = null,
            PerformanceMemoryService? perfMemory = null,
            DesktopResourceGovernor? resourceGovernor = null,
            LLATIA.Services.Agent.WorkspaceApprovalBroker? approvalBroker = null)
        {
            _factory = factory ?? throw new ArgumentNullException(nameof(factory));
            _chat = chatEngine ?? throw new ArgumentNullException(nameof(chatEngine));
            _sharedHost = sharedHost;
            _router = router;
            _scheduler = scheduler;
            _templates = templates;
            _loadFallback = loadFallback;
            _interactive = interactive;
            _vramProbe = vramProbe;
            _appSettings = appSettings;
            _perfMemory = perfMemory;
            _resourceGovernor = resourceGovernor;
            _approvalBroker = approvalBroker;
        }

        private const int FillMaxGpuLayers = 100;

        private int PlanGpuLayers(string modelPath, LlamaConfigModel config, int requestedLayers, int contextSize)
        {
            if (requestedLayers <= 0) return 0;
            if (LlamaServerEngine.RequiresServer(modelPath))
                return ApplyResourceGpuLimit(Math.Min(requestedLayers, FillMaxGpuLayers));
            if (config.MoeCpuLayers > 0)
                return ApplyResourceGpuLimit(Math.Max(requestedLayers, FillMaxGpuLayers));
            if (requestedLayers < FillMaxGpuLayers)
                return ApplyResourceGpuLimit(requestedLayers);

            var reading = _vramProbe?.Detect();
            var manual = _appSettings?.VramBudgetGb ?? 0d;
            var totalVramGb = manual > 0d ? manual : (reading?.TotalGb ?? 0d);
            if (totalVramGb <= 0d) return ApplyResourceGpuLimit(requestedLayers);
            var adapter = manual > 0d ? "manual override" : reading?.AdapterName;

            long ggufBytes = 0;
            try { ggufBytes = GgufModelFiles.Inspect(modelPath).TotalBytes; }
            catch { try { ggufBytes = new System.IO.FileInfo(modelPath).Length; } catch { } }

            var kvType = string.Equals(
                    (config.KCacheQuantizationType ?? "").Trim(),
                    (config.VCacheQuantizationType ?? "").Trim(),
                    StringComparison.OrdinalIgnoreCase)
                ? config.KCacheQuantizationType
                : null;
            var effectiveContext = (int)Math.Min(
                int.MaxValue,
                (long)Math.Max(256, contextSize) * Math.Clamp(config.MaxConcurrentPredictions, 1, 64));
            var plan = LLATIA.Core.Hardware.VramSafetyPlanner.Plan(
                ggufBytes, requestedLayers, effectiveContext, totalVramGb, adapter,
                flashAttention: config.UseFlashAttention, kvCacheType: kvType);
            if (!string.IsNullOrEmpty(plan.LogLine)) Console.WriteLine(plan.LogLine);
            if (plan.Downgraded)
                Console.WriteLine($"[LlamaEngineManager] VRAM fill: GPU layers requested {requestedLayers} -> using {plan.SafeLayers} (live; current VRAM + {contextSize} ctx × {Math.Clamp(config.MaxConcurrentPredictions, 1, 64)} concurrent prediction(s)).");
            return ApplyResourceGpuLimit(plan.SafeLayers);
        }

        private int ApplyResourceGpuLimit(int plannedLayers)
        {
            var limited = _resourceGovernor?.ApplyGpuOffloadLimit(plannedLayers) ?? plannedLayers;
            if (limited != plannedLayers && _resourceGovernor is { } governor)
            {
                var snapshot = governor.Snapshot;
                Console.WriteLine(
                    $"[LlamaEngineManager] {snapshot.RequestedProfile} resource profile limits GPU layers "
                    + $"{plannedLayers} -> {limited}; {snapshot.Reason}.");
            }
            return limited;
        }

        public EngineState State { get; private set; } = EngineState.Unloaded;
        public string? LoadedModelPath { get; private set; }
        public LLATIA.Core.Hardware.VramReading? DetectVram() => _vramProbe?.Detect();

        public LlamaConfigModel? GetLoadedModelConfiguration()
        {
            if (LoadedModelPath is not { } path || _lastLoadRequest is not { } request
                || !string.Equals(path, request.Path, StringComparison.OrdinalIgnoreCase)) return null;
            var config = request.Config.Clone();
            config.ModelPath = path;
            return config;
        }

        public static LlamaConfigModel? ReadCompanionBackendModel(AppSettings settings)
        {
            try
            {
                var loaded = settings.CompanionBackendModel is { ValueKind: System.Text.Json.JsonValueKind.Object } config
                    ? System.Text.Json.JsonSerializer.Deserialize<LlamaConfigModel>(config)
                    : null;
                if (loaded is not null)
                {
                    loaded.ContextLength = LLATIA.Core.Ai.LocalModelDefaults.UpgradeContextLength(loaded.ContextLength, 0);
                    if (loaded.GpuLayers <= 0) loaded.GpuLayers = FillMaxGpuLayers;
                }
                return loaded;
            }
            catch (System.Text.Json.JsonException) { return null; }
        }

        public AiFinishReason LastFinishReason { get; private set; } = AiFinishReason.Unknown;

        public string? LastLoadError { get; private set; }

        public event Action<EngineState>? StateChanged;

        private CancellationTokenSource? _loadCts;

        public async Task LoadModelAsync(string modelPath, LlamaConfigModel config, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(modelPath)) throw new ArgumentException("Model path is required.", nameof(modelPath));
            ArgumentNullException.ThrowIfNull(config);

            using var loadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _loadCts = loadCts;
            var ct = loadCts.Token;

            await _inferenceGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                SetState(EngineState.Loading);
                LastLoadError = null;
                _lastLoadRequest = (modelPath, config);

                var policy = _loadFallback?.Policy;
                if (policy?.Mode == LLATIA.Core.Ai.Loading.ModelLoadMode.OfflineOnly)
                {
                    _loadFallback?.RecordOffline();
                    LastLoadError = "Offline mode — local model loading is disabled by policy.";
                    SetState(EngineState.Unloaded);
                    return;
                }

                var ctx = Math.Max(256, config.ContextLength);
                var nativeBackend = _loadFallback?.BackendStatus ?? LLATIA.Core.Ai.Loading.NativeBackendRuntimeState.Snapshot;
                var forceCpu = policy?.Mode == LLATIA.Core.Ai.Loading.ModelLoadMode.CpuOnly
                               || (!LLATIA.Core.Ai.LlamaServerEngine.RequiresServer(modelPath)
                                   && nativeBackend.SelectedBackend == LLATIA.Core.Ai.Loading.NativeBackendKind.Cpu);
                var requestedLayers = Math.Max(0, config.GpuLayers);
                var layers = forceCpu ? 0 : PlanGpuLayers(modelPath, config, requestedLayers, ctx);
                var modelName = System.IO.Path.GetFileName(modelPath);
                var maxAttempts = Math.Max(1, policy?.MaxAttempts ?? 1);
                var strategy = LLATIA.Core.Ai.Loading.ModelLoadFallbackStrategy.RetrySame;

                for (var attempt = 1; attempt <= maxAttempts; attempt++)
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var attemptInfo = new LLATIA.Core.Ai.Loading.ModelLoadAttempt(
                        attempt, strategy, modelName, ctx, layers, layers > 0 ? "cuda/gpu" : "cpu");
                    _loadFallback?.RecordAttemptStarted(attemptInfo);
                    try
                    {
                        if (_factory.Current is not null)
                        {
                            await _factory.UnloadAsync(ct).ConfigureAwait(false);
                            GC.Collect();
                            GC.WaitForPendingFinalizers();
                            GC.Collect();
                        }

                        var attemptConfig = CloneWith(config, ctx, layers);
                        await _factory.UseLocalAsync(ToEngineOptions(modelPath, attemptConfig), ct).ConfigureAwait(false);

                        _sampling = new AiSamplingOptions
                        {
                            Temperature = config.Temperature,
                            TopP = config.TopP,
                        };
                        lock (_lastSentCount) { _lastSentCount.Clear(); _warmConversationId = Guid.Empty; }
                        LoadedModelPath = modelPath;
                        ReportEmbeddedTemplate(modelPath);
                        sw.Stop();
                        _loadFallback?.RecordAttempt(new LLATIA.Core.Ai.Loading.ModelLoadAttemptResult(
                            attemptInfo, Success: true, LLATIA.Core.Ai.Loading.ModelLoadFailureReason.Unknown,
                            "", sw.Elapsed, null));
                        if (attempt > 1) _loadFallback?.RecordRecovered(modelName, attempt);
                        SetState(EngineState.Ready);
                        return;
                    }
                    catch (OperationCanceledException)
                    {
                        LoadedModelPath = null;
                        SetState(EngineState.Unloaded);
                        throw;
                    }
                    catch (Exception ex)
                    {
                        sw.Stop();
                        var reason = _loadFallback?.Classify(ex) ?? LLATIA.Core.Ai.Loading.ModelLoadFailureReason.Unknown;
                        var next = _loadFallback?.PlanNext(reason, attempt, ctx, layers);
                        var redacted = $"{ex.GetType().Name}: {Clip(LLATIA.Core.Agents.SecretRedactor.Redact(ex.Message) ?? ex.Message)}";
                        _loadFallback?.RecordAttempt(new LLATIA.Core.Ai.Loading.ModelLoadAttemptResult(
                            attemptInfo, Success: false, reason, redacted, sw.Elapsed, next));

                        if (next is null || attempt >= maxAttempts)
                        {
                            var cloudFallbackEligible = policy?.Mode == LLATIA.Core.Ai.Loading.ModelLoadMode.CloudFallback
                                                        && LLATIA.Core.Ai.Loading.NativeBackendPolicy.IsRetryableLocalFailure(reason);
                            if (cloudFallbackEligible)
                            {
                                try
                                {
                                    await _factory.UseCloudAsync(ct: ct).ConfigureAwait(false);
                                    _loadFallback?.RecordCloudFallback(modelName, attempt);
                                    lock (_lastSentCount) { _lastSentCount.Clear(); _warmConversationId = Guid.Empty; }
                                    LoadedModelPath = null;
                                    LastLoadError = "Local model failed; cloud fallback is serving chat.";
                                    SetState(EngineState.Ready);
                                    return;
                                }
                                catch (Exception cloudEx)
                                {
                                    _loadFallback?.RecordAttempt(new LLATIA.Core.Ai.Loading.ModelLoadAttemptResult(
                                        new LLATIA.Core.Ai.Loading.ModelLoadAttempt(
                                            attempt + 1,
                                            LLATIA.Core.Ai.Loading.ModelLoadFallbackStrategy.UseCloudProvider,
                                            modelName,
                                            ctx,
                                            0,
                                            "cloud"),
                                        Success: false,
                                        LLATIA.Core.Ai.Loading.ModelLoadFailureReason.Unknown,
                                        $"{cloudEx.GetType().Name}: {Clip(LLATIA.Core.Agents.SecretRedactor.Redact(cloudEx.Message) ?? cloudEx.Message)}",
                                        TimeSpan.Zero,
                                        null));
                                }
                            }
                            var hint = _loadFallback?.Describe(reason).FixHint;
                            LastLoadError = hint is null ? ex.Message : $"{ex.Message} — {hint}";
                            LoadedModelPath = null;
                            SetState(EngineState.Unloaded);
                            throw;
                        }

                        strategy = next.Strategy;
                        ctx = next.NextContextSize ?? ctx;
                        layers = next.NextGpuLayers ?? layers;
                    }
                }
            }
            finally
            {
                _inferenceGate.Release();
            }
        }

        public void CancelLoad()
        {
            var cts = _loadCts;
            if (cts is null) return;
            try { cts.Cancel(); }
            catch (ObjectDisposedException) {                                                           }
        }

        public Task RetryLastLoadAsync(CancellationToken ct = default) =>
            _lastLoadRequest is { } last ? LoadModelAsync(last.Path, last.Config, ct) : Task.CompletedTask;

        private static LlamaConfigModel CloneWith(LlamaConfigModel source, int contextLength, int gpuLayers) => new()
        {
            ModelPath = source.ModelPath,
            GpuLayers = gpuLayers,
            ContextLength = contextLength,
            Threads = source.Threads,
            BatchSize = source.BatchSize,
            PhysicalBatchSize = source.PhysicalBatchSize,
            MaxConcurrentPredictions = source.MaxConcurrentPredictions,
            UnifiedKvCache = source.UnifiedKvCache,
            RopeFrequencyBase = source.RopeFrequencyBase,
            RopeFrequencyScale = source.RopeFrequencyScale,
            OffloadKvCacheToGpu = source.OffloadKvCacheToGpu,
            KeepModelInMemory = source.KeepModelInMemory,
            TryMmap = source.TryMmap,
            NumberOfExperts = source.NumberOfExperts,
            MoeCpuLayers = source.MoeCpuLayers,
            Temperature = source.Temperature,
            TopP = source.TopP,
            Seed = source.Seed,
            UseFlashAttention = source.UseFlashAttention,
            KCacheQuantizationType = source.KCacheQuantizationType,
            VCacheQuantizationType = source.VCacheQuantizationType,
        };

        private static string Clip(string value) => value.Length <= 200 ? value : value[..200] + "…";

        public async IAsyncEnumerable<string> InferenceAsync(
            Guid conversationId, AiChatRequest request, InferenceResult? result = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);

            await _inferenceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_factory.Current is null)
                    throw new InvalidOperationException("No model is loaded. Call LoadModelAsync first.");

                try { _router?.Report(ModelRouteRequest.For(ModelRouteKind.Chat, correlationId: conversationId.ToString())); } catch { }

                var count = request.Messages.Count;
                bool reset;
                Guid switchedAwayFrom;
                lock (_lastSentCount)
                {
                    reset = request.ResetConversation
                            || conversationId != _warmConversationId
                            || !_lastSentCount.TryGetValue(conversationId, out var last)
                            || count <= last;
                    switchedAwayFrom = conversationId != _warmConversationId ? _warmConversationId : Guid.Empty;
                    _warmConversationId = conversationId;
                    _lastSentCount[conversationId] = count;
                }

                if (reset && !request.ResetConversation && switchedAwayFrom != Guid.Empty)
                {
                    await ParkConversationAsync(switchedAwayFrom, cancellationToken).ConfigureAwait(false);
                    if (TryResumeConversation(conversationId))
                        reset = false;
                }

                var effectiveSampling = request.Sampling is { MaxTokens: > 0 } rs
                    ? _sampling with { MaxTokens = rs.MaxTokens }
                    : _sampling;
                var req = request with { Sampling = effectiveSampling, ResetConversation = reset };

                var perfSw = System.Diagnostics.Stopwatch.StartNew();
                var perfTokens = 0;

                SetState(EngineState.Inferring);
                using var interactiveScope = _interactive?.BeginInteractive("chat");
                try
                {
                    var stream = _scheduler is null
                        ? _chat.InferStreamAsync(req, cancellationToken)
                        : _scheduler.EnqueueStream(
                            LLATIA.Core.Ai.Scheduling.InferenceRequest.For(
                                LLATIA.Core.Ai.Scheduling.InferenceClientKind.Chat,
                                LLATIA.Core.Ai.Scheduling.InferencePriority.InteractiveNormal,
                                LLATIA.Core.Ai.Scheduling.InferenceLane.LocalGeneration,
                                label: "chat turn") with
                                {
                                    CorrelationId = conversationId.ToString(),
                                    TimeoutSeconds = 0,
                                },
                            ct2 => _chat.InferStreamAsync(req, ct2),
                            cancellationToken).Stream;
                    await foreach (var token in stream.ConfigureAwait(false))
                    {
                        if (perfTokens == 0) perfSw.Restart();
                        perfTokens++;
                        yield return token;
                    }
                }
                finally
                {
                    if (result is not null) result.FinishReason = _chat.LastFinishReason;
                    LastFinishReason = _chat.LastFinishReason;
                    SetState(_factory.Current is not null ? EngineState.Ready : EngineState.Unloaded);

                    try
                    {
                        if (!cancellationToken.IsCancellationRequested
                            && _perfMemory is { } pm && perfTokens >= pm.MinTokensForSample
                            && perfSw.ElapsedMilliseconds > 0
                            && _lastLoadRequest is { } lr && LoadedModelPath is { } mp)
                        {
                            var tps = perfTokens * 1000.0 / perfSw.ElapsedMilliseconds;
                            var backend = LLATIA.Core.Ai.Loading.NativeBackendRuntimeState.Snapshot.SelectedBackend;
                            pm.Record(System.IO.Path.GetFileName(mp), backend,
                                lr.Config.GpuLayers, lr.Config.MoeCpuLayers, lr.Config.ContextLength, tps);
                        }
                    }
                    catch {                                            }
                }
            }
            finally
            {
                _inferenceGate.Release();
            }
        }

        public void ResetConversation()
        {
            lock (_lastSentCount) { _lastSentCount.Clear(); _warmConversationId = Guid.Empty; }
        }

        public void ForgetConversation(Guid conversationId)
        {
            lock (_lastSentCount)
            {
                _lastSentCount.Remove(conversationId);
                if (_warmConversationId == conversationId) _warmConversationId = Guid.Empty;
            }
        }

        public async Task UnloadAsync(CancellationToken cancellationToken = default)
        {
            await _inferenceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_factory.Current is null) { SetState(EngineState.Unloaded); return; }

                await _factory.UnloadAsync(cancellationToken).ConfigureAwait(false);

                if (_sharedHost is not null) await _sharedHost.UnloadAsync().ConfigureAwait(false);

                ConversationSnapshotCache? snapshots;
                lock (_snapshotGate) { snapshots = _snapshots; }
                snapshots?.Clear();

                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();

                lock (_lastSentCount) { _lastSentCount.Clear(); _warmConversationId = Guid.Empty; }
                LoadedModelPath = null;
                SetState(EngineState.Unloaded);
            }
            finally
            {
                _inferenceGate.Release();
            }
        }

        private LlamaEngineOptions ToEngineOptions(string modelPath, LlamaConfigModel c)
        {
            var kind = LLATIA.Core.Ai.ChatTemplateKind.Auto;
            try { kind = _templates?.EffectiveRenderKind(modelPath) ?? LLATIA.Core.Ai.ChatTemplateKind.Auto; }
            catch {                                                   }
            var formatter = ChatTemplates.FormatterFor(kind);
            var stops = kind == LLATIA.Core.Ai.ChatTemplateKind.Auto
                ? new[] { "<|im_end|>", "<|im_start|>" }
                : System.Linq.Enumerable.ToArray(ChatTemplates.StopTokensFor(kind));

            var a = c.Advanced ?? new LLATIA.Models.LlamaAdvancedOptions();
            return new()
            {
                ModelPath = modelPath,
                ContextSize = (uint)Math.Max(256, c.ContextLength),
                GpuLayerCount = Math.Max(0, c.GpuLayers),
                Threads = c.Threads > 0 ? c.Threads : null,
                BatchSize = Math.Max(1, c.BatchSize),
                FlashAttention = c.UseFlashAttention,
                OffloadKvToGpu = c.OffloadKvCacheToGpu,
                UseMemoryLock = c.KeepModelInMemory,
                UseMemoryMap = c.TryMmap,
                UBatchSize = (uint)Math.Max(1, c.PhysicalBatchSize),
                MaxConcurrentPredictions = (uint)Math.Clamp(c.MaxConcurrentPredictions, 1, 64),
                UnifiedKvCache = c.UnifiedKvCache,
                RopeFreqBase = c.RopeFrequencyBase,
                RopeFreqScale = c.RopeFrequencyScale,
                KCacheType = CacheTypeOrNull(c.KCacheQuantizationType),
                VCacheType = CacheTypeOrNull(c.VCacheQuantizationType),
                MoeCpuLayers = Math.Max(0, c.MoeCpuLayers),

                RopeScalingType         = NullIfAuto(a.RopeScalingType),
                YarnExtrapolationFactor = a.YarnExtrapolationFactor,
                YarnAttentionFactor     = a.YarnAttentionFactor,
                YarnBetaFast            = a.YarnBetaFast,
                YarnBetaSlow            = a.YarnBetaSlow,
                YarnOriginalContext     = a.YarnOriginalContext is > 0 ? (uint)a.YarnOriginalContext.Value : null,

                DefragThreshold            = a.DefragThreshold,
                AttentionType              = NullIfAuto(a.AttentionType),
                PoolingType                = NullIfAuto(a.PoolingType),
                OpOffload                  = a.OpOffload,
                SwaFull                    = a.SwaFull,
                RecurrentRollbackSnapshots = (uint)Math.Max(0, a.RecurrentRollbackSnapshots),
                OutputsMax                 = a.OutputsMax is > 0 ? (uint)a.OutputsMax.Value : null,
                NoPerf                     = a.NoPerf,

                SplitMode    = NullIfAuto(a.SplitMode),
                MainGpu      = Math.Max(0, a.MainGpu),
                TensorSplits = ParseTensorSplits(a.TensorSplits),

                CheckTensors        = a.CheckTensors,
                UseExtraBufferTypes = a.UseExtraBufferTypes,
                NoHostBuffer        = a.NoHostBuffer,
                NoAlloc             = a.NoAlloc,
                LoadMtpLayers       = a.LoadMtpLayers,
                Devices             = SplitList(a.Devices),
                TensorOverrides     = a.TensorOverrides is { Count: > 0 }
                    ? a.TensorOverrides
                        .Where(t => !string.IsNullOrWhiteSpace(t.Pattern) && !string.IsNullOrWhiteSpace(t.BufferType))
                        .Select(t => new LLATIA.Core.Ai.TensorPlacementRule(t.Pattern.Trim(), t.BufferType.Trim()))
                        .ToArray()
                    : null,
                MetadataOverrides   = a.MetadataOverrides is { Count: > 0 }
                    ? a.MetadataOverrides
                        .Where(o => !string.IsNullOrWhiteSpace(o.Key))
                        .Select(o => new LLATIA.Core.Ai.GgufMetadataOverride(o.Key, o.Value ?? string.Empty, o.Kind ?? "str"))
                        .ToArray()
                    : null,

                PromptFormatter = formatter ?? FormatChatMl,
                AntiPrompts = stops
            };
        }


        private ConversationSnapshotCache? _snapshots;
        private readonly object _snapshotGate = new();

        private ConversationSnapshotCache Snapshots
        {
            get
            {
                lock (_snapshotGate)
                {
                    return _snapshots ??= new ConversationSnapshotCache(
                        System.IO.Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                            "LLATIA", "kv-snapshots"),
                        requestConsent: AskToUseDiskAsync);
                }
            }
        }

        private async Task<bool> AskToUseDiskAsync(SnapshotDiskConsentRequest request, CancellationToken ct)
        {
            if (_approvalBroker is null) return false;

            return (await _approvalBroker.RequestApprovalAsync(
                LLATIA.Core.Permissions.ToolPermissionRequest.Create(
                    LLATIA.Core.Permissions.ToolPermissionCategory.FileWrite,
                    "local-model.snapshot", "Store local conversation snapshots on disk", "directory", request.Directory,
                    reason: $"About {request.ProjectedTotalBytes / (1024 * 1024)} MB of local KV cache."), ct).ConfigureAwait(false)).Approved;
        }

        private async Task ParkConversationAsync(Guid conversationId, CancellationToken ct)
        {
            if (_factory.Current is not LlamaSharpEngine engine) return;

            try
            {
                var snapshot = engine.TrySnapshotConversation();
                if (snapshot is null) return;

                var key = conversationId.ToString("N");
                await Snapshots.StoreAsync(key, snapshot, path => engine.TrySnapshotConversationToFile(path), ct)
                    .ConfigureAwait(false);
            }
            catch
            {
            }
        }

        private bool TryResumeConversation(Guid conversationId)
        {
            if (_factory.Current is not LlamaSharpEngine engine) return false;

            try
            {
                var key = conversationId.ToString("N");
                if (!Snapshots.TryTake(
                        key,
                        path => engine.TryRestoreConversationFromFile(path, Array.Empty<ChatMessage>(), 0),
                        out var snapshot))
                {
                    return false;
                }

                if (snapshot is null)
                {
                    return true;
                }

                var restored = engine.TryRestoreConversation(snapshot);
                if (restored)
                {
                    Snapshots.Remove(key);
                }

                return restored;
            }
            catch
            {
                return false;
            }
        }

        private static IReadOnlyList<string>? SplitList(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var parts = text.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 0 ? parts : null;
        }

        private static string? NullIfAuto(string? value)
        {
            var v = (value ?? "").Trim();
            return v.Length == 0 || v.Equals("Auto", StringComparison.OrdinalIgnoreCase) ? null : v;
        }

        private static IReadOnlyList<float>? ParseTensorSplits(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;

            var parts = text.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var result = new List<float>(parts.Length);
            foreach (var part in parts)
            {
                if (!float.TryParse(part, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var value) || value < 0)
                    return null;
                result.Add(value);
            }

            return result.Count > 0 ? result : null;
        }

        private static string? CacheTypeOrNull(string? value)
        {
            var v = (value ?? "").Trim();
            return v.Length == 0 || v.Equals("Auto", StringComparison.OrdinalIgnoreCase)
                ? null
                : v.ToLowerInvariant();
        }

        private void ReportEmbeddedTemplate(string modelPath)
        {
            if (_templates is null) return;
            string? embedded = null;
            try
            {
                embedded = null;
            }
            catch {                                                                                     }
            try { _templates.ReportLoadedModel(modelPath, embedded); } catch {                }
        }

        private static string FormatChatMl(IEnumerable<ChatMessage> messages)
        {
            var sb = new StringBuilder();
            foreach (var m in messages)
            {
                var role = m.Role switch
                {
                    ChatRole.System => "system",
                    ChatRole.Assistant => "assistant",
                    ChatRole.Tool => "tool",
                    _ => "user"
                };
                sb.Append("<|im_start|>").Append(role).Append('\n')
                  .Append(m.Content).Append("<|im_end|>\n");
            }
            sb.Append("<|im_start|>assistant\n");
            return sb.ToString();
        }

        private void SetState(EngineState state)
        {
            if (State == state) return;
            State = state;
            StateChanged?.Invoke(state);
        }
    }
}
