using System.Text.Json.Nodes;
using LLATIA.Agent.Config;
using LLATIA.Core.Identity;
using LLATIA.Agent.Credentials;
using LLATIA.Agent.Providers;

static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
if (!PlatformProtectedData.IsSupported) { Console.WriteLine("OS credential vault unavailable on this platform; secure persistence is intentionally unsupported."); return; }
var directory = Directory.CreateTempSubdirectory("latia-openrouter-storage-");
var home = AgentHome.Resolve(environment: new Dictionary<string, string?> { [AgentHome.HomeEnvironmentVariable] = directory.FullName });
var store = new AuthJsonStore(home);
const string owned = "sk-or-owned-storage-fixture-not-a-real-key";
const string pooled = "sk-or-pool-storage-fixture-not-a-real-key";
var input = new JsonObject
{
    ["providers"] = new JsonObject
    {
        ["openrouter"] = new JsonObject { ["access_token"] = owned, ["source"] = "oauth-pkce" },
        ["test-provider"] = new JsonObject { ["token"] = "unrelated-test-credential" },
    },
    ["credential_pool"] = new JsonObject { ["openrouter"] = new JsonArray(new JsonObject { ["api_key"] = pooled, ["id"] = "test-key" }) },
};
try
{
    await store.WriteAsync(input);
    var persisted = await File.ReadAllTextAsync(home.AuthJsonPath);
    Check(!persisted.Contains(owned) && !persisted.Contains(pooled), "OpenRouter secrets must not persist as plaintext");
    var read = await store.ReadAsync();
    Check(read["providers"]?["openrouter"]?["access_token"]?.GetValue<string>() == owned, "Account key must roundtrip through the OS vault");
    Check(read["credential_pool"]?["openrouter"]?[0]?["api_key"]?.GetValue<string>() == pooled, "Pooled keys must also be protected");
    Check(read["providers"]?["test-provider"]?["token"]?.GetValue<string>() == "unrelated-test-credential", "Other providers must remain compatible");
    var snapshot = await AgentConfigSnapshot.LoadAsync(home, processEnvironment: new Dictionary<string, string?> { ["OPENROUTER_API_KEY"] = "sk-or-other-environment-fixture" });
    var resolver = new CredentialResolver(snapshot, store);
    var request = new ProviderCredentialRequest { ProviderId = "openrouter", CredentialScope = "openrouter", BaseUrl = "https://openrouter.ai/api/v1", EnvironmentVariables = ["OPENROUTER_API_KEY"] };
    Check((await resolver.ResolveAsync(request))?.Secret == owned, "An explicitly connected account must not be shadowed by an older environment key");
    await store.UpdateAsync(root => root["test_update"] = true);
    Check(!(await File.ReadAllTextAsync(home.AuthJsonPath)).Contains(owned), "Unrelated updates must not write decrypted keys");
    await File.WriteAllTextAsync(home.AuthJsonPath, input.ToJsonString());
    Check((await store.ReadAsync())["providers"]?["openrouter"]?["access_token"]?.GetValue<string>() == owned, "Legacy credentials must remain readable");
    Check(!(await File.ReadAllTextAsync(home.AuthJsonPath)).Contains(owned), "Legacy plaintext must migrate on read");
    var corrupt = JsonNode.Parse(await File.ReadAllTextAsync(home.AuthJsonPath))!.AsObject();
    corrupt["providers"]!["openrouter"]!["os_protected_credentials"]!["access_token"] = "invalid-vault-record";
    await File.WriteAllTextAsync(home.AuthJsonPath, corrupt.ToJsonString());
    var unavailable = await store.ReadAsync();
    Check(unavailable["providers"]?["openrouter"]?["access_token"] is null, "Unreadable protected credentials must fail closed");
    Check(unavailable["providers"]?["openrouter"]?["credential_vault_error"] is not null, "Vault failure must remain identifiable");
    Check(await resolver.ResolveAsync(request) is null, "Vault failure must not silently bill another account through environment fallback");
    await store.UpdateAsync(root => root["test_update"] = false);
    Check((await File.ReadAllTextAsync(home.AuthJsonPath)).Contains("invalid-vault-record"), "An unrelated update must preserve an unreadable vault record");
    Console.WriteLine("OpenRouter OS-vault checks passed: account/pool encryption, roundtrip, legacy migration, failure isolation and preservation. Network requests: 0.");
}
finally
{
    var absolute = Path.GetFullPath(directory.FullName);
    Check(absolute.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)
        && Path.GetFileName(absolute).StartsWith("latia-openrouter-storage-", StringComparison.Ordinal), "Cleanup must stay inside the isolated test directory");
    directory.Delete(recursive: true);
}
