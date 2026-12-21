using System.Globalization;

namespace LLATIA.Agent.ComputerUse;

public enum ComputerUseCaptureMode
{
    Accessibility,
    Vision,
    SetOfMarks,
}

public enum ComputerUseActionKind
{
    FocusWindow,
    Click,
    DoubleClick,
    RightClick,
    MiddleClick,
    Drag,
    Scroll,
    TypeText,
    KeyPress,
    SetValue,
}

public enum ComputerUseMouseButton
{
    Left,
    Right,
    Middle,
}

public enum ComputerUseDeliveryMode
{
    Background,
    Foreground,
}

public static class ComputerUseEffects
{
    public const string Confirmed = "confirmed";
    public const string Unverifiable = "unverifiable";
    public const string SuspectedNoop = "suspected_noop";
}

public static class ComputerUseEscalationTargets
{
    public const string Pixel = "px";
    public const string Foreground = "foreground";
    public const string Page = "page";
}

public readonly record struct ComputerUsePoint(int X, int Y);

public readonly record struct ComputerUseBounds(int X, int Y, int Width, int Height)
{
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public bool Contains(ComputerUsePoint point) =>
        !IsEmpty
        && point.X >= X
        && point.Y >= Y
        && point.X < X + Width
        && point.Y < Y + Height;

    public ComputerUsePoint Center => new(X + (Width / 2), Y + (Height / 2));

    public override string ToString() =>
        FormattableString.Invariant($"({X},{Y},{Width},{Height})");
}

public readonly record struct ComputerUseNormalizedRegion(double X, double Y, double Width, double Height)
{
    public static ComputerUseNormalizedRegion Full { get; } = new(0, 0, 1, 1);

    public bool IsValid =>
        double.IsFinite(X)
        && double.IsFinite(Y)
        && double.IsFinite(Width)
        && double.IsFinite(Height)
        && X >= 0
        && Y >= 0
        && Width > 0
        && Height > 0
        && X + Width <= 1.000001
        && Y + Height <= 1.000001;

    public bool IsFull =>
        Math.Abs(X) < 0.000001
        && Math.Abs(Y) < 0.000001
        && Math.Abs(Width - 1) < 0.000001
        && Math.Abs(Height - 1) < 0.000001;

    public bool Contains(ComputerUsePoint point, int windowWidth, int windowHeight)
    {
        if (!IsValid || windowWidth <= 0 || windowHeight <= 0) return false;
        var normalizedX = point.X / (double)windowWidth;
        var normalizedY = point.Y / (double)windowHeight;
        return normalizedX >= X
               && normalizedY >= Y
               && normalizedX < X + Width
               && normalizedY < Y + Height;
    }
}

public sealed record ComputerUseWindow(
    string Id,
    string Application,
    string Title,
    ComputerUseBounds Bounds,
    bool IsMinimized,
    bool CanCapture)
{
    public string ScopeKey => ComputerUseScope.NormalizeApplication(Application);
}

public sealed record ComputerUseElement(
    int Index,
    string Token,
    string Role,
    string Name,
    ComputerUseBounds Bounds,
    bool IsEnabled,
    bool IsKeyboardFocusable,
    string? AutomationId = null,
    string? Value = null);

public sealed record ComputerUseFrame(
    byte[] Bytes,
    string MediaType,
    int Width,
    int Height);

public sealed record ComputerUseObservation(
    string Id,
    string WindowId,
    string Application,
    string Title,
    ComputerUseBounds WindowBounds,
    DateTimeOffset CapturedAt,
    ComputerUseCaptureMode Mode,
    IReadOnlyList<ComputerUseElement> Elements,
    ComputerUseFrame? Frame);

public sealed record ComputerUseBackendCapabilities(
    string BackendName,
    string Platform,
    bool IsAvailable,
    bool IsInteractiveDesktop,
    bool CanListWindows,
    bool CanCaptureWindows,
    bool CanReadAccessibility,
    bool CanMutate,
    bool SupportsBackgroundInput,
    string CaptureBackend,
    string AccessibilityBackend,
    string InputBackend,
    string Status,
    bool SupportsForegroundInput = false);

public sealed record ComputerUseBackendAction
{
    public required ComputerUseActionKind Kind { get; init; }
    public required string WindowId { get; init; }
    public string? ObservationId { get; init; }
    public string? ElementToken { get; init; }
    public ComputerUsePoint? Coordinate { get; init; }
    public ComputerUsePoint? EndCoordinate { get; init; }
    public string? EndElementToken { get; init; }
    public ComputerUseMouseButton Button { get; init; } = ComputerUseMouseButton.Left;
    public string? Text { get; init; }
    public string? Keys { get; init; }
    public string? ScrollDirection { get; init; }
    public int ScrollAmount { get; init; } = 3;
    public ComputerUseDeliveryMode DeliveryMode { get; init; } = ComputerUseDeliveryMode.Background;
    public bool BringToFront { get; init; }
}

public sealed record ComputerUseEscalation(
    string Recommended,
    string Reason);

public sealed record ComputerUseBackendResult(
    bool Succeeded,
    string Message,
    bool TargetStillValid,
    bool UserInterruptionDetected = false,
    bool? Verified = null,
    string? Effect = null,
    ComputerUseEscalation? Escalation = null,
    string? Path = null,
    bool? Degraded = null,
    string? Code = null,
    ComputerUseDeliveryMode? DeliveryMode = null);

public interface IComputerUseBackend : IAsyncDisposable
{
    Task<ComputerUseBackendCapabilities> GetCapabilitiesAsync(
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ComputerUseWindow>> ListWindowsAsync(
        CancellationToken cancellationToken = default);

    Task<ComputerUseObservation> CaptureAsync(
        string windowId,
        ComputerUseCaptureMode mode,
        CancellationToken cancellationToken = default);

    Task<ComputerUseBackendResult> ExecuteAsync(
        ComputerUseBackendAction action,
        CancellationToken cancellationToken = default);

    void EmergencyStop();
}

public static class ComputerUseScope
{
    public static string NormalizeApplication(string? value)
    {
        var normalized = (value ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized.EndsWith(".exe", StringComparison.Ordinal))
        {
            normalized = normalized[..^4];
        }

        var safe = new string(normalized
            .Where(character => char.IsLetterOrDigit(character) || character is '-' or '_' or '.')
            .ToArray());
        return safe.Length > 96 ? safe[..96] : safe;
    }

    public static IReadOnlyList<string> NormalizeApplications(IEnumerable<string>? values) =>
        (values ?? [])
        .Select(NormalizeApplication)
        .Where(value => value.Length > 0)
        .Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal)
        .ToArray();
}
