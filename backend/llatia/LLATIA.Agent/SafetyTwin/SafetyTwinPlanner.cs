using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Tools;

namespace LLATIA.Agent.SafetyTwin;

public static class SafetyTwinPlanner
{
    private static readonly string[] ShellNetworkMarkers =
    [
        "curl ", "wget ", "invoke-webrequest", "invoke-restmethod", "git push",
        "gh pr ", "gh api ", "ssh ", "scp ", "rsync ",
    ];

    private static readonly string[] CriticalShellMarkers =
    [
        "format ", "diskpart", "remove-item -recurse", "rm -rf", "git clean -fd",
        "git reset --hard", "drop database", "shutdown ", "restart-computer",
    ];

    private static readonly string[] ExternalMutationTokens =
    [
        "create", "update", "delete", "remove", "send", "post", "publish",
        "push", "merge", "reply", "write", "edit", "apply", "install",
        "uninstall", "approve", "revoke", "trigger", "run", "execute",
    ];

    private static readonly string[] ReadOnlyNames =
    [
        "read_file", "search_files", "tool_search", "tool_describe", "clarify",
        "browser_snapshot", "browser_get_images", "session_search",
        "skills_list", "skill_view", "project_list",
    ];

    private static readonly string[] NetworkReadNames =
    [
        "web_search", "web_extract", "x_search", "vision_analyze", "video_analyze",
        "memory_search",
    ];

    private static readonly HashSet<string> DiscordMutationActions = new(
    [
        "pin_message", "unpin_message", "delete_message", "create_thread",
        "add_role", "remove_role",
    ], StringComparer.Ordinal);

    private static readonly HashSet<string> KanbanReadNames = new(
        ["kanban_show", "kanban_list", "kanban_attachments"],
        StringComparer.Ordinal);

    private static readonly string[] McpReadTokens =
    [
        "get", "list", "read", "search", "find", "fetch", "query", "inspect",
        "describe", "status", "snapshot", "view", "lookup", "show", "export",
    ];

    public static SafetyTwinPlan Create(
        ToolCall call,
        ToolExecutionContext context,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        var builder = new Builder(call, context);
        builder.Plan();
        return builder.Build((timeProvider ?? TimeProvider.System).GetUtcNow());
    }

    private sealed class Builder
    {
        private readonly ToolCall _call;
        private readonly ToolExecutionContext _context;
        private readonly string _workspaceRoot;
        private readonly List<SafetyTwinEffectNode> _effects = [];
        private readonly List<SafetyTwinEffectEdge> _edges = [];
        private readonly List<SafetyTwinEffectRule> _rules = [];
        private SafetyTwinRisk _risk = SafetyTwinRisk.Low;
        private int _omittedEffects;

        public Builder(ToolCall call, ToolExecutionContext context)
        {
            _call = call;
            _context = context;
            _workspaceRoot = NormalizeRoot(context.SandboxRoot);
        }

        public void Plan()
        {
            var name = _call.Name.Trim().ToLowerInvariant();
            if (name is "write_file" or "patch")
            {
                PlanFileMutation(name);
                return;
            }

            if (name == "terminal")
            {
                PlanTerminal();
                return;
            }

            if (name == "execute_code")
            {
                AddProcess("execute", "sandboxed Python", SafetyTwinRisk.High);
                AddWorkspaceFileEffect(
                    "may modify",
                    "workspace paths declared by generated code",
                    SafetyTwinRisk.High,
                    SafetyTwinReversibility.Unknown,
                    "use a managed worktree or explicit backup");
                AddNetworkIfRequested();
                return;
            }

            if (name == "computer_use")
            {
                var rawAction = String(_call.Arguments, "action")?.Trim().ToLowerInvariant();
                if (rawAction is "list_apps" or "capture" or "wait")
                {
                    return;
                }
                var action = SafeAction(rawAction);
                Add(
                    SafetyTwinEffectKind.ComputerUse,
                    action,
                    "approved application window",
                    SafetyTwinRisk.High,
                    SafetyTwinReversibility.Unknown,
                    "fresh observation and emergency stop",
                    new SafetyTwinEffectRule(
                        string.Empty,
                        SafetyTwinEffectKind.ComputerUse,
                        action));
                return;
            }

            if (name.StartsWith("mcp__", StringComparison.Ordinal))
            {
                PlanMcp(name);
                return;
            }

            if (name.StartsWith("browser_", StringComparison.Ordinal))
            {
                PlanBrowser(name);
                return;
            }

            if (name == "process")
            {
                var action = SafeAction(String(_call.Arguments, "action"));
                if (action is "kill" or "write" or "submit" or "close")
                {
                    AddProcess(action, "session-owned process", SafetyTwinRisk.High);
                }
                return;
            }

            if (name == "memory")
            {
                PlanPersistentMemory();
                return;
            }

            if (name is "discord" or "discord_admin")
            {
                PlanDiscord();
                return;
            }

            if (name.StartsWith("ha_", StringComparison.Ordinal))
            {
                PlanHomeAssistant(name);
                return;
            }

            if (name == "cronjob")
            {
                PlanCron();
                return;
            }

            if (name.StartsWith("kanban_", StringComparison.Ordinal))
            {
                PlanKanban(name);
                return;
            }

            if (name == "todo")
            {
                if (_call.Arguments.ContainsKey("todos"))
                {
                    AddExternal(
                        "update",
                        "session task list",
                        SafetyTwinRisk.Low,
                        SafetyTwinReversibility.Reversible,
                        "replace the session task list");
                }
                return;
            }

            if (name == "skill_manage")
            {
                var action = SafeOperation(String(_call.Arguments, "action"), "mutate");
                AddExternal(
                    action,
                    "AgentHome skill files",
                    SafetyTwinRisk.High,
                    SafetyTwinReversibility.Unknown,
                    "verify version control or a backup before approval");
                return;
            }

            if (name.StartsWith("project_", StringComparison.Ordinal))
            {
                if (name != "project_list")
                {
                    AddExternal(
                        name["project_".Length..],
                        name is "project_create" or "project_switch" or "project_add_folder" or "project_remove_folder"
                            ? "Desktop workspace metadata and session filesystem boundary"
                            : "Desktop workspace metadata",
                        SafetyTwinRisk.Medium,
                        SafetyTwinReversibility.CompensatingAction,
                        "restore the prior project selection or metadata");
                }
                return;
            }

            if (name is "image_gen" or "video_gen" or "tts")
            {
                AddExternal(
                    "generate",
                    "configured media provider",
                    SafetyTwinRisk.High,
                    SafetyTwinReversibility.Unknown,
                    "inspect the provider receipt before retrying");
                AddNetwork("request", "configured media provider", SafetyTwinRisk.High, allowAny: true);
                AddCredentialUseIfPresent(force: true, risk: SafetyTwinRisk.High);
                return;
            }

            if (NetworkReadNames.Contains(name, StringComparer.Ordinal))
            {
                AddNetwork("read", HostLabel(), SafetyTwinRisk.Medium, allowAny: true);
                AddCredentialUseIfPresent(force: true, risk: SafetyTwinRisk.Medium);
                return;
            }

            if (ReadOnlyNames.Contains(name, StringComparer.Ordinal))
            {
                return;
            }

            if (ContainsMutationToken(name))
            {
                PlanGenericExternalMutation(name);
                return;
            }

            AddExternal(
                "invoke",
                $"unclassified tool · {SafeToken(name)}",
                SafetyTwinRisk.High,
                SafetyTwinReversibility.Unknown,
                "inspect the provider/plugin receipt before retrying");
            AddNetwork(
                "request",
                "unclassified tool boundary",
                SafetyTwinRisk.High,
                allowAny: true);
            AddCredentialUseIfPresent(force: true, risk: SafetyTwinRisk.High);
        }

        public SafetyTwinPlan Build(DateTimeOffset createdUtc)
        {
            var stableMaterial = string.Join(
                '\n',
                _context.SessionId,
                _call.Id,
                _call.Name,
                _call.RawArguments,
                _context.Iteration.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (_context.TurnId is { Length: > 0 } turnId) stableMaterial += "\n" + turnId;
            var contractHash = Hash(stableMaterial, 16);
            var planId = "stp_" + contractHash;
            var hasExternalEffect = _effects.Any(effect =>
                effect.Kind == SafetyTwinEffectKind.ExternalSystem);
            var idempotencyKey = hasExternalEffect
                ? "sti_" + Hash("idempotency\n" + stableMaterial, 24)
                : "not-required";
            var idempotencyStrategy = !hasExternalEffect
                ? "not required"
                : _effects.Any(effect => effect.Kind == SafetyTwinEffectKind.Network)
                    ? "per-request key; provider support required"
                    : "receipt correlation; inspect before retry";
            var simulation = _effects.Any(effect => effect.Kind is SafetyTwinEffectKind.File
                    or SafetyTwinEffectKind.Process
                    or SafetyTwinEffectKind.ComputerUse)
                ? SafetyTwinSimulationMode.SandboxObservation
                : SafetyTwinSimulationMode.Contract;

            for (var index = 1; index < _effects.Count; index++)
            {
                _edges.Add(new SafetyTwinEffectEdge(
                    _effects[index - 1].Id,
                    _effects[index].Id,
                    "may_trigger"));
            }

            return new SafetyTwinPlan(
                planId,
                SafetyTwinReceiptHub.StableKey("session", _context.SessionId),
                SafetyTwinReceiptHub.StableKey("call", _call.Id),
                SafeToolName(_call.Name),
                createdUtc,
                _risk,
                simulation,
                idempotencyKey,
                idempotencyStrategy,
                _workspaceRoot,
                _effects.ToArray(),
                _edges.ToArray(),
                _rules.ToArray(),
                _omittedEffects);
        }

        private void PlanFileMutation(string name)
        {
            if (name == "write_file")
            {
                AddFilePath(
                    String(_call.Arguments, "path"),
                    "write",
                    SafetyTwinRisk.High,
                    SafetyTwinReversibility.Unknown,
                    "verify version control or a backup before approval");
                return;
            }

            var mode = String(_call.Arguments, "mode") ?? "replace";
            if (!string.Equals(mode, "patch", StringComparison.Ordinal))
            {
                AddFilePath(
                    String(_call.Arguments, "path"),
                    "modify",
                    SafetyTwinRisk.High,
                    SafetyTwinReversibility.Unknown,
                    "verify version control or a backup before approval");
                return;
            }

            var parsed = V4aPatchParser.Parse(String(_call.Arguments, "patch") ?? string.Empty);
            if (!parsed.Success)
            {
                AddWorkspaceFileEffect(
                    "modify",
                    "workspace paths in validated patch",
                    SafetyTwinRisk.High,
                    SafetyTwinReversibility.Unknown,
                    "verify version control or a backup before approval");
                return;
            }

            foreach (var operation in parsed.Operations)
            {
                var action = operation.Kind switch
                {
                    V4aOperationKind.Add => "create",
                    V4aOperationKind.Update => "modify",
                    V4aOperationKind.Delete => "delete",
                    V4aOperationKind.Move => "move from",
                    _ => "modify",
                };
                AddFilePath(
                    operation.Path,
                    action,
                    operation.Kind is V4aOperationKind.Delete or V4aOperationKind.Move
                        ? SafetyTwinRisk.Critical
                        : SafetyTwinRisk.High,
                    SafetyTwinReversibility.Unknown,
                    "verify version control or a backup before approval");
                if (operation.Destination is not null)
                {
                    AddFilePath(
                        operation.Destination,
                        "move to",
                        SafetyTwinRisk.Critical,
                        SafetyTwinReversibility.Unknown,
                        "verify version control or a backup before approval");
                }
            }
        }

        private void PlanTerminal()
        {
            var command = String(_call.Arguments, "command") ?? string.Empty;
            var normalized = command.ToLowerInvariant();
            var requestsNetwork = HasArrayValue(_call.Arguments, "capabilities", "network");
            var requestsHostWrite = HasArrayValue(_call.Arguments, "capabilities", "host_write");
            var risk = CriticalShellMarkers.Any(normalized.Contains) || requestsHostWrite
                ? SafetyTwinRisk.Critical
                : SafetyTwinRisk.High;
            AddProcess("start", "sandboxed shell", risk);
            AddWorkspaceFileEffect(
                "may modify",
                "sandbox workspace",
                risk,
                SafetyTwinReversibility.Unknown,
                "use a managed worktree or command-specific backup");

            if (requestsHostWrite)
            {
                AddFileRoot(
                    String(_call.Arguments, "workdir") ?? _context.WorkingDirectory,
                    "may modify descendants",
                    SafetyTwinRisk.Critical,
                    "host path requires an explicit external backup");
            }

            if (ShellNetworkMarkers.Any(normalized.Contains) || requestsNetwork)
            {
                AddNetwork(
                    "connect",
                    "policy-approved destination",
                    SafetyTwinRisk.High,
                    allowAny: true);
            }
            AddCredentialUseIfPresent();
        }

        private void PlanMcp(string name)
        {
            var pieces = name.Split("__", StringSplitOptions.RemoveEmptyEntries);
            var originalName = pieces.Length >= 3 ? pieces[^1] : name;
            var readOnly = IsLikelyReadOnlyMcpTool(originalName);
            var target = pieces.Length >= 3
                ? $"MCP {SafeToken(pieces[1])} · {SafeToken(pieces[2])}"
                : "approved MCP capability";
            var risk = readOnly ? SafetyTwinRisk.Medium : SafetyTwinRisk.High;
            if (!readOnly)
            {
                AddExternal(
                    "invoke",
                    target,
                    risk,
                    SafetyTwinReversibility.Unknown,
                    "inspect the MCP receipt before retrying or compensating");
            }
            AddNetwork(readOnly ? "read" : "request", "MCP policy endpoint", risk, allowAny: true);
            AddCredentialUseIfPresent(force: true, risk: risk);
        }

        private void PlanPersistentMemory()
        {
            var action = _call.Arguments["operations"] is JsonArray
                ? "batch"
                : SafeOperation(String(_call.Arguments, "action"), "mutate");
            var target = string.Equals(
                String(_call.Arguments, "target")?.Trim(),
                "user",
                StringComparison.OrdinalIgnoreCase)
                ? "persistent user profile"
                : "persistent agent memory";
            AddExternal(
                action,
                target,
                SafetyTwinRisk.High,
                SafetyTwinReversibility.Unknown,
                "review the prior memory version before compensating");
        }

        private void PlanDiscord()
        {
            var action = SafeOperation(String(_call.Arguments, "action"), "invoke");
            var mutating = DiscordMutationActions.Contains(action);
            var risk = mutating ? SafetyTwinRisk.High : SafetyTwinRisk.Medium;
            if (mutating)
            {
                AddExternal(
                    action,
                    "configured Discord server",
                    risk,
                    SafetyTwinReversibility.Unknown,
                    "use an action-specific Discord compensation if available");
            }
            AddNetwork(mutating ? "request" : "read", "discord.com", risk, allowAny: true);
            AddCredentialUseIfPresent(force: true, risk: risk);
        }

        private void PlanHomeAssistant(string name)
        {
            var mutating = name == "ha_call_service";
            var risk = mutating ? SafetyTwinRisk.High : SafetyTwinRisk.Medium;
            if (mutating)
            {
                AddExternal(
                    "call service",
                    "configured Home Assistant instance",
                    risk,
                    SafetyTwinReversibility.Unknown,
                    "use a domain-specific compensating service if one exists");
            }
            AddNetwork(mutating ? "request" : "read", "Home Assistant instance", risk, allowAny: true);
            AddCredentialUseIfPresent(force: true, risk: risk);
        }

        private void PlanCron()
        {
            var action = SafeOperation(String(_call.Arguments, "action"), "invoke");
            if (action is "list" or "runs")
            {
                return;
            }
            AddExternal(
                action,
                "local scheduler state",
                action == "trigger" ? SafetyTwinRisk.High : SafetyTwinRisk.Medium,
                SafetyTwinReversibility.Unknown,
                "inspect the scheduler run history before retrying");
        }

        private void PlanKanban(string name)
        {
            if (KanbanReadNames.Contains(name))
            {
                return;
            }
            var operation = name["kanban_".Length..];
            var network = name == "kanban_attach_url";
            var risk = network ? SafetyTwinRisk.High : SafetyTwinRisk.Medium;
            AddExternal(
                operation,
                "session Kanban board",
                risk,
                SafetyTwinReversibility.CompensatingAction,
                "apply the inverse board transition when available");
            if (network)
            {
                AddNetwork("read", HostLabel(), SafetyTwinRisk.High, allowAny: true);
            }
        }

        private void PlanBrowser(string name)
        {
            var operation = name["browser_".Length..];
            var localPreview = operation == "navigate"
                               && TryGetLocalFileUri(out _);
            var mayInspectCurrentLocalPreview = operation != "navigate";
            var mutating = operation is "click" or "type" or "press" or "dialog"
                or "upload" or "select" or "scroll";
            var risk = mutating ? SafetyTwinRisk.High : SafetyTwinRisk.Medium;
            if (mutating)
            {
                Add(
                    SafetyTwinEffectKind.ExternalSystem,
                    operation,
                    "isolated browser page",
                    risk,
                    SafetyTwinReversibility.Unknown,
                    "browser history or site-specific compensation",
                    new SafetyTwinEffectRule(
                        string.Empty,
                        SafetyTwinEffectKind.ExternalSystem,
                        operation));
            }
            AddProcess("start if needed", "isolated browser", SafetyTwinRisk.Medium);
            if (localPreview || mayInspectCurrentLocalPreview)
            {
                AddWorkspaceFileEffect(
                    "read",
                    localPreview
                        ? "Workspace HTML preview and local dependencies"
                        : "authorized Workspace HTML preview and local dependencies",
                    SafetyTwinRisk.Medium,
                    SafetyTwinReversibility.Reversible,
                    "cancel the local preview read");
            }

            if (operation == "vision")
            {
                AddExternal(
                    "analyze",
                    "configured auxiliary vision provider",
                    SafetyTwinRisk.High,
                    SafetyTwinReversibility.Unknown,
                    "inspect the provider result before retrying");
                AddCredentialUseIfPresent(force: true, risk: SafetyTwinRisk.High);
            }

            var networkTarget = TryGetUri(out var targetUri)
                ? $"{targetUri.IdnHost.ToLowerInvariant()} and policy-approved page dependencies"
                : operation == "vision"
                    ? "configured auxiliary vision provider and policy-approved browser destinations"
                    : "policy-approved browser destinations";
            AddNetwork(
                mutating || operation == "vision" ? "request" : "read",
                networkTarget,
                operation == "vision" ? SafetyTwinRisk.High : risk,
                allowAny: true);
        }

        private void PlanGenericExternalMutation(string name)
        {
            AddExternal(
                MutationToken(name),
                SafeToolName(name),
                SafetyTwinRisk.High,
                SafetyTwinReversibility.Unknown,
                "inspect the remote receipt before retrying or compensating");
            AddNetworkIfRequested(force: true);
            AddCredentialUseIfPresent(force: true, risk: SafetyTwinRisk.High);
        }

        private void AddExternal(
            string operation,
            string target,
            SafetyTwinRisk risk,
            SafetyTwinReversibility reversibility,
            string rollback) => Add(
                SafetyTwinEffectKind.ExternalSystem,
                operation,
                target,
                risk,
                reversibility,
                rollback,
                new SafetyTwinEffectRule(
                    string.Empty,
                    SafetyTwinEffectKind.ExternalSystem,
                    operation));

        private void AddNetworkIfRequested(bool force = false)
        {
            if (force || _call.Arguments.Any(property =>
                    property.Key.Contains("url", StringComparison.OrdinalIgnoreCase)
                    || property.Key.Contains("endpoint", StringComparison.OrdinalIgnoreCase)
                    || property.Key.Contains("host", StringComparison.OrdinalIgnoreCase)))
            {
                AddNetwork("request", HostLabel(), SafetyTwinRisk.High, allowAny: !TryGetUri(out _));
            }
        }

        private void AddCredentialUseIfPresent(
            bool force = false,
            SafetyTwinRisk risk = SafetyTwinRisk.High)
        {
            if (!force && !_call.Arguments.Any(property =>
                    property.Key.Contains("token", StringComparison.OrdinalIgnoreCase)
                    || property.Key.Contains("secret", StringComparison.OrdinalIgnoreCase)
                    || property.Key.Contains("password", StringComparison.OrdinalIgnoreCase)
                    || property.Key.Contains("credential", StringComparison.OrdinalIgnoreCase)
                    || property.Key.Contains("api_key", StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            Add(
                SafetyTwinEffectKind.Credential,
                "lease",
                "write-only secret handle",
                risk,
                SafetyTwinReversibility.Reversible,
                "short-lived lease revocation",
                new SafetyTwinEffectRule(
                    string.Empty,
                    SafetyTwinEffectKind.Credential,
                    "lease"));
        }

        private void AddProcess(string operation, string target, SafetyTwinRisk risk) => Add(
            SafetyTwinEffectKind.Process,
            operation,
            target,
            risk,
            SafetyTwinReversibility.Reversible,
            "sandbox process termination",
            new SafetyTwinEffectRule(
                string.Empty,
                SafetyTwinEffectKind.Process,
                operation,
                AllowAnyProcess: true));

        private void AddNetwork(
            string operation,
            string target,
            SafetyTwinRisk risk,
            bool allowAny)
        {
            var exactHost = TryGetUri(out var uri) ? uri.IdnHost.ToLowerInvariant() : null;
            var method = String(_call.Arguments, "method")?.Trim().ToUpperInvariant();
            if (method is not ("GET" or "HEAD" or "POST" or "PUT" or "PATCH" or "DELETE" or "CONNECT"))
            {
                method = null;
            }
            Add(
                SafetyTwinEffectKind.Network,
                operation,
                target,
                risk,
                operation == "read"
                    ? SafetyTwinReversibility.Reversible
                    : SafetyTwinReversibility.Unknown,
                operation == "read"
                    ? "cancel the read request"
                    : "a transmitted request may require provider-specific compensation",
                new SafetyTwinEffectRule(
                    string.Empty,
                    SafetyTwinEffectKind.Network,
                    operation,
                    NetworkHost: exactHost,
                    NetworkMethod: method,
                    AllowAnyNetwork: allowAny || exactHost is null));
        }

        private void AddFilePath(
            string? path,
            string operation,
            SafetyTwinRisk risk,
            SafetyTwinReversibility reversibility,
            string rollback)
        {
            if (!TryResolvePath(path, out var exactPath, out var label))
            {
                AddWorkspaceFileEffect(
                    operation,
                    "workspace path pending validation",
                    risk,
                    reversibility,
                    rollback);
                return;
            }

            Add(
                SafetyTwinEffectKind.File,
                operation,
                label,
                risk,
                reversibility,
                rollback,
                new SafetyTwinEffectRule(
                    string.Empty,
                    SafetyTwinEffectKind.File,
                    operation,
                    ExactPath: exactPath));
        }

        private void AddWorkspaceFileEffect(
            string operation,
            string target,
            SafetyTwinRisk risk,
            SafetyTwinReversibility reversibility,
            string rollback) => Add(
                SafetyTwinEffectKind.File,
                operation,
                target,
                risk,
                reversibility,
                rollback,
                new SafetyTwinEffectRule(
                    string.Empty,
                    SafetyTwinEffectKind.File,
                    operation,
                    AllowWorkspacePaths: true));

        private void AddFileRoot(
            string path,
            string operation,
            SafetyTwinRisk risk,
            string rollback)
        {
            if (!TryResolvePath(path, out var exactPath, out var label))
            {
                AddWorkspaceFileEffect(
                    operation,
                    "external path pending validation",
                    risk,
                    SafetyTwinReversibility.Unknown,
                    rollback);
                return;
            }
            Add(
                SafetyTwinEffectKind.File,
                operation,
                label + "/**",
                risk,
                SafetyTwinReversibility.Unknown,
                rollback,
                new SafetyTwinEffectRule(
                    string.Empty,
                    SafetyTwinEffectKind.File,
                    operation,
                    PathRoot: exactPath));
        }

        private void Add(
            SafetyTwinEffectKind kind,
            string operation,
            string target,
            SafetyTwinRisk risk,
            SafetyTwinReversibility reversibility,
            string rollback,
            SafetyTwinEffectRule rule)
        {
            if (_effects.Count >= 32)
            {
                _omittedEffects++;
                return;
            }
            var id = $"effect-{_effects.Count + 1:00}";
            _effects.Add(new SafetyTwinEffectNode(
                id,
                kind,
                operation,
                Bound(target, 120),
                risk,
                reversibility,
                Bound(rollback, 120)));
            _rules.Add(rule with { NodeId = id });
            if (risk > _risk)
            {
                _risk = risk;
            }
        }

        private bool TryResolvePath(
            string? path,
            out string exactPath,
            out string label)
        {
            exactPath = string.Empty;
            label = string.Empty;
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }
            try
            {
                exactPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(
                    Path.IsPathFullyQualified(path)
                        ? path
                        : Path.Combine(_context.WorkingDirectory, path)));
                var relative = Path.GetRelativePath(_workspaceRoot, exactPath);
                if (!Path.IsPathRooted(relative)
                    && !string.Equals(relative, "..", StringComparison.Ordinal)
                    && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                    && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
                {
                    label = "workspace/" + relative.Replace('\\', '/');
                }
                else
                {
                    label = "outside-workspace/" + Hash(exactPath, 12);
                }
                return true;
            }
            catch (Exception exception) when (
                exception is ArgumentException or IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        private bool TryGetUri(out Uri uri)
        {
            foreach (var key in new[] { "url", "uri", "endpoint" })
            {
                var value = String(_call.Arguments, key);
                if (Uri.TryCreate(value, UriKind.Absolute, out var parsed)
                    && parsed.Scheme is "http" or "https")
                {
                    uri = parsed;
                    return true;
                }
            }
            uri = null!;
            return false;
        }

        private bool TryGetLocalFileUri(out Uri uri)
        {
            var value = String(_call.Arguments, "url");
            if (Uri.TryCreate(value, UriKind.Absolute, out var parsed) && parsed.IsFile)
            {
                uri = parsed;
                return true;
            }
            uri = null!;
            return false;
        }

        private string HostLabel() => TryGetUri(out var uri)
            ? uri.IdnHost.ToLowerInvariant()
            : "policy-approved destination";
    }

    private static string? String(JsonObject arguments, string key)
    {
        if (arguments[key] is not JsonValue value)
        {
            return null;
        }
        return value.TryGetValue<string>(out var text) ? text : null;
    }

    private static bool ContainsMutationToken(string name) =>
        ExternalMutationTokens.Any(token =>
            name.Contains(token, StringComparison.OrdinalIgnoreCase));

    internal static bool IsLikelyReadOnlyMcpTool(string name)
    {
        var normalized = name.Trim().ToLowerInvariant();
        var tokens = normalized.Split(
            ['_', '-', '.', '/'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return tokens.Length > 0
               && McpReadTokens.Contains(tokens[0], StringComparer.Ordinal)
               && !ExternalMutationTokens.Any(token =>
                   normalized.Contains(token, StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasArrayValue(
        JsonObject arguments,
        string key,
        string expected) =>
        arguments[key] is JsonArray values
        && values.Any(value => value is JsonValue item
                               && item.TryGetValue<string>(out var text)
                               && string.Equals(
                                   text?.Trim(),
                                   expected,
                                   StringComparison.OrdinalIgnoreCase));

    private static string MutationToken(string name) =>
        ExternalMutationTokens.FirstOrDefault(token =>
            name.Contains(token, StringComparison.OrdinalIgnoreCase)) ?? "invoke";

    private static string SafeOperation(string? value, string fallback)
    {
        var normalized = SafeToken(value?.Trim().ToLowerInvariant() ?? string.Empty);
        return normalized.Length == 0 ? fallback : normalized;
    }

    private static string SafeAction(string? value)
    {
        var normalized = value?.Trim().ToLowerInvariant();
        return normalized is "click" or "type" or "press" or "scroll" or "drag"
            or "observe" or "screenshot" or "wait" or "kill" or "write"
            or "submit" or "close" or "navigate"
            ? normalized
            : "mutate";
    }

    private static string SafeToolName(string value)
    {
        var normalized = SafeToken(value);
        return normalized.Length == 0 ? "tool/" + Hash(value, 12) : normalized;
    }

    private static string SafeToken(string value)
    {
        var characters = value
            .Take(64)
            .Where(character => char.IsAsciiLetterOrDigit(character)
                                || character is '_' or '-' or '.')
            .ToArray();
        return new string(characters);
    }

    private static string NormalizeRoot(string value)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        }
        catch (Exception exception) when (exception is ArgumentException or IOException)
        {
            return Path.GetFullPath(".");
        }
    }

    private static string Bound(string value, int maximum)
    {
        var normalized = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return normalized.Length <= maximum ? normalized : normalized[..maximum];
    }

    private static string Hash(string value, int characters)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))
            .ToLowerInvariant();
        return hash[..Math.Clamp(characters, 8, hash.Length)];
    }
}
