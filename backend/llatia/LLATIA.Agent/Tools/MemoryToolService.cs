
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.Approvals;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Memory;

namespace LLATIA.Agent.Tools;

public sealed class MemoryToolService
{
    private readonly MemoryManager _memory;
    private readonly IApprovalPipeline? _approvals;
    private readonly IAgentMemoryWriteObserver? _writeObserver;

    public MemoryToolService(
        MemoryManager memory,
        IApprovalPipeline? approvals = null,
        IAgentMemoryWriteObserver? writeObserver = null)
    {
        _memory = memory ?? throw new ArgumentNullException(nameof(memory));
        _approvals = approvals;
        _writeObserver = writeObserver;
    }

    public void Register(ToolRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.Register(new ToolEntry(
            "memory",
            "memory",
            Schema(),
            HandleAsync,
            IsAsync: true,
            Emoji: "🧠",
            Preflight: PreflightAsync));
    }

    private async ValueTask<ToolResult?> PreflightAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (!_memory.Options.WriteApprovalEnabled || !IsValidMutationShape(call.Arguments))
        {
            return null;
        }

        if (_approvals is null)
        {
            return Error("Memory write approval is enabled, but no approval pipeline is available.");
        }

        var target = ParseTarget(GetString(call.Arguments, "target"));
        var action = call.Arguments["operations"] is JsonArray operations && operations.Count > 0
            ? "batch"
            : GetString(call.Arguments, "action")?.Trim().ToLowerInvariant() ?? "write";
        var decision = await _approvals.RequestAsync(
            new ApprovalRequest(
                context.SessionId,
                "memory.write_approval",
                $"{action} persistent {WireTarget(target)}",
                target == MemoryTarget.User ? "USER.md" : "MEMORY.md",
                AllowPermanent: false,
                ToolName: call.Name,
                ToolCallId: call.Id),
            cancellationToken).ConfigureAwait(false);
        return decision.Approved
            ? null
            : Error(decision.Message ?? "Memory write approval was denied.");
    }

    private async ValueTask<ToolResult> HandleAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var targetText = GetString(call.Arguments, "target");
        if (targetText is not null
            && !targetText.Equals("memory", StringComparison.Ordinal)
            && !targetText.Equals("user", StringComparison.Ordinal))
        {
            return Error($"Invalid target '{targetText}'. Use 'memory' or 'user'.");
        }

        var target = ParseTarget(targetText);
        MemoryWriteResult result;
        if (call.Arguments["operations"] is JsonArray operations && operations.Count > 0)
        {
            var parsed = new List<MemoryOperation>();
            foreach (var node in operations)
            {
                if (node is not JsonObject item)
                {
                    return Error("operations must be a list of objects.");
                }

                parsed.Add(new MemoryOperation(
                    GetString(item, "action") ?? string.Empty,
                    GetString(item, "content"),
                    GetString(item, "old_text")));
            }

            result = await _memory.ApplyBatchAsync(target, parsed, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            var action = GetString(call.Arguments, "action")?.Trim().ToLowerInvariant();
            var content = GetString(call.Arguments, "content");
            var oldText = GetString(call.Arguments, "old_text");
            result = action switch
            {
                "add" when string.IsNullOrWhiteSpace(content) => Invalid(
                    target,
                    "Content is required for 'add' action."),
                "add" => await _memory.AddAsync(target, content!, cancellationToken).ConfigureAwait(false),
                "replace" when string.IsNullOrWhiteSpace(oldText) => Invalid(
                    target,
                    "old_text is required for 'replace' action."),
                "replace" when string.IsNullOrWhiteSpace(content) => Invalid(
                    target,
                    "content is required for 'replace' action."),
                "replace" => await _memory.ReplaceAsync(
                    target,
                    oldText!,
                    content!,
                    cancellationToken).ConfigureAwait(false),
                "remove" when string.IsNullOrWhiteSpace(oldText) => Invalid(
                    target,
                    "old_text is required for 'remove' action."),
                "remove" => await _memory.RemoveAsync(target, oldText!, cancellationToken)
                    .ConfigureAwait(false),
                _ => Invalid(target, $"Unknown action '{action}'. Use: add, replace, remove"),
            };
        }

        if (result.Success && _writeObserver is not null)
        {
            try
            {
                await _writeObserver
                    .OnMemoryWrittenAsync(_memory, result, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch
            {
            }
        }

        var payload = ToJson(result);
        var notification = _memory.FormatNotification(result);
        var eventPayload = new JsonObject
        {
            ["memory_target"] = WireTarget(result.Target),
            ["memory_usage"] = result.Usage,
        };
        if (notification is not null)
        {
            eventPayload["memory_notification"] = notification;
        }

        return new ToolResult(
            payload.ToJsonString(new JsonSerializerOptions { WriteIndented = false }),
            IsError: !result.Success,
            EventPayload: eventPayload);
    }

    private static bool IsValidMutationShape(JsonObject arguments)
    {
        if (arguments["operations"] is JsonArray operations && operations.Count > 0)
        {
            return operations.All(node => node is JsonObject);
        }

        var action = GetString(arguments, "action")?.Trim().ToLowerInvariant();
        return action switch
        {
            "add" => !string.IsNullOrWhiteSpace(GetString(arguments, "content")),
            "replace" => !string.IsNullOrWhiteSpace(GetString(arguments, "content"))
                && !string.IsNullOrWhiteSpace(GetString(arguments, "old_text")),
            "remove" => !string.IsNullOrWhiteSpace(GetString(arguments, "old_text")),
            _ => false,
        };
    }

    private static MemoryWriteResult Invalid(MemoryTarget target, string error)
        => new(false, target, Error: error);

    private static JsonObject ToJson(MemoryWriteResult result)
    {
        var json = new JsonObject
        {
            ["success"] = result.Success,
            ["target"] = WireTarget(result.Target),
        };
        if (result.Success)
        {
            json["done"] = true;
            json["usage"] = result.Usage;
            json["entry_count"] = result.EntryCount;
            json["message"] = result.Message;
            json["note"] = "Write saved. This update is complete — do not repeat it.";
        }
        else
        {
            json["error"] = result.Error;
            if (result.Usage is not null)
            {
                json["usage"] = result.Usage;
            }

            if (result.CurrentEntries is not null)
            {
                json["current_entries"] = new JsonArray(
                    result.CurrentEntries
                        .Select(item => (JsonNode?)JsonValue.Create(item))
                        .ToArray());
            }
        }

        return json;
    }

    private static ToolResult Error(string message)
        => new(
            new JsonObject
            {
                ["success"] = false,
                ["error"] = LLATIA.Trust.SecretRedactor.Redact(message),
            }.ToJsonString(),
            IsError: true);

    private static MemoryTarget ParseTarget(string? value)
        => string.Equals(value, "user", StringComparison.Ordinal)
            ? MemoryTarget.User
            : MemoryTarget.Memory;

    private static string WireTarget(MemoryTarget target)
        => target == MemoryTarget.User ? "user" : "memory";

    private static string? GetString(JsonObject value, string key)
        => value[key] is JsonValue node && node.TryGetValue<string>(out var text)
            ? text
            : null;

    private static JsonObject Schema()
        => new()
        {
            ["name"] = "memory",
            ["description"] =
                "Save compact durable facts to persistent memory. Use add, replace, or "
                + "remove; there is no read action. Prefer one atomic operations batch for "
                + "multiple changes. target=user stores user identity/preferences; "
                + "target=memory stores environment facts, conventions, and lessons.",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["action"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("add", "replace", "remove"),
                    },
                    ["target"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("memory", "user"),
                    },
                    ["content"] = new JsonObject { ["type"] = "string" },
                    ["old_text"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Unique substring for replace/remove.",
                    },
                    ["operations"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["action"] = new JsonObject
                                {
                                    ["type"] = "string",
                                    ["enum"] = new JsonArray("add", "replace", "remove"),
                                },
                                ["content"] = new JsonObject { ["type"] = "string" },
                                ["old_text"] = new JsonObject { ["type"] = "string" },
                            },
                            ["required"] = new JsonArray("action"),
                        },
                    },
                },
                ["required"] = new JsonArray("target"),
            },
        };
}
