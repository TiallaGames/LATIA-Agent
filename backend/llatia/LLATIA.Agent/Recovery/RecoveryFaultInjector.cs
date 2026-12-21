namespace LLATIA.Agent.Recovery;

public static class RecoveryFaultInjector
{
    public const string LedgerBeforePrepareCommit = "p1-10.ledger.before-prepare-commit";
    public const string LedgerAfterPrepareCommit = "p1-10.ledger.after-prepare-commit";
    public const string LedgerBeforeStartCommit = "p1-10.ledger.before-start-commit";
    public const string LedgerAfterStartCommit = "p1-10.ledger.after-start-commit";
    public const string LedgerBeforeReceiptCommit = "p1-10.ledger.before-receipt-commit";
    public const string LedgerAfterReceiptCommit = "p1-10.ledger.after-receipt-commit";
    public const string LedgerBeforeFinalizeCommit = "p1-10.ledger.before-finalize-commit";
    public const string LedgerAfterFinalizeCommit = "p1-10.ledger.after-finalize-commit";
    public const string SandboxBeforeLeaseJournal = "p1-10.sandbox.before-lease-journal";
    public const string SandboxAfterLeaseJournal = "p1-10.sandbox.after-lease-journal";
    public const string SandboxBeforeProcessStart = "p1-10.sandbox.before-process-start";
    public const string SandboxAfterProcessStart = "p1-10.sandbox.after-process-start";
    public const string RemoteBeforeIo = "p1-10.remote.before-io";
    public const string RemoteAfterIo = "p1-10.remote.after-io";
    public const string ProviderBeforeIo = "p1-10.provider.before-io";
    public const string ProviderAfterIo = "p1-10.provider.after-io";
    public const string CronAfterClaim = "p1-10.cron.after-claim";
    public const string CronBeforeExecute = "p1-10.cron.before-execute";
    public const string GitHubBeforeWrite = "p1-10.github.before-write";
    public const string GitHubAfterWrite = "p1-10.github.after-write";
    public const string GatewayBeforeSend = "p1-10.gateway.before-send";
    public const string GatewayAfterSend = "p1-10.gateway.after-send";
    public const string PromptBeforeReplace = "p1-10.prompt.before-replace";
    public const string PromptAfterReplace = "p1-10.prompt.after-replace";
    public const string RecoveryBeforeScan = "p1-10.recovery.before-scan";
    public const string RecoveryAfterScan = "p1-10.recovery.after-scan";

    public static IReadOnlyList<string> StableHookIds { get; } =
    [
        LedgerBeforePrepareCommit,
        LedgerAfterPrepareCommit,
        LedgerBeforeStartCommit,
        LedgerAfterStartCommit,
        LedgerBeforeReceiptCommit,
        LedgerAfterReceiptCommit,
        LedgerBeforeFinalizeCommit,
        LedgerAfterFinalizeCommit,
        SandboxBeforeLeaseJournal,
        SandboxAfterLeaseJournal,
        SandboxBeforeProcessStart,
        SandboxAfterProcessStart,
        RemoteBeforeIo,
        RemoteAfterIo,
        ProviderBeforeIo,
        ProviderAfterIo,
        CronAfterClaim,
        CronBeforeExecute,
        GitHubBeforeWrite,
        GitHubAfterWrite,
        GatewayBeforeSend,
        GatewayAfterSend,
        PromptBeforeReplace,
        PromptAfterReplace,
        RecoveryBeforeScan,
        RecoveryAfterScan,
    ];

    internal static Action<string>? Observer { get; set; }

    public static void Hit(string hookId)
    {
        Observer?.Invoke(hookId);
        var selected = Environment.GetEnvironmentVariable("LLATIA_RECOVERY_FAULT_POINT");
        if (string.Equals(selected, hookId, StringComparison.Ordinal))
        {
            Environment.FailFast($"P1-10 fault injection: {hookId}");
        }
    }
}
