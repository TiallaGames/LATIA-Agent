
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Evals;

public interface IEvalHarness
{
    EvalPolicy Policy { get; }
    void SetPolicy(EvalPolicy policy);

    IReadOnlyList<EvalSuite> Suites { get; }
    IReadOnlyList<string> FixtureErrors { get; }
    void ReloadSuites();

    Task<EvalRunResult> RunAsync(EvalRunRequest request, CancellationToken cancellationToken = default);

    bool IsRunning { get; }
    void CancelRun();

    IReadOnlyList<EvalRunResult> RecentRuns(int max = 10);

    bool HasRecordedReplay { get; }

    Task<IReadOnlyList<ReplayCaseSummary>> ListReplayCasesAsync(
        CancellationToken cancellationToken = default);

    Task<ReplayRunResult> RunReplayAsync(
        ReplayRunRequest request,
        CancellationToken cancellationToken = default);

    Task<ReplayComparisonResult?> CompareReplayAsync(
        string leftCaseId,
        string rightCaseId,
        int fromTurnOrdinal = 1,
        CancellationToken cancellationToken = default);

    Task<ReplayForkResult> ForkReplayAsync(
        ReplayForkRequest request,
        CancellationToken cancellationToken = default);

    Task<ReplayExportResult> ExportReplayAsync(
        ReplayExportRequest request,
        CancellationToken cancellationToken = default);

    event Action? Changed;
}
