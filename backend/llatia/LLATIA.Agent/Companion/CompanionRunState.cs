using System.Text.Json;
using System.Text;
using LLATIA.Agent.Approvals;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Events;
using LLATIA.Core.Api;
using LLATIA.Trust;

namespace LLATIA.Agent.Companion;

internal sealed class CompanionRunState : IDisposable
{
    internal const int EventLimit = 128;
    private const int TextLimit = 128_000;
    private static readonly JsonSerializerOptions EventJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly object _sync = new();
    private readonly CancellationTokenSource _cancel = new();
    private readonly Queue<CompanionRunEvent> _events = new();
    private readonly Dictionary<string, (string SessionId, CompanionApproval Approval)> _pending = new();
    private readonly Dictionary<string, string> _fileChanges = new(OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly Dictionary<string, string> _toolTargets = new(StringComparer.Ordinal);
    private readonly Func<bool> _isAuthorized;
    private readonly CompanionRunRequest _request;
    private ApprovalPipeline? _approvals;
    private ApprovalMode _liveMode;
    private bool _sessionConsent;
    private string _status = "queued";
    private readonly StringBuilder _text = new();
    private string? _finishReason;
    private string? _error;
    private int _toolErrors;
    private long _inputTokens;
    private long _outputTokens;
    private long _sequence;

    public CompanionRunState(string runId, string owner, string fingerprint, string rootSessionId,
        CompanionRunRequest request, Func<bool> isAuthorized, ApprovalMode mode = ApprovalMode.Manual,
        bool sessionConsent = false)
    {
        RunId = runId;
        Owner = owner;
        Fingerprint = fingerprint;
        RootSessionId = rootSessionId;
        _request = request;
        _isAuthorized = isAuthorized;
        _liveMode = mode;
        _sessionConsent = sessionConsent;
    }

    public string RunId { get; }
    public string Owner { get; }
    public string Fingerprint { get; }
    public string RootSessionId { get; }
    public string Mode => _request.Mode;
    public CancellationToken Token => _cancel.Token;
    public Task Work { get; set; } = Task.CompletedTask;

    public void Start(ApprovalPipeline approvals)
    {
        lock (_sync)
        {
            _approvals = approvals;
            ApplyApprovalMode();
            if (_status == "queued")
            {
                _status = "running";
                AddEvent("run.started", new { });
            }
        }
    }

    public bool SetApprovalMode(ApprovalMode mode)
    {
        lock (_sync)
        {
            var revokeConsent = mode == ApprovalMode.Manual && _liveMode != ApprovalMode.Manual;
            if (revokeConsent) _sessionConsent = false;
            _liveMode = mode;
            ApplyApprovalMode();
            return revokeConsent;
        }
    }

    private void ApplyApprovalMode() => _approvals?.SetMode(
        _sessionConsent && _liveMode == ApprovalMode.Manual ? ApprovalMode.Off : _liveMode);

    public void Cancel()
    {
        lock (_sync)
        {
            if (_status is not ("queued" or "running" or "waiting_approval")) return;
            _status = "cancelling";
            AddEvent("run.cancelling", new { });
        }
        try { _cancel.Cancel(); }
        catch (AggregateException) { }
    }

    public bool Respond(string requestId, ApprovalChoice choice)
    {
        lock (_sync)
        {
            if (_cancel.IsCancellationRequested || !_isAuthorized()
                || !_pending.TryGetValue(requestId, out var pending)
                || !(pending.Approval.Choices ?? ["once", "deny"]).Contains(choice.ToString().ToLowerInvariant(), StringComparer.Ordinal)
                || _approvals?.RespondForSession(requestId, pending.SessionId, choice) != true)
                return false;
            _pending.Remove(requestId);
            if (choice == ApprovalChoice.SessionAll)
            {
                _sessionConsent = true;
                ApplyApprovalMode();
            }
            if (_status == "waiting_approval" && _pending.Count == 0) _status = "running";
            AddEvent("approval.resolved", new { request_id = requestId, choice = choice.ToString().ToLowerInvariant() });
            return true;
        }
    }

    public void Observe(AgentEvent evt)
    {
        var payload = evt.Payload;
        if (payload is not { ValueKind: JsonValueKind.Object }) return;
        lock (_sync)
        {
            switch (evt.Type.Value)
            {
                case "message.start":
                    _text.Clear();
                    AddEvent("message.start", new { message_id = String(payload.Value, "message_id") });
                    break;
                case "message.delta":
                    var replacement = Boolean(payload.Value, "replace");
                    var delta = String(payload.Value, replacement ? "text" : "delta");
                    if (replacement) _text.Clear();
                    _text.Append(delta.AsSpan(0, Math.Min(delta.Length, TextLimit - _text.Length)));
                    AddEvent("message.delta", new
                    {
                        message_id = String(payload.Value, "message_id"),
                        replace = replacement,
                    });
                    break;
                case "tool.start":
                case "tool.progress":
                case "tool.complete":
                    var error = Boolean(payload.Value, "is_error");
                    var name = SafeText(String(payload.Value, "name"), 128);
                    var callId = String(payload.Value, "tool_call_id");
                    long? exitCode = null;
                    string? detail = null;
                    var target = ToolTarget(payload.Value);
                    if (target.Length > 0 && callId.Length > 0) _toolTargets[callId] = target;
                    else if (callId.Length > 0) _toolTargets.TryGetValue(callId, out target);
                    target ??= "";
                    if (evt.Type.Value == "tool.complete")
                    {
                        if (error) _toolErrors++;
                        ObserveToolResult(payload.Value, name, error, out exitCode, out detail);
                    }
                    AddEvent(evt.Type.Value, new
                    {
                        tool_call_id = callId,
                        name,
                        is_error = error,
                        duration_ms = Number(payload.Value, "duration_ms"),
                        exit_code = exitCode,
                        error = detail,
                        target,
                    });
                    break;
                case "todo.updated":
                    if (payload.Value.TryGetProperty("todos", out var todos) && todos.ValueKind == JsonValueKind.Array)
                        AddEvent("todo.updated", new { todos, revision = Number(payload.Value, "revision") });
                    break;
                case "approval.request":
                    var id = String(payload.Value, "request_id");
                    if (id.Length == 0 || evt.SessionId is null) break;
                    var approval = new CompanionApproval(id,
                        SafeText(String(payload.Value, "tool_name"), 128),
                        SafeText(String(payload.Value, "description"), 1_000),
                        SafeText(String(payload.Value, "command"), 4_000),
                        (int)Math.Clamp(Number(payload.Value, "timeout_seconds"), 0, 600),
                        payload.Value.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array
                            ? choices.EnumerateArray().Select(value => value.GetString() ?? "").ToArray() : ["once", "deny"]);
                    _pending[id] = (evt.SessionId, approval);
                    if (_status == "running") _status = "waiting_approval";
                    AddEvent("approval.request", approval);
                    break;
                case "approval.expire":
                    var expiredId = String(payload.Value, "request_id");
                    if (!_pending.Remove(expiredId)) break;
                    if (_status == "waiting_approval" && _pending.Count == 0) _status = "running";
                    if (String(payload.Value, "status") == "resolved")
                        AddEvent("approval.resolved", new { request_id = expiredId, choice = Boolean(payload.Value, "approved") ? "once" : "deny" });
                    else AddEvent("approval.expire", new { request_id = expiredId });
                    break;
            }
        }
    }

    public void Finish(AgentTurnResult? result, string? failure)
    {
        lock (_sync)
        {
            _pending.Clear();
            _approvals = null;
            if (result?.Response is not null)
            {
                _text.Clear();
                _text.Append(Limit(result.Response, TextLimit));
            }
            _finishReason = result?.FinishReason;
            _inputTokens = result?.Usage.InputTokens ?? 0;
            _outputTokens = result?.Usage.OutputTokens ?? 0;
            _status = result?.Completed == true ? (_toolErrors > 0 || failure is not null ? "completed_with_errors" : "completed")
                : _cancel.IsCancellationRequested ? "cancelled"
                : result?.Interrupted == true ? "interrupted"
                : "failed";
            var error = failure ?? result?.Error?.SafeMessage;
            _error = error is null ? null : SafeText(error, 2_000);
            if (_status == "failed" && string.IsNullOrEmpty(_error)) _error = "The Agent turn did not complete.";
            if (_status == "completed_with_errors" && string.IsNullOrEmpty(_error))
                _error = "One or more tools reported an error. Review the task progress before relying on the result.";
            AddEvent("run." + _status, new { finish_reason = _finishReason, error = _error });
        }
    }

    public CompanionRunSnapshot Snapshot(long after)
    {
        lock (_sync)
        {
            var reset = after > _sequence || (_events.TryPeek(out var first) && after < first.Sequence - 1);
            return new CompanionRunSnapshot(RunId, _request.RequestId, _request.ConversationId, _request.Mode,
                _status, SafeText(_text.ToString(), TextLimit), _finishReason, _error, _inputTokens, _outputTokens, _toolErrors,
                _fileChanges.Select(pair => new CompanionFileChange(pair.Key, pair.Value)).ToArray(),
                _sequence, reset, _pending.Values.Select(value => value.Approval).ToArray(),
                reset ? _events.ToArray() : _events.Where(evt => evt.Sequence > after).ToArray());
        }
    }

    private void AddEvent<T>(string type, T payload)
    {
        _events.Enqueue(new CompanionRunEvent(++_sequence, type, JsonSerializer.SerializeToElement(payload, EventJson)));
        if (_events.Count > EventLimit) _events.Dequeue();
    }

    private void ObserveToolResult(JsonElement payload, string tool, bool error, out long? exitCode, out string? detail)
    {
        exitCode = null;
        detail = null;
        var resultText = String(payload, "result");
        if (string.IsNullOrEmpty(resultText)) return;
        try
        {
            using var result = JsonDocument.Parse(resultText);
            var root = result.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            if (error)
            {
                detail = SafeText(String(root, "error"), 1_000);
            }
            if (tool == "terminal" && root.TryGetProperty("exit_code", out var code)
                && code.ValueKind == JsonValueKind.Number && code.TryGetInt64(out var value))
                exitCode = value;
            if (!error && (tool is "write_file" or "patch"))
            {
                AddFileChanges(root, "files_modified", "modified");
                AddFileChanges(root, "files_created", "created");
                AddFileChanges(root, "files_deleted", "deleted");
            }
        }
        catch (JsonException) { }
    }

    private void AddFileChanges(JsonElement result, string field, string action)
    {
        if (!result.TryGetProperty(field, out var paths) || paths.ValueKind != JsonValueKind.Array) return;
        foreach (var path in paths.EnumerateArray())
        {
            if (path.ValueKind != JsonValueKind.String || path.GetString() is not { Length: > 0 } value) continue;
            var key = SafeText(value, 2_048);
            if (_fileChanges.Count >= 64 && !_fileChanges.ContainsKey(key)) break;
            _fileChanges[key] = action;
        }
    }

    private static string ToolTarget(JsonElement payload)
    {
        if (!payload.TryGetProperty("arguments", out var arguments)) return "";
        var raw = arguments.ValueKind == JsonValueKind.String ? arguments.GetString() ?? "" : arguments.GetRawText();
        if (string.IsNullOrWhiteSpace(raw)) return "";
        try
        {
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var key in new[] { "path", "file", "target", "command", "query", "pattern", "glob" })
                {
                    if (document.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                        && value.GetString() is { Length: > 0 } text)
                        return SafeText(text, 240);
                }
            }
        }
        catch (JsonException) { }
        return SafeText(raw, 240);
    }

    private static string String(JsonElement payload, string name)
        => payload.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static bool Boolean(JsonElement payload, string name)
        => payload.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static long Number(JsonElement payload, string name)
        => payload.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number : 0;

    private static string SafeText(string text, int limit) => Limit(SecretRedactor.Redact(text), limit);
    private static string Limit(string text, int limit) => text.Length <= limit ? text : text[..limit];

    public void Dispose() => _cancel.Dispose();
}
