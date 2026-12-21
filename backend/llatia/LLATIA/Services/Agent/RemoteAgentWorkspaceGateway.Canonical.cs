using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Events;

namespace LLATIA.Services.Agent;

public sealed partial class RemoteAgentWorkspaceGateway
{
    private volatile bool _canonicalWire;
    private TaskCompletionSource<bool>? _protocolReady;
    private readonly ConcurrentDictionary<string, CanonicalFence> _canonicalFences = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CanonicalPrompt> _canonicalPrompts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, string>> _canonicalImages = new(StringComparer.Ordinal);

    private sealed record CanonicalFence(string? Profile, long Revision, long Generation);
    private sealed record CanonicalPrompt(string SessionId, long Generation);

    private void ObserveCanonicalFence(string sessionId, JsonElement value, string? profile = null, long? generation = null)
    {
        if (!_canonicalWire || string.IsNullOrWhiteSpace(sessionId) || value.ValueKind != JsonValueKind.Object) return;
        var revision = ReadLong(value, "revision", -1);
        var execution = generation ?? ReadLong(value, "execution_generation", -1);
        if (value.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object)
            profile ??= ReadString(info, "profile_name");
        _canonicalFences.AddOrUpdate(sessionId,
            _ => new(string.IsNullOrWhiteSpace(profile) ? null : profile, revision, execution),
            (_, previous) => new(string.IsNullOrWhiteSpace(profile) ? previous.Profile : profile,
                Math.Max(previous.Revision, revision), Math.Max(previous.Generation, execution)));
    }

    private CanonicalFence RequireCanonicalFence(string sessionId)
    {
        if (!_canonicalFences.TryGetValue(sessionId, out var fence) || fence.Generation < 0)
            throw new InvalidOperationException("Reopen the remote session to establish its current execution identity.");
        return fence;
    }

    private async Task PublishCanonicalSnapshotAsync(string sessionId, JsonElement snapshot, CancellationToken ct)
    {
        if (!_canonicalWire) return;
        ObserveCanonicalFence(sessionId, snapshot);
        if (!snapshot.TryGetProperty("prompts", out var prompts) || prompts.ValueKind != JsonValueKind.Array) return;
        foreach (var prompt in prompts.EnumerateArray())
        {
            var kind = ReadString(prompt, "kind");
            if (kind is not ("approval" or "clarify")) continue;
            var type = kind + ".request";
            var payload = NormalizeCanonicalEvent(type, sessionId, prompt, ReadLong(prompt, "execution_generation", -1));
            await _events.PublishAsync(new AgentEvent(AgentEventType.Parse(type), sessionId, payload), ct).ConfigureAwait(false);
        }
    }

    private JsonElement NormalizeCanonicalEvent(string type, string sessionId, JsonElement payload, long generation)
    {
        if (!_canonicalWire || payload.ValueKind != JsonValueKind.Object || !type.StartsWith("approval.", StringComparison.Ordinal)
            && !type.StartsWith("clarify.", StringComparison.Ordinal)) return payload;
        var promptId = ReadString(payload, "prompt_id");
        if (promptId.Length == 0) return payload;
        if (type.EndsWith(".settled", StringComparison.Ordinal) || type.EndsWith(".expire", StringComparison.Ordinal))
            _canonicalPrompts.TryRemove(promptId, out _);
        else if (type.EndsWith(".request", StringComparison.Ordinal))
        {
            if (generation < 0 && _canonicalFences.TryGetValue(sessionId, out var fence)) generation = fence.Generation;
            if (generation >= 0) _canonicalPrompts[promptId] = new(sessionId, generation);
        }
        var normalized = JsonNode.Parse(payload.GetRawText())!.AsObject();
        normalized["request_id"] = promptId;
        return JsonSerializer.SerializeToElement(normalized);
    }

    private (string Method, IReadOnlyDictionary<string, object?> Params) PrepareCanonicalRequest(string method,
        IReadOnlyDictionary<string, object?> parameters)
    {
        if (!_canonicalWire) return (method, parameters);
        var result = new Dictionary<string, object?>(parameters);
        var sessionId = result.TryGetValue("session_id", out var id) ? id as string : null;
        var stored = sessionId is not null && _storedByRuntime.TryGetValue(sessionId, out var mapped) ? mapped : sessionId;
        CanonicalFence? fence = null;
        if (stored is not null) _canonicalFences.TryGetValue(stored, out fence);

        switch (method)
        {
            case "session.create":
                result["request_id"] = result.Remove("idempotency_key", out var requestId) ? requestId : Guid.NewGuid().ToString("N");
                result.Remove("cols");
                result["source"] = "gui";
                break;
            case "session.resume":
                result["source"] = "desktop";
                result["omit_messages"] = true;
                break;
            case "prompt.submit":
                if (!result.ContainsKey("submission_id")) result["submission_id"] = Guid.NewGuid().ToString("N");
                result["surface"] = "desktop";
                break;
            case "session.interrupt":
                result["execution_generation"] = RequireCanonicalFence(stored!).Generation;
                if (!result.ContainsKey("hold_queue")) result["hold_queue"] = true;
                break;
            case "approval.respond":
            case "clarify.respond":
                var promptId = result.Remove("request_id", out var promptValue) ? promptValue as string : null;
                if (promptId is null || !_canonicalPrompts.TryGetValue(promptId, out var prompt)
                    || (stored is not null && stored != prompt.SessionId)
                    || RequireCanonicalFence(prompt.SessionId).Generation != prompt.Generation)
                    throw new InvalidOperationException("The remote interaction is stale. Reopen the session before answering.");
                stored = prompt.SessionId;
                result["session_id"] = RuntimeFor(stored) ?? stored;
                result["prompt_id"] = promptId;
                result["execution_generation"] = prompt.Generation;
                break;
            case "config.set":
                result.Remove("provider");
                break;
        }
        if (stored is not null && _canonicalFences.TryGetValue(stored, out fence) && fence.Profile is { Length: > 0 } profile)
            result["profile"] = profile;
        return (method, result);
    }

    private async Task<JsonElement> MutateCanonicalSessionAsync(string stored, string operation,
        object payload, CancellationToken ct, string sessionNamespace)
    {
        var runtime = await EnsureRuntimeAsync(stored, ct, sessionNamespace).ConfigureAwait(false);
        var fence = RequireCanonicalFence(stored);
        if (fence.Revision < 0) throw new InvalidOperationException("The remote session revision is unavailable.");
        var reply = await RequestAsync("session.mutate", new Dictionary<string, object?>
        {
            ["session_id"] = runtime,
            ["request_id"] = Guid.NewGuid().ToString("N"),
            ["expected_revision"] = fence.Revision,
            ["expected_generation"] = fence.Generation,
            ["operation"] = operation,
            ["payload"] = payload,
        }, RequestTimeout, ct, sessionNamespace).ConfigureAwait(false);
        ObserveCanonicalFence(stored, reply);
        if (ReadString(reply, "status") == "confirmation_required")
            throw new InvalidOperationException("The remote gateway requires an explicit confirmation for this model or session policy.");
        return reply;
    }

    private async Task WaitForCanonicalAdmissionAsync(string runtime, string sessionId, JsonElement receipt,
        CancellationToken ct, string sessionNamespace)
    {
        if (ReadBoolean(receipt, "voice_stopped", false)) return;
        var admissionId = ReadString(receipt, "admission_id");
        if (admissionId.Length == 0) throw new InvalidDataException("The remote authority did not return an admission receipt.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(PromptTimeout);
        while (true)
        {
            ObserveCanonicalFence(sessionId, receipt);
            var status = ReadString(receipt, "status");
            if (status == "terminal") return;
            if (status == "unknown") throw new InvalidOperationException("The remote gateway could not determine the turn outcome; reopen its session before retrying.");
            if (status is not ("queued" or "started")) throw new InvalidDataException("The remote gateway returned an unsupported admission status.");
            await Task.Delay(TimeSpan.FromMilliseconds(700), timeout.Token).ConfigureAwait(false);
            try
            {
                receipt = await RequestAsync("prompt.receipt", new Dictionary<string, object?>
                {
                    ["session_id"] = runtime, ["admission_id"] = admissionId,
                }, RequestTimeout, timeout.Token, sessionNamespace).ConfigureAwait(false);
            }
            catch (Exception error) when (!timeout.IsCancellationRequested && error is IOException or TimeoutException or OperationCanceledException)
            {
                // The read is safe to retry; the admission itself must never be submitted again.
                runtime = await EnsureRuntimeAsync(sessionId, timeout.Token, sessionNamespace).ConfigureAwait(false);
            }
        }
    }
}
