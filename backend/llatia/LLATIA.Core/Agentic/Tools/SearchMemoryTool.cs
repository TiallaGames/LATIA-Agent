
using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Memory;

namespace LLATIA.Core.Agentic.Tools;

public sealed class SearchMemoryTool : IAgenticTool
{
    private readonly IRagService _rag;

    public SearchMemoryTool(IRagService rag) => _rag = rag ?? throw new ArgumentNullException(nameof(rag));

    public string Name => "search_memory";

    public ToolDefinition Definition => new(
        Name,
        "Search the assistant's long-term memory (distilled facts, entities, preferences, and archived "
        + "conversation summaries) using hybrid keyword+semantic retrieval. Use this FIRST for anything the "
        + "user has told us before.",
        new[]
        {
            new ToolParameter("query", "string", "Natural-language search query describing what to recall.", Required: true),
            new ToolParameter("max_results", "integer", "How many memories to return (1-12). Default 6."),
            new ToolParameter("kind", "string", "Optional filter by memory type.",
                Enum: new[] { "entity", "fact", "summary", "preference" })
        });

    public async Task<string> InvokeAsync(JsonElement args, CancellationToken ct = default)
    {
        var query = ToolArgs.GetString(args, "query").Trim();
        if (query.Length == 0) return "search_memory: 'query' is required.";

        var max = ToolArgs.GetIntClamped(args, "max_results", 6, 1, 12);
        var kindFilter = ParseKind(ToolArgs.GetString(args, "kind"));

        var fetch = kindFilter is null ? max : Math.Min(24, max * 3);

        IReadOnlyList<MemoryHit> hits;
        try
        {
            hits = await _rag.RetrieveAsync(new RagQuery { Prompt = query, MaxResults = fetch }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"search_memory failed: {ex.Message}"; }

        var sb = new StringBuilder();
        var shown = 0;
        foreach (var h in hits)
        {
            if (kindFilter is { } k && h.Kind != k) continue;
            var label = string.IsNullOrEmpty(h.Key) ? h.Kind.ToString() : $"{h.Kind}:{h.Key}";
            var content = h.Content.Trim();
            if (content.Length > 220) content = content[..220] + " …";
            sb.Append("- [").Append(label).Append("] ").Append(content)
              .Append("  (score ").Append(h.Score.ToString("0.000")).Append(")\n");
            if (++shown >= max) break;
        }

        return shown == 0
            ? $"No memories matched \"{query}\"" + (kindFilter is null ? "." : $" (kind={kindFilter}).")
            : sb.ToString().TrimEnd();
    }

    private static SemanticMemoryKind? ParseKind(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        "entity" => SemanticMemoryKind.Entity,
        "fact" => SemanticMemoryKind.Fact,
        "summary" => SemanticMemoryKind.Summary,
        "preference" => SemanticMemoryKind.Preference,
        _ => null
    };
}
