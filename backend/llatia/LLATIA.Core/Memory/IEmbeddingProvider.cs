
using System;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Memory;

public interface IEmbeddingProvider
{
    bool IsAvailable { get; }

    string ModelId { get; }

    Task<float[]?> EmbedAsync(string text, CancellationToken cancellationToken = default);
}

public interface IPersistentEmbeddingSpaceProvider
{
    bool CanProvidePersistentSpace { get; }

    bool IsPersistentSpaceActive { get; }
}

public static class EmbeddingText
{
    public const int CharsPerToken = 3;

    public static string Clamp(string text, uint contextWindowTokens)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var budgetTokens = contextWindowTokens > 16 ? contextWindowTokens - 16 : Math.Max(1u, contextWindowTokens);
        var maxChars = (int)Math.Min(int.MaxValue, (long)budgetTokens * CharsPerToken);
        return text.Length <= maxChars ? text : text.Substring(0, maxChars);
    }
}
