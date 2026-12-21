
using System.Text.Json.Nodes;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Tools;

namespace LLATIA.Agent.Memory;

public static class MemoryProviderToolService
{
    public static void Register(
        ToolRegistry registry,
        IReadOnlyList<IMemoryProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(providers);

        var owners = new Dictionary<string, IMemoryProvider>(StringComparer.Ordinal);
        foreach (var provider in providers)
        {
            if (provider is null || !SafeAvailable(provider))
            {
                continue;
            }

            foreach (var schema in provider.GetToolSchemas())
            {
                if (schema is null
                    || schema["name"] is not JsonValue nameNode
                    || !nameNode.TryGetValue<string>(out var name)
                    || string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                name = name.Trim();
                if (!owners.TryAdd(name, provider))
                {
                    throw new InvalidOperationException(
                        $"Memory provider tool '{name}' is declared by more than one active provider.");
                }

                var capturedProvider = provider;
                registry.Register(new ToolEntry(
                    name,
                    "memory-provider",
                    (JsonObject)schema.DeepClone(),
                    (call, _, cancellationToken) => ExecuteAsync(
                        capturedProvider,
                        call,
                        cancellationToken),
                    Check: _ => SafeAvailable(capturedProvider),
                    IsAsync: true,
                    Emoji: "🧠"));
            }
        }
    }

    private static async ValueTask<ToolResult> ExecuteAsync(
        IMemoryProvider provider,
        ToolCall call,
        CancellationToken cancellationToken)
    {
        try
        {
            var content = await provider
                .HandleToolCallAsync(call.Name, call.Arguments, cancellationToken)
                .ConfigureAwait(false);
            return new ToolResult(content, IsErrorPayload(content));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new ToolResult(
                new JsonObject
                {
                    ["success"] = false,
                    ["error"] = $"Memory provider tool failed ({exception.GetType().Name}).",
                }.ToJsonString(),
                IsError: true);
        }
    }

    private static bool IsErrorPayload(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return false;
        }

        try
        {
            var node = JsonNode.Parse(content) as JsonObject;
            if (node?["success"] is JsonValue success
                && success.TryGetValue<bool>(out var value))
            {
                return !value;
            }

            return node?["error"] is not null;
        }
        catch
        {
            return false;
        }
    }

    private static bool SafeAvailable(IMemoryProvider provider)
    {
        try
        {
            return provider.IsAvailable();
        }
        catch
        {
            return false;
        }
    }
}
