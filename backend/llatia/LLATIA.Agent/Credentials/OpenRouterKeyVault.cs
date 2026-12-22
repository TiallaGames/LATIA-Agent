using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LLATIA.Core.Identity;

namespace LLATIA.Agent.Credentials;

internal static class OpenRouterKeyVault
{
    private const string Vault = "os_protected_credentials";
    private static readonly HashSet<string> SecretFields = new(
        ["agent_key", "access_token", "refresh_token", "api_key", "token", "oauth_token", "secret", "key"], StringComparer.OrdinalIgnoreCase);

    internal static bool HasPlaintext(JsonObject root) => Nodes(root).Any(node => node.Any(pair =>
        SecretFields.Contains(pair.Key) && pair.Value is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)));

    internal static JsonObject Seal(JsonObject source)
    {
        var root = (JsonObject)source.DeepClone();
        foreach (var node in Nodes(root))
        {
            var fields = node.Where(pair => SecretFields.Contains(pair.Key) && pair.Value is JsonValue value
                && value.TryGetValue<string>(out var secret) && !string.IsNullOrWhiteSpace(secret)).ToArray();
            if (fields.Length == 0) continue;
            if (!PlatformProtectedData.IsSupported) throw new PlatformNotSupportedException("OpenRouter credential storage requires Windows DPAPI or macOS Keychain.");
            var protectedFields = node[Vault] as JsonObject;
            if (protectedFields is null) { protectedFields = new JsonObject(); node[Vault] = protectedFields; }
            foreach (var field in fields)
            {
                var bytes = Encoding.UTF8.GetBytes(field.Value!.GetValue<string>());
                try
                {
                    protectedFields[field.Key] = Convert.ToBase64String(PlatformProtectedData.Protect(bytes, Entropy(field.Key), DataProtectionScope.CurrentUser));
                }
                finally { CryptographicOperations.ZeroMemory(bytes); }
                node.Remove(field.Key);
            }
            node.Remove("credential_vault_error");
        }
        return root;
    }

    internal static void Unseal(JsonObject root)
    {
        foreach (var node in Nodes(root))
        {
            if (node[Vault] is not JsonObject fields) continue;
            var restored = new Dictionary<string, string>();
            try
            {
                foreach (var pair in fields)
                {
                    if (!SecretFields.Contains(pair.Key) || pair.Value is not JsonValue value || !value.TryGetValue<string>(out var packed)) continue;
                    var bytes = PlatformProtectedData.Unprotect(Convert.FromBase64String(packed), Entropy(pair.Key), DataProtectionScope.CurrentUser);
                    try { restored[pair.Key] = Encoding.UTF8.GetString(bytes); }
                    finally { CryptographicOperations.ZeroMemory(bytes); }
                }
                foreach (var pair in restored) node[pair.Key] = pair.Value;
                node.Remove("credential_vault_error");
            }
            catch (Exception error) when (error is CryptographicException or FormatException or PlatformNotSupportedException or InvalidOperationException)
            {
                foreach (var field in SecretFields) node.Remove(field);
                node["credential_vault_error"] = "System credential storage is unavailable. Reconnect OpenRouter on this device.";
            }
        }
    }

    private static byte[] Entropy(string field) => Encoding.UTF8.GetBytes("LATIA-Agent/OpenRouter/v1/" + field.ToLowerInvariant());
    private static IEnumerable<JsonObject> Nodes(JsonObject root)
    {
        foreach (var section in new[] { "providers", "credential_pool" })
            if (root[section] is JsonObject providers)
                foreach (var pair in providers)
                    if (pair.Key.Equals("openrouter", StringComparison.OrdinalIgnoreCase))
                        foreach (var node in Walk(pair.Value)) yield return node;
    }
    private static IEnumerable<JsonObject> Walk(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            yield return obj;
            foreach (var pair in obj.ToArray())
                if (pair.Key != Vault)
                    foreach (var nested in Walk(pair.Value)) yield return nested;
        }
        else if (node is JsonArray array)
            foreach (var item in array)
                foreach (var nested in Walk(item)) yield return nested;
    }
}
