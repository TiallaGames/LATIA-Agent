
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Ai.Contexts;
using LLATIA.Core.Ai.Resources;

namespace LLATIA.Core.Ai;

public sealed class SharedWeightsAiEngine : IAiEngine
{
    private readonly SharedModelHost _host;
    private readonly IAiContextPool? _pool;
    private readonly IInferenceResourceBudgetService? _resources;
    private readonly InferenceResourceClass _resourceClass;
    private readonly string _resourceLabel;
    private readonly uint? _contextTokenCap;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile AiFinishReason _lastFinishReason = AiFinishReason.Unknown;
    private volatile bool _disposed;

    public SharedWeightsAiEngine(SharedModelHost host, IAiContextPool? pool = null,
        IInferenceResourceBudgetService? resources = null,
        InferenceResourceClass resourceClass = InferenceResourceClass.LocalAgenticContext,
        string resourceLabel = "shared-weights",
        uint? contextTokenCap = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _pool = pool;
        _resources = resources;
        _resourceClass = resourceClass;
        _resourceLabel = string.IsNullOrWhiteSpace(resourceLabel) ? "shared-weights" : resourceLabel;
        _contextTokenCap = contextTokenCap;
    }

    private LlamaEngineOptions CapContext(LlamaEngineOptions options)
        => _contextTokenCap is { } cap && options.ContextSize > cap
            ? options with { ContextSize = cap }
            : options;

    public AiEngineKind Kind => AiEngineKind.Local;

    public string ModelId =>
        _host.CurrentOptions?.ModelPath is { Length: > 0 } p ? Path.GetFileNameWithoutExtension(p) : "(shared: none)";

    public bool IsReady => _host.IsLoaded;

    public AiFinishReason LastFinishReason => _lastFinishReason;

    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public async IAsyncEnumerable<string> InferStreamAsync(
        AiChatRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var options = _host.CurrentOptions;
        if (!_host.IsLoaded || options is null)
        {
            _lastFinishReason = AiFinishReason.EndOfSequence;
            yield break;
        }

        options = CapContext(options);

        var (admitted, resourceLease) = TryAcquireResourceLease(options);
        if (!admitted)
        {
            _lastFinishReason = AiFinishReason.Error;
            yield break;
        }

        var gateHeld = false;
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            gateHeld = true;

            if (_pool is not null && _pool.Policy.Enabled)
            {
                AiContextLease? lease = null;
                try
                {
                    lease = await _pool.RentAsync(BuildPoolKey(options), async ct =>
                    {
                        var built = new LlamaServerEngine(options, _host);
                        try { await built.InitializeAsync(ct).ConfigureAwait(false); }
                        catch { await built.DisposeAsync().ConfigureAwait(false); throw; }
                        return built;
                    }, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    _lastFinishReason = AiFinishReason.Error;
                }

                if (lease is null) yield break;

                var pooledRequest = request with { ResetConversation = true };
                Exception? error = null;
                var source = lease.Engine.InferStreamAsync(pooledRequest, cancellationToken).GetAsyncEnumerator(cancellationToken);
                try
                {
                    while (true)
                    {
                        var moved = false;
                        string? token = null;
                        try
                        {
                            moved = await source.MoveNextAsync().ConfigureAwait(false);
                            if (moved) token = source.Current;
                        }
                        catch (Exception ex) { error = ex; }
                        if (error is not null || !moved) break;
                        yield return token!;
                    }
                    if (error is null) _lastFinishReason = lease.Engine.LastFinishReason;
                }
                finally
                {
                    try { await source.DisposeAsync().ConfigureAwait(false); } catch { }
                    if (error is not null)
                    {
                        lease.MarkFaulted();
                        _lastFinishReason = AiFinishReason.Error;
                    }
                    await lease.DisposeAsync().ConfigureAwait(false);
                }
                if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
                yield break;
            }

            LlamaServerEngine? engine = null;
            try
            {
                engine = new LlamaServerEngine(options, _host);
                await engine.InitializeAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (engine is not null) await engine.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            catch
            {
                if (engine is not null) await engine.DisposeAsync().ConfigureAwait(false);
                engine = null;
                _lastFinishReason = AiFinishReason.Error;
            }

            if (engine is null) yield break;

            try
            {
                await foreach (var token in engine.InferStreamAsync(request, cancellationToken).ConfigureAwait(false))
                    yield return token;
                _lastFinishReason = engine.LastFinishReason;
            }
            finally
            {
                await engine.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            if (gateHeld) _gate.Release();
            resourceLease?.Dispose();
        }
    }

    private static AiContextPoolKey BuildPoolKey(LlamaEngineOptions o) => AiContextPoolKey.From(
        o.ModelPath, o.ContextSize, o.BatchSize, o.UBatchSize, o.GpuLayerCount,
        o.FlashAttention, o.OffloadKvToGpu, KvKey(o), o.LoraAdapterPath, o.LoraScale);

    private static string KvKey(LlamaEngineOptions o)
    {
        var k = string.IsNullOrWhiteSpace(o.KCacheType) ? o.KvCacheType : o.KCacheType;
        var v = string.IsNullOrWhiteSpace(o.VCacheType) ? o.KvCacheType : o.VCacheType;
        return $"{k ?? ""}/{v ?? ""}";
    }

    private (bool Admitted, IDisposable? Lease) TryAcquireResourceLease(LlamaEngineOptions options)
    {
        if (_resources is null) return (true, null);
        try
        {
            var (decision, lease) = _resources.TryAdmit(new InferenceResourceRequest(_resourceClass)
            {
                ContextTokens = options.ContextSize > int.MaxValue ? int.MaxValue : (int)options.ContextSize,
                ModelFileBytes = SafeFileBytes(options.ModelPath),
                GpuLayerCount = options.GpuLayerCount,
                IsInteractive = _resourceClass is not InferenceResourceClass.BackgroundCpuTask,
                LocalOnly = true,
                Label = _resourceLabel,
            });

            if (decision is { AdvisoryOnly: false } &&
                decision.Kind is InferenceAdmissionKind.Queue
                               or InferenceAdmissionKind.Reject
                               or InferenceAdmissionKind.RequireLowerContext
                               or InferenceAdmissionKind.RequireModelReload
                               or InferenceAdmissionKind.Unavailable)
            {
                lease.Dispose();
                return (false, null);
            }
            return (true, lease);
        }
        catch
        {
            return (true, null);
        }
    }

    private static long? SafeFileBytes(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var f = new FileInfo(path);
            return f.Exists ? f.Length : null;
        }
        catch { return null; }
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed) return ValueTask.CompletedTask;
        _disposed = true;
        _gate.Dispose();
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }
}
