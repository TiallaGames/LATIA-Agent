using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Permissions;

namespace LLATIA.Services.Agent;

public sealed class WorkspaceApprovalBroker : IToolApprovalHandler, IDisposable
{
    private readonly ConcurrentDictionary<string, PendingApproval> _pending = new();

    public event Action<string, string?, object>? Changed;

    public async Task<ToolApprovalResponse> RequestApprovalAsync(ToolPermissionRequest request, CancellationToken cancellationToken)
    {
        var publisher = Changed;
        if (publisher is null || cancellationToken.IsCancellationRequested) return ToolApprovalResponse.Denied;

        var id = "core-" + Guid.NewGuid().ToString("N");
        var pending = new PendingApproval(request.SessionId);
        if (!_pending.TryAdd(id, pending)) return ToolApprovalResponse.Denied;
        try
        {
            var choices = request.SessionId is null ? new[] { "once", "deny" } : new[] { "once", "session", "deny" };
            publisher("approval.request", request.SessionId, new
            {
                request_id = id,
                description = string.IsNullOrWhiteSpace(request.Reason) ? request.Action.Title : request.Reason,
                command = request.Resource.Display,
                choices,
            });
            return await pending.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return ToolApprovalResponse.Denied; }
        finally
        {
            _pending.TryRemove(id, out _);
            Changed?.Invoke("approval.expire", request.SessionId, new { request_id = id });
        }
    }

    public bool Respond(string id, string? sessionId, string response)
    {
        if (!_pending.TryGetValue(id, out var pending) || pending.SessionId != sessionId) return false;
        ToolApprovalResponse? result = response switch
        {
            "once" => ToolApprovalResponse.AllowOnce,
            "session" when sessionId is not null => new(true, ToolPermissionScope.CurrentSession),
            "deny" => ToolApprovalResponse.Denied,
            _ => null,
        };
        return result is not null && pending.Completion.TrySetResult(result);
    }

    public void Dispose()
    {
        foreach (var approval in _pending.Values) approval.Completion.TrySetResult(ToolApprovalResponse.Denied);
    }

    private sealed record PendingApproval(string? SessionId)
    {
        public TaskCompletionSource<ToolApprovalResponse> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
