
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using LLATIA.Core.Ai;
using LLATIA.Core.Memory;

namespace LLATIA.Core.Agentic.Tools;

public sealed class RecallConversationTool : IAgenticTool
{
    private readonly MemoryStore _store;

    private const int ScanCap = 600;

    public RecallConversationTool(MemoryStore store) => _store = store ?? throw new ArgumentNullException(nameof(store));

    public string Name => "recall_conversation";

    public ToolDefinition Definition => new(
        Name,
        "Look up the verbatim conversation history (exact user/assistant messages). Provide a 'query' to "
        + "keyword-search past turns, or omit it to see the most recent turns. Use when you need exact "
        + "wording or recent context rather than a distilled fact.",
        new[]
        {
            new ToolParameter("query", "string", "Keywords to find in past messages. Omit to fetch the most recent turns."),
            new ToolParameter("conversation_id", "string", "Restrict to one conversation. Omit to search all."),
            new ToolParameter("limit", "integer", "Max turns to return (1-15). Default 8.")
        });

    public async Task<string> InvokeAsync(JsonElement args, CancellationToken ct = default)
    {
        var query = ToolArgs.GetString(args, "query").Trim();
        var convo = ToolArgs.GetString(args, "conversation_id").Trim();
        var limit = ToolArgs.GetIntClamped(args, "limit", 8, 1, 15);
        var terms = MemoryText.ExtractTerms(query);

        List<ChatLogEntry> rows;
        try
        {
            rows = await _store.ReadAsync(db =>
            {
                var col = db.GetCollection<ChatLogEntry>(MemoryStore.ChatCollection);
                var q = col.Query();
                if (convo.Length > 0) q = q.Where(x => x.ConversationId == convo);
                return q.OrderByDescending(x => x.TimestampUtc).Limit(ScanCap).ToList();
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"recall_conversation failed: {ex.Message}"; }

        if (rows.Count == 0) return "The conversation log is empty.";

        IEnumerable<ChatLogEntry> selected;
        if (terms.Count == 0)
        {
            selected = rows.Take(limit);
        }
        else
        {
            selected = rows
                .Select(r => (Row: r, Hits: CountTermHits(r.Content, terms)))
                .Where(t => t.Hits > 0)
                .OrderByDescending(t => t.Hits)
                .ThenByDescending(t => t.Row.TimestampUtc)
                .Take(limit)
                .Select(t => t.Row);
        }

        var ordered = selected.OrderBy(r => r.TimestampUtc).ToList();
        if (ordered.Count == 0) return $"No conversation turns matched \"{query}\".";

        var sb = new StringBuilder();
        foreach (var r in ordered)
        {
            var who = r.Role.ToWireRole();
            var text = r.Content.Trim();
            if (text.Length > 320) text = text[..320] + " …";
            sb.Append('[').Append(r.TimestampUtc.ToString("yyyy-MM-dd HH:mm")).Append("] ")
              .Append(who).Append(": ").Append(text).Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    private static int CountTermHits(string? content, IReadOnlyList<string> terms)
    {
        if (string.IsNullOrEmpty(content)) return 0;
        var hits = 0;
        foreach (var t in terms)
            if (content.Contains(t, StringComparison.OrdinalIgnoreCase)) hits++;
        return hits;
    }
}
