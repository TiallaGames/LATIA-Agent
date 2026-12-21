
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Agentic;

public interface IAgenticTool
{
    string Name { get; }

    ToolDefinition Definition { get; }

    Task<string> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken = default);
}
