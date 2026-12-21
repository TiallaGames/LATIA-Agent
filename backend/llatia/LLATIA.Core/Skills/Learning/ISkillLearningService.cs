
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Skills.Learning;

public interface ISkillLearningService
{
    Task<SkillLearningResult> ScanAsync(SkillLearningRequest request, CancellationToken ct = default);

    IReadOnlyList<SkillLearningProposal> Proposals(int max = 100);

    IReadOnlyList<SkillLearningProposal> PendingProposals(int max = 100);

    SkillLearningProposal? Get(string proposalId);

    void Decide(string proposalId, bool approve);

    Task<bool> ExportAsync(string proposalId, CancellationToken ct = default);

    Task<bool> InstallAsync(string proposalId, CancellationToken ct = default);

    int ClearResolved();

    IReadOnlyList<SkillLearningResult> RecentRuns(int max = 20);

    bool CanInstall { get; }

    event Action? Changed;
}
