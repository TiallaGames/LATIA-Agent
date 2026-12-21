
namespace LLATIA.Agent.Engine;

public interface IUserPromptPreprocessor
{
    ValueTask<string> ProcessAsync(
        string prompt,
        string sessionId,
        CancellationToken cancellationToken = default);
}

public sealed class IdentityUserPromptPreprocessor : IUserPromptPreprocessor
{
    public static IdentityUserPromptPreprocessor Instance { get; } = new();

    private IdentityUserPromptPreprocessor()
    {
    }

    public ValueTask<string> ProcessAsync(
        string prompt,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(prompt);
    }
}

public sealed class SequentialUserPromptPreprocessor : IUserPromptPreprocessor
{
    private readonly IReadOnlyList<IUserPromptPreprocessor> _processors;

    public SequentialUserPromptPreprocessor(params IUserPromptPreprocessor[] processors)
    {
        ArgumentNullException.ThrowIfNull(processors);
        if (processors.Length == 0 || processors.Any(processor => processor is null))
        {
            throw new ArgumentException(
                "At least one non-null prompt preprocessor is required.",
                nameof(processors));
        }

        _processors = processors.ToArray();
    }

    public async ValueTask<string> ProcessAsync(
        string prompt,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        var current = prompt;
        foreach (var processor in _processors)
        {
            current = await processor.ProcessAsync(current, sessionId, cancellationToken)
                .ConfigureAwait(false);
        }

        return current;
    }
}
