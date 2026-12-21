
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Ai.Providers;

public interface IAiProviderAdapter
{
    AiProviderKind Kind { get; }
    AiProviderCapabilities BaseCapabilities { get; }

    Task<AiProviderValidationResult> ValidateAsync(AiProviderEndpoint endpoint, string? apiKey, CancellationToken cancellationToken = default);

    Task<AiProviderResponse> CompleteAsync(AiProviderEndpoint endpoint, string? apiKey, AiProviderRequest request, CancellationToken cancellationToken = default);

    IAsyncEnumerable<AiProviderStreamChunk> StreamAsync(AiProviderEndpoint endpoint, string? apiKey, AiProviderRequest request, CancellationToken cancellationToken = default);
}

public interface IAiProviderFactory
{
    IAiProviderAdapter? GetAdapter(AiProviderKind kind);

    IReadOnlyList<AiProviderKind> ImplementedKinds { get; }
}

public interface IAiProviderRegistry
{
    IReadOnlyList<AiProviderEndpoint> Endpoints { get; }

    IReadOnlyList<AiProviderDescriptor> Descriptors { get; }

    AiProviderDescriptor? Get(AiProviderId id);

    void AddOrUpdate(AiProviderEndpoint endpoint, string? apiKey = null);

    void Remove(AiProviderId id);
    void SetEnabled(AiProviderId id, bool enabled);

    Task<AiProviderValidationResult> ValidateAsync(AiProviderId id, CancellationToken cancellationToken = default);

    IAiEngine? CreateEngine(AiProviderId id);

    event Action? Changed;
}
