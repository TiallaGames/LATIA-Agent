using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLATIA.Agent.Approvals;
using LLATIA.Agent.Config;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Events;
using LLATIA.Agent.Memory;
using LLATIA.Agent.State;
using LLATIA.Core.Api;

namespace LLATIA.Agent.Companion;

public sealed record CompanionEngineContext(
    SessionDb Sessions,
    string SessionId,
    string Mode,
    string WorkingDirectory,
    bool AllowEdits,
    bool UseConfiguredModel,
    bool AllowTerminal,
    string? CharacterPrompt,
    IMemorySurface? Memory,
    IAgentEventBus Events,
    IApprovalPipeline Approvals,
    Func<bool>? IsAuthorized = null,
    bool AllowUnrestrictedFullAccess = false);

public sealed class CompanionAgentBridge : ICompanionAgentApi, IAsyncDisposable
{
    private const int MaximumRuns = 4;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _root;
    private readonly FileStream _ownerLock;
    private readonly SessionDb _sessions;
    private readonly Func<bool> _modelReady;
    private readonly IDeclarativeApprovalPolicy? _approvalPolicy;
    private readonly Func<ApprovalOptions> _approvalOptions;
    private readonly IReadOnlyList<string> _privateRoots;
    private readonly Func<CompanionEngineContext, CancellationToken, Task<AgentEngine>> _createEngine;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, CompanionRunState> _active = new(StringComparer.Ordinal);
    private readonly HashSet<(string RootId, string KeyId, CompanionPairing Pairing)> _sessionConsents = new();
    private readonly Dictionary<string, RunReceipt> _pendingReceipts = new(StringComparer.Ordinal);
    private bool _stopping;

    private CompanionAgentBridge(
        string root,
        FileStream ownerLock,
        SessionDb sessions,
        Func<bool> modelReady,
        Func<CompanionEngineContext, CancellationToken, Task<AgentEngine>> createEngine,
        IDeclarativeApprovalPolicy? approvalPolicy, Func<ApprovalOptions>? approvalOptions,
        IReadOnlyList<string> privateRoots)
    {
        _root = root;
        _ownerLock = ownerLock;
        _sessions = sessions;
        _modelReady = modelReady;
        _createEngine = createEngine;
        _approvalPolicy = approvalPolicy;
        _approvalOptions = approvalOptions ?? (() => new ApprovalOptions());
        _privateRoots = privateRoots;
    }

    public static async Task<CompanionAgentBridge> OpenAsync(
        string root,
        Func<bool> modelReady,
        Func<CompanionEngineContext, CancellationToken, Task<AgentEngine>> createEngine,
        CancellationToken cancellationToken = default,
        IDeclarativeApprovalPolicy? approvalPolicy = null,
        Func<ApprovalOptions>? approvalOptions = null,
        IReadOnlyList<string>? privateRoots = null)
    {
        root = Path.GetFullPath(root);
        var protectedRoots = (privateRoots ?? Array.Empty<string>())
            .Append(Path.GetDirectoryName(root)!).Select(Path.GetFullPath).ToArray();
        Directory.CreateDirectory(root);
        var ownerLock = new FileStream(Path.Combine(root, "owner.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        try
        {
            var sessions = await SessionDb.OpenAsync(Path.Combine(root, "state.db"),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return new CompanionAgentBridge(root, ownerLock, sessions, modelReady, createEngine, approvalPolicy, approvalOptions, protectedRoots);
        }
        catch
        {
            await ownerLock.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task<CompanionStatus> GetStatusAsync(CompanionAccess access, CancellationToken cancellationToken)
    {
        RequireAccess(access);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new CompanionStatus(_modelReady(), access.Pairing.Workspace is not null,
            access.Pairing.AllowEdits, access.Pairing.UseConfiguredTaskModel, access.Pairing.AllowTerminal));
    }

    public async Task<CompanionRunSnapshot> StartRunAsync(
        CompanionAccess access, CompanionRunRequest request, CancellationToken cancellationToken)
    {
        RequireAccess(access);
        ValidateRequest(request);
        var owner = access.Pairing.ScopeId;
        var runId = Hash(owner, request.RequestId);
        var fingerprint = Hash(JsonSerializer.Serialize(request, Json));
        var rootId = "companion-" + Hash(owner, request.PlayerId, request.Mode, request.ConversationId);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RequireAccess(access);
            if (_stopping) throw Unavailable("The companion Agent is stopping.");

            if (_active.TryGetValue(runId, out var active))
            {
                ValidateFingerprint(active.Fingerprint, fingerprint);
                return active.Snapshot(0);
            }

            if (_pendingReceipts.TryGetValue(runId, out var pending))
            {
                if (pending.Owner != owner) throw RunNotFound();
                ValidateFingerprint(pending.Fingerprint, fingerprint);
                await TryFlushReceiptAsync(pending).ConfigureAwait(false);
                return pending.Snapshot;
            }

            var previous = await ReadReceiptAsync(runId, cancellationToken).ConfigureAwait(false);
            RequireAccess(access);
            if (previous is not null)
            {
                if (previous.Owner != owner) throw RunNotFound();
                ValidateFingerprint(previous.Fingerprint, fingerprint);
                return (await RecoverReceiptAsync(previous).ConfigureAwait(false)).Snapshot;
            }
            foreach (var receipt in _pendingReceipts.Values.ToArray())
                if (!await TryFlushReceiptAsync(receipt).ConfigureAwait(false))
                    throw Unavailable("A finished run could not be saved. Agent storage is temporarily unavailable.");

            if (!_modelReady() && (request.Mode != "task" || !access.Pairing.UseConfiguredTaskModel))
                throw Unavailable("Load a local GGUF model in LLATIA first.");
            if (_active.Count >= MaximumRuns || _active.Values.Any(run => run.RootSessionId == rootId))
                throw new CompanionApiException(409, "agent_busy", "This conversation or the companion Agent is busy.");
            if (request.Mode == "task" && _active.Values.Any(run => run.Owner == owner && run.Mode == "task"))
                throw new CompanionApiException(409, "task_busy", "A private task is already running for this pairing.");

            var workingDirectory = ResolveDirectory(access.Pairing, request.Mode);
            var session = await _sessions.GetSessionAsync(rootId, cancellationToken).ConfigureAwait(false);
            var characterPrompt = request.CharacterPrompt;
            if (session is null)
            {
                await _sessions.CreateSessionAsync(new SessionCreate
                {
                    Id = rootId,
                    Source = "companion:" + request.Mode,
                    UserId = Hash(owner, request.PlayerId),
                    OriginJson = JsonSerializer.Serialize(characterPrompt, Json),
                    Cwd = workingDirectory,
                }, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                if (!SameWorkspace(session.Cwd, workingDirectory)) throw WorkspaceChanged();
                var storedPrompt = session.OriginJson is null ? null : JsonSerializer.Deserialize<string>(session.OriginJson, Json);
                if (characterPrompt is not null && characterPrompt != storedPrompt)
                    throw new CompanionApiException(409, "character_changed", "Use a new conversation to change its character prompt.");
                characterPrompt = storedPrompt;
            }

            var lineage = await _sessions.GetCompressionLineageAsync(rootId, cancellationToken).ConfigureAwait(false);
            var sessionId = lineage.LastOrDefault() ?? rootId;
            var tip = await _sessions.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
            if (tip is null || !SameWorkspace(tip.Cwd, workingDirectory)) throw WorkspaceChanged();
            var requestedMode = ParseCompanionApprovalMode(request.ApprovalMode);
            var sessionConsent = _sessionConsents.Contains((rootId, access.KeyId, access.Pairing));
            var approvalOptions = _approvalOptions() with
            {
                Mode = requestedMode,
                AllowUnrestrictedFullAccess = access.Pairing.ScopeId == LocalApiSecurityGateway.EmbeddedScopeId
                    && access.Pairing.AllowEdits && access.Pairing.AllowTerminal,
                ProcessYolo = false,
                CronMode = CronApprovalMode.Deny,
                Timeout = ApprovalOptions.DefaultTimeout,
            };
            var state = new CompanionRunState(runId, owner, fingerprint, rootId, request, access.IsAuthorized,
                requestedMode, sessionConsent);
            RequireAccess(access);
            await WriteReceiptAsync(new RunReceipt(owner, fingerprint, state.Snapshot(0)),
                CancellationToken.None).ConfigureAwait(false);
            _active.Add(runId, state);
            state.Work = Task.Run(() => ExecuteAsync(access, request, state, sessionId, workingDirectory, characterPrompt, approvalOptions));
            return state.Snapshot(0);
        }
        finally { _gate.Release(); }
    }

    public async Task<CompanionRunSnapshot> GetRunAsync(
        CompanionAccess access, string runId, long after, CancellationToken cancellationToken)
    {
        RequireAccess(access);
        ValidateRunId(runId);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RequireAccess(access);
            if (_active.TryGetValue(runId, out var state) && state.Owner == access.Pairing.ScopeId)
                return state.Snapshot(after);
            RunReceipt? receipt;
            if (_pendingReceipts.TryGetValue(runId, out var pending) && pending.Owner == access.Pairing.ScopeId)
            {
                await TryFlushReceiptAsync(pending).ConfigureAwait(false);
                receipt = pending;
            }
            else receipt = await ReadReceiptAsync(runId, cancellationToken).ConfigureAwait(false);
            RequireAccess(access);
            if (receipt is null || receipt.Owner != access.Pairing.ScopeId) throw RunNotFound();
            var result = (await RecoverReceiptAsync(receipt).ConfigureAwait(false)).Snapshot;
            var reset = after > result.Cursor
                || (result.Events.Count > 0 && after < result.Events[0].Sequence - 1)
                || (result.Events.Count == 0 && after != result.Cursor);
            return result with { Events = reset ? result.Events : result.Events.Where(evt => evt.Sequence > after).ToArray(), Reset = reset };
        }
        finally { _gate.Release(); }
    }

    public async Task<CompanionRunSnapshot> CancelRunAsync(
        CompanionAccess access, string runId, CancellationToken cancellationToken)
    {
        RequireAccess(access);
        ValidateRunId(runId);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RequireAccess(access);
            if (_active.TryGetValue(runId, out var state) && state.Owner == access.Pairing.ScopeId)
            {
                state.Cancel();
                return state.Snapshot(0);
            }
        }
        finally { _gate.Release(); }
        return await GetRunAsync(access, runId, 0, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CompanionRunSnapshot> RespondAsync(
        CompanionAccess access, string runId, CompanionApprovalRequest request, CancellationToken cancellationToken)
    {
        RequireAccess(access);
        ValidateRunId(runId);
        if (request.Choice is not ("once" or "session" or "sessionall" or "deny") || string.IsNullOrWhiteSpace(request.RequestId))
            throw Invalid("Unsupported approval choice.");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RequireAccess(access);
            if (!_active.TryGetValue(runId, out var state) || state.Owner != access.Pairing.ScopeId)
                throw RunNotFound();
            var choice = request.Choice switch
            {
                "once" => ApprovalChoice.Once,
                "session" => ApprovalChoice.Session,
                "sessionall" => ApprovalChoice.SessionAll,
                _ => ApprovalChoice.Deny,
            };
            if (!state.Respond(request.RequestId, choice))
                throw new CompanionApiException(409, "approval_inactive", "This approval is no longer pending.");
            if (choice == ApprovalChoice.SessionAll)
                _sessionConsents.Add((state.RootSessionId, access.KeyId, access.Pairing));
            return state.Snapshot(0);
        }
        finally { _gate.Release(); }
    }

    public async Task<CompanionRunSnapshot> SetApprovalModeAsync(
        CompanionAccess access, string runId, CompanionApprovalModeRequest request, CancellationToken cancellationToken)
    {
        RequireAccess(access);
        ValidateRunId(runId);
        var mode = ParseCompanionApprovalMode(request.Mode);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RequireAccess(access);
            if (!_active.TryGetValue(runId, out var state) || state.Owner != access.Pairing.ScopeId)
                throw RunNotFound();
            if (state.SetApprovalMode(mode))
                _sessionConsents.Remove((state.RootSessionId, access.KeyId, access.Pairing));
            return state.Snapshot(0);
        }
        finally { _gate.Release(); }
    }

    private static ApprovalMode ParseCompanionApprovalMode(string? value) => value switch
    {
        null or "manual" => ApprovalMode.Manual,
        "auto" or "off" => ApprovalMode.Off,
        "full_access" => ApprovalMode.FullAccess,
        _ => throw Invalid("Approval mode must be manual, auto or full_access."),
    };

    public Task<CompanionMemorySnapshot> GetMemoryAsync(
        CompanionAccess access, string playerId, CancellationToken cancellationToken)
    {
        RequireAccess(access);
        ValidateId(playerId, "player_id");
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(ReadMemory(CreateMemory(access.Pairing.ScopeId, playerId)));
    }

    public async Task<CompanionMemorySnapshot> MutateMemoryAsync(
        CompanionAccess access, string playerId, CompanionMemoryMutation request, CancellationToken cancellationToken)
    {
        RequireAccess(access);
        ValidateId(playerId, "player_id");
        if (LLATIA.Trust.SecretRedactor.ContainsSecretShape(request.Content))
            throw Invalid("Credentials and secret tokens cannot be saved as companion memory.");
        var target = request.Target switch
        {
            "memory" => MemoryTarget.Memory,
            "user" => MemoryTarget.User,
            _ => throw Invalid("Memory target must be memory or user."),
        };
        var memory = CreateMemory(access.Pairing.ScopeId, playerId);
        var result = request.Action switch
        {
            "add" when !string.IsNullOrWhiteSpace(request.Content) => await memory.AddAsync(target, request.Content, cancellationToken),
            "replace" when !string.IsNullOrWhiteSpace(request.Content) && !string.IsNullOrWhiteSpace(request.OldText)
                => await memory.ReplaceAsync(target, request.OldText, request.Content, cancellationToken),
            "remove" when !string.IsNullOrWhiteSpace(request.OldText)
                => await memory.RemoveAsync(target, request.OldText, cancellationToken),
            _ => throw Invalid("Provide an add, replace or remove memory operation with the required text."),
        };
        if (!result.Success) throw Invalid(result.Error ?? "The memory operation failed.");
        return ReadMemory(memory);
    }

    private async Task ExecuteAsync(
        CompanionAccess access, CompanionRunRequest request, CompanionRunState state,
        string sessionId, string workingDirectory, string? characterPrompt, ApprovalOptions approvalOptions)
    {
        AgentTurnResult? result = null;
        string? failure = null;
        try
        {
            await using var events = new ChannelAgentEventBus();
            await using var subscription = events.Subscribe();
            var approvals = new ApprovalPipeline(events, new EmptyApprovalStore(), approvalOptions,
                declarativePolicy: _approvalPolicy);
            state.Start(approvals);
            var eventPump = ObserveEventsAsync(subscription, state);
            using var monitorStop = new CancellationTokenSource();
            var monitor = MonitorAuthorizationAsync(access, state, monitorStop.Token);
            try
            {
                bool StillAuthorized()
                {
                    if (access.IsAuthorized()) return true;
                    state.Cancel();
                    return false;
                }
                state.Token.ThrowIfCancellationRequested();
                RequireAccess(access);
                IMemorySurface? memory = null;
                if (request.Mode == "chat")
                {
                    var workingMemory = CreateMemory(access.Pairing.ScopeId, request.PlayerId);
                    memory = request.RecallHistory
                        ? new CompanionRecallMemorySurface(workingMemory, _sessions, Hash(access.Pairing.ScopeId, request.PlayerId))
                        : workingMemory;
                }
                await using var engine = await _createEngine(new CompanionEngineContext(
                    _sessions, sessionId, request.Mode, workingDirectory,
                    access.Pairing.AllowEdits, request.Mode == "task" && access.Pairing.UseConfiguredTaskModel,
                    request.Mode == "task" && access.Pairing.AllowTerminal, characterPrompt, memory, events, approvals,
                    StillAuthorized, approvalOptions.AllowUnrestrictedFullAccess), state.Token).ConfigureAwait(false);
                result = await engine.SubmitPromptAsync(request.Message, state.Token).ConfigureAwait(false);
            }
            finally
            {
                await monitorStop.CancelAsync().ConfigureAwait(false);
                try { await monitor.ConfigureAwait(false); }
                finally
                {
                    await events.DisposeAsync().ConfigureAwait(false);
                    await eventPump.ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (state.Token.IsCancellationRequested) { }
        catch (CompanionApiException ex)
        {
            if (ex.Code == "pairing_revoked") state.Cancel();
            failure = ex.Message;
        }
        catch (Exception)
        {
            failure = "The local Agent could not complete the turn. Check model readiness and the approved workspace.";
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            try
            {
                state.Finish(result, failure);
                await TryFlushReceiptAsync(new RunReceipt(state.Owner, state.Fingerprint, state.Snapshot(0)))
                    .ConfigureAwait(false);
            }
            finally
            {
                _active.Remove(state.RunId);
                state.Dispose();
            }
        }
        finally { _gate.Release(); }
    }

    private async Task ObserveEventsAsync(IAgentEventSubscription subscription, CompanionRunState state)
    {
        var nextCheckpoint = Environment.TickCount64 + 2_000;
        await foreach (var evt in subscription.ReadAllAsync().ConfigureAwait(false))
        {
            try { state.Observe(evt); }
            catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException)
            {
            }
            if (evt.Type.Value is "tool.complete" or "approval.request" or "approval.expire"
                || Environment.TickCount64 >= nextCheckpoint)
            {
                nextCheckpoint = Environment.TickCount64 + 2_000;
                try
                {
                    await WriteReceiptAsync(new RunReceipt(state.Owner, state.Fingerprint, state.Snapshot(0)),
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }

    private static async Task MonitorAuthorizationAsync(CompanionAccess access, CompanionRunState state, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                if (!access.IsAuthorized())
                {
                    state.Cancel();
                    return;
                }
                await Task.Delay(250, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch { state.Cancel(); }
    }

    private MemoryManager CreateMemory(string owner, string player)
        => new(new MemoryScopeResolver(Path.Combine(_root, "memory", Hash(owner, player))),
            "companion", new MemoryOptions { Scope = MemoryScope.Isolated, NudgeInterval = 0 });

    private static CompanionMemorySnapshot ReadMemory(MemoryManager memory)
        => new(memory.ReadLiveEntries(MemoryTarget.Memory), memory.ReadLiveEntries(MemoryTarget.User));

    private string ResolveDirectory(CompanionPairing pairing, string mode)
    {
        if (mode == "chat")
        {
            var directory = Path.Combine(_root, "chat");
            Directory.CreateDirectory(directory);
            return directory;
        }
        var workspace = pairing.Workspace;
        if (workspace is null)
            throw new CompanionApiException(403, "workspace_not_paired", "Authorize a project folder in LLATIA Settings first.");
        if (!Directory.Exists(workspace) || File.GetAttributes(workspace).HasFlag(FileAttributes.ReparsePoint))
            throw Invalid("The approved project folder is unavailable.");
        if (_privateRoots.Any(root => IsWithin(workspace, root) || IsWithin(root, workspace)))
            throw new CompanionApiException(403, "private_storage", "The project folder overlaps private Agent storage.");
        for (var directory = new DirectoryInfo(workspace); directory is not null; directory = directory.Parent)
            if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw Invalid("The approved project folder traverses a filesystem link.");
        return workspace;
    }

    private static bool IsWithin(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool SameWorkspace(string? stored, string approved)
        => !string.IsNullOrWhiteSpace(stored) && string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(stored)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(approved)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private sealed record RunReceipt(string Owner, string Fingerprint, CompanionRunSnapshot Snapshot);

    private async Task<RunReceipt?> ReadReceiptAsync(string runId, CancellationToken cancellationToken)
    {
        try
        {
            var content = await File.ReadAllTextAsync(ReceiptPath(runId), cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<RunReceipt>(content, Json)
                ?? throw Unavailable("The run receipt is unreadable.");
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (JsonException) { throw Unavailable("The stored run receipt is unreadable."); }
    }

    private Task WriteReceiptAsync(RunReceipt receipt, CancellationToken cancellationToken)
        => AtomicFile.WriteTextAsync(ReceiptPath(receipt.Snapshot.RunId), JsonSerializer.Serialize(receipt, Json), cancellationToken);

    private async Task<bool> TryFlushReceiptAsync(RunReceipt receipt)
    {
        try
        {
            await WriteReceiptAsync(receipt, CancellationToken.None).ConfigureAwait(false);
            _pendingReceipts.Remove(receipt.Snapshot.RunId);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _pendingReceipts[receipt.Snapshot.RunId] = receipt;
            return false;
        }
    }

    private string ReceiptPath(string id) => Path.Combine(_root, "runs", id[..2], id + ".json");

    private async Task<RunReceipt> RecoverReceiptAsync(RunReceipt receipt)
    {
        if (receipt.Snapshot.Terminal) return receipt;
        var recovered = receipt with
        {
            Snapshot = receipt.Snapshot with
            {
                Status = "interrupted",
                Error = "LLATIA stopped before the run completed. Review any task changes before submitting it again.",
                PendingApprovals = Array.Empty<CompanionApproval>(),
                Cursor = receipt.Snapshot.Cursor + 1,
                Events = receipt.Snapshot.Events.TakeLast(CompanionRunState.EventLimit - 1)
                    .Append(new CompanionRunEvent(receipt.Snapshot.Cursor + 1, "run.interrupted",
                        JsonSerializer.SerializeToElement(new { reason = "host_stopped" }))).ToArray(),
                Reset = true,
            },
        };
        await WriteReceiptAsync(recovered, CancellationToken.None).ConfigureAwait(false);
        return recovered;
    }

    private static void RequireAccess(CompanionAccess access)
    {
        if (!access.IsAuthorized()) throw new CompanionApiException(401, "pairing_revoked", "The pairing key is no longer active.");
    }

    private static void ValidateRequest(CompanionRunRequest request)
    {
        ValidateId(request.RequestId, "request_id");
        ValidateId(request.PlayerId, "player_id");
        ValidateId(request.ConversationId, "conversation_id");
        if (request.Channel != "private")
            throw new CompanionApiException(403, "private_channel_required", "This Agent endpoint is reserved for private companion interactions.");
        if (request.Mode is not ("chat" or "task")) throw Invalid("Mode must be chat or task.");
        _ = ParseCompanionApprovalMode(request.ApprovalMode);
        if (string.IsNullOrWhiteSpace(request.Message) || request.Message.Length > 32_000)
            throw Invalid("Message must contain between 1 and 32000 characters.");
        if (request.CharacterPrompt?.Length > 4_000 || (request.Mode == "task" && request.CharacterPrompt is not null))
            throw Invalid("Character prompts are limited to 4000 characters in private chat mode.");
        if (LLATIA.Trust.SecretRedactor.ContainsSecretShape(request.Message)
            || LLATIA.Trust.SecretRedactor.ContainsSecretShape(request.CharacterPrompt))
            throw Invalid("Remove credential values and secret tokens from the companion request.");
    }

    private static void ValidateId(string? id, string field)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 128
            || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            throw Invalid(field + " must be a stable identifier of 1–128 ASCII characters.");
    }

    private static void ValidateRunId(string id)
    {
        if (id.Length != 64 || !id.All(char.IsAsciiHexDigitLower)) throw RunNotFound();
    }

    private static void ValidateFingerprint(string previous, string current)
    {
        if (previous != current)
            throw new CompanionApiException(409, "request_id_conflict", "This request_id was already used for different content.");
    }

    private static string Hash(params string[] parts)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(parts)))).ToLowerInvariant();

    private static CompanionApiException Invalid(string message) => new(400, "invalid_request", message);
    private static CompanionApiException Unavailable(string message) => new(503, "agent_unavailable", message);
    private static CompanionApiException RunNotFound() => new(404, "run_not_found", "The run does not exist.");
    private static CompanionApiException WorkspaceChanged() => new(409, "workspace_changed", "Use a new conversation for the currently approved workspace.");

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        Task[] work;
        try
        {
            if (_stopping) return;
            _stopping = true;
            foreach (var state in _active.Values) state.Cancel();
            work = _active.Values.Select(state => state.Work).ToArray();
        }
        finally { _gate.Release(); }
        try
        {
            await Task.WhenAll(work).ConfigureAwait(false);
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                foreach (var receipt in _pendingReceipts.Values.ToArray())
                    await TryFlushReceiptAsync(receipt).ConfigureAwait(false);
            }
            finally { _gate.Release(); }
        }
        finally
        {
            await _sessions.DisposeAsync().ConfigureAwait(false);
            await _ownerLock.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class EmptyApprovalStore : IApprovalAllowlistStore
    {
        public Task<IReadOnlySet<string>> LoadAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
        public Task SaveAsync(IReadOnlySet<string> entries, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Companion approvals are operation-scoped.");
    }
}
