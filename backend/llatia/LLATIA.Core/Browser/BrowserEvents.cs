
using LLATIA.Core.Events;

namespace LLATIA.Core.Browser;

public sealed record BrowserSessionStartedEvent(string SessionId, string DriverKind, string Host) : DomainEvent
{
    public override string EventName => "BrowserSessionStarted";
    public override string Summary => $"Browser session started ({DriverKind}) → {Host}";
}

public sealed record BrowserNavigationCompletedEvent(string SessionId, string Host, string DriverKind) : DomainEvent
{
    public override string EventName => "BrowserNavigationCompleted";
    public override string Summary => $"Navigated to {Host} ({DriverKind})";
}

public sealed record BrowserScreenshotCapturedEvent(string SessionId, int Bytes, string? ArtifactId) : DomainEvent
{
    public override string EventName => "BrowserScreenshotCaptured";
    public override string Summary => $"Screenshot captured ({Bytes} bytes)" + (ArtifactId is null ? "" : $" → artifact {ArtifactId}");
}

public sealed record BrowserActionCompletedEvent(string SessionId, string Action, bool Success, string DriverKind) : DomainEvent
{
    public override string EventName => "BrowserActionCompleted";
    public override string Summary => $"Browser {Action} {(Success ? "ok" : "failed")} ({DriverKind})";
}

public sealed record BrowserActionDeniedEvent(string Action, string Reason) : DomainEvent
{
    public override string EventName => "BrowserActionDenied";
    public override string Summary => $"Browser {Action} denied: {Reason}";
}

public sealed record BrowserDriverUnavailableEvent(string DriverKind, string Reason) : DomainEvent
{
    public override string EventName => "BrowserDriverUnavailable";
    public override string Summary => $"Browser driver unavailable ({DriverKind}): {Reason}";
}
