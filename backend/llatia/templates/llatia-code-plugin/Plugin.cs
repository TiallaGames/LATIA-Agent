using System.Text.Json;
using LLATIA.PluginSdk;

namespace LlatiaPlugin.Template;

public sealed class Plugin : ILlatiaPlugin
{
    public ValueTask<PluginDescriptor> InitializeAsync(
        PluginInitializationContext context,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new PluginDescriptor
        {
            PluginId = "org.example.llatia-plugin",
            Version = "1.0.0",
            Tools =
            [
                new PluginToolDescriptor
                {
                    Id = "hello",
                    Name = "plugin_hello",
                    Description = "Return a greeting from an isolated LLATIA plugin.",
                    InputSchema = JsonDocument.Parse("""{"type":"object","additionalProperties":false}""").RootElement.Clone(),
                    TimeoutMilliseconds = 5_000,
                    MaximumResultCharacters = 4_000,
                },
            ],
        });

    public ValueTask<PluginInvocationResult> InvokeAsync(
        PluginInvocation invocation,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(invocation.Kind == PluginInvocationKind.Tool && invocation.Target == "hello"
            ? new PluginInvocationResult
            {
                Success = true,
                Output = PluginRpcJson.ToElement(new { message = "Hello from PluginHost." }),
            }
            : PluginInvocationResult.Failure("unknown_target", "Contribution is not declared."));

    public ValueTask StopAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
