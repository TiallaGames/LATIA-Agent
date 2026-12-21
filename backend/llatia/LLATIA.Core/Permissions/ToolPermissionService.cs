
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using LLATIA.Core.Checkpoints;
using System.Threading.Tasks;
using LLATIA.Core.Agents;

namespace LLATIA.Core.Permissions;

public sealed class ToolPermissionService : IToolPermissionService
{
    private const int MaxAudit = 200;

    private readonly object _gate = new();
    private readonly IAgentTaskService? _tasks;
    private readonly ICheckpointService? _checkpoints;

    private ToolPermissionPolicy _policy = new(ToolPermissionProfile.WorkspaceRead);
    private bool _approvalsEnabled = true;
    private bool _fullAccessOverride;
    private bool _automaticOverride;
    private readonly AsyncLocal<(bool Automatic, bool FullAccess)?> _agentApprovalScope = new();
    private TaskCompletionSource _automaticModeChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Func<bool> _networkGate = static () => true;
    private IToolApprovalHandler? _handler;
    private static readonly AsyncLocal<bool> _nonInteractive = new();

    private static readonly TimeSpan SessionGrantTtl = TimeSpan.FromHours(8);
    private static readonly TimeSpan TaskGrantTtl = TimeSpan.FromHours(8);
    private static readonly TimeSpan ProfileGrantTtl = TimeSpan.FromDays(30);
    internal Func<DateTimeOffset> Clock = static () => DateTimeOffset.UtcNow;

    private readonly Dictionary<(ToolPermissionCategory Category, string Action, string Resource), DateTimeOffset> _sessionGrants = new();
    private readonly Dictionary<(AgentTaskId Task, ToolPermissionCategory Category, string Action, string Resource), DateTimeOffset> _taskGrants = new();
    private readonly Dictionary<(ToolPermissionProfile Profile, ToolPermissionCategory Category, string Action, string Resource), DateTimeOffset> _profileGrants = new();

    private readonly List<ToolPermissionAuditEntry> _audit = new();

    public event Action<ToolPermissionAuditEntry>? AuditAdded;
    public event Action? PolicyChanged;

    public ToolPermissionService(IAgentTaskService? tasks = null, ICheckpointService? checkpoints = null)
    {
        _tasks = tasks;
        _checkpoints = checkpoints;
    }

    public ToolPermissionProfile ActiveProfile { get { lock (_gate) return _policy.Profile; } }
    public bool ApprovalsEnabled { get { lock (_gate) return _approvalsEnabled; } }
    public bool FullAccessOverride { get { lock (_gate) return _agentApprovalScope.Value?.FullAccess ?? _fullAccessOverride; } }

    public IDisposable BeginAgentApprovalScope(bool automatic, bool fullAccess)
    {
        var previous = _agentApprovalScope.Value;
        _agentApprovalScope.Value = (automatic, fullAccess);
        return new NonInteractiveScope(() => _agentApprovalScope.Value = previous);
    }

    public async Task<ToolPermissionResult> EvaluateAsync(ToolPermissionRequest request, CancellationToken cancellationToken = default)
    {
        if (request is null)
            return Finish(FallbackUnknown(), ToolPermissionProfile.WorkspaceRead, ToolPermissionDecision.Deny, null, false, "Denied (null request)");

        ToolPermissionProfile profile;
        ToolPermissionDecision baseDecision;
        ToolPermissionScope? cachedScope;
        bool approvalsEnabled;
        IToolApprovalHandler? handler;
        bool fullAccessOverride;
        bool automaticOverride;
        Task automaticModeChanged;

        lock (_gate)
        {
            profile = _policy.Profile;
            approvalsEnabled = _approvalsEnabled;
            handler = _handler;
            fullAccessOverride = (_agentApprovalScope.Value?.FullAccess ?? _fullAccessOverride) && !_nonInteractive.Value;
            automaticOverride = (_agentApprovalScope.Value?.Automatic ?? _automaticOverride) && !_nonInteractive.Value;
            automaticModeChanged = _automaticModeChanged.Task;

            if (request.Category == ToolPermissionCategory.SecretAccess)
            {
                baseDecision = ToolPermissionDecision.Deny;
            }
            else if (request.Category == ToolPermissionCategory.Network && !NetworkAllowedLocked())
            {
                baseDecision = ToolPermissionDecision.Deny;
            }
            else if ((fullAccessOverride && request.Category != ToolPermissionCategory.Unknown)
                || (automaticOverride && IsEligibleForFullAccess(request)))
            {
                baseDecision = ToolPermissionDecision.Allow;
            }
            else
            {
                baseDecision = _policy.DefaultFor(request.Category);
            }
            if (!fullAccessOverride && baseDecision == ToolPermissionDecision.Allow && request.Risk == ToolRiskLevel.Critical)
                baseDecision = ToolPermissionDecision.RequireApproval;

            cachedScope = baseDecision == ToolPermissionDecision.RequireApproval && TryGetGrantLocked(request, out var s) ? s : null;
        }

        if (baseDecision == ToolPermissionDecision.Allow)
            return Finish(request, profile, ToolPermissionDecision.Allow, null, false, "Allowed by policy");

        if (baseDecision == ToolPermissionDecision.Deny)
        {
            WarnTask(request, "denied by policy");
            return Finish(request, profile, ToolPermissionDecision.Deny, null, false, DenyNote(request));
        }

        if (cachedScope is { } cached)
            return Finish(request, profile, ToolPermissionDecision.Allow, cached, true, $"Allowed by cached approval ({cached})");

        if (_nonInteractive.Value)
        {
            WarnTask(request, "non-interactive: approval required");
            return Finish(request, profile, ToolPermissionDecision.Deny, null, false, "Denied (approval required while running non-interactively)");
        }

        if (fullAccessOverride || automaticOverride)
            return Finish(request, profile, ToolPermissionDecision.Deny, null, false,
                "This protected action requires manual approval.");

        if (!approvalsEnabled)
        {
            WarnTask(request, "approvals disabled");
            return Finish(request, profile, ToolPermissionDecision.Deny, null, false, "Denied (approvals disabled)");
        }
        if (handler is null)
        {
            WarnTask(request, "no approval UI");
            return Finish(request, profile, ToolPermissionDecision.Deny, null, false, "Denied (no approval UI available)");
        }

        MarkTaskAwaiting(request, true);
        ToolApprovalResponse response;
        var recheck = false;
        using var promptCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            if (automaticModeChanged.IsCompleted)
            {
                recheck = true;
                response = ToolApprovalResponse.Denied;
            }
            else
            {
                var prompt = handler.RequestApprovalAsync(request, promptCancellation.Token);
                var completed = await Task.WhenAny(prompt, automaticModeChanged).WaitAsync(cancellationToken).ConfigureAwait(false);
                recheck = completed == automaticModeChanged;
                if (recheck)
                {
                    await promptCancellation.CancelAsync().ConfigureAwait(false);
                    _ = prompt.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    response = ToolApprovalResponse.Denied;
                }
                else response = await prompt.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            await promptCancellation.CancelAsync().ConfigureAwait(false);
            response = ToolApprovalResponse.Denied;
        }
        catch
        {
            response = ToolApprovalResponse.Denied;
        }
        finally
        {
            MarkTaskAwaiting(request, false);
        }

        if (recheck && !cancellationToken.IsCancellationRequested)
            return await EvaluateAsync(request, cancellationToken).ConfigureAwait(false);

        if (!response.Approved)
        {
            WarnTask(request, "denied by user");
            return Finish(request, profile, ToolPermissionDecision.Deny, null, false, "Denied by user");
        }

        if (response.Scope != ToolPermissionScope.Once)
        {
            lock (_gate) StoreGrantLocked(request, response.Scope, profile);
            RaisePolicyChanged();
        }

        return Finish(request, profile, ToolPermissionDecision.Allow, response.Scope, true, $"Approved by user ({response.Scope})");
    }

    public void Configure(ToolPermissionProfile profile, bool approvalsEnabled)
    {
        ToolPermissionProfile prevProfile;
        bool prevApprovals;
        lock (_gate) { prevProfile = _policy.Profile; prevApprovals = _approvalsEnabled; }

        if (_checkpoints is not null && (prevProfile != profile || prevApprovals != approvalsEnabled))
        {
            _checkpoints.Create(new CheckpointRequest
            {
                Scope = CheckpointScope.Permissions,
                Kind = CheckpointKind.PermissionPolicyChange,
                Target = new CheckpointTarget("PermissionPolicy", "policy",
                    $"Profile {prevProfile}→{profile}, approvals {(prevApprovals ? "on" : "off")}→{(approvalsEnabled ? "on" : "off")}"),
                Source = "Permissions",
                Description = "Tool permission policy change.",
                PayloadSizeBytes = 64,
                Rollback = _ =>
                {
                    ApplyConfigure(prevProfile, prevApprovals);
                    return Task.FromResult(RollbackResult.Ok($"Restored profile {prevProfile}, approvals {(prevApprovals ? "on" : "off")}."));
                }
            });
        }

        ApplyConfigure(profile, approvalsEnabled);
    }

    public void SetFullAccessOverride(bool enabled) => SetAgentApprovalOverride(false, enabled);

    public void SetAgentApprovalOverride(bool automatic, bool fullAccess)
    {
        bool changed;
        lock (_gate)
        {
            changed = _fullAccessOverride != fullAccess || _automaticOverride != automatic;
            _fullAccessOverride = fullAccess;
            _automaticOverride = automatic;
            if (changed)
            {
                var previous = _automaticModeChanged;
                _automaticModeChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
                previous.TrySetResult();
            }
        }
        if (changed) RaisePolicyChanged();
    }

    private void ApplyConfigure(ToolPermissionProfile profile, bool approvalsEnabled)
    {
        bool changed;
        lock (_gate)
        {
            changed = _policy.Profile != profile || _approvalsEnabled != approvalsEnabled;
            if (_policy.Profile != profile)
            {
                _policy = new ToolPermissionPolicy(profile);
                _profileGrants.Clear();
                _sessionGrants.Clear();
                _taskGrants.Clear();
            }
            _approvalsEnabled = approvalsEnabled;
        }
        if (changed) RaisePolicyChanged();
    }

    public void SetNetworkGate(Func<bool> isNetworkEnabled)
    {
        lock (_gate) _networkGate = isNetworkEnabled ?? (static () => true);
    }

    public void SetApprovalHandler(IToolApprovalHandler? handler)
    {
        lock (_gate) _handler = handler;
    }

    public IDisposable BeginNonInteractive()
    {
        var previous = _nonInteractive.Value;
        _nonInteractive.Value = true;
        return new NonInteractiveScope(() => _nonInteractive.Value = previous);
    }

    private sealed class NonInteractiveScope : IDisposable
    {
        private Action? _reset;
        public NonInteractiveScope(Action reset) => _reset = reset;
        public void Dispose() { _reset?.Invoke(); _reset = null; }
    }

    public void ClearSessionApprovals()
    {
        lock (_gate) { _sessionGrants.Clear(); _taskGrants.Clear(); }
        RaisePolicyChanged();
    }

    public void ClearTaskApprovals(AgentTaskId taskId)
    {
        lock (_gate)
        {
            var stale = _taskGrants.Keys.Where(k => k.Task.Equals(taskId)).ToList();
            foreach (var key in stale) _taskGrants.Remove(key);
        }
        RaisePolicyChanged();
    }

    public IReadOnlyList<ToolPermissionAuditEntry> RecentAudit(int max = 100)
    {
        lock (_gate)
        {
            var take = Math.Clamp(max, 1, MaxAudit);
            var n = _audit.Count;
            var start = Math.Max(0, n - take);
            var slice = new ToolPermissionAuditEntry[n - start];
            for (var i = 0; i < slice.Length; i++) slice[i] = _audit[n - 1 - i];
            return slice;
        }
    }

    public IReadOnlyDictionary<ToolPermissionCategory, ToolPermissionDecision> CurrentDefaults()
    {
        lock (_gate) return new Dictionary<ToolPermissionCategory, ToolPermissionDecision>(_policy.Defaults);
    }

    public string DescribePolicy()
    {
        lock (_gate)
        {
            var net = NetworkAllowedLocked() ? "allowed" : "blocked";
            return $"Profile {_policy.Profile} · approvals {(_approvalsEnabled ? "on" : "off")} · network {net}"
                   + (_fullAccessOverride ? " · full access overlay on" : string.Empty);
        }
    }

    private bool NetworkAllowedLocked()
    {
        try { return _networkGate(); }
        catch { return false; }
    }

    private static bool IsEligibleForFullAccess(ToolPermissionRequest request) =>
        request.Risk != ToolRiskLevel.Critical
        && request.Category is not ToolPermissionCategory.SecretAccess
            and not ToolPermissionCategory.Unknown
            and not ToolPermissionCategory.ComputerUse;

    private static (string Action, string Resource) GrantIdentity(ToolPermissionRequest r)
    {
        var action = (r.Action.Name ?? "").Trim().ToLowerInvariant();
        var resource = ((r.Resource.Kind ?? "") + "|" + (r.Resource.Display ?? "")).Trim().ToLowerInvariant();
        if (resource.Length > 200) resource = resource[..200];
        return (action, resource);
    }

    private bool TryGetGrantLocked(ToolPermissionRequest r, out ToolPermissionScope scope)
    {
        var now = Clock();
        var (action, resource) = GrantIdentity(r);

        if (TryLive(_profileGrants, (_policy.Profile, r.Category, action, resource), now))
        { scope = ToolPermissionScope.AlwaysForProfile; return true; }

        if (TryLive(_sessionGrants, (r.Category, action, resource), now))
        { scope = ToolPermissionScope.CurrentSession; return true; }

        if (r.TaskId is { } tid && TryLive(_taskGrants, (tid, r.Category, action, resource), now))
        { scope = ToolPermissionScope.CurrentTask; return true; }

        scope = ToolPermissionScope.Once;
        return false;

        static bool TryLive<TKey>(Dictionary<TKey, DateTimeOffset> grants, TKey key, DateTimeOffset now)
            where TKey : notnull
        {
            if (!grants.TryGetValue(key, out var expires)) return false;
            if (expires > now) return true;
            grants.Remove(key);
            return false;
        }
    }

    private void StoreGrantLocked(ToolPermissionRequest r, ToolPermissionScope scope, ToolPermissionProfile profile)
    {
        var now = Clock();
        var (action, resource) = GrantIdentity(r);
        switch (scope)
        {
            case ToolPermissionScope.AlwaysForProfile:
                _profileGrants[(profile, r.Category, action, resource)] = now + ProfileGrantTtl;
                break;
            case ToolPermissionScope.CurrentSession:
                _sessionGrants[(r.Category, action, resource)] = now + SessionGrantTtl;
                break;
            case ToolPermissionScope.CurrentTask:
                if (r.TaskId is { } tid) _taskGrants[(tid, r.Category, action, resource)] = now + TaskGrantTtl;
                else _sessionGrants[(r.Category, action, resource)] = now + SessionGrantTtl;
                break;
        }
    }

    private ToolPermissionResult Finish(
        ToolPermissionRequest r, ToolPermissionProfile profile,
        ToolPermissionDecision decision, ToolPermissionScope? scope, bool viaApproval, string note)
    {
        var safeNote = PermissionText.Clip(PermissionText.Redact(note), 200);
        var entry = new ToolPermissionAuditEntry
        {
            Category = r.Category,
            Action = r.Action.Name,
            Decision = decision,
            ResourceSummary = PermissionText.Clip(PermissionText.Redact($"{r.Resource.Kind}: {r.Resource.Display}"), 160),
            Profile = profile,
            Risk = r.Risk,
            GrantedScope = scope,
            TaskId = r.TaskId?.ToString(),
            CorrelationId = r.CorrelationId,
            Note = safeNote,
            ViaApproval = viaApproval
        };

        lock (_gate)
        {
            _audit.Add(entry);
            if (_audit.Count > MaxAudit) _audit.RemoveRange(0, _audit.Count - MaxAudit);
        }
        Raise(entry);
        return new ToolPermissionResult(decision, safeNote, scope, entry.Id);
    }

    private static ToolPermissionRequest FallbackUnknown() => ToolPermissionRequest.Create(
        ToolPermissionCategory.Unknown, "unknown", "Unknown action", "unknown", "(none)", ToolRiskLevel.High);

    private static string DenyNote(ToolPermissionRequest r) => r.Category switch
    {
        ToolPermissionCategory.SecretAccess => "Denied: secret access is never permitted",
        ToolPermissionCategory.Network      => "Denied: network/web access is disabled",
        _                                   => "Denied by policy"
    };

    private void MarkTaskAwaiting(ToolPermissionRequest r, bool awaiting)
    {
        if (_tasks is null || r.TaskId is not { } id) return;
        _tasks.MarkAwaitingApproval(id, awaiting, awaiting ? $"Awaiting approval: {r.Action.Title}" : "Approval resolved");
    }

    private void WarnTask(ToolPermissionRequest r, string why)
    {
        if (_tasks is null || r.TaskId is not { } id) return;
        _tasks.Warn(id, $"Permission {why}: {r.Action.Name} ({r.Category})");
    }

    private void Raise(ToolPermissionAuditEntry entry)
    {
        try { AuditAdded?.Invoke(entry); } catch {                                                           }
    }

    private void RaisePolicyChanged()
    {
        try { PolicyChanged?.Invoke(); } catch {             }
    }
}
