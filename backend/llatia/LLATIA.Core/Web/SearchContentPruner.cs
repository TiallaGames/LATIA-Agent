
using System;
using System.Collections.Generic;
using System.Text;
using LLATIA.Core.Memory;

namespace LLATIA.Core.Web;

public sealed record PrunedChunk(string Text, string SourceUrl, string SourceTitle, double Score);

public sealed record SearchContentPrunerOptions
{
    public int MaxChunkChars { get; init; } = 700;

    public int MinChunkChars { get; init; } = 80;

    public int MaxChunks { get; init; } = 8;

    public int MaxTotalChars { get; init; } = 4000;
}

public sealed class SearchContentPruner
{
    private readonly SearchContentPrunerOptions _options;

    public SearchContentPruner(SearchContentPrunerOptions? options = null)
        => _options = options ?? new SearchContentPrunerOptions();

    public IReadOnlyList<PrunedChunk> Prune(string query, IReadOnlyList<ScrapedPage> pages)
    {
        ArgumentNullException.ThrowIfNull(pages);

        var queryTerms = MemoryText.ExtractTerms(query);
        if (queryTerms.Count == 0 || pages.Count == 0) return Array.Empty<PrunedChunk>();
        var querySet = new HashSet<string>(queryTerms, StringComparer.Ordinal);

        var chunks = new List<ChunkInfo>();
        foreach (var page in pages)
        {
            if (page is null || string.IsNullOrWhiteSpace(page.Text)) continue;
            foreach (var text in ChunkText(page.Text))
            {
                if (text.Length < _options.MinChunkChars) continue;
                chunks.Add(new ChunkInfo(text, page.Url, page.Title, MemoryText.ExtractTerms(text)));
            }
        }
        if (chunks.Count == 0) return Array.Empty<PrunedChunk>();

        var df = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var ch in chunks)
        {
            var distinct = new HashSet<string>(ch.Terms, StringComparer.Ordinal);
            foreach (var t in distinct)
                if (querySet.Contains(t))
                    df[t] = df.TryGetValue(t, out var v) ? v + 1 : 1;
        }
        double n = chunks.Count;

        var scored = new List<PrunedChunk>(chunks.Count);
        foreach (var ch in chunks)
        {
            if (ch.Terms.Count == 0) continue;

            var tf = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var t in ch.Terms)
                if (querySet.Contains(t))
                    tf[t] = tf.TryGetValue(t, out var v) ? v + 1 : 1;
            if (tf.Count == 0) continue;

            double score = 0d;
            foreach (var (term, freq) in tf)
            {
                var docFreq = df.TryGetValue(term, out var d) ? d : 1;
                var idf = Math.Log((1.0 + n) / (1.0 + docFreq)) + 1.0;
                var tfn = (double)freq / ch.Terms.Count;
                score += tfn * idf;
            }
            score *= 1.0 + 0.15 * (tf.Count - 1);

            if (score > 0d) scored.Add(new PrunedChunk(ch.Text, ch.Url, ch.Title, score));
        }
        if (scored.Count == 0) return Array.Empty<PrunedChunk>();

        scored.Sort(static (a, b) => b.Score.CompareTo(a.Score));

        var result = new List<PrunedChunk>(Math.Min(_options.MaxChunks, scored.Count));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var used = 0;
        foreach (var c in scored)
        {
            if (result.Count >= _options.MaxChunks) break;

            var fingerprint = c.Text.Length > 64 ? c.Text.Substring(0, 64) : c.Text;
            if (!seen.Add(fingerprint)) continue;
            if (used + c.Text.Length > _options.MaxTotalChars && result.Count > 0) break;

            result.Add(c);
            used += c.Text.Length;
        }
        return result;
    }

    private IEnumerable<string> ChunkText(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var sb = new StringBuilder();

        foreach (var line in lines)
        {
            if (line.Length >= _options.MaxChunkChars)
            {
                if (sb.Length > 0) { yield return sb.ToString(); sb.Clear(); }
                for (var i = 0; i < line.Length; i += _options.MaxChunkChars)
                    yield return line.Substring(i, Math.Min(_options.MaxChunkChars, line.Length - i));
                continue;
            }

            if (sb.Length + line.Length + 1 > _options.MaxChunkChars && sb.Length > 0)
            {
                yield return sb.ToString();
                sb.Clear();
            }
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(line);
        }
        if (sb.Length > 0) yield return sb.ToString();
    }

    private readonly record struct ChunkInfo(string Text, string Url, string Title, List<string> Terms);
}
