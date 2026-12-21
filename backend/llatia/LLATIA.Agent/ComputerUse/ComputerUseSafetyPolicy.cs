namespace LLATIA.Agent.ComputerUse;

public static class ComputerUseSafetyPolicy
{
    public const string SafetyVersion = "hermes-verify-escalate-v2";
    public const string SecondConfirmationText =
        "I understand scoped Computer Use permissions can be reused for this session or always";

    private static readonly HashSet<string> HardDeniedApplicationKeys = new(StringComparer.Ordinal)
    {
        "llatia",
        "codex",
        "chatgpt",
        "windowsterminal",
        "wt",
        "cmd",
        "powershell",
        "pwsh",
        "conhost",
        "regedit",
        "taskmgr",
        "credentialui",
        "credentialmanager",
        "keepass",
        "keepassxc",
        "1password",
        "bitwarden",
    };

    private static readonly string[] HardDeniedTitleFragments =
    [
        "sign in",
        "log in",
        "password",
        "passkey",
        "two-factor",
        "2fa",
        "authentication",
        "credential",
        "windows security",
        "user account control",
        "permission",
        "privacy",
        "payment",
        "checkout",
        "bank",
        "wallet",
    ];

    private static readonly string[] HardDeniedElementFragments =
    [
        "password",
        "passkey",
        "verification code",
        "security code",
        "two-factor",
        "2fa",
        "sign in",
        "log in",
        "authorize",
        "authentication",
        "permission",
        "payment",
        "purchase",
        "checkout",
        "credit card",
        "delete account",
        "factory reset",
    ];

    public static bool IsHardDeniedApplication(string? application) =>
        HardDeniedApplicationKeys.Contains(ComputerUseScope.NormalizeApplication(application));

    public static bool IsHardDeniedWindow(string? application, string? title)
    {
        if (IsHardDeniedApplication(application))
        {
            return true;
        }

        var normalizedTitle = (title ?? string.Empty).Trim().ToLowerInvariant();
        return HardDeniedTitleFragments.Any(fragment => normalizedTitle.Contains(fragment, StringComparison.Ordinal));
    }

    public static bool IsHardDeniedElement(ComputerUseElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        var text = $"{element.Role} {element.Name} {element.AutomationId}".ToLowerInvariant();
        return HardDeniedElementFragments.Any(fragment => text.Contains(fragment, StringComparison.Ordinal));
    }

    public static bool ContainsSecretLikeText(string? value)
    {
        var text = value ?? string.Empty;
        var normalized = text.ToLowerInvariant();
        return normalized.Contains("-----begin ", StringComparison.Ordinal)
               || normalized.Contains("bearer ", StringComparison.Ordinal)
               || normalized.Contains("password=", StringComparison.Ordinal)
               || normalized.Contains("passwd=", StringComparison.Ordinal)
               || normalized.Contains("api_key=", StringComparison.Ordinal)
               || normalized.Contains("api-key=", StringComparison.Ordinal)
               || normalized.Contains("secret=", StringComparison.Ordinal)
               || normalized.Contains("token=", StringComparison.Ordinal)
               || normalized.Contains("sk-proj-", StringComparison.Ordinal)
               || normalized.Contains("sk-ant-", StringComparison.Ordinal);
    }
}
