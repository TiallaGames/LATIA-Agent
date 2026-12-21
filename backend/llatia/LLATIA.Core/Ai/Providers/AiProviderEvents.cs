
using LLATIA.Core.Events;

namespace LLATIA.Core.Ai.Providers;

public sealed record AiProviderRegisteredEvent(string ProviderId, string Kind) : DomainEvent
{
    public override string EventName => "AiProviderRegistered";
    public override string Summary => $"Provider registered '{ProviderId}' [{Kind}]";
}

public sealed record AiProviderValidatedEvent(string ProviderId, bool Ok, string Message) : DomainEvent
{
    public override string EventName => "AiProviderValidated";
    public override string Summary => $"Provider '{ProviderId}' validation {(Ok ? "ok" : "failed")} — {Message}";
}

public sealed record AiProviderRequestStartedEvent(string ProviderId, string ModelId) : DomainEvent
{
    public override string EventName => "AiProviderRequestStarted";
    public override string Summary => $"Provider request started '{ProviderId}' ({ModelId})";
}

public sealed record AiProviderRequestCompletedEvent(string ProviderId, string FinishReason, int TotalTokens) : DomainEvent
{
    public override string EventName => "AiProviderRequestCompleted";
    public override string Summary => $"Provider request completed '{ProviderId}' [{FinishReason}]" + (TotalTokens > 0 ? $" ({TotalTokens} tokens)" : "");
}

public sealed record AiProviderRequestFailedEvent(string ProviderId, string ErrorKind, string Message) : DomainEvent
{
    public override string EventName => "AiProviderRequestFailed";
    public override string Summary => $"Provider request failed '{ProviderId}' [{ErrorKind}] — {Message}";
}

public sealed record AiProviderStreamCompletedEvent(string ProviderId, string FinishReason, int TotalTokens) : DomainEvent
{
    public override string EventName => "AiProviderStreamCompleted";
    public override string Summary => $"Provider stream completed '{ProviderId}' [{FinishReason}]" + (TotalTokens > 0 ? $" ({TotalTokens} tokens)" : "");
}
