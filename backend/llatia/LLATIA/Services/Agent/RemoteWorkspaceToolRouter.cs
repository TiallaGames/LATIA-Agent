using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Execution.Backends;
using LLATIA.Agent.Remote;
using LLATIA.Agent.SafetyTwin;
using LLATIA.Agent.Tools;

namespace LLATIA.Services.Agent;

internal sealed class RemoteWorkspaceToolRouter(RemoteEnvironmentManager environments)
    : IToolExecutionRouter
{
    private static readonly HashSet<string> RoutedNames = new(StringComparer.Ordinal)
    {
        "terminal", "process", "close_terminal",
        "read_file", "write_file", "patch", "search_files",
        "execute_code",
    };

    public bool ShouldRoute(string toolName) =>
        environments.IsRemoteActive
        && (RoutedNames.Contains(toolName)
            || toolName.StartsWith("mcp__", StringComparison.Ordinal));

    public async ValueTask<ToolResult> ExecuteAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (!environments.IsRemoteReady)
        {
            return Error(
                "remote_not_ready",
                $"The selected execution location is {environments.ActiveSnapshot.State}; local fallback is disabled.");
        }
        try
        {
            return call.Name switch
            {
                "terminal" => await TerminalAsync(call, context, cancellationToken).ConfigureAwait(false),
                "read_file" => await ReadFileAsync(call, cancellationToken).ConfigureAwait(false),
                "write_file" => await WriteFileAsync(call, context, cancellationToken).ConfigureAwait(false),
                "execute_code" => await ExecuteCodeAsync(call, context, cancellationToken).ConfigureAwait(false),
                "process" or "close_terminal" => Error(
                    "remote_capability_unavailable",
                    "Interactive process control is not available remotely yet. Background task recovery remains visible in Remote Environments."),
                "patch" => Error(
                    "remote_capability_unavailable",
                    "Remote patch is disabled until the helper provides an fd-relative atomic patch primitive; local fallback is disabled."),
                "search_files" => Error(
                    "remote_capability_unavailable",
                    "Remote recursive search is disabled until fd-by-fd traversal is available; local fallback is disabled."),
                _ when call.Name.StartsWith("mcp__", StringComparison.Ordinal) => Error(
                    "remote_capability_unavailable",
                    "Remote dynamic MCP transport is not configured for this server; local MCP fallback is disabled."),
                _ => Error("remote_route_missing", "This tool has no remote route; local fallback is disabled."),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is
            ArgumentException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return Error("remote_execution_failed", Safe(exception.Message));
        }
    }

    private async ValueTask<ToolResult> TerminalAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var command = String(call.Arguments, "command");
        var tokens = Tokenize(command);
        if (tokens.Count == 0)
        {
            return Error("invalid_arguments", "terminal requires one executable followed by argument tokens.");
        }
        if (Boolean(call.Arguments, "pty"))
        {
            return Error("remote_capability_unavailable", "Remote PTY is not supported; local fallback is disabled.");
        }
        var timeoutSeconds = Math.Clamp(Integer(call.Arguments, "timeout") ?? 300, 1, 86_400);
        SafetyTwinRuntime.BlockUnobservableEffect(
            "remote process without syscall/file/network observation");
        var root = environments.ActiveSnapshot.Definition.WorkspaceRoot;
        var requestedDirectory = String(call.Arguments, "workdir");
        var workingDirectory = RemotePathPolicy.ResolveUnderRoot(root, requestedDirectory, allowEmpty: true);
        var result = await environments.ExecuteAsync(
                new BackendCommandRequest
                {
                    RequestId = call.Id,
                    Executable = tokens[0],
                    Arguments = tokens.Skip(1).ToArray(),
                    WorkingDirectory = workingDirectory,
                    Timeout = TimeSpan.FromSeconds(timeoutSeconds),
                    MaximumOutputBytes = 4L * 1024 * 1024,
                    RunInBackground = Boolean(call.Arguments, "background"),
                    SideEffect = BackendSideEffectKind.ExternalSideEffect,
                    IdempotencyKey = Idempotency(context, call),
                },
                cancellationToken)
            .ConfigureAwait(false);
        return Json(new JsonObject
        {
            ["output"] = result.StandardOutput,
            ["stderr"] = result.StandardError,
            ["exit_code"] = result.ExitCode,
            ["status"] = result.BackgroundTaskId is not null
                ? "running"
                : result.TimedOut ? "timeout" : "exited",
            ["background_task_id"] = result.BackgroundTaskId,
            ["timed_out"] = result.TimedOut,
            ["truncated"] = result.Truncated,
            ["cwd"] = result.WorkingDirectory,
            ["execution_location"] = environments.ActiveSnapshot.Definition.DisplayName,
            ["replayed_from_ledger"] = result.ReplayedFromLedger,
        }, result.TimedOut || (result.BackgroundTaskId is null && result.ExitCode != 0));
    }

    private async ValueTask<ToolResult> ReadFileAsync(
        ToolCall call,
        CancellationToken cancellationToken)
    {
        var path = String(call.Arguments, "path");
        if (string.IsNullOrWhiteSpace(path))
        {
            return Error("invalid_arguments", "read_file requires path.");
        }
        var offset = Math.Max(1, Integer(call.Arguments, "offset") ?? 1);
        var limit = Math.Clamp(Integer(call.Arguments, "limit") ?? 200, 1, 2_000);
        var result = await environments.ReadFileAsync(
                new BackendFileRequest
                {
                    RequestId = call.Id,
                    Path = path,
                    MaximumBytes = 4L * 1024 * 1024,
                },
                cancellationToken)
            .ConfigureAwait(false);
        var text = Encoding.UTF8.GetString(result.Content);
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var selected = lines.Skip(offset - 1).Take(limit).ToArray();
        var body = string.Join(
            Environment.NewLine,
            selected.Select((line, index) => $"{offset + index}|{line}"));
        if (offset - 1 + selected.Length < lines.Length || result.Truncated)
        {
            body += Environment.NewLine +
                    $"[remote read_file truncated; continue with offset={offset + selected.Length}]";
        }
        return new ToolResult(body);
    }

    private async ValueTask<ToolResult> WriteFileAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var path = String(call.Arguments, "path");
        var content = String(call.Arguments, "content", allowNull: true);
        if (string.IsNullOrWhiteSpace(path) || content is null)
        {
            return Error("invalid_arguments", "write_file requires path and string content.");
        }
        SafetyTwinRuntime.AuthorizeDeclaredFileMutation();
        var result = await environments.WriteFileAsync(
                new BackendFileRequest
                {
                    RequestId = call.Id,
                    Path = path,
                    Content = Encoding.UTF8.GetBytes(content),
                    MaximumBytes = 128L * 1024 * 1024,
                    IdempotencyKey = Idempotency(context, call),
                },
                cancellationToken)
            .ConfigureAwait(false);
        return Json(new JsonObject
        {
            ["success"] = result.Succeeded,
            ["path"] = path,
            ["exit_code"] = result.ExitCode,
            ["replayed_from_ledger"] = result.ReplayedFromLedger,
        }, !result.Succeeded);
    }

    private async ValueTask<ToolResult> ExecuteCodeAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var code = String(call.Arguments, "code");
        if (string.IsNullOrWhiteSpace(code) || code.Length > 100_000)
        {
            return Error("invalid_arguments", "execute_code requires 1-100000 Python characters.");
        }
        SafetyTwinRuntime.BlockUnobservableEffect(
            "remote code execution without syscall/file/network observation");
        var timeoutSeconds = Math.Clamp(Integer(call.Arguments, "timeout") ?? 300, 1, 300);
        var resetRequested = call.Arguments["reset"] is JsonValue resetValue
                             && resetValue.TryGetValue<bool>(out var reset)
                             && reset;
        var result = await environments.ExecuteAsync(
                new BackendCommandRequest
                {
                    RequestId = call.Id,
                    Executable = "python3",
                    Arguments = ["-I", "-c", code],
                    WorkingDirectory = environments.ActiveSnapshot.Definition.WorkspaceRoot,
                    Timeout = TimeSpan.FromSeconds(timeoutSeconds),
                    MaximumOutputBytes = 4L * 1024 * 1024,
                    SideEffect = BackendSideEffectKind.ExternalSideEffect,
                    IdempotencyKey = Idempotency(context, call),
                },
                cancellationToken)
            .ConfigureAwait(false);
        return Json(new JsonObject
        {
            ["success"] = result.Succeeded,
            ["exit_code"] = result.ExitCode,
            ["timed_out"] = result.TimedOut,
            ["stdout"] = result.StandardOutput,
            ["stderr"] = result.StandardError,
            ["truncated"] = result.Truncated,
            ["execution_location"] = environments.ActiveSnapshot.Definition.DisplayName,
            ["replayed_from_ledger"] = result.ReplayedFromLedger,
            ["kernel"] = new JsonObject
            {
                ["mode"] = "per-call",
                ["reset_requested"] = resetRequested,
            },
        }, !result.Succeeded);
    }

    private static string Idempotency(ToolExecutionContext context, ToolCall call) =>
        $"agent-tool:{context.SessionId}:{call.Id}";

    private static IReadOnlyList<string> Tokenize(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return [];
        }
        var result = new List<string>();
        var current = new StringBuilder();
        char quote = '\0';
        var escaped = false;
        foreach (var character in command.Trim())
        {
            if (escaped)
            {
                current.Append(character);
                escaped = false;
                continue;
            }
            if (character == '\\')
            {
                escaped = true;
                continue;
            }
            if (quote != '\0')
            {
                if (character == quote) quote = '\0'; else current.Append(character);
                continue;
            }
            if (character is '\'' or '"')
            {
                quote = character;
                continue;
            }
            if (char.IsWhiteSpace(character))
            {
                Flush(result, current);
                continue;
            }
            if (character is '|' or '&' or ';' or '<' or '>' or '\r' or '\n' or '`')
            {
                throw new ArgumentException(
                    "Remote terminal accepts executable + argument tokens; shell operators and substitutions are disabled.");
            }
            if (character == '$')
            {
                throw new ArgumentException("Remote terminal variable/substitution expansion is disabled.");
            }
            current.Append(character);
        }
        if (escaped || quote != '\0')
        {
            throw new ArgumentException("Remote terminal contains an incomplete escape or quote.");
        }
        Flush(result, current);
        return result;
    }

    private static void Flush(ICollection<string> target, StringBuilder current)
    {
        if (current.Length == 0) return;
        target.Add(current.ToString());
        current.Clear();
    }

    private static string? String(JsonObject arguments, string name, bool allowNull = false)
    {
        if (!arguments.TryGetPropertyValue(name, out var node) || node is null)
        {
            return allowNull ? null : string.Empty;
        }
        return node is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : allowNull ? null : string.Empty;
    }

    private static int? Integer(JsonObject arguments, string name) =>
        arguments.TryGetPropertyValue(name, out var node)
        && node is JsonValue value
        && value.TryGetValue<int>(out var number)
            ? number
            : null;

    private static bool Boolean(JsonObject arguments, string name) =>
        arguments.TryGetPropertyValue(name, out var node)
        && node is JsonValue value
        && value.TryGetValue<bool>(out var flag)
        && flag;

    private static ToolResult Json(JsonObject payload, bool isError = false) =>
        new(payload.ToJsonString(), isError, payload.DeepClone().AsObject());

    private static ToolResult Error(string code, string message) => Json(new JsonObject
    {
        ["error"] = code,
        ["message"] = message,
        ["execution_location"] = "remote",
        ["local_fallback"] = false,
    }, isError: true);

    private static string Safe(string value)
    {
        value = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return value.Length <= 300 ? value : value[..300];
    }
}
