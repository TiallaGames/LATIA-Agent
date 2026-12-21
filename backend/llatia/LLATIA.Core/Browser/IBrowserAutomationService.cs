
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Agentic;

namespace LLATIA.Core.Browser;

public interface IBrowserAutomationService
{
    bool Enabled { get; }

    BrowserAutomationPolicy Policy { get; }

    void Configure(BrowserAutomationPolicy policy);

    IReadOnlyList<BrowserAutomationSession> Sessions { get; }
    IReadOnlyList<BrowserAutomationScreenshot> RecentScreenshots { get; }
    IReadOnlyList<BrowserAutomationAction> RecentActions { get; }

    Task<IReadOnlyList<BrowserDriverInfo>> GetDriversAsync(CancellationToken cancellationToken = default);

    Task<BrowserAutomationResult> ExecuteAsync(BrowserAutomationRequest request, CancellationToken cancellationToken = default);

    Task CloseSessionAsync(BrowserSessionId id);
    void ClearScreenshots();

    IReadOnlyList<IAgenticTool> GetAgenticTools();

    Task ShutdownAsync();

    event Action? Changed;
}
