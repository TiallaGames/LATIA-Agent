using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Events;
using LLATIA.Agent.Memory;
using LLATIA.Agent.Providers;
using LLATIA.Core.Ai;
using LLATIA.Core.Identity;
using LLATIA.Models;
using LLATIA.Trust;

namespace LLATIA.Services.Agent;

public sealed record WorkspaceBridgeEvent(long Sequence, string Type, string? SessionId, JsonElement? Payload, string? SessionNamespace);

public sealed partial class WorkspaceRpc : IDisposable
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly IAgentWorkspaceGateway _gateway;
    private readonly IAgentSettingsGateway _settings;
    private readonly LlamaEngineManager _model;
    private readonly AppSettings _appSettings;
    private readonly TiallaAccountService _account;
    private readonly AgentGatewayConnectionService _connections;
    private readonly WorkspaceApprovalBroker _coreApprovals;
    private readonly RemoteAgentWorkspaceGateway _remote;
    private readonly IAgentPromptQueueStore _queue;
    private readonly ExtensionCatalogService? _extensions;
    private readonly AgentEngineHost? _engineHost;
    private readonly LLATIA.Core.Voice.ITtsProvider? _speech;
    private AgentEngineHost LocalEngine => _engineHost ?? throw new NotSupportedException("The local Agent engine is unavailable.");
    private readonly object _submissionLock = new();
    private readonly Dictionary<string, string> _runningEntries = new(StringComparer.Ordinal);
    private readonly HashSet<string> _heldQueues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PromptAdmission> _admissions = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _runs = new(StringComparer.Ordinal);
    private readonly object _eventLock = new();
    private readonly Queue<WorkspaceBridgeEvent> _events = new();
    private readonly Dictionary<string, WorkspaceBridgeEvent> _pending = new(StringComparer.Ordinal);
    private readonly HashSet<(string Namespace, string Session)> _observedRuns = new();
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _sequence;

    public WorkspaceRpc(IAgentWorkspaceGateway gateway, IAgentSettingsGateway settings,
        LlamaEngineManager model, AppSettings appSettings, TiallaAccountService account, AgentGatewayConnectionService connections,
        WorkspaceApprovalBroker coreApprovals, RemoteAgentWorkspaceGateway remote, IAgentPromptQueueStore queue,
        ExtensionCatalogService? extensions = null, AgentEngineHost? engineHost = null, LLATIA.Core.Voice.ITtsProvider? speech = null)
    {
        _gateway = gateway;
        _settings = settings;
        _model = model;
        _appSettings = appSettings;
        _account = account;
        _connections = connections;
        _coreApprovals = coreApprovals;
        _remote = remote;
        _queue = queue;
        _extensions = extensions;
        _engineHost = engineHost;
        _speech = speech;
        _coreApprovals.Changed += PublishCoreApproval;
        _account.Changed += PublishAccountState;
    }

    private void PublishAccountState() => Publish("account.changed", null, JsonSerializer.SerializeToElement(_account.State, Json));

    private void PublishCoreApproval(string type, string? sessionId, object payload)
        => Publish(type, sessionId, JsonSerializer.SerializeToElement(payload, Json));

    public async Task ObserveAsync(CancellationToken cancellationToken)
    {
        await using var subscription = _gateway.Subscribe();
        await foreach (var item in subscription.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            var type = item.Type.Value;
            if (IsWorkspaceEvent(type)) Publish(type, item.SessionId, item.Payload, item.SessionNamespace);
            if (type == "message.complete" && item.SessionId is { Length: > 0 } session
                && (item.SessionNamespace is null || item.SessionNamespace == _gateway.SessionNamespace))
            {
                if (_runtimeTerminals.TryGetValue(session, out var completion))
                {
                    lock (_eventLock) completion.TrySetResult(_sequence);
                }
                try { TryStartQueuedPrompt(session); }
                catch (Exception error) { Publish("error", session, JsonSerializer.SerializeToElement(new { message = SecretRedactor.Redact(error.Message) }, Json)); }
            }
        }
    }

    private static bool IsWorkspaceEvent(string type) => type.StartsWith("message.", StringComparison.Ordinal)
        || type.StartsWith("thinking.", StringComparison.Ordinal) || type.StartsWith("reasoning.", StringComparison.Ordinal)
        || type.StartsWith("tool.", StringComparison.Ordinal) || type.StartsWith("todo.", StringComparison.Ordinal)
        || type.StartsWith("session.", StringComparison.Ordinal) || type.StartsWith("subagent.", StringComparison.Ordinal)
        || type.StartsWith("approval.", StringComparison.Ordinal) || type.StartsWith("clarify.", StringComparison.Ordinal)
        || type.StartsWith("secret.", StringComparison.Ordinal) || type.StartsWith("sudo.", StringComparison.Ordinal)
        || type.StartsWith("terminal.", StringComparison.Ordinal) || type == "agent.terminal.output"
        || type is "sessions.changed" or "projects.changed"
            or "status.update" or "error" or "background.complete" or "gateway.ready";

    private void Publish(string type, string? sessionId, JsonElement? payload, string? sessionNamespace = null)
    {
        lock (_eventLock)
        {
            var item = new WorkspaceBridgeEvent(++_sequence, type, sessionId, payload?.Clone(), sessionNamespace ?? _gateway.SessionNamespace);
            _events.Enqueue(item);
            while (_events.Count > 1024) _events.Dequeue();
            if (sessionId is not null && item.SessionNamespace is { } currentNamespace)
            {
                if (type == "message.start") _observedRuns.Add((currentNamespace, sessionId));
                else if (type is "message.complete" or "workspace.prompt.finished")
                {
                    _observedRuns.Remove((currentNamespace, sessionId));
                    foreach (var key in _pending.Where(pair => pair.Value.SessionId == sessionId
                        && pair.Value.SessionNamespace == currentNamespace).Select(pair => pair.Key).ToArray())
                        _pending.Remove(key);
                }
            }
            if (payload is { ValueKind: JsonValueKind.Object } body
                && (body.TryGetProperty("request_id", out var idValue) || body.TryGetProperty("requestId", out idValue))
                && idValue.ValueKind == JsonValueKind.String && idValue.GetString() is { Length: > 0 } id)
            {
                if (type is "approval.request" or "clarify.request" or "secret.request" or "sudo.request" or "terminal.read.request")
                    _pending[id] = item;
                else if (type.EndsWith(".expire", StringComparison.Ordinal)) _pending.Remove(id);
            }
            _changed.TrySetResult();
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public async Task<IReadOnlyList<WorkspaceBridgeEvent>> ReadEventsAsync(long after, CancellationToken ct)
    {
        Task change;
        lock (_eventLock)
        {
            var replay = _events.Where(item => item.Sequence > after).ToArray();
            if (after > _sequence || replay.Length > 0 && replay[0].Sequence > after + 1)
                return [new WorkspaceBridgeEvent(_sequence, "workspace.reset", null, null, _gateway.SessionNamespace)];
            if (replay.Length > 0) return replay;
            change = _changed.Task;
        }
        try { await change.WaitAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false); }
        catch (TimeoutException) { return []; }
        lock (_eventLock)
        {
            var replay = _events.Where(item => item.Sequence > after).ToArray();
            return replay.Length > 0 && replay[0].Sequence > after + 1
                ? [new WorkspaceBridgeEvent(_sequence, "workspace.reset", null, null, _gateway.SessionNamespace)] : replay;
        }
    }

    public async Task<object?> InvokeAsync(string method, JsonElement args, CancellationToken ct)
    {
        switch (method)
        {
            case "gateway.status":
                lock (_eventLock)
                    return new { state = _gateway.State, lastError = _gateway.LastErrorType, sessionNamespace = _gateway.SessionNamespace,
                        remote = _gateway.IsRemoteWorkspace, projects = _gateway.SupportsProjectManagement,
                        active = _runs.Keys.Concat(_observedRuns.Where(run => run.Namespace == _gateway.SessionNamespace).Select(run => run.Session)).Distinct().ToArray(),
                        submitted = _runs.Keys.ToArray(), pending = _pending.Values.Where(value => value.SessionNamespace == _gateway.SessionNamespace).ToArray(), sequence = _sequence };
            case "gateway.profile": return await _connections.GetProfileAsync(ct);
            case "gateway.probe": return await _connections.ProbeAsync(Text(args, "url"), ct);
            case "gateway.oauth.import":
                return await _connections.ImportGatewayLoginAsync(Text(args, "url"), Read<GatewayOAuthCookie[]>(args.GetProperty("cookies")), ct);
            case "gateway.logout":
                await _connections.SignOutGatewayAsync(Text(args, "url"), ct); return true;
            case "gateway.apply":
                lock (_eventLock)
                    if (!_runs.IsEmpty || _observedRuns.Any(run => run.Namespace == _gateway.SessionNamespace))
                        throw new InvalidOperationException("Stop active workspace tasks before changing the gateway.");
                return await _connections.SaveAndApplyAsync(Text(args, "mode"), Optional(args, "url"),
                    Optional(args, "authMode") ?? "token", Optional(args, "token"), ct);
            case "session.list": return await _gateway.ListSessionsAsync(ct);
            case "session.search": return await _gateway.SearchSessionsAsync(Text(args, "query"), ct);
            case "session.create":
                var directory=Optional(args,"cwd");
                if(directory is null && Optional(args,"projectId") is null && !_gateway.IsRemoteWorkspace)
                { directory=Path.Combine(BackendStoragePaths.DocumentsDirectory,"Workspaces");Directory.CreateDirectory(directory); }
                return await _gateway.CreateCodingSessionAsync(new AgentCodingSessionOptions(ProjectId: Optional(args, "projectId")),
                    Optional(args, "title"), cancellationToken: ct, workingDirectory: directory);
            case "session.history": return await _gateway.GetHistoryPageAsync(Text(args, "sessionId"), Optional(args, "cursor"),
                Math.Clamp(Integer(args, "limit", 120), 1, 200), ct);
            case "session.sideQuestion": return await _gateway.AskSideQuestionAsync(Text(args, "sessionId"), Text(args, "question"), ct);
            case "session.rename": return await _gateway.RenameSessionAsync(Text(args, "sessionId"), Text(args, "title"), ct);
            case "session.move": return await _gateway.SetSessionProjectAsync(Text(args, "sessionId"), Optional(args, "projectId"), ct);
            case "session.pin":
                await _gateway.UpdateSessionSidebarStatesAsync([new(Text(args, "sessionId"), IsPinned: Boolean(args, "value"))], ct); return true;
            case "session.archive":
                await _gateway.UpdateSessionSidebarStatesAsync([new(Text(args, "sessionId"), IsArchived: Boolean(args, "value"))], ct); return true;
            case "session.delete": return await _gateway.SoftDeleteSessionsAsync([Text(args, "sessionId")], TimeSpan.FromSeconds(30), ct);
            case "session.undo": return await _gateway.UndoSessionDeleteAsync(Text(args, "undoToken"), ct);
            case "project.list": return await _gateway.GetProjectOverviewAsync(ct);
            case "project.create": return await _gateway.CreateProjectAsync(Read<AgentProjectEdit>(args), activate: true, cancellationToken: ct);
            case "project.update": return await _gateway.UpdateProjectAsync(Text(args, "projectId"), Read<AgentProjectEdit>(args.GetProperty("edit")), ct);
            case "project.delete": await _gateway.DeleteProjectAsync(Text(args, "projectId"), ct); return true;
            case "project.activate": await _gateway.SetActiveProjectAsync(Optional(args, "projectId"), ct); return true;
            case "prompt.submit": return Submit(args);
            case "model.complete":
                return await LocalEngine.CompleteWorkspaceModelAsync(System.Text.Json.Nodes.JsonNode.Parse(args.GetRawText())!.AsObject(), ct);
            case "runtime.run": return await RunDesktopRuntimeAsync(args, ct);
            case "runtime.history": return await _gateway.GetHistoryAsync(Text(args, "sessionId"), ct);
            case "voice.synthesize": return await SynthesizeSpeechAsync(args, ct);
            case "voice.cancel": return CancelSpeech(Text(args, "requestId"));
            case "session.rewind":
                await RewindWorkspacePromptAsync(args, ct); return true;
            case "session.workflow.get":
                return _gateway.IsRemoteWorkspace ? new LLATIA.Agent.Engine.AgentInteractionProfile() : await LocalEngine.GetInteractionProfileAsync(Text(args, "sessionId"), ct);
            case "session.workflow.set":
                if (_gateway.IsRemoteWorkspace) throw new NotSupportedException("Conversation policy is managed by the remote Gateway.");
                return await LocalEngine.SaveInteractionProfileAsync(Text(args, "sessionId"), Read<LLATIA.Agent.Engine.AgentInteractionProfile>(args), ct);
            case "session.usage": return _gateway.IsRemoteWorkspace ? null : await LocalEngine.GetWorkspaceUsageAsync(Text(args, "sessionId"), ct);
            case "session.todo": return _gateway.IsRemoteWorkspace ? null : await LocalEngine.GetWorkspaceTodoAsync(Text(args,"sessionId"),ct);
            case "session.compact":
                if (_gateway.IsRemoteWorkspace) throw new NotSupportedException("Compact the session through the remote Gateway.");
                return await LocalEngine.CompactWorkspaceAsync(Text(args, "sessionId"), ct);
            case "prompt.interrupt": return Interrupt(Text(args, "sessionId"), holdQueue: true);
            case "queue.list": return QueueSnapshot(Text(args, "sessionId"));
            case "queue.remove": return RemoveQueuedPrompt(Text(args, "sessionId"), Text(args, "entryId"));
            case "queue.promote": return PromoteQueuedPrompt(Text(args, "sessionId"), Text(args, "entryId"));
            case "queue.resume": return ResumeQueue(Text(args, "sessionId"), Optional(args, "entryId"));
            case "prompt.attach": return await _gateway.AttachFileAsync(Text(args, "sessionId"), Text(args, "path"), ct);
            case "prompt.attachImage": return await _gateway.AttachImageAsync(Text(args, "sessionId"), Text(args, "path"), ct);
            case "prompt.detachImage": return await _gateway.DetachImageAsync(Text(args, "sessionId"), Text(args, "attachmentId"), ct);
            case "interaction.respond": return await RespondAsync(args, ct);
            case "commands.catalog": return await _gateway.GetCommandsCatalogAsync(ct);
            case "command.complete":
                return Optional(args, "sessionId") is { } commandSession
                    ? await _gateway.CompleteSlashForSessionAsync(commandSession, Text(args, "text"), 30, ct)
                    : await _gateway.CompleteSlashAsync(Text(args, "text"), 30, ct);
            case "context.complete": return await _gateway.CompleteContextReferencesAsync(Text(args, "sessionId"), Text(args, "word"), 30, ct);
            case "context.get":
                if (_gateway.IsRemoteWorkspace) throw new NotSupportedException("Context configuration is managed by the remote Agent profile.");
                return await _settings.GetContextAsync(ct);
            case "context.set":
                if (_gateway.IsRemoteWorkspace) throw new NotSupportedException("Context configuration is managed by the remote Agent profile.");
                return await _settings.SaveContextAsync(Integer(args, "contextLength", 4096), Number(args, "compressionThreshold", 0.8), ct);
            case "model.catalog": return await GetModelCatalogAsync(Optional(args, "sessionId"), Boolean(args, "refresh"), ct);
            case "model.select": return await SelectModelAsync(args, ct);
            case "model.local.status": return LocalStatus();
            case "model.local.discover": return DiscoverLocalModels(args);
            case "model.local.load": return await LoadLocalAsync(args, ct);
            case "model.local.unload": await _model.UnloadAsync(ct); return LocalStatus();
            case "approval.get": return _gateway.IsRemoteWorkspace ? await _remote.GetRemoteApprovalsAsync(ct) : await _settings.GetApprovalsAsync(ct);
            case "approval.set":
            {
                var mode = Text(args, "mode");
                if (mode is not ("manual" or "smart" or "off" or "full_access")) throw new ArgumentException("Invalid approval mode.");
                if (_gateway.IsRemoteWorkspace)
                {
                    if (!await _gateway.SetApprovalModeAsync(mode, ct)) throw new InvalidOperationException("The remote Gateway rejected the approval mode.");
                    return await _remote.GetRemoteApprovalsAsync(ct);
                }
                var saved = await _settings.SaveApprovalsAsync(mode, false, ct);
                await _gateway.SetApprovalModeAsync(mode, ct);
                return saved;
            }
            case "provider.list": return await _settings.GetProvidersAsync(ct);
            case "provider.key": return await _settings.SaveProviderKeyAsync(Text(args, "providerId"), Text(args, "secret"), ct);
            case "provider.enabled": return await _settings.SetProviderEnabledAsync(Text(args, "providerId"), Boolean(args, "value"), ct);
            case "provider.login": return await _settings.StartProviderLoginAsync(Text(args, "providerId"), ct);
            case "provider.login.poll": return await _settings.PollProviderLoginAsync(Text(args, "providerId"), Text(args, "sessionId"), ct);
            case "provider.login.code": return await _settings.SubmitProviderLoginCodeAsync(Text(args, "providerId"), Text(args, "sessionId"), Text(args, "code"), ct);
            case "provider.login.cancel": await _settings.CancelProviderLoginAsync(Text(args, "sessionId"), ct); return true;
            case "memory.get": return _gateway.IsRemoteWorkspace ? await _remote.GetRemoteMemoryStatusAsync(ct) : await _settings.GetMemoryAsync(Optional(args, "personaId") ?? "default", ct);
            case "memory.pending": return _gateway.IsRemoteWorkspace ? Array.Empty<AgentMemoryPendingWrite>() : await _settings.GetPendingMemoryWritesAsync(ct);
            case "memory.write":
                if (_gateway.IsRemoteWorkspace) throw new NotSupportedException("Use the remote Agent's memory tool to edit remote memory.");
                if (!Enum.TryParse<MemoryTarget>(Text(args, "target"), true, out var target) || !Enum.IsDefined(target)) throw new ArgumentException("Invalid memory target.");
                return await _settings.QueueMemoryWriteAsync(Optional(args, "personaId") ?? "default", target, Text(args, "content"), ct);
            case "memory.review":
                if (_gateway.IsRemoteWorkspace) throw new NotSupportedException("Remote memory writes are managed by the remote Agent.");
                return await _settings.ReviewMemoryWriteAsync(Text(args, "id"), Boolean(args, "approve"), ct);
            case "skills.list": return _gateway.IsRemoteWorkspace ? await _remote.GetRemoteSkillsAsync(ct) : await _settings.GetSkillsAsync(ct);
            case "skills.toggle":
                if(_gateway.IsRemoteWorkspace)return await _remote.ToggleRemoteSkillAsync(Text(args,"name"),ct);
                var skill=await _settings.ToggleSkillAsync(Text(args,"name"),ct);await LocalEngine.ReloadSkillPreferencesAsync(false,ct);return skill;
            case "cron.list": return _gateway.IsRemoteWorkspace ? await _remote.GetRemoteCronAsync(ct) : await _settings.GetCronJobsAsync(ct);
            case "cron.create": return _gateway.IsRemoteWorkspace ? await _remote.CreateRemoteCronAsync(Text(args, "name"), Text(args, "prompt"), Text(args, "schedule"), ct) : await _settings.CreateCronJobAsync(Text(args, "name"), Text(args, "prompt"), Text(args, "schedule"), ct);
            case "cron.toggle": return _gateway.IsRemoteWorkspace ? await _remote.ToggleRemoteCronAsync(Text(args, "id"), ct) : await _settings.ToggleCronJobAsync(Text(args, "id"), ct);
            case "cron.trigger": return _gateway.IsRemoteWorkspace ? await _remote.TriggerRemoteCronAsync(Text(args, "id"), ct) : await _settings.TriggerCronJobAsync(Text(args, "id"), ct);
            case "cron.delete": return _gateway.IsRemoteWorkspace ? await _remote.DeleteRemoteCronAsync(Text(args, "id"), ct) : await _settings.DeleteCronJobAsync(Text(args, "id"), ct);
            case "mcp.list": return _gateway.IsRemoteWorkspace ? await _remote.GetRemoteMcpAsync(ct) : await _settings.GetMcpServersAsync(ct);
            case "mcp.toggle":
                if (_gateway.IsRemoteWorkspace) return await _remote.SetRemoteMcpEnabledAsync(Text(args, "name"), Boolean(args, "value"), ct);
                return await _settings.SetMcpServerEnabledAsync(Text(args, "name"), Boolean(args, "value"), ct);
            case "mcp.add":
                if (_gateway.IsRemoteWorkspace) return await _remote.AddRemoteMcpAsync(Text(args, "name"), Text(args, "endpoint"), ct);
                return await _settings.AddMcpServerAsync(Text(args, "name"), Text(args, "endpoint"), ct);
            case "mcp.delete": return _gateway.IsRemoteWorkspace ? await _remote.DeleteRemoteMcpAsync(Text(args, "name"), ct) : await _settings.DeleteMcpServerAsync(Text(args, "name"), ct);
            case "account.state": return _account.State;
            case "account.deviceTicket": return await _account.DeviceTicketAsync(Text(args, "owner"), ct);
            case "account.aiBilling": return await _account.AiBillingAsync(Text(args, "action"), args.GetProperty("payload"), ct).ConfigureAwait(false);
            case "account.aiAccess": return await _account.GetAiAccessAsync(ct).ConfigureAwait(false);
            case "account.login": await _account.LoginAsync(Text(args, "identifier"), Text(args, "password"), Optional(args, "factor"), ct); return _account.State;
            case "account.logout": await _account.LogoutAsync(ct); return _account.State;
            case "voice.cloud":
                return await TiallaVoiceRelay.SynthesizeAsync(
                    _account,
                    Text(args, "text"),
                    Number(args, "speed", 1),
                    Optional(args, "refAudioPath"),
                    ct).ConfigureAwait(false);
            case "voice.lastReply":
                return TiallaReplyAudio.Take();
            default: return await InvokeSettingsAsync(method, args, ct);
        }
    }

    private object LocalStatus()
    {
        var loadedPath = _model.LoadedModelPath;
        var activeConfig = _model.GetLoadedModelConfiguration() ?? LlamaEngineManager.ReadCompanionBackendModel(_appSettings);
        var inspectPath = loadedPath ?? activeConfig?.ModelPath;
        GgufModelFiles? files = null;
        string? architecture = null;
        if (!string.IsNullOrWhiteSpace(inspectPath) && File.Exists(inspectPath))
        {
            try { files = GgufModelFiles.Inspect(inspectPath); } catch { }
            architecture = GgufArchitecture.TryRead(files?.Path ?? inspectPath);
        }
        var vram = _model.DetectVram();
        var serverPath = LlamaServerEngine.FindExecutable();
        var strata = string.IsNullOrWhiteSpace(inspectPath) ? null : StrataRuntime.Find(inspectPath);
        return new
        {
            state = _model.State,
            path = loadedPath,
            savedPath = activeConfig?.ModelPath,
            error = _model.LastLoadError,
            modelName = string.IsNullOrWhiteSpace(inspectPath) ? null : Path.GetFileNameWithoutExtension(inspectPath),
            architecture,
            runtime = strata is not null ? "Strata" : "llama.cpp",
            totalBytes = files?.TotalBytes ?? 0L,
            shardCount = files?.Shards.Count ?? 0,
            projectorPath = files?.ProjectorPath,
            hasVision = !string.IsNullOrWhiteSpace(files?.ProjectorPath),
            contextLength = activeConfig?.ContextLength ?? LocalModelDefaults.ContextLength,
            gpuLayers = activeConfig?.GpuLayers ?? 999,
            moeCpuLayers = activeConfig?.MoeCpuLayers ?? 0,
            flashAttention = activeConfig?.UseFlashAttention ?? true,
            kCacheQuant = activeConfig?.KCacheQuantizationType ?? "Auto",
            vCacheQuant = activeConfig?.VCacheQuantizationType ?? "Auto",
            vramAdapter = vram?.AdapterName,
            vramTotalGb = vram is not null ? Math.Round(vram.TotalGb, 2) : 0d,
            vramManualGb = _appSettings.VramBudgetGb > 0d ? Math.Round(_appSettings.VramBudgetGb, 2) : 0d,
            llamaServerReady = serverPath is not null,
            llamaServerPath = serverPath,
        };
    }

    private object DiscoverLocalModels(JsonElement args)
    {
        var dirs = new List<string>();
        void AddDir(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            try
            {
                var full = Path.GetFullPath(candidate.Trim());
                if (Directory.Exists(full) && !dirs.Contains(full, StringComparer.OrdinalIgnoreCase))
                    dirs.Add(full);
            }
            catch { }
        }

        if (args.ValueKind == JsonValueKind.Object
            && args.TryGetProperty("directories", out var extraDirs)
            && extraDirs.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in extraDirs.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String) AddDir(item.GetString());
        }

        foreach (var registered in StrataRuntime.Models()) AddDir(Path.GetDirectoryName(registered.ModelPath));
        AddDir(Environment.GetEnvironmentVariable("LLATIA_MODELS_DIR"));
        if (!string.IsNullOrWhiteSpace(_model.LoadedModelPath)) AddDir(Path.GetDirectoryName(_model.LoadedModelPath));
        var saved = LlamaEngineManager.ReadCompanionBackendModel(_appSettings);
        if (!string.IsNullOrWhiteSpace(saved?.ModelPath)) AddDir(Path.GetDirectoryName(saved.ModelPath));

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        AddDir(Path.Combine(localAppData, "LLATIA", "models"));
        AddDir(Path.Combine(userProfile, "Models"));
        AddDir(Path.Combine(userProfile, ".lmstudio", "models"));
        AddDir(Path.Combine(userProfile, ".cache", "lm-studio", "models"));
        AddDir(@"D:\Projects\GGUF");
        AddDir(@"D:\Models");
        AddDir(@"C:\Models");

        var seenPrimary = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var found = new List<object>();
        const int maxFilesPerRoot = 160;
        foreach (var root in dirs)
        {
            var inspectedCount = 0;
            var stack = new Stack<(string Dir, int Depth)>();
            stack.Push((root, 0));
            while (stack.Count > 0 && inspectedCount < maxFilesPerRoot)
            {
                var (current, depth) = stack.Pop();
                IEnumerable<string> ggufs;
                try { ggufs = Directory.EnumerateFiles(current, "*.gguf"); }
                catch { continue; }

                foreach (var file in ggufs)
                {
                    if (++inspectedCount > maxFilesPerRoot) break;
                    if (GgufModelFiles.IsProjectorFile(file)) continue;
                    try
                    {
                        var info = GgufModelFiles.Inspect(file);
                        if (!seenPrimary.Add(info.Path)) continue;
                        var arch = GgufArchitecture.TryRead(info.Path);
                        var modifiedUtc = File.GetLastWriteTimeUtc(info.Path);
                        found.Add(new
                        {
                            path = info.Path,
                            name = Path.GetFileNameWithoutExtension(info.Path),
                            directory = Path.GetDirectoryName(info.Path) ?? current,
                            architecture = arch ?? "unknown",
                            totalBytes = info.TotalBytes,
                            shardCount = info.Shards.Count,
                            hasVision = !string.IsNullOrWhiteSpace(info.ProjectorPath),
                            projectorPath = info.ProjectorPath,
                            requiresServer = LlamaServerEngine.RequiresServer(info.Path),
                            isLoaded = string.Equals(_model.LoadedModelPath, info.Path, StringComparison.OrdinalIgnoreCase),
                            modifiedAt = new DateTimeOffset(modifiedUtc, TimeSpan.Zero).ToUnixTimeMilliseconds(),
                        });
                    }
                    catch { }
                }

                if (depth < 3)
                {
                    try
                    {
                        foreach (var sub in Directory.EnumerateDirectories(current))
                        {
                            var name = Path.GetFileName(sub);
                            if (name.StartsWith(".", StringComparison.Ordinal) || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase)) continue;
                            stack.Push((sub, depth + 1));
                        }
                    }
                    catch { }
                }
            }
        }

        return new { models = found, scannedDirs = dirs };
    }

    private async Task<AgentModelCatalog> GetModelCatalogAsync(string? sessionId, bool refresh, CancellationToken ct)
    {
        if (_gateway.IsRemoteWorkspace) return await _remote.GetRemoteModelCatalogAsync(sessionId, refresh, ct);
        var catalog = await _settings.GetModelCatalogAsync(refresh, ct);
        if (!string.IsNullOrWhiteSpace(_model.LoadedModelPath) && LLATIA.Core.Ai.LlamaServerEngine.RequiresServer(_model.LoadedModelPath))
            catalog = catalog with { Providers = catalog.Providers.Select(p =>
                LocalLlamaRoute.IsPreset(p.Id) ? p with { Models = p.Models.Select(m => m with {
                    SupportedReasoningEfforts = new[] {"none","low","high","xhigh"},
                    ReasoningEffort = m.ReasoningEffort is "medium" or "auto" ? "high" : m.ReasoningEffort
                }).ToArray() } : p).ToArray() };
        if (sessionId is null) return catalog;
        var session = (await _gateway.ListSessionsAsync(ct)).FirstOrDefault(s => s.Id == sessionId);
        if (session is null) throw new InvalidOperationException("Session not found.");
        var provider = string.IsNullOrWhiteSpace(session.Provider) ? catalog.CurrentProvider : session.Provider;
        var model = string.IsNullOrWhiteSpace(session.Model) ? catalog.CurrentModel : session.Model;
        var effort = session.ReasoningEffort is "" or "auto" ? catalog.ReasoningEffort : session.ReasoningEffort;
        return catalog with { CurrentProvider = provider, CurrentModel = model, ReasoningEffort = effort,
            Providers = catalog.Providers.Select(p => p with { Models = p.Models.Select(m => m with {
                IsCurrent = string.Equals(m.ProviderId, provider, StringComparison.OrdinalIgnoreCase) && m.Model == model,
                ReasoningEffort = m.Model == model && string.Equals(m.ProviderId, provider, StringComparison.OrdinalIgnoreCase) ? effort : m.ReasoningEffort
            }).ToArray() }).ToArray() };
    }

    private async Task<object> LoadLocalAsync(JsonElement args, CancellationToken ct)
    {
        if (_gateway.IsRemoteWorkspace) throw new InvalidOperationException("Local model loading is available in the local workspace.");
        var rawPath = Path.GetFullPath(Text(args, "path"));
        if (!File.Exists(rawPath) || !string.Equals(Path.GetExtension(rawPath), ".gguf", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose an existing GGUF file.");
        var inspected = GgufModelFiles.Inspect(rawPath);
        var path = inspected.Path;
        var flashAttention = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("flashAttention", out var fa)
            ? fa.ValueKind != JsonValueKind.False
            : true;
        var kCache = Optional(args, "kCacheQuant") ?? "Auto";
        var vCache = Optional(args, "vCacheQuant") ?? "Auto";
        var config = new LlamaConfigModel
        {
            ModelPath = path,
            ContextLength = LocalModelDefaults.UpgradeContextLength(Math.Clamp(Integer(args, "context", LocalModelDefaults.ContextLength), 256, 262144), 0),
            GpuLayers = Math.Clamp(Integer(args, "gpuLayers", 999), 0, 999),
            MoeCpuLayers = Math.Clamp(Integer(args, "moeCpuLayers", 0), 0, 999),
            UseFlashAttention = flashAttention,
            KCacheQuantizationType = kCache,
            VCacheQuantizationType = vCache,
        };
        await _model.LoadModelAsync(path, config, ct).ConfigureAwait(false);
        if (!string.Equals(_model.LoadedModelPath, path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(_model.LastLoadError ?? "The local model could not be loaded.");
        _appSettings.CompanionBackendModel = JsonSerializer.SerializeToElement(config);
        return LocalStatus();
    }

    private async Task<object> SelectModelAsync(JsonElement args, CancellationToken ct)
    {
        var provider = Text(args, "providerId");
        var model = Text(args, "model");
        var effort = Optional(args, "effort") ?? "auto";
        var fast = Boolean(args, "fast");
        var sessionId = Optional(args, "sessionId");
        var catalog = await GetModelCatalogAsync(sessionId, false, ct).ConfigureAwait(false);
        var choice = catalog.Providers.SelectMany(item => item.Models).FirstOrDefault(item =>
            string.Equals(item.ProviderId, provider, StringComparison.OrdinalIgnoreCase) && string.Equals(item.Model, model, StringComparison.OrdinalIgnoreCase));
        if (choice is null || !choice.IsAuthenticated) throw new InvalidOperationException("Configure the selected model provider first.");
        model = fast && !string.IsNullOrWhiteSpace(choice.FastVariantModel) ? choice.FastVariantModel : choice.Model;
        var fastParameter = fast && string.IsNullOrWhiteSpace(choice.FastVariantModel) && ModelFastModeConfiguration.SupportsParameter(choice.Model);
        if (!choice.SupportsReasoning) effort = "none";
        else if (choice.SupportedReasoningEfforts is { Count: > 0 } levels && !levels.Contains(effort, StringComparer.OrdinalIgnoreCase))
            effort = choice.ReasoningEffort;
        if (_gateway.IsRemoteWorkspace && sessionId is null)
        {
            var created = await _gateway.CreateCodingSessionAsync(new AgentCodingSessionOptions(ProjectId: Optional(args, "projectId")),
                workingDirectory: Optional(args, "cwd"), cancellationToken: ct).ConfigureAwait(false);
            var remoteUpdated = await _gateway.SetSessionModelOptionsAsync(created.Id, model, provider, effort, fast, ct).ConfigureAwait(false);
            return new { session = remoteUpdated ?? created, created = true };
        }
        if (!_gateway.IsRemoteWorkspace && sessionId is null) await _settings.SaveModelPresetAsync(provider, choice.Model, effort, fast, ct).ConfigureAwait(false);
        if (sessionId is null)
        {
            await _settings.SaveModelOptionsAsync(model, provider, effort, fastParameter, ct).ConfigureAwait(false);
            return new { session = (AgentSessionSnapshot?)null, created = false };
        }
        var previous = (await _gateway.ListSessionsAsync(ct)).FirstOrDefault(item => item.Id == sessionId)
            ?? throw new InvalidOperationException("The session is unavailable.");
        var routeChanged = !string.Equals(previous.Model, model, StringComparison.OrdinalIgnoreCase) || !string.Equals(previous.Provider, provider, StringComparison.OrdinalIgnoreCase);
        var effortChanged = KimiEndpointPolicy.IsK3Model(previous.Model) && !string.Equals(KimiEndpointPolicy.NormalizeK3Effort(previous.ReasoningEffort), KimiEndpointPolicy.NormalizeK3Effort(effort), StringComparison.Ordinal);
        var fresh = false;
        if ((routeChanged && (KimiEndpointPolicy.RequiresPreservedThinking(previous.Model) || KimiEndpointPolicy.RequiresPreservedThinking(model))) || effortChanged)
        {
            var history = await _gateway.GetHistoryPageAsync(sessionId, limit: 1, cancellationToken: ct).ConfigureAwait(false);
            if (_runs.ContainsKey(sessionId) || previous.TotalTokens > 0 || history.Entries.Count > 0 || history.HasMore)
            {
                var created = await _gateway.CreateCodingSessionAsync(new AgentCodingSessionOptions(ProjectId: previous.ProjectId),
                    personality: previous.Personality, workingDirectory: previous.Cwd, cancellationToken: ct).ConfigureAwait(false);
                sessionId = created.Id;
                fresh = true;
            }
        }
        var updated = await _gateway.SetSessionModelOptionsAsync(sessionId, model, provider, effort, _gateway.IsRemoteWorkspace ? fast : fastParameter, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The model could not be changed.");
        if (fresh && !_gateway.IsRemoteWorkspace && _engineHost is not null)
        {
            var interaction = await _engineHost.GetInteractionProfileAsync(previous.Id, ct).ConfigureAwait(false);
            await _engineHost.SaveInteractionProfileAsync(sessionId, interaction, ct).ConfigureAwait(false);
        }
        return new { session = updated, created = fresh };
    }

    private sealed record PromptAdmission(bool Accepted, bool Queued, string EntryId);

    private string QueueKey(string sessionId) => _gateway.IsRemoteWorkspace
        ? _gateway.SessionNamespace + ":" + sessionId : sessionId;

    private bool IsSessionBusy(string sessionId)
    {
        if (_runs.ContainsKey(sessionId)) return true;
        lock (_eventLock) return _observedRuns.Contains((_gateway.SessionNamespace, sessionId));
    }

    private PromptAdmission Submit(JsonElement args)
    {
        var sessionId = Text(args, "sessionId");
        var prompt = Optional(args, "text") ?? string.Empty;
        if (prompt.Length > 512 * 1024) throw new ArgumentException("The prompt is too large.");
        var attachments = args.TryGetProperty("attachments", out var raw) && raw.ValueKind == JsonValueKind.Array
            ? Read<QueuedPromptAttachment[]>(raw) : [];
        if (attachments.Length > 32) throw new ArgumentException("Too many attachments.");
        foreach (var attachment in attachments)
            if (string.IsNullOrWhiteSpace(attachment.Path) || !Path.IsPathFullyQualified(attachment.Path) || !File.Exists(attachment.Path))
                throw new ArgumentException("Choose existing attachment files.");
        if (prompt.Length == 0 && attachments.Length == 0) throw new ArgumentException("A prompt requires text or an attachment.");
        var key = QueueKey(sessionId);
        var mode = Optional(args, "mode") ?? "queue";
        if (mode is not ("queue" or "interrupt")) throw new ArgumentException("Unknown prompt dispatch mode.");
        var sendId = Optional(args, "sendId");
        var receiptKey = sendId is null ? null : key + "|" + sendId;
        lock (_submissionLock)
        {
            if (receiptKey is not null && _admissions.TryGetValue(receiptKey, out var previous)) return previous;
            var entry = _queue.Enqueue(key, prompt, attachments);
            _heldQueues.Remove(key);
            if (mode == "interrupt" && IsSessionBusy(sessionId))
            {
                _queue.Promote(key, entry.Id);
                Interrupt(sessionId, holdQueue: false);
            }
            TryStartQueuedPrompt(sessionId);
            var queued = !_runningEntries.TryGetValue(key, out var running) || running != entry.Id;
            var admission = new PromptAdmission(true, queued, entry.Id);
            if (receiptKey is not null)
            {
                if (_admissions.Count >= 2048) _admissions.Remove(_admissions.Keys.First());
                _admissions[receiptKey] = admission;
            }
            PublishQueueChanged(sessionId);
            return admission;
        }
    }

    private object QueueSnapshot(string sessionId)
    {
        var key = QueueKey(sessionId);
        lock (_submissionLock)
        {
            _runningEntries.TryGetValue(key, out var running);
            var entries = _queue.Get(key).Where(entry => entry.Id != running).ToArray();
            return new { entries, held = _heldQueues.Contains(key) || entries.FirstOrDefault()?.AutoAttemptCount > 0 };
        }
    }

    private bool RemoveQueuedPrompt(string sessionId, string entryId)
    {
        var key = QueueKey(sessionId);
        lock (_submissionLock)
        {
            if (_runningEntries.TryGetValue(key, out var running) && running == entryId) return false;
            var removed = _queue.Remove(key, entryId);
            if (removed) PublishQueueChanged(sessionId);
            return removed;
        }
    }

    private bool PromoteQueuedPrompt(string sessionId, string entryId)
    {
        var key = QueueKey(sessionId);
        lock (_submissionLock)
        {
            if (_runningEntries.TryGetValue(key, out var running) && running == entryId) return false;
            var promoted = _queue.Promote(key, entryId);
            if (promoted) PublishQueueChanged(sessionId);
            return promoted;
        }
    }

    private object ResumeQueue(string sessionId, string? entryId)
    {
        var key = QueueKey(sessionId);
        lock (_submissionLock)
        {
            if (entryId is not null && (!_runningEntries.TryGetValue(key, out var running) || running != entryId))
            {
                _queue.Promote(key, entryId);
                _queue.ResetAutoAttempts(key, entryId);
            }
            _heldQueues.Remove(key);
            TryStartQueuedPrompt(sessionId);
            PublishQueueChanged(sessionId);
            return QueueSnapshot(sessionId);
        }
    }

    private void PublishQueueChanged(string sessionId)
        => Publish("workspace.queue.changed", sessionId, null);

    private void TryStartQueuedPrompt(string sessionId)
    {
        lock (_submissionLock)
        {
            if (_stop.IsCancellationRequested || IsSessionBusy(sessionId)) return;
            var key = QueueKey(sessionId);
            if (_heldQueues.Contains(key)) return;
            var entry = _queue.Get(key).FirstOrDefault();
            if (entry is null || entry.AutoAttemptCount > 0) return;
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            if (!_runs.TryAdd(sessionId, cancellation)) { cancellation.Dispose(); return; }
            try { _queue.RecordAutoAttempt(key, entry.Id); }
            catch
            {
                _runs.TryRemove(sessionId, out _);
                cancellation.Dispose();
                throw;
            }
            _runningEntries[key] = entry.Id;
            Publish("workspace.prompt.started", sessionId, JsonSerializer.SerializeToElement(new { entryId = entry.Id, text = entry.Text }, Json));
            PublishQueueChanged(sessionId);
            _ = Task.Run(() => RunAsync(sessionId, key, entry, cancellation));
        }
    }

    private async Task RunAsync(string sessionId, string key, QueuedPromptEntry entry, CancellationTokenSource cancellation)
    {
        string? error = null;
        var imageIds = new List<string>();
        try
        {
            var fileRefs = new List<string>();
            foreach (var attachment in entry.Attachments)
            {
                if (attachment.IsImage)
                {
                    var image = await _gateway.AttachImageAsync(sessionId, attachment.Path, cancellation.Token).ConfigureAwait(false);
                    imageIds.Add(image.Id);
                }
                else
                {
                    var file = await _gateway.AttachFileAsync(sessionId, attachment.Path, cancellation.Token).ConfigureAwait(false);
                    fileRefs.Add(file.RefText);
                }
            }
            var prompt = string.Join("\n\n", new[] { entry.Text.Trim(), string.Join("\n", fileRefs) }.Where(value => !string.IsNullOrWhiteSpace(value)));
            await _gateway.SubmitPromptAsync(sessionId, prompt.Length == 0 ? "请查看附件。" : prompt, cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) { error = SecretRedactor.Redact(ex.Message) ?? "The Agent task failed."; }
        finally
        {
            if (error is not null || cancellation.IsCancellationRequested)
                foreach (var id in imageIds)
                    try { await _gateway.DetachImageAsync(sessionId, id, CancellationToken.None).ConfigureAwait(false); } catch { }
            lock (_submissionLock)
            {
                try
                {
                    if (error is null && !_stop.IsCancellationRequested) _queue.Remove(key, entry.Id);
                    else _heldQueues.Add(key);
                }
                catch (Exception exception) { error ??= SecretRedactor.Redact(exception.Message); _heldQueues.Add(key); }
                _runningEntries.Remove(key);
                _runs.TryRemove(sessionId, out _);
                cancellation.Dispose();
                Publish("workspace.prompt.finished", sessionId, JsonSerializer.SerializeToElement(new { error }, Json));
                PublishQueueChanged(sessionId);
                if (error is null && !_heldQueues.Contains(key)) TryStartQueuedPrompt(sessionId);
            }
        }
    }

    private bool Interrupt(string sessionId, bool holdQueue)
    {
        lock (_submissionLock)
        {
            if (holdQueue) _heldQueues.Add(QueueKey(sessionId));
            if (_gateway.IsRemoteWorkspace)
            {
                _ = InterruptRemoteAsync(sessionId, holdQueue);
                PublishQueueChanged(sessionId);
                return true;
            }
            var interrupted = _gateway.Interrupt(sessionId, "Stopped by user.");
            if (_runs.TryGetValue(sessionId, out var cancellation))
            {
                try { cancellation.Cancel(); } catch (ObjectDisposedException) { }
                interrupted = true;
            }
            PublishQueueChanged(sessionId);
            return interrupted;
        }
    }

    private async Task InterruptRemoteAsync(string sessionId, bool holdQueue)
    {
        try { await _remote.InterruptAsync(sessionId, holdQueue, _stop.Token).ConfigureAwait(false); }
        catch (Exception error)
        {
            Publish("error", sessionId, JsonSerializer.SerializeToElement(new { message = SecretRedactor.Redact(error.Message) }, Json));
        }
    }

    private async Task<bool> RespondAsync(JsonElement args, CancellationToken ct)
    {
        var session = Optional(args, "sessionId");
        var request = Text(args, "requestId");
        if (!Enum.TryParse<AgentInteractionKind>(Text(args, "kind"), true, out var kind) || !Enum.IsDefined(kind))
            throw new ArgumentException("Invalid interaction kind.");
        WorkspaceBridgeEvent pending;
        lock (_eventLock)
        {
            if (!_pending.TryGetValue(request, out pending!) || pending.SessionId != session
                || pending.SessionNamespace != _gateway.SessionNamespace) return false;
        }
        var expectedKind = pending.Type switch
        {
            "approval.request" => AgentInteractionKind.Approval,
            "clarify.request" => AgentInteractionKind.Clarify,
            "secret.request" => AgentInteractionKind.Secret,
            "sudo.request" => AgentInteractionKind.Sudo,
            "terminal.read.request" => AgentInteractionKind.TerminalRead,
            _ => throw new InvalidOperationException("Unknown interaction kind."),
        };
        if (kind != expectedKind) return false;
        if (request.StartsWith("core-", StringComparison.Ordinal))
            return _coreApprovals.Respond(request, session, Text(args, "response"));
        if (session is null) return false;
        bool accepted;
        if (kind == AgentInteractionKind.Clarify && pending.Payload is { } payload
            && payload.TryGetProperty("questions", out var questions) && questions.ValueKind == JsonValueKind.Array)
        {
            var answers = Read<Dictionary<string, string>>(args.GetProperty("answers"));
            var ids = questions.EnumerateArray().Select(item => item.GetProperty("qid").GetString()!).ToArray();
            if (ids.Length != answers.Count || ids.Any(id => !answers.TryGetValue(id, out var value) || string.IsNullOrWhiteSpace(value)))
                throw new ArgumentException("Answer every clarification question.");
            accepted = true;
            foreach (var id in ids)
                accepted &= await _gateway.RespondClarifyQuestionAsync(session, request, id, answers[id], ct).ConfigureAwait(false);
        }
        else
        {
            var response = kind is AgentInteractionKind.TerminalRead or AgentInteractionKind.Clarify
                ? args.GetProperty("response").GetString() ?? string.Empty : Text(args, "response");
            accepted = await _gateway.RespondAsync(kind, session, request, response, ct).ConfigureAwait(false);
        }
        if (accepted)
        {
            lock (_eventLock) _pending.Remove(request);
            Publish("workspace.interaction.resolved", session, JsonSerializer.SerializeToElement(new { requestId = request }, Json));
        }
        return accepted;
    }

    private static T Read<T>(JsonElement value) => value.Deserialize<T>(Json) ?? throw new ArgumentException("Invalid workspace parameters.");
    private static string Text(JsonElement value, string name) => Optional(value, name) ?? throw new ArgumentException($"{name} is required.");
    private static string? Optional(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item)
        && item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } text && !string.IsNullOrWhiteSpace(text) ? text : null;
    private static bool Boolean(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.True;
    private static int Integer(JsonElement value, string name, int fallback) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) && item.TryGetInt32(out var number) ? number : fallback;
    private static double Number(JsonElement value, string name, double fallback) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) && item.TryGetDouble(out var number) && double.IsFinite(number) ? number : fallback;

    public void Dispose()
    {
        _coreApprovals.Changed -= PublishCoreApproval;
        _account.Changed -= PublishAccountState;
        _stop.Cancel();
        _stop.Dispose();
    }
}
