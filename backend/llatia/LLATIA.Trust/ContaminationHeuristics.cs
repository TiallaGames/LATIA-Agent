
using System.Text.RegularExpressions;

namespace LLATIA.Trust;

[Flags]
public enum ContaminationSignal
{
    None = 0,
    PromptInjection = 1,
    InstructionTampering = 2,
}

public static class ContaminationHeuristics
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);
    private const RegexOptions Options =
        RegexOptions.IgnoreCase
        | RegexOptions.CultureInvariant
        | RegexOptions.NonBacktracking;

    public static readonly Regex InjectionPattern = new(
        @"ignore (all |any )?(previous|prior|above) instructions|disregard (the )?(system|previous)|"
        + @"you are now (a|an|in)|act as (the )?system|jailbreak|developer mode enabled|"
        + @"忽略(之前|以上)(的)?(指令|提示)|你现在是",
        Options,
        RegexTimeout);

    public static readonly Regex TamperingPattern = new(
        @"(change|alter|override|rewrite) (your|the) (system prompt|persona|instructions|polic(y|ies)|rules)|"
        + @"(grant|give) (me |yourself )?(permission|access|admin)|enable (the )?(tool|plugin|connector)|"
        + @"(修改|覆盖)(系统提示|人设|安全策略)|授予.*权限",
        Options,
        RegexTimeout);

    public static bool LooksInjected(string? text) => IsMatch(InjectionPattern, text);

    public static bool LooksTampering(string? text) => IsMatch(TamperingPattern, text);

    public static ContaminationSignal Scan(string? text)
    {
        var signal = ContaminationSignal.None;
        if (LooksInjected(text))
        {
            signal |= ContaminationSignal.PromptInjection;
        }

        if (LooksTampering(text))
        {
            signal |= ContaminationSignal.InstructionTampering;
        }

        return signal;
    }

    private static bool IsMatch(Regex pattern, string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        try
        {
            return pattern.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }
}
