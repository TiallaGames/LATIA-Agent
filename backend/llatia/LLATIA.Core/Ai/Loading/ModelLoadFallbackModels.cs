using System;
using System.Collections.Generic;
using System.Linq;
using LLama.Abstractions;
using LLama.Native;
using LLATIA.Core.Events;

namespace LLATIA.Core.Ai.Loading
{
    public enum ModelLoadMode
    {
        CudaOnly = 0,
        AutoFallback = 1,
        CpuOnly = 2,
        CloudFallback = 3,
        OfflineOnly = 4,
    }

    public enum ModelLoadFailureReason
    {
        ModelPathMissing,
        ModelFileInvalid,
        NativeBackendUnavailable,
        CudaUnavailable,
        CudaDriverMismatch,
        VramInsufficient,
        ContextTooLarge,
        GpuLayerUnsupported,
        LoraAdapterInvalid,
        LoraLoadFailed,
        PromptTemplateUnsupported,
        PermissionDenied,
        ModelUnsupported,
        Unknown,
    }

    public enum ModelLoadFallbackStrategy
    {
        RetrySame,
        RetryReducedContext,
        RetryReducedGpuLayers,
        RetryCpu,
        UseCloudProvider,
        EnterOfflineMode,
        RequireUserAction,
    }

    public enum LoraFailurePolicy
    {
        FailWholeLoad = 0,
        LoadBaseWithWarning = 1,
        RequireUserAction = 2,
    }

    public enum NativeBackendKind
    {
        Unknown = 0,
        Cpu = 1,
        Cuda = 2,
    }

    public enum NativeBackendProbeStatus
    {
        Unknown = 0,
        NotRun = 1,
        Succeeded = 2,
        Failed = 3,
        AlreadyLoaded = 4,
    }

    public sealed record ModelLoadPolicy
    {
        public ModelLoadMode Mode { get; init; } = ModelLoadMode.AutoFallback;
        public bool AllowCpuFallback { get; init; } = true;
        public LoraFailurePolicy LoraPolicy { get; init; } = LoraFailurePolicy.FailWholeLoad;
        public int MaxAttempts { get; init; } = 3;
        public int MinFallbackContext { get; init; } = 2048;
    }

    public sealed record ModelLoadAttempt(
        int Number,
        ModelLoadFallbackStrategy Strategy,
        string ModelName,
        int ContextSize,
        int GpuLayers,
        string Backend)
    {
        public string? LoraSummary { get; init; }
        public DateTimeOffset StartedUtc { get; init; } = DateTimeOffset.UtcNow;
    }

    public sealed record ModelLoadAttemptResult(
        ModelLoadAttempt Attempt,
        bool Success,
        ModelLoadFailureReason Reason,
        string RedactedError,
        TimeSpan Duration,
        ModelLoadFallbackDecision? NextDecision);

    public sealed record ModelLoadFallbackDecision(
        ModelLoadFallbackStrategy Strategy,
        string Reason,
        int? NextContextSize = null,
        int? NextGpuLayers = null);

    public sealed record ModelLoadDiagnostic(
        ModelLoadFailureReason Reason,
        string Message,
        string FixHint);

    public sealed record ModelLoadRecoveryAction(string Label, ModelLoadFallbackStrategy Strategy);

    public sealed record NativeBackendProbeSnapshot
    {
        public NativeBackendProbeStatus Status { get; init; } = NativeBackendProbeStatus.NotRun;
        public ModelLoadMode Policy { get; init; } = ModelLoadMode.AutoFallback;
        public NativeBackendKind DesiredBackend { get; init; } = NativeBackendKind.Cuda;
        public NativeBackendKind SelectedBackend { get; init; } = NativeBackendKind.Unknown;
        public bool CudaUsable { get; init; }
        public bool FallbackAllowed { get; init; } = true;
        public bool FallbackUsed { get; init; }
        public ModelLoadFailureReason FailureReason { get; init; } = ModelLoadFailureReason.Unknown;
        public string RedactedReason { get; init; } = "";
        public string RecoveryHint { get; init; } = "";
        public DateTimeOffset CheckedUtc { get; init; } = DateTimeOffset.UtcNow;

        public string Summary => Status switch
        {
            NativeBackendProbeStatus.Succeeded => SelectedBackend == NativeBackendKind.Cuda
                ? "CUDA backend is selected."
                : FallbackUsed ? "CPU backend selected after fallback." : "CPU backend is selected.",
            NativeBackendProbeStatus.AlreadyLoaded => $"Native backend already loaded ({SelectedBackend}).",
            NativeBackendProbeStatus.Failed => $"Backend probe failed ({FailureReason}).",
            _ => "Backend probe has not run yet.",
        };
    }

    public static class NativeBackendRuntimeState
    {
        private static readonly object Gate = new();
        private static NativeBackendProbeSnapshot _snapshot = new();

        public static NativeBackendProbeSnapshot Snapshot
        {
            get { lock (Gate) return _snapshot; }
        }

        public static void Set(NativeBackendProbeSnapshot snapshot)
        {
            lock (Gate) _snapshot = snapshot ?? new NativeBackendProbeSnapshot();
        }
    }

    public static class NativeBackendPolicy
    {
        public static ModelLoadMode ParseMode(string? value) =>
            Enum.TryParse<ModelLoadMode>(value, true, out var mode) ? mode : ModelLoadMode.AutoFallback;

        public static NativeBackendKind DesiredBackend(ModelLoadMode mode) =>
            mode is ModelLoadMode.CpuOnly or ModelLoadMode.OfflineOnly ? NativeBackendKind.Cpu : NativeBackendKind.Cuda;

        public static bool AllowsNativeFallback(ModelLoadMode mode) =>
            mode is ModelLoadMode.AutoFallback or ModelLoadMode.CloudFallback;

        public static bool AllowsCpuRetry(ModelLoadMode mode) =>
            mode is ModelLoadMode.AutoFallback or ModelLoadMode.CloudFallback or ModelLoadMode.CpuOnly;

        public static bool IsRetryableLocalFailure(ModelLoadFailureReason reason) =>
            reason is ModelLoadFailureReason.CudaUnavailable
                or ModelLoadFailureReason.CudaDriverMismatch
                or ModelLoadFailureReason.VramInsufficient
                or ModelLoadFailureReason.ContextTooLarge
                or ModelLoadFailureReason.GpuLayerUnsupported
                or ModelLoadFailureReason.Unknown;
    }

    public static class ModelLoadFailureClassifier
    {
        public static ModelLoadFailureReason Classify(Exception exception)
        {
            var text = $"{exception.GetType().Name} {exception.Message}".ToLowerInvariant();
            if (exception is System.IO.FileNotFoundException or System.IO.DirectoryNotFoundException
                || text.Contains("no such file")
                || (text.Contains("not found") && text.Contains(".gguf")))
                return ModelLoadFailureReason.ModelPathMissing;
            if (exception is DllNotFoundException || text.Contains("dllnotfound") || text.Contains("native library"))
                return ModelLoadFailureReason.NativeBackendUnavailable;
            if (text.Contains("driver") && text.Contains("cuda"))
                return ModelLoadFailureReason.CudaDriverMismatch;
            if (text.Contains("cuda") || text.Contains("cublas") || text.Contains("cudart"))
                return ModelLoadFailureReason.CudaUnavailable;
            if (text.Contains("out of memory") || text.Contains("oom") || (text.Contains("alloc") && text.Contains("buffer")))
                return ModelLoadFailureReason.VramInsufficient;
            if (text.Contains("n_ctx") || (text.Contains("context") && (text.Contains("too large") || text.Contains("exceed"))))
                return ModelLoadFailureReason.ContextTooLarge;
            if (text.Contains("gpu layer") || text.Contains("n_gpu_layers"))
                return ModelLoadFailureReason.GpuLayerUnsupported;
            if (text.Contains("lora") && (text.Contains("invalid") || text.Contains("magic")))
                return ModelLoadFailureReason.LoraAdapterInvalid;
            if (text.Contains("lora"))
                return ModelLoadFailureReason.LoraLoadFailed;
            if (text.Contains("unsupported") && (text.Contains("model") || text.Contains("architecture")))
                return ModelLoadFailureReason.ModelUnsupported;
            if (text.Contains("magic") || (text.Contains("gguf") && text.Contains("invalid")))
                return ModelLoadFailureReason.ModelFileInvalid;
            if (exception is UnauthorizedAccessException)
                return ModelLoadFailureReason.PermissionDenied;
            return ModelLoadFailureReason.Unknown;
        }
    }

    public static class NativeBackendConfigurator
    {
        public static NativeBackendProbeSnapshot Configure(ModelLoadMode mode, Action<string>? log = null)
        {
            if (LlamaServerEngine.IsExecutableAvailable)
                return Store(ProbeConfigured(mode), log);
            var desired = NativeBackendPolicy.DesiredBackend(mode);
            var allowFallback = NativeBackendPolicy.AllowsNativeFallback(mode);
            var checkedUtc = DateTimeOffset.UtcNow;

            try
            {
                if (NativeLibraryConfig.LLama.LibraryHasLoaded)
                {
                    var loaded = SafeLoadedKind();
                    return Store(new NativeBackendProbeSnapshot
                    {
                        Status = NativeBackendProbeStatus.AlreadyLoaded,
                        Policy = mode,
                        DesiredBackend = desired,
                        SelectedBackend = loaded,
                        CudaUsable = loaded == NativeBackendKind.Cuda,
                        FallbackAllowed = allowFallback,
                        FallbackUsed = desired == NativeBackendKind.Cuda && loaded == NativeBackendKind.Cpu,
                        CheckedUtc = checkedUtc,
                        RecoveryHint = "Restart the app to apply a different native backend policy."
                    }, log);
                }

                NativeLibraryConfig.All
                    .WithCuda(true)
                    .WithAutoFallback(true)
                    .SkipCheck(false);

#if DEBUG
                NativeLibraryConfig.All.WithLogCallback((level, message) =>
                    System.Diagnostics.Debug.Write($"[llama.cpp] {NormalizeNativeLevel(level, message)}: {message}"));
#endif

                return Store(ProbeConfigured(mode), log);
            }
            catch (Exception ex)
            {
                return Store(Failure(mode, desired, allowFallback, ex, checkedUtc), log);
            }
        }

        public static NativeBackendProbeSnapshot ProbeConfigured(ModelLoadMode mode)
        {
            var desired = NativeBackendPolicy.DesiredBackend(mode);
            var allowFallback = NativeBackendPolicy.AllowsNativeFallback(mode);
            var checkedUtc = DateTimeOffset.UtcNow;
            if (LlamaServerEngine.IsExecutableAvailable)
                return new NativeBackendProbeSnapshot
                {
                    Status = NativeBackendProbeStatus.Succeeded,
                    Policy = mode,
                    DesiredBackend = desired,
                    SelectedBackend = desired == NativeBackendKind.Cpu ? NativeBackendKind.Cpu : NativeBackendKind.Unknown,
                    FallbackAllowed = allowFallback,
                    CheckedUtc = checkedUtc,
                    RecoveryHint = "llama-server is available. CPU/GPU availability is checked when the model is loaded."
                };
            try
            {
                if (NativeLibraryConfig.LLama.LibraryHasLoaded)
                {
                    var loaded = SafeLoadedKind();
                    return new NativeBackendProbeSnapshot
                    {
                        Status = NativeBackendProbeStatus.AlreadyLoaded,
                        Policy = mode,
                        DesiredBackend = desired,
                        SelectedBackend = loaded,
                        CudaUsable = loaded == NativeBackendKind.Cuda,
                        FallbackAllowed = allowFallback,
                        FallbackUsed = desired == NativeBackendKind.Cuda && loaded == NativeBackendKind.Cpu,
                        CheckedUtc = checkedUtc,
                        RecoveryHint = "Restart the app to apply a different native backend policy."
                    };
                }

                if (!NativeLibraryConfig.LLama.DryRun(out var llama) || llama is null)
                {
                    throw new DllNotFoundException("The llama.cpp native backend could not be loaded.");
                }
                var selected = KindFromLibrary(llama);
                return new NativeBackendProbeSnapshot
                {
                    Status = NativeBackendProbeStatus.Succeeded,
                    Policy = mode,
                    DesiredBackend = desired,
                    SelectedBackend = selected,
                    CudaUsable = selected == NativeBackendKind.Cuda,
                    FallbackAllowed = allowFallback,
                    FallbackUsed = desired == NativeBackendKind.Cuda && selected == NativeBackendKind.Cpu,
                    CheckedUtc = checkedUtc,
                    RecoveryHint = selected == NativeBackendKind.Cuda
                        ? "CUDA is available for local model loading."
                        : "CPU backend is available; GPU acceleration is not currently selected."
                };
            }
            catch (Exception ex)
            {
                return Failure(mode, desired, allowFallback, ex, checkedUtc);
            }
        }

        private static NativeBackendProbeSnapshot Store(NativeBackendProbeSnapshot snapshot, Action<string>? log)
        {
            NativeBackendRuntimeState.Set(snapshot);
            try { log?.Invoke(snapshot.Summary); } catch { }
            return snapshot;
        }

        private static NativeBackendProbeSnapshot Failure(
            ModelLoadMode mode,
            NativeBackendKind desired,
            bool allowFallback,
            Exception ex,
            DateTimeOffset checkedUtc)
        {
            var reason = ModelLoadFailureClassifier.Classify(ex);
            return new NativeBackendProbeSnapshot
            {
                Status = NativeBackendProbeStatus.Failed,
                Policy = mode,
                DesiredBackend = desired,
                SelectedBackend = NativeBackendKind.Unknown,
                CudaUsable = false,
                FallbackAllowed = allowFallback,
                FailureReason = reason,
                RedactedReason = $"{ex.GetType().Name}: {Clip(Agents.SecretRedactor.Redact(ex.Message) ?? ex.Message)}",
                RecoveryHint = reason switch
                {
                    ModelLoadFailureReason.CudaUnavailable => "Use Automatic/CPU safe mode, or update the NVIDIA driver.",
                    ModelLoadFailureReason.CudaDriverMismatch => "Update the NVIDIA driver, or use CPU safe mode.",
                    ModelLoadFailureReason.NativeBackendUnavailable => "Verify the LLamaSharp native backend files are present.",
                    _ => "Use CPU safe mode or review the native backend installation."
                },
                CheckedUtc = checkedUtc
            };
        }

        internal static LLamaLogLevel NormalizeNativeLevel(LLamaLogLevel level, string message)
        {
            if (level != LLamaLogLevel.Error || string.IsNullOrEmpty(message))
                return level;

            return IsAbortNoise(message) ? LLamaLogLevel.Info : level;
        }

        private static bool IsAbortNoise(string message) =>
            message.Contains("ret = 2", StringComparison.Ordinal)
            || message.Contains("compute status: 1", StringComparison.Ordinal)
            || (message.Contains("ggml_backend_sched_graph_compute_async", StringComparison.Ordinal)
                && message.Contains("error 1", StringComparison.Ordinal));

        private static NativeBackendKind SafeLoadedKind()
        {
            try { return KindFromLibrary(NativeApi.GetLoadedNativeLibrary(NativeLibraryName.LLama)); }
            catch { return NativeBackendKind.Unknown; }
        }

        private static NativeBackendKind KindFromLibrary(INativeLibrary? library)
        {
            try
            {
                var metadata = library?.Metadata;
                if (metadata?.UseCuda == true) return NativeBackendKind.Cuda;
                if (library is not null) return NativeBackendKind.Cpu;
            }
            catch { }
            return NativeBackendKind.Unknown;
        }

        private static string Clip(string value) => value.Length <= 180 ? value : value[..180] + "...";
    }

    public interface IModelLoadFallbackService
    {
        ModelLoadPolicy Policy { get; }
        ModelLoadFailureReason Classify(Exception exception);
        ModelLoadFallbackDecision? PlanNext(ModelLoadFailureReason reason, int attemptNumber, int currentContext, int currentGpuLayers);
        ModelLoadDiagnostic Describe(ModelLoadFailureReason reason);

        void RecordAttemptStarted(ModelLoadAttempt attempt);
        void RecordAttempt(ModelLoadAttemptResult result);
        void RecordRecovered(string modelName, int attempts);
        void RecordCloudFallback(string modelName, int attempts);
        void RecordOffline();

        IReadOnlyList<ModelLoadAttemptResult> RecentAttempts { get; }
        NativeBackendProbeSnapshot BackendStatus { get; }
        NativeBackendProbeSnapshot RecheckBackend();
        string StatusSummary { get; }
        event Action? Changed;
    }

    public sealed class ModelLoadFallbackService : IModelLoadFallbackService
    {
        private readonly object _gate = new();
        private readonly List<ModelLoadAttemptResult> _recent = new();
        private readonly Func<ModelLoadPolicy>? _policyProvider;
        private readonly IDomainEventBus? _bus;
        private string _status = "no load attempted yet";
        private NativeBackendProbeSnapshot _backend = NativeBackendRuntimeState.Snapshot;

        public ModelLoadFallbackService(Func<ModelLoadPolicy>? policyProvider = null, IDomainEventBus? bus = null)
        {
            _policyProvider = policyProvider;
            _bus = bus;
        }

        public event Action? Changed;

        public ModelLoadPolicy Policy
        {
            get
            {
                try { return _policyProvider?.Invoke() ?? new ModelLoadPolicy(); }
                catch { return new ModelLoadPolicy(); }
            }
        }

        public IReadOnlyList<ModelLoadAttemptResult> RecentAttempts { get { lock (_gate) return _recent.ToList(); } }
        public NativeBackendProbeSnapshot BackendStatus { get { lock (_gate) return _backend; } }
        public string StatusSummary { get { lock (_gate) return _status; } }

        public ModelLoadFailureReason Classify(Exception exception) => ModelLoadFailureClassifier.Classify(exception);

        public ModelLoadFallbackDecision? PlanNext(ModelLoadFailureReason reason, int attemptNumber, int currentContext, int currentGpuLayers)
        {
            var policy = Policy;
            if (attemptNumber >= policy.MaxAttempts) return null;
            if (!NativeBackendPolicy.IsRetryableLocalFailure(reason)) return null;

            return policy.Mode switch
            {
                ModelLoadMode.CudaOnly or ModelLoadMode.OfflineOnly => null,
                ModelLoadMode.CpuOnly => null,
                ModelLoadMode.AutoFallback or ModelLoadMode.CloudFallback => PlanAuto(policy, reason, currentContext, currentGpuLayers),
                _ => null
            };
        }

        private static ModelLoadFallbackDecision? PlanAuto(ModelLoadPolicy policy, ModelLoadFailureReason reason, int currentContext, int currentGpuLayers)
        {
            var allowCpu = NativeBackendPolicy.AllowsCpuRetry(policy.Mode) || policy.AllowCpuFallback;

            if (reason is ModelLoadFailureReason.VramInsufficient or ModelLoadFailureReason.ContextTooLarge
                && currentContext > policy.MinFallbackContext)
            {
                return new ModelLoadFallbackDecision(
                    ModelLoadFallbackStrategy.RetryReducedContext,
                    $"Halving the context window to relieve memory pressure ({reason}).",
                    NextContextSize: Math.Max(policy.MinFallbackContext, currentContext / 2),
                    NextGpuLayers: currentGpuLayers);
            }

            if (currentGpuLayers <= 0) return null;
            if (reason is not (ModelLoadFailureReason.VramInsufficient
                or ModelLoadFailureReason.CudaUnavailable
                or ModelLoadFailureReason.CudaDriverMismatch
                or ModelLoadFailureReason.GpuLayerUnsupported
                or ModelLoadFailureReason.Unknown)) return null;

            var cudaBackendBroken = reason is ModelLoadFailureReason.CudaUnavailable or ModelLoadFailureReason.CudaDriverMismatch;
            var nextLayers = allowCpu && cudaBackendBroken
                ? 0
                : Math.Max(allowCpu ? 0 : 1, currentGpuLayers / 2);
            if (nextLayers == 0 && !allowCpu) return null;

            return new ModelLoadFallbackDecision(
                nextLayers == 0 ? ModelLoadFallbackStrategy.RetryCpu : ModelLoadFallbackStrategy.RetryReducedGpuLayers,
                nextLayers == 0 ? "Retrying on CPU (allowed by policy)." : $"Halving GPU offload ({reason}).",
                NextContextSize: currentContext,
                NextGpuLayers: nextLayers);
        }

        public ModelLoadDiagnostic Describe(ModelLoadFailureReason reason) => reason switch
        {
            ModelLoadFailureReason.ModelPathMissing => new(reason, "The model file was not found.", "Re-pick the GGUF in the Model Library."),
            ModelLoadFailureReason.ModelFileInvalid => new(reason, "The file is not a valid GGUF model.", "Re-download the model; the file may be corrupt."),
            ModelLoadFailureReason.NativeBackendUnavailable => new(reason, "The native inference backend could not load.", "Reinstall the app or verify the LLamaSharp backend files exist."),
            ModelLoadFailureReason.CudaUnavailable => new(reason, "CUDA is unavailable on this machine.", "Use Automatic/CPU safe mode, or update the NVIDIA driver."),
            ModelLoadFailureReason.CudaDriverMismatch => new(reason, "The CUDA driver does not match the runtime.", "Update the NVIDIA driver, or use CPU safe mode."),
            ModelLoadFailureReason.VramInsufficient => new(reason, "Not enough free VRAM for these settings.", "Lower context size or GPU layers, or pick a smaller quantization."),
            ModelLoadFailureReason.ContextTooLarge => new(reason, "The context window is too large for this model/hardware.", "Lower the context size."),
            ModelLoadFailureReason.GpuLayerUnsupported => new(reason, "The GPU layer setting is not supported here.", "Lower GPU layers, or use CPU safe mode."),
            ModelLoadFailureReason.LoraAdapterInvalid => new(reason, "The LoRA adapter file is invalid.", "Re-export or remove the adapter."),
            ModelLoadFailureReason.LoraLoadFailed => new(reason, "The LoRA adapter failed to load.", "Fix the adapter, or load the base model according to your LoRA policy."),
            ModelLoadFailureReason.PermissionDenied => new(reason, "The file could not be read.", "Check file/folder permissions."),
            ModelLoadFailureReason.ModelUnsupported => new(reason, "This model architecture is not supported by the current backend.", "Try a supported GGUF build or update the inference backend."),
            _ => new(reason, "The model failed to load.", "Check the model file and settings, then retry."),
        };

        public void RecordAttemptStarted(ModelLoadAttempt attempt)
        {
            lock (_gate) _status = $"loading ({attempt.ModelName}, attempt {attempt.Number}, {attempt.Backend})";
            Publish(new ModelLoadAttemptStarted(attempt.Number, attempt.ModelName, attempt.ContextSize, attempt.GpuLayers) { Source = "ModelLoad" });
            Notify();
        }

        public void RecordAttempt(ModelLoadAttemptResult result)
        {
            lock (_gate)
            {
                _recent.Insert(0, result);
                if (_recent.Count > 12) _recent.RemoveAt(_recent.Count - 1);
                _status = result.Success
                    ? $"loaded ({result.Attempt.ModelName}, attempt {result.Attempt.Number})"
                    : result.NextDecision is null
                        ? $"failed - needs attention ({result.Reason})"
                        : $"retrying ({result.NextDecision.Strategy})";
            }

            Publish(new ModelLoadAttemptCompleted(result.Attempt.Number, result.Success, result.Reason, result.Duration.TotalMilliseconds)
            {
                Source = "ModelLoad",
                Severity = result.Success ? DomainEventSeverity.Info : DomainEventSeverity.Warning
            });
            if (!result.Success && result.NextDecision is { } next)
            {
                Publish(new ModelLoadFallbackSelected(next.Strategy, result.Reason) { Source = "ModelLoad", Severity = DomainEventSeverity.Warning });
                Publish(new NativeBackendFallbackStarted(next.Strategy, result.Reason) { Source = "ModelLoad", Severity = DomainEventSeverity.Warning });
            }
            if (!result.Success && result.NextDecision is null)
                Publish(new ModelLoadFailed(result.Reason, result.Attempt.Number) { Source = "ModelLoad", Severity = DomainEventSeverity.Error });
            Notify();
        }

        public void RecordRecovered(string modelName, int attempts)
        {
            lock (_gate) _status = $"loaded after fallback ({modelName}, {attempts} attempt(s))";
            Publish(new ModelLoadRecovered(attempts) { Source = "ModelLoad" });
            Publish(new NativeBackendFallbackCompleted(ModelLoadFallbackStrategy.RetryCpu, attempts) { Source = "ModelLoad" });
            Notify();
        }

        public void RecordCloudFallback(string modelName, int attempts)
        {
            lock (_gate) _status = $"using cloud fallback after local load failed ({modelName}, {attempts} attempt(s))";
            Publish(new ModelLoadCloudFallbackActivated(attempts) { Source = "ModelLoad", Severity = DomainEventSeverity.Warning });
            Notify();
        }

        public void RecordOffline()
        {
            lock (_gate) _status = "offline mode - no local model (non-model features remain usable)";
            Publish(new ModelOfflineModeEntered() { Source = "ModelLoad", Severity = DomainEventSeverity.Warning });
            Notify();
        }

        public NativeBackendProbeSnapshot RecheckBackend()
        {
            var policy = Policy;
            Publish(new NativeBackendProbeStarted(policy.Mode) { Source = "ModelLoad" });
            var snap = NativeBackendConfigurator.ProbeConfigured(policy.Mode);
            lock (_gate) _backend = snap;
            NativeBackendRuntimeState.Set(snap);
            Publish(new NativeBackendProbeCompleted(
                snap.Policy, snap.DesiredBackend, snap.SelectedBackend, snap.FallbackUsed, snap.FailureReason)
            {
                Source = "ModelLoad",
                Severity = snap.Status == NativeBackendProbeStatus.Failed ? DomainEventSeverity.Warning : DomainEventSeverity.Info
            });
            if (snap.Status == NativeBackendProbeStatus.Failed)
                Publish(new NativeBackendProbeFailed(snap.Policy, snap.FailureReason) { Source = "ModelLoad", Severity = DomainEventSeverity.Warning });
            Notify();
            return snap;
        }

        private void Publish(DomainEvent evt)
        {
            try { _bus?.Publish(evt); } catch { }
        }

        private void Notify()
        {
            try { Changed?.Invoke(); } catch { }
        }
    }

    public sealed record ModelLoadAttemptStarted(int Attempt, string ModelName, int ContextSize, int GpuLayers) : DomainEvent
    {
        public override string EventName => "modelload.attempt.started";
        public override string Summary => $"Model load attempt {Attempt}: {ModelName} (ctx {ContextSize}, layers {GpuLayers})";
    }

    public sealed record ModelLoadAttemptCompleted(int Attempt, bool Success, ModelLoadFailureReason Reason, double DurationMs) : DomainEvent
    {
        public override string EventName => "modelload.attempt.completed";
        public override string Summary => Success
            ? $"Model load attempt {Attempt} succeeded in {DurationMs:0} ms"
            : $"Model load attempt {Attempt} failed ({Reason}) in {DurationMs:0} ms";
    }

    public sealed record ModelLoadFallbackSelected(ModelLoadFallbackStrategy Strategy, ModelLoadFailureReason Reason) : DomainEvent
    {
        public override string EventName => "modelload.fallback.selected";
        public override string Summary => $"Model load fallback selected: {Strategy} (after {Reason})";
    }

    public sealed record ModelLoadFailed(ModelLoadFailureReason Reason, int Attempts) : DomainEvent
    {
        public override string EventName => "modelload.failed";
        public override string Summary => $"Model load failed after {Attempts} attempt(s): {Reason}";
    }

    public sealed record ModelLoadRecovered(int Attempts) : DomainEvent
    {
        public override string EventName => "modelload.recovered";
        public override string Summary => $"Model load recovered via fallback ({Attempts} attempt(s))";
    }

    public sealed record ModelOfflineModeEntered() : DomainEvent
    {
        public override string EventName => "modelload.offline";
        public override string Summary => "Offline mode entered - no local model; non-model features remain usable";
    }

    public sealed record ModelLoadCloudFallbackActivated(int Attempts) : DomainEvent
    {
        public override string EventName => "backend.fallback.completed";
        public override string Summary => $"Cloud fallback activated after {Attempts} local attempt(s)";
    }

    public sealed record NativeBackendProbeStarted(ModelLoadMode Policy) : DomainEvent
    {
        public override string EventName => "backend.probe.started";
        public override string Summary => $"Native backend probe started ({Policy})";
    }

    public sealed record NativeBackendProbeCompleted(
        ModelLoadMode Policy,
        NativeBackendKind Desired,
        NativeBackendKind Selected,
        bool FallbackUsed,
        ModelLoadFailureReason Reason) : DomainEvent
    {
        public override string EventName => "backend.probe.completed";
        public override string Summary => $"Native backend probe completed: {Desired} -> {Selected}{(FallbackUsed ? " (fallback)" : "")}{(Reason == ModelLoadFailureReason.Unknown ? "" : $" ({Reason})")}";
    }

    public sealed record NativeBackendProbeFailed(ModelLoadMode Policy, ModelLoadFailureReason Reason) : DomainEvent
    {
        public override string EventName => "backend.probe.failed";
        public override string Summary => $"Native backend probe failed ({Policy}, {Reason})";
    }

    public sealed record NativeBackendFallbackStarted(ModelLoadFallbackStrategy Strategy, ModelLoadFailureReason Reason) : DomainEvent
    {
        public override string EventName => "backend.fallback.started";
        public override string Summary => $"Backend fallback started: {Strategy} after {Reason}";
    }

    public sealed record NativeBackendFallbackCompleted(ModelLoadFallbackStrategy Strategy, int Attempts) : DomainEvent
    {
        public override string EventName => "backend.fallback.completed";
        public override string Summary => $"Backend fallback completed: {Strategy} after {Attempts} attempt(s)";
    }

    public sealed record NativeBackendFallbackFailed(ModelLoadFallbackStrategy Strategy, ModelLoadFailureReason Reason) : DomainEvent
    {
        public override string EventName => "backend.fallback.failed";
        public override string Summary => $"Backend fallback failed: {Strategy} after {Reason}";
    }
}
