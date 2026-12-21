
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Ai;

public sealed class NullAiEngine : IAiEngine
{
    public AiEngineKind Kind => AiEngineKind.Cloud;
    public string ModelId => "(none)";
    public bool IsReady => false;
    public AiFinishReason LastFinishReason => AiFinishReason.EndOfSequence;

    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public async IAsyncEnumerable<string> InferStreamAsync(
        AiChatRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        yield break;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
