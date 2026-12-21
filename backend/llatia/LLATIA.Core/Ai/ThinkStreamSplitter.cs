using System;
using System.Text;

namespace LLATIA.Core.Ai;

public sealed class ThinkStreamSplitter
{
    private const string ThinkName = "think";

    private readonly StringBuilder _raw = new();
    private string _answer = "";
    private string _reasoning = "";

    public string Answer => _answer;

    public string Reasoning => _reasoning;

    public bool Append(string token)
    {
        if (string.IsNullOrEmpty(token)) return false;
        _raw.Append(token);
        var prevAnswer = _answer;
        var prevReasoning = _reasoning;
        Reparse();
        return !string.Equals(_answer, prevAnswer, StringComparison.Ordinal)
            || !string.Equals(_reasoning, prevReasoning, StringComparison.Ordinal);
    }

    private void Reparse()
    {
        var raw = _raw.ToString();
        var answer = new StringBuilder(raw.Length);
        var reasoningSegments = new List<string>();
        StringBuilder? reasoning = null;
        var depth = 0;
        var cursor = 0;
        var sawThinkTag = false;
        while (cursor < raw.Length)
        {
            if (raw[cursor] == '<' && !IsEscaped(raw, cursor))
            {
                var status = TryReadThinkTag(raw, cursor, out var tag);
                if (status == TagReadStatus.Pending)
                {
                    break;
                }

                if (status == TagReadStatus.Complete)
                {
                    cursor = tag.End;
                    var isFirstMarker = !sawThinkTag;
                    sawThinkTag = true;
                    if (tag.IsSelfClosing)
                    {
                        continue;
                    }

                    if (!tag.IsClosing)
                    {
                        if (depth == 0)
                        {
                            reasoning = new StringBuilder();
                        }

                        depth++;
                        continue;
                    }

                    if (depth == 0)
                    {
                        if (isFirstMarker)
                        {
                            var prefix = answer.ToString();
                            if (!string.IsNullOrWhiteSpace(prefix))
                            {
                                reasoningSegments.Add(prefix);
                            }

                            answer.Clear();
                            continue;
                        }

                        answer.Append(raw, tag.Start, tag.End - tag.Start);
                        continue;
                    }

                    depth--;
                    if (depth == 0 && reasoning is not null)
                    {
                        reasoningSegments.Add(reasoning.ToString());
                        reasoning = null;
                    }

                    continue;
                }
            }

            if (depth > 0)
            {
                reasoning?.Append(raw[cursor]);
            }
            else
            {
                answer.Append(raw[cursor]);
            }

            cursor++;
        }

        if (depth > 0 && reasoning is not null)
        {
            reasoningSegments.Add(reasoning.ToString());
        }

        _answer = answer.ToString();
        _reasoning = string.Join(
            "\n\n",
            reasoningSegments.Where(segment => !string.IsNullOrWhiteSpace(segment)));
    }

    private static TagReadStatus TryReadThinkTag(string raw, int start, out ThinkTag tag)
    {
        tag = default;
        var cursor = start + 1;
        var closing = false;
        if (cursor < raw.Length && raw[cursor] == '/')
        {
            closing = true;
            cursor++;
        }

        for (var index = 0; index < ThinkName.Length; index++)
        {
            if (cursor >= raw.Length)
            {
                var candidate = raw[start..];
                return "<think".StartsWith(candidate, StringComparison.OrdinalIgnoreCase)
                       || "</think".StartsWith(candidate, StringComparison.OrdinalIgnoreCase)
                    ? TagReadStatus.Pending
                    : TagReadStatus.None;
            }

            if (char.ToLowerInvariant(raw[cursor]) != ThinkName[index])
            {
                return TagReadStatus.None;
            }

            cursor++;
        }

        if (cursor >= raw.Length)
        {
            return TagReadStatus.Pending;
        }

        if (raw[cursor] is not ('>' or '/' or ' ' or '\t' or '\r' or '\n'))
        {
            return TagReadStatus.None;
        }

        if (closing)
        {
            while (cursor < raw.Length && char.IsWhiteSpace(raw[cursor]))
            {
                cursor++;
            }

            if (cursor >= raw.Length)
            {
                return TagReadStatus.Pending;
            }

            if (raw[cursor] != '>')
            {
                return TagReadStatus.None;
            }

            tag = new ThinkTag(start, cursor + 1, IsClosing: true, IsSelfClosing: false);
            return TagReadStatus.Complete;
        }

        if (raw[cursor] == '/')
        {
            cursor++;
            while (cursor < raw.Length && char.IsWhiteSpace(raw[cursor]))
            {
                cursor++;
            }

            if (cursor >= raw.Length)
            {
                return TagReadStatus.Pending;
            }

            if (raw[cursor] != '>')
            {
                return TagReadStatus.None;
            }

            tag = new ThinkTag(start, cursor + 1, IsClosing: false, IsSelfClosing: true);
            return TagReadStatus.Complete;
        }

        var quote = '\0';
        for (; cursor < raw.Length; cursor++)
        {
            var character = raw[cursor];
            if (quote != '\0')
            {
                if (character == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (character is '\'' or '"')
            {
                quote = character;
                continue;
            }

            if (character != '>')
            {
                continue;
            }

            var beforeClose = cursor - 1;
            while (beforeClose >= start && char.IsWhiteSpace(raw[beforeClose]))
            {
                beforeClose--;
            }

            tag = new ThinkTag(
                start,
                cursor + 1,
                IsClosing: false,
                IsSelfClosing: beforeClose >= start && raw[beforeClose] == '/');
            return TagReadStatus.Complete;
        }

        return TagReadStatus.Pending;
    }

    private static bool IsEscaped(string raw, int cursor)
    {
        var backslashes = 0;
        for (var index = cursor - 1; index >= 0 && raw[index] == '\\'; index--)
        {
            backslashes++;
        }

        return backslashes % 2 == 1;
    }

    private enum TagReadStatus
    {
        None,
        Pending,
        Complete,
    }

    private readonly record struct ThinkTag(
        int Start,
        int End,
        bool IsClosing,
        bool IsSelfClosing);
}
