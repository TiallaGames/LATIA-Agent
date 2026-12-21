
using LLATIA.Core.Events;

namespace LLATIA.Core.Ai;

public sealed record AiToolCallRequestedEvent(string Tool, string CallId, string ArgsSummary) : DomainEvent
{
    public override string EventName => "AiToolCallRequested";
    public override string Summary => $"Tool call requested {Tool} [{CallId}]{(ArgsSummary.Length > 0 ? $" args({ArgsSummary})" : "")}";
}

public sealed record AiToolCallValidatedEvent(string Tool, string CallId, bool Ok, string? Detail = null) : DomainEvent
{
    public override string EventName => "AiToolCallValidated";
    public override string Summary => $"Tool call {(Ok ? "validated" : "rejected")} {Tool} [{CallId}]{(string.IsNullOrEmpty(Detail) ? "" : $" — {Detail}")}";
}

public sealed record AiToolCallExecutedEvent(string Tool, string CallId, bool Success, long DurationMs) : DomainEvent
{
    public override string EventName => "AiToolCallExecuted";
    public override string Summary => $"Tool call executed {Tool} [{CallId}] {(Success ? "ok" : "error")} in {DurationMs} ms";
}

public sealed record AiToolCallFailedEvent(string Tool, string CallId, string Reason) : DomainEvent
{
    public override string EventName => "AiToolCallFailed";
    public override string Summary => $"Tool call failed {Tool} [{CallId}] — {Reason}";
}

public sealed record AiToolResultReturnedEvent(string Tool, string CallId, int Chars) : DomainEvent
{
    public override string EventName => "AiToolResultReturned";
    public override string Summary => $"Tool result returned {Tool} [{CallId}] ({Chars} chars, untrusted)";
}
