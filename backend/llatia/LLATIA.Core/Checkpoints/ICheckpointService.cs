
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Checkpoints;

public interface ICheckpointService
{
    CheckpointRecord? Create(CheckpointRequest request);

    IReadOnlyList<CheckpointRecord> Recent(int max = 50);

    CheckpointRecord? Get(CheckpointId id);

    Task<RollbackResult> RollbackAsync(CheckpointId id, CancellationToken cancellationToken = default);

    void Commit(CheckpointId id, string? note = null);

    void Expire(CheckpointId id);

    void Fail(CheckpointId id, string message);

    int Cleanup();

    event Action? Changed;
}
