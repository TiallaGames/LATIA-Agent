using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LLATIA.Core.Plugins;

public static class PluginPermissionSet
{
    public static IReadOnlyList<string> Normalize(AgentPluginManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var values = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in manifest.Tools)
        {
            values.Add($"tool:{tool.Id}:{tool.Name}:{tool.TimeoutMilliseconds}:{tool.MaximumResultCharacters}:{HashJson(tool.InputSchema)}");
        }
        foreach (var ui in manifest.UiContributions)
        {
            values.Add($"ui:{ui.Kind}:{ui.Area}:{ui.Id}:{ui.CommandId}:{ui.Route}");
        }
        foreach (var mcp in manifest.McpContributions)
        {
            values.Add($"mcp:{mcp.Id}:{mcp.Transport}:{mcp.ConnectorId}");
        }
        foreach (var network in manifest.NetworkCapabilities)
        {
            foreach (var domain in network.Domains)
            foreach (var method in network.Methods)
            {
                values.Add($"network:{network.Id}:{method.ToUpperInvariant()}:{domain.ToLowerInvariant()}:{network.MaximumRequestBytes}:{network.MaximumResponseBytes}");
            }
        }
        foreach (var fileSystem in manifest.FileSystemCapabilities)
        {
            values.Add($"filesystem:{fileSystem.Id}:{fileSystem.Root}:{(fileSystem.Read ? 'r' : '-')}{(fileSystem.Write ? 'w' : '-')}");
        }
        foreach (var secret in manifest.SecretCapabilities)
        {
            values.Add($"secret:{secret.Id}:{secret.Scope}:{secret.Optional}");
        }
        foreach (var background in manifest.BackgroundCapabilities)
        {
            values.Add($"background:{background.Id}:{background.MinimumIntervalSeconds}:{background.MaximumRunSeconds}");
        }
        foreach (var permission in manifest.RequiredPermissions)
        {
            values.Add($"legacy:{permission.Category}:{permission.Scope}:{permission.Risk}:{permission.AlwaysRequired}");
        }
        return values.Order(StringComparer.Ordinal).ToArray();
    }

    private static string HashJson(JsonElement element)
    {
        var json = element.ValueKind == JsonValueKind.Undefined ? "null" : element.GetRawText();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }

    public static string Fingerprint(AgentPluginManifest manifest)
    {
        var bytes = Encoding.UTF8.GetBytes(string.Join('\n', Normalize(manifest)));
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    public static AgentPluginPermissionDiff Diff(
        AgentPluginManifest? previous,
        AgentPluginManifest next)
    {
        ArgumentNullException.ThrowIfNull(next);
        var oldSet = previous is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(Normalize(previous), StringComparer.Ordinal);
        var newSet = new HashSet<string>(Normalize(next), StringComparer.Ordinal);
        return new AgentPluginPermissionDiff
        {
            Added = newSet.Except(oldSet, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            Removed = oldSet.Except(newSet, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
        };
    }
}
