namespace LLATIA.Agent.ComputerUse;

public enum ComputerUseDoctorSeverity
{
    Information,
    Warning,
    Error,
}

public sealed record ComputerUseDoctorFinding(
    string Check,
    ComputerUseDoctorSeverity Severity,
    string Message);

public sealed record ComputerUseDoctorReport(
    bool IsReady,
    ComputerUseBackendCapabilities Capabilities,
    IReadOnlyList<ComputerUseDoctorFinding> Findings,
    IReadOnlyList<ComputerUseWindow> Windows,
    DateTimeOffset CheckedAt);

public sealed class ComputerUseDoctor
{
    private readonly IComputerUseRuntime _runtime;

    public ComputerUseDoctor(IComputerUseRuntime runtime)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
    }

    public async Task<ComputerUseDoctorReport> InspectAsync(
        CancellationToken cancellationToken = default)
    {
        var findings = new List<ComputerUseDoctorFinding>();
        var capabilities = await _runtime.GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<ComputerUseWindow> windows = [];

        AddCapability(findings, "backend", capabilities.IsAvailable,
            capabilities.IsAvailable
                ? $"Native backend: {capabilities.BackendName}."
                : capabilities.Status);
        AddCapability(findings, "interactive-session", capabilities.IsInteractiveDesktop,
            capabilities.IsInteractiveDesktop
                ? "An interactive desktop session is available."
                : "No interactive desktop session is available (Session 0/remote service sessions are unsupported).");
        AddCapability(findings, "window-capture", capabilities.CanCaptureWindows,
            capabilities.CanCaptureWindows
                ? $"Window capture is available through {capabilities.CaptureBackend}."
                : "Window-scoped capture is unavailable.");
        AddCapability(findings, "accessibility", capabilities.CanReadAccessibility,
            capabilities.CanReadAccessibility
                ? $"Semantic element discovery is available through {capabilities.AccessibilityBackend}."
                : "Accessibility elements are unavailable; coordinate fallback would be less reliable.",
            required: false);
        AddCapability(findings, "input", capabilities.CanMutate,
            capabilities.CanMutate
                ? $"Scoped desktop input is available through {capabilities.InputBackend}."
                : "Desktop mutation is unavailable.");
        AddCapability(findings, "background-input", capabilities.SupportsBackgroundInput,
            capabilities.SupportsBackgroundInput
                ? "Background input delivery is available as the default co-work path."
                : "Background input is unavailable; actions must not silently downgrade or claim success.",
            required: false);
        AddCapability(findings, "foreground-escalation", capabilities.SupportsForegroundInput,
            capabilities.SupportsForegroundInput
                ? "Approval-scoped foreground input is available when a returned verdict recommends escalation."
                : "Foreground escalation is unavailable in this backend.",
            required: false);

        if (capabilities.IsAvailable && capabilities.CanListWindows)
        {
            try
            {
                windows = await _runtime.ListWindowsAsync(cancellationToken).ConfigureAwait(false);
                findings.Add(new ComputerUseDoctorFinding(
                    "windows",
                    windows.Count > 0 ? ComputerUseDoctorSeverity.Information : ComputerUseDoctorSeverity.Warning,
                    windows.Count > 0
                        ? $"Found {windows.Count} capturable top-level window(s)."
                        : "No capturable top-level windows were found."));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                findings.Add(new ComputerUseDoctorFinding(
                    "windows",
                    ComputerUseDoctorSeverity.Error,
                    $"Window discovery failed ({exception.GetType().Name})."));
            }
        }

        var isReady = capabilities.IsAvailable
                      && capabilities.IsInteractiveDesktop
                      && capabilities.CanListWindows
                      && capabilities.CanCaptureWindows
                      && capabilities.CanMutate
                      && findings.All(finding => finding.Severity != ComputerUseDoctorSeverity.Error);
        return new ComputerUseDoctorReport(
            isReady,
            capabilities,
            findings,
            windows,
            DateTimeOffset.UtcNow);
    }

    private static void AddCapability(
        ICollection<ComputerUseDoctorFinding> findings,
        string check,
        bool passed,
        string message,
        bool required = true)
    {
        findings.Add(new ComputerUseDoctorFinding(
            check,
            passed
                ? ComputerUseDoctorSeverity.Information
                : required
                    ? ComputerUseDoctorSeverity.Error
                    : ComputerUseDoctorSeverity.Warning,
            message));
    }
}
