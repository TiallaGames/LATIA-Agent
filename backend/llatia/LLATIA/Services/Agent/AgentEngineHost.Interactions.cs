using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Engine;

namespace LLATIA.Services.Agent;

public sealed partial class AgentEngineHost
{
    private readonly ConcurrentDictionary<string, AgentInteractionProfile> _interactionProfiles = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _interactionGate = new(1, 1);
    private bool _interactionsLoaded;
    private static readonly JsonSerializerOptions InteractionJson = new(JsonSerializerDefaults.Web);

    private async Task LoadInteractionProfilesAsync(CancellationToken ct)
    {
        await _interactionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_interactionsLoaded) return;
            var file = Path.Combine(Home.Directory, "desktop-workflows.json");
            if (File.Exists(file))
            {
                var data = JsonSerializer.Deserialize<ConcurrentDictionary<string, AgentInteractionProfile>>(await File.ReadAllTextAsync(file, ct).ConfigureAwait(false), InteractionJson);
                if (data is not null) foreach (var pair in data) { pair.Value.Validate(); _interactionProfiles[pair.Key] = pair.Value; }
            }
            _interactionsLoaded = true;
        }
        finally { _interactionGate.Release(); }
    }

    public async Task<AgentInteractionProfile> GetInteractionProfileAsync(string sessionId, CancellationToken ct)
    {
        await EnsureWorkspaceReadyAsync(ct).ConfigureAwait(false);
        if (await Sessions.GetSessionAsync(sessionId, ct).ConfigureAwait(false) is null) throw new ArgumentException("Unknown conversation.");
        await LoadInteractionProfilesAsync(ct).ConfigureAwait(false);
        return _interactionProfiles.TryGetValue(sessionId, out var profile) ? profile : new();
    }

    public async Task<AgentInteractionProfile> SaveInteractionProfileAsync(string sessionId, AgentInteractionProfile profile, CancellationToken ct)
    {
        profile.Validate();
        await GetInteractionProfileAsync(sessionId, ct).ConfigureAwait(false);
        await _interactionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var next = _interactionProfiles.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            next[sessionId] = profile;
            var file = Path.Combine(Home.Directory, "desktop-workflows.json");
            var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(next, InteractionJson), ct).ConfigureAwait(false);
                File.Move(temporary, file, overwrite: true);
                _interactionProfiles[sessionId] = profile;
                Interlocked.Increment(ref _skillFilterGeneration);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            return profile;
        }
        finally { _interactionGate.Release(); }
    }

    public async Task<object?> GetWorkspaceUsageAsync(string sessionId, CancellationToken ct)
    {
        await EnsureWorkspaceReadyAsync(ct).ConfigureAwait(false);
        if (!_engines.TryGetValue(sessionId, out var engine))
        {
            if (await Sessions.GetSessionAsync(sessionId, ct).ConfigureAwait(false) is null) return null;
            engine = await GetOrCreateEngineAsync(sessionId, ct).ConfigureAwait(false);
        }
        var value = await engine.GetContextBreakdown(ct).ConfigureAwait(false);
        var messages = await Sessions.GetMessagesAsync(sessionId, cancellationToken: ct).ConfigureAwait(false);
        return new
        {
            phase = engine.State == AgentEngineState.Idle ? "terminal" : "preRequest",
            contextWindowTokens = value.ContextMax,
            totalTokens = value.ContextUsed,
            messageCount = messages.Count,
            updatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            categories = value.Categories.GroupBy(item => item.Id switch
            {
                "system_prompt" => "systemPrompt", "tool_definitions" => "tools", "skills" => "skills", "conversation" => "conversation", _ => "other",
            }).Select(group => new { key = group.Key, tokens = group.Sum(item => item.Tokens) }).ToArray(),
        };
    }
    public async Task<object> GetWorkspaceTodoAsync(string sessionId,CancellationToken ct)
    {
        await GetInteractionProfileAsync(sessionId,ct).ConfigureAwait(false);
        var items=_todo is null?Array.Empty<LLATIA.Agent.Tools.TodoItem>():await _todo.ReadAsync(sessionId,ct).ConfigureAwait(false);
        return new {todos=items,updatedAt=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()};
    }

    public async Task<object> CompactWorkspaceAsync(string sessionId, CancellationToken ct)
    {
        var engine = await GetOrCreateEngineAsync(sessionId, ct).ConfigureAwait(false);
        var result = await engine.CompressAsync(cancellationToken: ct).ConfigureAwait(false);
        if (result.Compressed && !string.IsNullOrEmpty(result.SessionId) && result.SessionId != sessionId)
            await SaveInteractionProfileAsync(result.SessionId, await GetInteractionProfileAsync(sessionId, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        return new { ok = result.Compressed, sessionId = result.SessionId, busy = result.LockContended, timedOut = result.TimedOut };
    }
}
