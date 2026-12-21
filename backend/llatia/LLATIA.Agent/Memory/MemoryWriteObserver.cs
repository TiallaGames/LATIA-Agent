
namespace LLATIA.Agent.Memory;

public interface IAgentMemoryWriteObserver
{
    ValueTask OnMemoryWrittenAsync(
        MemoryManager memory,
        MemoryWriteResult result,
        CancellationToken cancellationToken = default);
}
