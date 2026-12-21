using System;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Services.Agent;

public sealed partial class WorkspaceRpc
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource<long>> _runtimeTerminals = new(StringComparer.Ordinal);

    private async Task<object> RunDesktopRuntimeAsync(JsonElement args, CancellationToken ct)
    {
        var id = Text(args, "sessionId");
        using var run = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        var terminal = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_submissionLock)
        {
            if (IsSessionBusy(id) || !_runs.TryAdd(id, run)) throw new InvalidOperationException("The session is already running.");
            _runtimeTerminals[id] = terminal;
        }
        try
        {
            using var voice = TiallaReplyAudio.Begin(Optional(args, "voiceMode"),
                segment => Publish("voice.segment", id, JsonSerializer.SerializeToElement(segment, Json)));
            var mode = Optional(args, "approvalMode");
            if (_gateway.IsRemoteWorkspace && mode is not null)
                throw new NotSupportedException("The remote Gateway does not support turn-scoped approval overrides. Configure its approval policy explicitly.");
            using var approvalScope = _gateway.IsRemoteWorkspace ? null : LocalEngine.BeginDesktopApprovalScope(mode);
            if (Boolean(args, "rewind"))
                await _gateway.RewindPromptAsync(id, Integer(args, "userOrdinal", -1), Text(args, "text"), run.Token).ConfigureAwait(false);
            else await _gateway.SubmitPromptAsync(id, Text(args, "text"), run.Token).ConfigureAwait(false);
            var sequence = await terminal.Task.WaitAsync(run.Token).ConfigureAwait(false);
            return new { sequence, audio = voice.Take() };
        }
        finally { _runtimeTerminals.TryRemove(id, out _); _runs.TryRemove(id, out _); }
    }
}
