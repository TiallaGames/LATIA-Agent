using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Ai;

namespace LLATIA.Core.Persona;

public enum PersonaSystemPromptMode
{
    Override = 0,

    FillIfEmpty = 1,

    Prepend = 2
}

public sealed record PromptInterceptorOptions
{
    public PersonaSystemPromptMode SystemPromptMode { get; init; } = PersonaSystemPromptMode.Override;

    public bool BoundRequestSystemPrompt { get; init; } = true;
}

public sealed class PromptPipelineInterceptor : IAiEngine
{
    private readonly Func<IAiEngine> _inner;
    private readonly IPersonaService _persona;
    private readonly PromptInterceptorOptions _options;

    public PromptPipelineInterceptor(
        Func<IAiEngine> innerProvider, IPersonaService persona, PromptInterceptorOptions? options = null)
    {
        _inner = innerProvider ?? throw new ArgumentNullException(nameof(innerProvider));
        _persona = persona ?? throw new ArgumentNullException(nameof(persona));
        _options = options ?? new PromptInterceptorOptions();
    }

    public PromptPipelineInterceptor(
        IAiEngine inner, IPersonaService persona, PromptInterceptorOptions? options = null)
        : this(() => inner, persona, options) { }

    public AiEngineKind Kind => _inner().Kind;
    public string ModelId => _inner().ModelId;
    public bool IsReady => _inner().IsReady;

    public AiFinishReason LastFinishReason => _inner().LastFinishReason;

    public Task InitializeAsync(CancellationToken cancellationToken = default) => _inner().InitializeAsync(cancellationToken);

    public IAsyncEnumerable<string> InferStreamAsync(AiChatRequest request, CancellationToken cancellationToken = default)
        => _inner().InferStreamAsync(Enrich(request), cancellationToken);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private AiChatRequest Enrich(AiChatRequest request)
        => request with { SystemPrompt = ResolveSystemPrompt(request.SystemPrompt) };

    private string? ResolveSystemPrompt(string? existing)
    {
        var persona = _persona.ComposeSystemPrompt();
        var hasPersona = !string.IsNullOrWhiteSpace(persona);
        var hasExisting = !string.IsNullOrWhiteSpace(existing);

        return _options.SystemPromptMode switch
        {
            PersonaSystemPromptMode.FillIfEmpty => hasExisting ? existing : (hasPersona ? persona : null),
            PersonaSystemPromptMode.Prepend => hasPersona
                ? (hasExisting ? persona + "\n\n" + BoundRequestSystem(existing, "chat-request") : persona)
                : existing,
            _ => hasPersona ? persona : existing
        };
    }

    private string BoundRequestSystem(string? text, string source)
        => _options.BoundRequestSystemPrompt ? PromptBoundary.WrapRequestSystemContext(text, source) : (text ?? string.Empty).Trim();

}
