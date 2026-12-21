
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Ai.Contexts;

public interface IAiContextPool : IAsyncDisposable
{
    AiContextPoolPolicy Policy { get; }
    void SetPolicy(AiContextPoolPolicy policy);

    Task<AiContextLease> RentAsync(AiContextPoolKey key, Func<CancellationToken, Task<IAiEngine>> factory,
        CancellationToken cancellationToken = default);

    void Invalidate(string reason);

    AiContextPoolStats Stats { get; }

    event Action? Changed;
}
