
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Research;

public delegate Task<string> ResearchSynthesizer(string prompt, CancellationToken ct);

public interface IResearchOrchestrator
{
    Task<ResearchResult> RunAsync(ResearchRequest request, CancellationToken ct = default);

    IReadOnlyList<ResearchResult> RecentRuns(int max = 20);

    ResearchResult? Latest();

    event Action? Changed;
}
