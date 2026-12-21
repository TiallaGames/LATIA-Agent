using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Services.Agent;

public sealed partial class RemoteAgentWorkspaceGateway
{
    public async Task<AgentApprovalSettings> GetRemoteApprovalsAsync(CancellationToken ct)
    {
        var value = await RequestAsync("config.get", new Dictionary<string, object?> { ["key"] = "approvals.mode" }, RequestTimeout, ct).ConfigureAwait(false);
        var mode = ReadString(value, "value");
        return new(mode.Length > 0 ? mode : "manual", false, [], "Managed by the remote Agent gateway profile.");
    }

    public async Task<AgentModelCatalog> GetRemoteModelCatalogAsync(string? sessionId, bool refresh, CancellationToken ct)
    {
        var sessionNamespace = SessionNamespace;
        var parameters = new Dictionary<string, object?> { ["refresh"] = refresh, ["include_unconfigured"] = true };
        if (!string.IsNullOrWhiteSpace(sessionId))
            parameters["session_id"] = await EnsureRuntimeAsync(sessionId, ct, sessionNamespace).ConfigureAwait(false);
        var result = await RequestAsync("model.options", parameters, RequestTimeout, ct, sessionNamespace).ConfigureAwait(false);
        var currentModel = ReadString(result, "model");
        var currentProvider = ReadString(result, "provider");
        var providers = new List<AgentModelProviderCatalog>();
        if (FindArray(result, "providers") is not { } rows)
            throw new InvalidOperationException("The remote gateway did not return a model catalog.");
        foreach (var row in rows.EnumerateArray())
        {
            var id = ReadString(row, "slug");
            var name = ReadString(row, "name");
            if (id.Length == 0) continue;
            if (name.Length == 0) name = id;
            var authenticated = ReadBoolean(row, "authenticated", false) || ReadBoolean(row, "is_current", false);
            var choices = new List<AgentModelChoiceSettings>();
            if (FindArray(row, "models") is { } models)
            foreach (var entry in models.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.String || entry.GetString() is not { Length: > 0 } model) continue;
                JsonElement capabilities = default;
                if (row.TryGetProperty("capabilities", out var capabilitiesByModel) && capabilitiesByModel.ValueKind == JsonValueKind.Object)
                    capabilitiesByModel.TryGetProperty(model, out capabilities);
                var reasoning = ReadBoolean(capabilities, "reasoning", false);
                var efforts = FindArray(capabilities, "reasoning_efforts")?.EnumerateArray()
                    .Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()!).ToArray();
                var required = reasoning && !ReadBoolean(capabilities, "can_disable_reasoning", true);
                choices.Add(new(id, name, model, id == currentProvider && model == currentModel, true,
                    authenticated, reasoning, ReadBoolean(capabilities, "fast", false),
                    ReasoningEffort: efforts?.Contains("medium") == false ? efforts.FirstOrDefault() ?? "auto" : "medium",
                    SupportedReasoningEfforts: efforts, ReasoningRequired: required));
            }
            providers.Add(new(id, name, authenticated, ReadString(row, "warning"), choices));
        }
        return new(currentModel, currentProvider, "auto", providers, DateTimeOffset.UtcNow, refresh);
    }

    public async Task<IReadOnlyList<AgentSkillSettings>> GetRemoteSkillsAsync(CancellationToken ct)
    {
        var value = await GetJsonAsync("/api/skills", ct).ConfigureAwait(false);
        var rows = value.ValueKind == JsonValueKind.Array ? value : FindArray(value, "skills") ?? default;
        if (rows.ValueKind != JsonValueKind.Array) throw new InvalidOperationException("Remote Agent gateway did not return the skill catalog.");
        return rows.EnumerateArray().Select(row => new AgentSkillSettings(ReadString(row, "name"),
            ReadString(row, "description"), ReadString(row, "category"), ReadBoolean(row, "enabled", true),
            ReadString(row, "provenance") == "external", ReadString(row, "path"))).ToArray();
    }

    public async Task<AgentSkillSettings?> ToggleRemoteSkillAsync(string name, CancellationToken ct)
    {
        var skill = (await GetRemoteSkillsAsync(ct).ConfigureAwait(false)).FirstOrDefault(item => item.Name == name);
        if (skill is null) return null;
        await MutateRemoteSettingsAsync(HttpMethod.Put, "/api/skills/toggle", new { name, enabled = !skill.IsEnabled }, ct).ConfigureAwait(false);
        return skill with { IsEnabled = !skill.IsEnabled };
    }

    public async Task<IReadOnlyList<AgentCronSettings>> GetRemoteCronAsync(CancellationToken ct)
    {
        var value = await GetJsonAsync("/api/cron/jobs", ct).ConfigureAwait(false);
        var rows = value.ValueKind == JsonValueKind.Array ? value : FindArray(value, "jobs") ?? default;
        if (rows.ValueKind != JsonValueKind.Array) throw new InvalidOperationException("Remote Agent gateway did not return cron jobs.");
        return rows.EnumerateArray().Select(ParseRemoteCron).ToArray();
    }

    public async Task<AgentCronSettings> CreateRemoteCronAsync(string name, string prompt, string schedule, CancellationToken ct)
        => ParseRemoteCron(await MutateRemoteSettingsAsync(HttpMethod.Post, "/api/cron/jobs", new { name, prompt, schedule }, ct).ConfigureAwait(false));

    public async Task<AgentCronSettings?> ToggleRemoteCronAsync(string id, CancellationToken ct)
    {
        var job = (await GetRemoteCronAsync(ct).ConfigureAwait(false)).FirstOrDefault(item => item.Id == id);
        if (job is null) return null;
        return ParseRemoteCron(await MutateRemoteSettingsAsync(HttpMethod.Post,
            $"/api/cron/jobs/{Uri.EscapeDataString(id)}/{(job.IsEnabled ? "pause" : "resume")}", null, ct).ConfigureAwait(false));
    }

    public async Task<bool> TriggerRemoteCronAsync(string id, CancellationToken ct)
    {
        await MutateRemoteSettingsAsync(HttpMethod.Post, $"/api/cron/jobs/{Uri.EscapeDataString(id)}/trigger", null, ct).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> DeleteRemoteCronAsync(string id, CancellationToken ct)
    {
        await MutateRemoteSettingsAsync(HttpMethod.Delete, $"/api/cron/jobs/{Uri.EscapeDataString(id)}", null, ct).ConfigureAwait(false);
        return true;
    }

    private static AgentCronSettings ParseRemoteCron(JsonElement job)
    {
        if (job.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("Invalid remote cron record.");
        var schedule = ReadString(job, "schedule_display");
        if (schedule.Length == 0) schedule = ReadString(job, "schedule");
        return new(ReadString(job, "id"), ReadString(job, "name"), ReadString(job, "prompt"), schedule,
            ReadBoolean(job, "enabled", false), ReadString(job, "state"), ReadString(job, "next_run_at"),
            ReadString(job, "last_status"), ReadString(job, "last_error"));
    }

    public async Task<IReadOnlyList<AgentMcpServerSettings>> GetRemoteMcpAsync(CancellationToken ct)
    {
        var value = await GetJsonAsync("/api/mcp/servers", ct).ConfigureAwait(false);
        return FindArray(value, "servers")?.EnumerateArray().Select(row => new AgentMcpServerSettings(
            ReadString(row, "name"), ReadString(row, "transport"),
            ReadString(row, "url") is { Length: > 0 } url ? url : ReadString(row, "command"),
            ReadBoolean(row, "enabled", true))).ToArray() ?? [];
    }

    public async Task<bool> SetRemoteMcpEnabledAsync(string name, bool enabled, CancellationToken ct)
    {
        await MutateRemoteSettingsAsync(HttpMethod.Put, $"/api/mcp/servers/{Uri.EscapeDataString(name)}/enabled", new { enabled }, ct).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> AddRemoteMcpAsync(string name, string endpoint, CancellationToken ct)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) throw new ArgumentException("Provide an HTTP MCP server URL.");
        await MutateRemoteSettingsAsync(HttpMethod.Post, "/api/mcp/servers", new { name, url = endpoint }, ct).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> DeleteRemoteMcpAsync(string name, CancellationToken ct)
    {
        await MutateRemoteSettingsAsync(HttpMethod.Delete, $"/api/mcp/servers/{Uri.EscapeDataString(name)}", null, ct).ConfigureAwait(false);
        return true;
    }

    public async Task<AgentMemorySettings> GetRemoteMemoryStatusAsync(CancellationToken ct)
    {
        var value = await GetJsonAsync("/api/memory", ct).ConfigureAwait(false);
        var files = value.TryGetProperty("builtin_files", out var fileSizes) ? fileSizes : default;
        return new("remote", false, "", "", $"{ReadLong(files, "memory", 0)} bytes", $"{ReadLong(files, "user", 0)} bytes", "", "");
    }

    private async Task<JsonElement> MutateRemoteSettingsAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var scope = SessionNamespace;
        using var response = await SendJsonAsync(method, path, body, ct, scope).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode == System.Net.HttpStatusCode.NoContent) return JsonSerializer.SerializeToElement(new { });
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false));
        EnsureRemoteNamespace(scope);
        return document.RootElement.Clone();
    }
}
