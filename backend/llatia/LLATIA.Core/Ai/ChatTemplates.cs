
using System.Collections.Generic;
using System.Text;

namespace LLATIA.Core.Ai;

public enum ChatTemplateKind
{
    Auto = 0,
    ChatML = 1,
    Llama3 = 2,
    Gemma  = 3
}

public static class ChatTemplates
{
    public static string ChatML(IEnumerable<ChatMessage> messages)
    {
        var sb = new StringBuilder();
        foreach (var m in messages)
            sb.Append("<|im_start|>").Append(m.Role.ToWireRole()).Append('\n')
              .Append(m.Content).Append("<|im_end|>\n");
        sb.Append("<|im_start|>assistant\n");
        return sb.ToString();
    }

    public static string Llama3(IEnumerable<ChatMessage> messages)
    {
        var sb = new StringBuilder("<|begin_of_text|>");
        foreach (var m in messages)
            sb.Append("<|start_header_id|>").Append(m.Role.ToWireRole()).Append("<|end_header_id|>\n\n")
              .Append(m.Content).Append("<|eot_id|>");
        sb.Append("<|start_header_id|>assistant<|end_header_id|>\n\n");
        return sb.ToString();
    }

    public static string Gemma(IEnumerable<ChatMessage> messages)
    {
        var sb = new StringBuilder("<bos>");
        foreach (var m in messages)
        {
            var role = m.Role == ChatRole.Assistant ? "model" : "user";
            sb.Append("<start_of_turn>").Append(role).Append('\n')
              .Append(m.Content).Append("<end_of_turn>\n");
        }
        sb.Append("<start_of_turn>model\n");
        return sb.ToString();
    }

    public static System.Func<IEnumerable<ChatMessage>, string>? FormatterFor(ChatTemplateKind kind) => kind switch
    {
        ChatTemplateKind.ChatML => ChatML,
        ChatTemplateKind.Llama3 => Llama3,
        ChatTemplateKind.Gemma  => Gemma,
        _ => null
    };

    public static IReadOnlyList<string> StopTokensFor(ChatTemplateKind kind) => kind switch
    {
        ChatTemplateKind.ChatML => new[] { "<|im_end|>", "<|im_start|>" },
        ChatTemplateKind.Llama3 => new[] { "<|eot_id|>", "<|end_of_text|>" },
        ChatTemplateKind.Gemma  => new[] { "<end_of_turn>" },
        _ => new[] { "User:", "\nUser:" }
    };
}
