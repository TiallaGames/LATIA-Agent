using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using LLATIA.Agent.Network;
using LLATIA.Agent.Sandbox;

namespace LLATIA.Agent.SafetyTwin;

public sealed class SafetyTwinViolationException : UnauthorizedAccessException
{
    internal SafetyTwinViolationException(string effectKind)
        : base($"Safety Twin blocked an undeclared {effectKind} effect before it started.")
    {
        EffectKind = effectKind;
    }

    public string EffectKind { get; }
}

public static class SafetyTwinRuntime
{
    private static readonly AsyncLocal<SafetyTwinInvocation?> Active = new();

    public static SafetyTwinPlan? CurrentPlan => Current?.Plan;

    private static SafetyTwinInvocation? Current =>
        Active.Value is { IsOpen: true } invocation ? invocation : null;

    public static bool TryGetIdempotencyKey(out string key)
    {
        var invocation = Current;
        if (invocation is null
            || !invocation.Plan.Rules.Any(rule =>
                rule.Kind == SafetyTwinEffectKind.ExternalSystem))
        {
            key = string.Empty;
            return false;
        }
        key = invocation.NextIdempotencyKey();
        return true;
    }

    public static void MarkApprovalPresented()
    {
        if (Current is { } invocation)
        {
            invocation.MarkApprovalPresented();
        }
    }

    public static void MarkPolicyAuthorized()
    {
        Current?.MarkPolicyAuthorized();
    }

    public static void AuthorizePath(string path, ExecutionPathAccess access)
    {
        var invocation = Current;
        if (invocation is null || !IsMutation(access))
        {
            return;
        }
        invocation.AuthorizePath(path);
    }

    public static void CommitPath(string path, ExecutionPathAccess access)
    {
        var invocation = Current;
        if (invocation is null || !IsMutation(access))
        {
            return;
        }
        invocation.CommitPath(path);
    }

    public static void AuthorizeProcess(
        string? executable,
        ExecutionCapability requiredCapabilities = ExecutionCapability.ExecuteProcess,
        bool unrestricted = false)
    {
        Current?.AuthorizeProcess(executable, requiredCapabilities, unrestricted);
    }

    public static void CommitProcess(string? executable)
    {
        Current?.CommitProcess(executable);
    }

    public static void AuthorizeNetwork(NetworkRequestContext request)
    {
        ArgumentNullException.ThrowIfNull(request);
        Current?.AuthorizeNetwork(request);
    }

    public static void CommitNetwork(NetworkRequestContext request)
    {
        ArgumentNullException.ThrowIfNull(request);
        Current?.CommitNetwork(request);
    }

    public static void AuthorizeComputerUse(string? action)
    {
        Current?.AuthorizeComputerUse(action);
    }

    public static void CommitComputerUse(string? action)
    {
        Current?.CommitComputerUse(action);
    }

    public static void AuthorizeCredential(string? scope)
    {
        Current?.AuthorizeCredential(scope);
    }

    public static void CommitCredential(string? scope)
    {
        Current?.CommitCredential(scope);
    }

    public static void MarkExternalAttemptIfPlanned()
    {
        Current?.MarkExternalAttemptIfPlanned();
    }

    public static void AuthorizeDeclaredFileMutation()
    {
        Current?.AuthorizeDeclaredFileMutation();
    }

    public static void BlockUnobservableEffect(string kind)
    {
        Current?.RejectUnobservable(kind);
    }

    public static void MarkAuthorizedOpaqueExtension()
    {
        if (Current is not { } invocation) return;
        if (!invocation.PolicyAuthorized) invocation.RejectUnobservable("MCP extension without authorization");
        invocation.MarkObservationLimited();
    }

    internal static IDisposable Enter(SafetyTwinInvocation invocation)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        var prior = Current;
        Active.Value = invocation;
        return new Scope(prior, invocation);
    }

    public static IDisposable Suppress()
    {
        var prior = Current;
        Active.Value = null;
        return new Scope(prior, entered: null);
    }

    internal static bool IsCurrent(SafetyTwinInvocation invocation) =>
        ReferenceEquals(Current, invocation);

    private static bool IsMutation(ExecutionPathAccess access) =>
        (access & (ExecutionPathAccess.Write
                   | ExecutionPathAccess.Delete
                   | ExecutionPathAccess.MoveSource
                   | ExecutionPathAccess.MoveDestination)) != 0;

    private sealed class Scope(
        SafetyTwinInvocation? prior,
        SafetyTwinInvocation? entered) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                if (ReferenceEquals(Active.Value, entered))
                {
                    Active.Value = prior is { IsOpen: true } ? prior : null;
                }
            }
        }
    }
}

internal sealed class SafetyTwinInvocation
{
    private readonly ConcurrentDictionary<string, byte> _observed = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _contractConfirmed = new(StringComparer.Ordinal);
    private int _unplanned;
    private int _approvalPresented;
    private int _preparedPersisted;
    private int _policyAuthorized;
    private int _observationLimited;
    private int _externalAttempted;
    private int _unrestrictedProcess;
    private int _idempotencyOrdinal;
    private int _closed;

    public SafetyTwinInvocation(SafetyTwinPlan plan)
    {
        Plan = plan ?? throw new ArgumentNullException(nameof(plan));
        ReceiptId = "str_" + Guid.NewGuid().ToString("N");
    }

    public SafetyTwinPlan Plan { get; }

    public string ReceiptId { get; }

    public bool ApprovalPresented => Volatile.Read(ref _approvalPresented) != 0;

    public bool PreparedPersisted => Volatile.Read(ref _preparedPersisted) != 0;

    public bool PolicyAuthorized => Volatile.Read(ref _policyAuthorized) != 0;
    public bool ObservationLimited => Volatile.Read(ref _observationLimited) != 0;

    public bool ExternalAttempted => Volatile.Read(ref _externalAttempted) != 0;

    public bool UnrestrictedProcess => Volatile.Read(ref _unrestrictedProcess) != 0;

    public bool IsOpen => Volatile.Read(ref _closed) == 0;

    public int UnplannedEffects => Volatile.Read(ref _unplanned);

    public IReadOnlyList<string> ObservedEffectIds => _observed.Keys
        .Order(StringComparer.Ordinal)
        .ToArray();

    public IReadOnlyList<string> ContractConfirmedEffectIds => _contractConfirmed.Keys
        .Order(StringComparer.Ordinal)
        .ToArray();

    public bool HasObservedFileMutation => Plan.Rules.Any(rule =>
        rule.Kind == SafetyTwinEffectKind.File && _observed.ContainsKey(rule.NodeId));

    public void MarkApprovalPresented() =>
        Interlocked.Exchange(ref _approvalPresented, 1);

    public void MarkPreparedPersisted() =>
        Interlocked.Exchange(ref _preparedPersisted, 1);

    public void MarkPolicyAuthorized() =>
        Interlocked.Exchange(ref _policyAuthorized, 1);
    public void MarkObservationLimited() => Interlocked.Exchange(ref _observationLimited, 1);

    public void Close() => Interlocked.Exchange(ref _closed, 1);

    public string NextIdempotencyKey()
    {
        var ordinal = Interlocked.Increment(ref _idempotencyOrdinal);
        return $"{Plan.IdempotencyKey}-{ordinal:x4}";
    }

    public void AuthorizePath(string path) => _ = FindPathRule(path);

    public void CommitPath(string path)
    {
        var rule = FindPathRule(path);
        _observed.TryAdd(rule.NodeId, 0);
    }

    public void AuthorizeProcess(
        string? executable,
        ExecutionCapability requiredCapabilities,
        bool unrestricted)
    {
        if (unrestricted) Interlocked.Exchange(ref _unrestrictedProcess, 1);
        if (!unrestricted && requiredCapabilities.HasFlag(ExecutionCapability.Network))
        {
            if (!Plan.Rules.Any(candidate =>
                    candidate.Kind == SafetyTwinEffectKind.Network
                    && candidate.AllowAnyNetwork))
            {
                Block("network-capable process without declared network capability");
            }
        }
        if (!unrestricted && requiredCapabilities.HasFlag(ExecutionCapability.HostWrite))
        {
            Block("host-write process without bounded file observation");
        }
        if (!Plan.Rules.Any(candidate =>
            candidate.Kind == SafetyTwinEffectKind.Process
            && candidate.AllowAnyProcess))
        {
            Block("process");
        }
    }

    public void CommitProcess(string? executable)
    {
        _ = executable;
        var rule = Plan.Rules.FirstOrDefault(candidate =>
            candidate.Kind == SafetyTwinEffectKind.Process
            && candidate.AllowAnyProcess);
        if (rule is null)
        {
            Block("process");
        }
        _observed.TryAdd(rule.NodeId, 0);
    }

    public void AuthorizeNetwork(NetworkRequestContext request) =>
        _ = FindNetworkRule(request);

    public void CommitNetwork(NetworkRequestContext request)
    {
        var rule = FindNetworkRule(request);
        _observed.TryAdd(rule.NodeId, 0);
    }

    public void AuthorizeComputerUse(string? action) =>
        _ = FindComputerUseRule(action);

    public void CommitComputerUse(string? action)
    {
        var rule = FindComputerUseRule(action);
        _observed.TryAdd(rule.NodeId, 0);
    }

    public void AuthorizeCredential(string? scope) => _ = FindCredentialRule(scope);

    public void CommitCredential(string? scope)
    {
        var rule = FindCredentialRule(scope);
        _observed.TryAdd(rule.NodeId, 0);
    }

    public void MarkExternalAttemptIfPlanned()
    {
        if (Plan.Rules.Any(candidate => candidate.Kind == SafetyTwinEffectKind.ExternalSystem))
        {
            Interlocked.Exchange(ref _externalAttempted, 1);
        }
    }

    public void CommitSuccessfulResult(string toolName)
    {
        if (toolName is "process" or "close_terminal")
        {
            CommitKind(SafetyTwinEffectKind.Process);
        }
        ConfirmContractKind(SafetyTwinEffectKind.ExternalSystem);
    }

    public void AuthorizeDeclaredFileMutation()
    {
        if (!Plan.Rules.Any(candidate => candidate.Kind == SafetyTwinEffectKind.File))
        {
            Block("file-system");
        }
    }

    public void RejectUnobservable(string kind) => Block(kind);

    private void CommitKind(SafetyTwinEffectKind kind)
    {
        foreach (var rule in Plan.Rules.Where(candidate => candidate.Kind == kind))
        {
            _observed.TryAdd(rule.NodeId, 0);
        }
    }

    private void ConfirmContractKind(SafetyTwinEffectKind kind)
    {
        foreach (var rule in Plan.Rules.Where(candidate => candidate.Kind == kind))
        {
            _contractConfirmed.TryAdd(rule.NodeId, 0);
        }
    }

    private SafetyTwinEffectRule FindPathRule(string path)
    {
        var exact = NormalizePath(path);
        var comparer = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var rule = Plan.Rules.FirstOrDefault(candidate =>
            candidate.Kind == SafetyTwinEffectKind.File
            && ((candidate.ExactPath is not null
                 && string.Equals(candidate.ExactPath, exact, comparer))
                || (candidate.PathRoot is not null
                    && IsWithin(exact, candidate.PathRoot))
                || (candidate.AllowWorkspacePaths
                    && IsWithin(exact, Plan.WorkspaceRoot))));
        return rule ?? BlockRule("file-system");
    }

    private SafetyTwinEffectRule FindNetworkRule(NetworkRequestContext request)
    {
        var host = request.Uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        var method = request.Method.Trim().ToUpperInvariant();
        var rule = Plan.Rules.FirstOrDefault(candidate =>
            candidate.Kind == SafetyTwinEffectKind.Network
            && (candidate.AllowAnyNetwork
                || string.Equals(candidate.NetworkHost, host, StringComparison.OrdinalIgnoreCase))
            && (candidate.NetworkMethod is null
                || string.Equals(candidate.NetworkMethod, method, StringComparison.OrdinalIgnoreCase)));
        return rule ?? BlockRule("network");
    }

    private SafetyTwinEffectRule FindComputerUseRule(string? action)
    {
        var normalized = action?.Trim().ToLowerInvariant() ?? string.Empty;
        var rule = Plan.Rules.FirstOrDefault(candidate =>
            candidate.Kind == SafetyTwinEffectKind.ComputerUse
            && (string.Equals(candidate.Operation, normalized, StringComparison.Ordinal)
                || string.Equals(candidate.Operation, "mutate", StringComparison.Ordinal)));
        return rule ?? BlockRule("Computer Use");
    }

    private SafetyTwinEffectRule FindCredentialRule(string? scope)
    {
        _ = scope;
        var rule = Plan.Rules.FirstOrDefault(candidate =>
            candidate.Kind == SafetyTwinEffectKind.Credential);
        return rule ?? BlockRule("credential");
    }

    [DoesNotReturn]
    private SafetyTwinEffectRule BlockRule(string kind)
    {
        Block(kind);
        throw new InvalidOperationException("Unreachable Safety Twin guard state.");
    }

    [DoesNotReturn]
    private void Block(string kind)
    {
        Interlocked.Increment(ref _unplanned);
        throw new SafetyTwinViolationException(kind);
    }

    private static string NormalizePath(string value)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        }
        catch (Exception exception) when (exception is ArgumentException or IOException)
        {
            throw new SafetyTwinViolationException("file-system");
        }
    }

    private static bool IsWithin(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative)
               && !string.Equals(relative, "..", StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }
}
