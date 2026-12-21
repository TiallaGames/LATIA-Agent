
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Memory.Curator;

public interface IMemoryCurator
{
    Task<MemoryCurationResult> ScanAsync(MemoryCurationRequest request, CancellationToken ct = default);

    IReadOnlyList<MemoryCurationProposal> Proposals(int max = 200);

    IReadOnlyList<MemoryCurationProposal> PendingProposals(int max = 200);

    IReadOnlyList<MemoryCurationProposal> RegisterExternalProposals(
        IReadOnlyList<MemoryCurationProposal> proposals,
        int maxNew = 200);

    MemoryCurationProposal? Get(string proposalId);

    void Decide(string proposalId, bool approve);

    Task<bool> ApplyAsync(string proposalId, CancellationToken ct = default);

    int ClearResolved();

    IReadOnlyList<MemoryCurationResult> RecentRuns(int max = 20);

    event Action? Changed;
}
