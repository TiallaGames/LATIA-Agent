
namespace LLATIA.Core.Browser;

public enum BrowserDriverKind { TextDom, Rendered }

public enum BrowserDriverMode { TextDomOnly, RenderedBrowser, Auto }

public sealed record BrowserDriverCapabilities(
    bool SupportsRenderedDom,
    bool SupportsScreenshot,
    bool SupportsClick,
    bool SupportsType,
    bool SupportsKeyboard,
    bool SupportsWaitForSelector,
    bool SupportsDownloads = false,
    bool SupportsAuthProfile = false)
{
    public static BrowserDriverCapabilities TextDom { get; } = new(false, false, false, false, false, false);

    public static BrowserDriverCapabilities Rendered { get; } = new(true, true, true, true, true, true);
}

public sealed record BrowserDriverInfo(
    string Name,
    BrowserDriverKind Kind,
    bool Available,
    BrowserDriverCapabilities Capabilities,
    string? Diagnostic = null);
