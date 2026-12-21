
using System;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Ai;

namespace LLATIA.Core.Context;

public sealed class EngineConversationSummarizer : IConversationSummarizer
{
    private readonly IAiEngine? _engine;

    public EngineConversationSummarizer(IAiEngine? engine) => _engine = engine;

    public bool IsAvailable => _engine is { IsReady: true };

    public string ModelId => _engine?.ModelId ?? "(none)";

    public async Task<string> SummarizeAsync(string prompt, int maxTokens, CancellationToken ct = default)
    {
        if (_engine is null || string.IsNullOrWhiteSpace(prompt)) return string.Empty;
        var request = new AiChatRequest
        {
            Messages = new[] { new ChatMessage(ChatRole.User, prompt) },
            Sampling = AiSamplingOptions.Default with { MaxTokens = Math.Max(64, maxTokens), Temperature = 0.3f },
            ResetConversation = true,
        };
        return await _engine.CompleteAsync(request, ct).ConfigureAwait(false);
    }
}
