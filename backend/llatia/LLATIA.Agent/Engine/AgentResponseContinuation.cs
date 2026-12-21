using System.Text;
using LLATIA.Agent.Text;

namespace LLATIA.Agent.Engine;

internal static class AgentResponseContinuation
{
    public const int TailCharacters = 1_200;
    public const int MaximumOverlapCharacters = 240;

    public static string Build(string? answerSoFar, bool includeNoThinkDirective)
    {
        var tail = Tail(answerSoFar ?? string.Empty, TailCharacters);
        var builder = new StringBuilder(1_800);
        if (includeNoThinkDirective)
        {
            builder.AppendLine("/no_think");
        }

        builder.AppendLine("Continue the previous final answer from exactly where it stopped.")
            .AppendLine("Output only the visible answer. Do not emit <think>...</think>, hidden reasoning, restart, repeat, summarize, or mention limits.")
            .AppendLine("Preserve list numbering and Markdown/code-fence state.");
        if (tail.Length == 0)
        {
            builder.AppendLine("The preceding segment ended before a visible answer. Give the answer directly now.");
        }
        else
        {
            builder.AppendLine("The bounded answer tail is:")
                .AppendLine("<<<ANSWER_TAIL")
                .AppendLine(tail)
                .AppendLine("ANSWER_TAIL");
        }

        return builder
            .Append(includeNoThinkDirective ? "/no_think\nContinue now:" : "Continue now:")
            .ToString();
    }

    public static bool SupportsNoThinkDirective(string? modelId)
        => modelId?.Contains("qwen", StringComparison.OrdinalIgnoreCase) == true;

    public static string Merge(string? existing, string? next)
    {
        var left = existing ?? string.Empty;
        var right = next ?? string.Empty;
        if (right.Length == 0)
        {
            return left;
        }

        if (left.Length == 0)
        {
            return right;
        }

        var window = Math.Min(MaximumOverlapCharacters, Math.Min(left.Length, right.Length));
        for (var length = window; length > 0; length--)
        {
            if (left.AsSpan(left.Length - length, length).SequenceEqual(right.AsSpan(0, length)))
            {
                return left + right[length..];
            }
        }

        var separator = !char.IsWhiteSpace(left[^1]) && !char.IsWhiteSpace(right[0]) ? " " : string.Empty;
        return left + separator + right;
    }

    public static string VisibleText(string? generated)
        => ThinkMarkupParser.Parse(generated).VisibleText.Trim();

    private static string Tail(string text, int characters)
    {
        if (text.Length <= characters)
        {
            return text;
        }

        var cut = text.Length - characters;
        var newline = text.IndexOf('\n', cut);
        return "…" + (newline > 0 && newline < text.Length - 1
            ? text[(newline + 1)..]
            : text[cut..]);
    }
}
