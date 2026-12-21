
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Tools;

namespace LLATIA.Agent.Cron;

public sealed class CronJobToolService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly CronStore _store;
    private readonly CronExecutionLedger? _executions;

    public CronJobToolService(CronStore store, CronExecutionLedger? executions = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _executions = executions;
    }

    public void Register(ToolRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.Register(CreateEntry());
    }

    public ToolEntry CreateEntry()
    {
        return new ToolEntry(
            "cronjob",
            "cron",
            new JsonObject
            {
                ["name"] = "cronjob",
                ["description"] =
                    "Create, list, update, trigger, or inspect durable runs for scheduled jobs.",
                ["parameters"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["action"] = EnumSchema("create", "list", "update", "trigger", "rearm", "runs"),
                        ["job_id"] = StringSchema(),
                        ["name"] = StringSchema(),
                        ["prompt"] = StringSchema(),
                        ["schedule"] = StringSchema(),
                        ["deliver"] = StringSchema(),
                        ["enabled"] = new JsonObject { ["type"] = "boolean" },
                        ["skills"] = StringArraySchema(),
                        ["enabled_toolsets"] = StringArraySchema(),
                        ["script"] = StringSchema(),
                        ["workdir"] = StringSchema(),
                        ["profile"] = StringSchema(),
                        ["model"] = StringSchema(),
                        ["provider"] = StringSchema(),
                        ["no_agent"] = new JsonObject { ["type"] = "boolean" },
                        ["limit"] = new JsonObject
                        {
                            ["type"] = "integer",
                            ["minimum"] = 1,
                            ["maximum"] = 500,
                        },
                        ["before_claimed_at"] = StringSchema(),
                        ["before_id"] = StringSchema(),
                    },
                    ["required"] = new JsonArray("action"),
                    ["additionalProperties"] = false,
                },
            },
            ExecuteAsync,
            Description: "Manage local scheduled agent jobs.");
    }

    private async ValueTask<ToolResult> ExecuteAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (context.IsCron)
        {
            return Error("cron_recursion_blocked", "Cron sessions cannot manage cron jobs.");
        }

        try
        {
            var action = GetString(call.Arguments, "action").ToLowerInvariant();
            return action switch
            {
                "create" => await CreateAsync(call.Arguments, context, cancellationToken)
                    .ConfigureAwait(false),
                "list" => await ListAsync(cancellationToken).ConfigureAwait(false),
                "update" => await UpdateAsync(call.Arguments, context, cancellationToken)
                    .ConfigureAwait(false),
                "trigger" => await TriggerAsync(call.Arguments, cancellationToken)
                    .ConfigureAwait(false),
                "rearm" => await RearmAsync(call.Arguments, cancellationToken)
                    .ConfigureAwait(false),
                "runs" => await RunsAsync(call.Arguments, cancellationToken).ConfigureAwait(false),
                _ => Error(
                    "invalid_action",
                    "action must be create, list, update, trigger, rearm, or runs."),
            };
        }
        catch (CronPromptRejectedException exception)
        {
            return Error("prompt_rejected", $"Cron prompt rejected ({string.Join(",", exception.Findings)}). ");
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or FormatException
                or IOException
                or NotSupportedException
                or UnauthorizedAccessException)
        {
            return Error("invalid_request", exception.Message);
        }
        catch (KeyNotFoundException exception)
        {
            return Error("not_found", exception.Message);
        }
        catch (CronTerminalJobException exception)
        {
            return Error("terminal_job", exception.Message);
        }
    }

    private async Task<ToolResult> CreateAsync(
        JsonObject arguments,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var request = new CronJobCreateRequest
        {
            Prompt = RequiredString(arguments, "prompt"),
            Schedule = RequiredString(arguments, "schedule"),
            Name = OptionalString(arguments, "name"),
            Deliver = OptionalString(arguments, "deliver") ?? "local",
            Skills = StringArray(arguments, "skills"),
            EnabledToolsets = StringArray(arguments, "enabled_toolsets"),
            Script = OptionalString(arguments, "script"),
            Workdir = ResolveOptionalWorkdir(arguments, context),
            Profile = OptionalString(arguments, "profile"),
            Model = OptionalString(arguments, "model"),
            Provider = OptionalString(arguments, "provider"),
            NoAgent = arguments["no_agent"]?.GetValue<bool>() ?? false,
            Origin = new JsonObject
            {
                ["session_id"] = context.SessionId,
                ["source"] = "llatia",
                ["workspace_root"] = Path.GetFullPath(context.SandboxRoot),
            },
        };
        var job = await _store.CreateAsync(request, cancellationToken).ConfigureAwait(false);
        return Success(new JsonObject
        {
            ["status"] = "created",
            ["job"] = JsonSerializer.SerializeToNode(job, JsonOptions),
        });
    }

    private async Task<ToolResult> ListAsync(CancellationToken cancellationToken)
    {
        var jobs = await _store.ListAsync(cancellationToken).ConfigureAwait(false);
        var latest = _executions is null
            ? new Dictionary<string, CronExecutionRecord>(StringComparer.Ordinal)
            : await _executions.LatestByJobIdsAsync(
                jobs.Select(job => job.Id),
                cancellationToken).ConfigureAwait(false);
        var nodes = new JsonArray();
        foreach (var job in jobs)
        {
            var node = JsonSerializer.SerializeToNode(job, JsonOptions)!.AsObject();
            if (latest.TryGetValue(job.Id, out var execution))
            {
                node["latest_execution"] = SerializeExecution(execution);
            }
            nodes.Add(node);
        }
        return Success(new JsonObject
        {
            ["status"] = "ok",
            ["jobs"] = nodes,
        });
    }

    private async Task<ToolResult> RunsAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        if (_executions is null)
        {
            return Error("runs_unavailable", "The durable cron execution ledger is unavailable.");
        }

        var beforeTimestamp = OptionalString(arguments, "before_claimed_at");
        var beforeId = OptionalString(arguments, "before_id");
        CronExecutionCursor? cursor = null;
        if (beforeTimestamp is not null || beforeId is not null)
        {
            if (beforeTimestamp is null
                || beforeId is null
                || !DateTimeOffset.TryParse(
                    beforeTimestamp,
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind,
                    out var parsed))
            {
                return Error(
                    "invalid_cursor",
                    "before_claimed_at and before_id must be supplied together using an ISO-8601 timestamp.");
            }
            cursor = new CronExecutionCursor(parsed, beforeId);
        }

        var limit = OptionalInt(arguments, "limit", 50, 1, 500);
        var records = await _executions.ListAsync(
            OptionalString(arguments, "job_id"),
            limit,
            cursor,
            cancellationToken).ConfigureAwait(false);
        var next = records.Count == Math.Clamp(limit, 1, 500)
            ? new JsonObject
            {
                ["before_claimed_at"] = records[^1].ClaimedAt.ToString("O"),
                ["before_id"] = records[^1].Id,
            }
            : null;
        return Success(new JsonObject
        {
            ["status"] = "ok",
            ["runs"] = new JsonArray(records.Select(SerializeExecution).ToArray()),
            ["next_cursor"] = next,
        });
    }

    private async Task<ToolResult> UpdateAsync(
        JsonObject arguments,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var id = RequiredString(arguments, "job_id");
        var patch = new CronJobPatch
        {
            Prompt = OptionalString(arguments, "prompt"),
            Schedule = OptionalString(arguments, "schedule"),
            Name = OptionalString(arguments, "name"),
            Deliver = OptionalString(arguments, "deliver"),
            Enabled = arguments["enabled"]?.GetValue<bool>(),
            Workdir = ResolveOptionalWorkdir(arguments, context),
            Skills = arguments.ContainsKey("skills") ? StringArray(arguments, "skills") : null,
            EnabledToolsets = arguments.ContainsKey("enabled_toolsets")
                ? StringArray(arguments, "enabled_toolsets")
                : null,
        };
        var job = await _store.UpdateAsync(id, patch, cancellationToken).ConfigureAwait(false);
        return Success(new JsonObject
        {
            ["status"] = "updated",
            ["job"] = JsonSerializer.SerializeToNode(job, JsonOptions),
        });
    }

    private async Task<ToolResult> TriggerAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var job = await _store.TriggerAsync(
            RequiredString(arguments, "job_id"),
            cancellationToken).ConfigureAwait(false);
        return Success(new JsonObject
        {
            ["status"] = "queued",
            ["job_id"] = job.Id,
            ["next_run_at"] = job.NextRunAt?.ToString("O"),
        });
    }

    private async Task<ToolResult> RearmAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var job = await _store.RearmOneShotAsync(
            RequiredString(arguments, "job_id"),
            RequiredString(arguments, "schedule"),
            cancellationToken).ConfigureAwait(false);
        return Success(new JsonObject
        {
            ["status"] = "rearmed",
            ["job_id"] = job.Id,
            ["next_run_at"] = job.NextRunAt?.ToString("O"),
        });
    }

    private static ToolResult Success(JsonObject payload)
        => new(payload.ToJsonString(), EventPayload: payload);

    private static ToolResult Error(string code, string message)
    {
        message = LLATIA.Trust.SecretRedactor.Redact(message);
        var payload = new JsonObject
        {
            ["status"] = "error",
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message,
            },
        };
        return new ToolResult(payload.ToJsonString(), IsError: true, EventPayload: payload);
    }

    private static string RequiredString(JsonObject arguments, string name)
    {
        var value = OptionalString(arguments, name);
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException($"{name} is required.")
            : value;
    }

    private static string GetString(JsonObject arguments, string name)
        => OptionalString(arguments, name) ?? string.Empty;

    private static string? OptionalString(JsonObject arguments, string name)
    {
        if (arguments[name] is not JsonValue value
            || !value.TryGetValue<string>(out var text)
            || string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return text.Trim();
    }

    private static string? ResolveOptionalWorkdir(
        JsonObject arguments,
        ToolExecutionContext context)
    {
        var requested = OptionalString(arguments, "workdir");
        if (requested is null)
        {
            return null;
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(context.SandboxRoot));
        var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(context.WorkingDirectory));
        if (!IsWithin(current, root))
        {
            throw new UnauthorizedAccessException(
                "The current working directory is outside the immutable workspace root.");
        }

        var resolved = Path.TrimEndingDirectorySeparator(
            Path.IsPathFullyQualified(requested)
                ? Path.GetFullPath(requested)
                : Path.GetFullPath(requested, current));
        if (!IsWithin(resolved, root))
        {
            throw new UnauthorizedAccessException(
                "Cron workdir must remain inside the immutable workspace root.");
        }
        if (!Directory.Exists(resolved))
        {
            throw new DirectoryNotFoundException(
                $"Cron workdir does not exist: {resolved}");
        }

        RejectReparsePath(resolved);
        return resolved;
    }

    private static bool IsWithin(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathFullyQualified(relative)
               && !string.Equals(relative, "..", StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static void RejectReparsePath(string path)
    {
        for (var current = new DirectoryInfo(path); current is not null; current = current.Parent)
        {
            if (current.Exists
                && current.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new UnauthorizedAccessException(
                    $"Cron workdir cannot traverse a reparse point: {current.FullName}");
            }
        }
    }

    private static int OptionalInt(
        JsonObject arguments,
        string name,
        int fallback,
        int minimum,
        int maximum)
    {
        if (arguments[name] is null)
        {
            return fallback;
        }
        if (arguments[name] is not JsonValue value
            || !value.TryGetValue<int>(out var parsed)
            || parsed < minimum
            || parsed > maximum)
        {
            throw new ArgumentException($"{name} must be an integer from {minimum} to {maximum}.");
        }
        return parsed;
    }

    private static IReadOnlyList<string> StringArray(JsonObject arguments, string name)
        => arguments[name] is JsonArray array
            ? array
                .Select(node => node?.GetValue<string>())
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value!.Trim())
                .ToArray()
            : Array.Empty<string>();

    private static JsonObject StringSchema() => new() { ["type"] = "string" };

    private static JsonObject SerializeExecution(CronExecutionRecord execution) => new()
    {
        ["id"] = execution.Id,
        ["job_id"] = execution.JobId,
        ["source"] = execution.Source,
        ["status"] = CronExecutionLedger.StatusName(execution.Status),
        ["claimed_at"] = execution.ClaimedAt.ToString("O"),
        ["started_at"] = execution.StartedAt?.ToString("O"),
        ["finished_at"] = execution.FinishedAt?.ToString("O"),
        ["error"] = execution.Error,
    };

    private static JsonObject StringArraySchema() => new()
    {
        ["type"] = "array",
        ["items"] = StringSchema(),
    };

    private static JsonObject EnumSchema(params string[] values) => new()
    {
        ["type"] = "string",
        ["enum"] = new JsonArray(
            values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()),
    };
}
