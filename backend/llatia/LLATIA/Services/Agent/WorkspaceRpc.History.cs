using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Services.Agent;

public sealed partial class WorkspaceRpc
{
    private async Task RewindWorkspacePromptAsync(JsonElement args, CancellationToken ct)
    {
        var sessionId = Text(args, "sessionId");
        if (IsSessionBusy(sessionId)) throw new InvalidOperationException("Stop the current turn before editing history.");
        var history = await _gateway.GetHistoryAsync(sessionId, ct).ConfigureAwait(false);
        var users = history.Where(message => message.Role.Equals("user", StringComparison.OrdinalIgnoreCase) && !message.IsCompressedSummary).ToArray();
        if (users.Length == 0) throw new InvalidOperationException("There is no user message to edit.");
        var targetId = Optional(args, "messageId");
        var ordinal = targetId is not null && targetId.StartsWith("history:", StringComparison.Ordinal)
            ? Array.FindIndex(users, message => "history:" + message.Id == targetId)
            : Boolean(args, "lastUser") ? users.Length - 1 : Integer(args, "userOrdinal", -1);
        if (ordinal < 0 || ordinal >= users.Length) throw new InvalidOperationException("The selected message is no longer in this conversation.");
        var prompt = Optional(args, "text") ?? users[ordinal].Content;
        if (string.IsNullOrWhiteSpace(prompt)) throw new ArgumentException("The message cannot be empty.");
        await _gateway.RewindPromptAsync(sessionId, ordinal, prompt, ct).ConfigureAwait(false);
    }
}
