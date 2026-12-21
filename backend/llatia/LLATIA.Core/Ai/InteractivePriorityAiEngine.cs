using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Ai.Resources;

namespace LLATIA.Core.Ai;

public sealed class InteractivePriorityAiEngine : IAiEngine
{
    private readonly IAiEngine _inner;
    private readonly IInteractiveInferenceGate _gate;
    private readonly string _label;

    public InteractivePriorityAiEngine(IAiEngine inner, IInteractiveInferenceGate gate, string label = "background")
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _label = string.IsNullOrWhiteSpace(label) ? "background" : label;
    }

    public AiEngineKind Kind => _inner.Kind;
    public string ModelId => _inner.ModelId;
    public bool IsReady => _inner.IsReady;
    public AiFinishReason LastFinishReason => _inner.LastFinishReason;

    public Task InitializeAsync(CancellationToken cancellationToken = default) => _inner.InitializeAsync(cancellationToken);

    public ValueTask DisposeAsync() => _inner.DisposeAsync();

    public async IAsyncEnumerable<string> InferStreamAsync(
        AiChatRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await _gate.WaitForIdleAsync(_label, cancellationToken).ConfigureAwait(false);

        await foreach (var token in _inner.InferStreamAsync(request, cancellationToken).ConfigureAwait(false))
        {
            yield return token;

            if (_gate.IsInteractiveActive)
                await _gate.WaitForIdleAsync(_label, cancellationToken).ConfigureAwait(false);
        }
    }
}
