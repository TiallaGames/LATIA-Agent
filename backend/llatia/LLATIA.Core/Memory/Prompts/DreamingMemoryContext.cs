
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using LLATIA.Core.Memory.Feedback;

namespace LLATIA.Core.Memory.Prompts;

public sealed record DreamingContextOptions
{
    public int MaxMemories { get; init; } = 6;

    public int MaxMemoryChars { get; init; } = 400;
}

public static class DreamingMemoryContext
{
    private static readonly string[] ExcludedTags =
        { "sensitive", "dont_mention", "dont-mention", "do_not_mention", "pii-review", "rejected", "disabled", "deleted",
          "quarantined", "needs-review", "needs-verification", "hidden-by-scan" };


    public static string BuildSelectedMemoriesBlock(IReadOnlyList<MemoryHit> hits, DreamingContextOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(hits);
        var opts = options ?? new DreamingContextOptions();

        var sb = new StringBuilder();
        var n = 0;
        foreach (var h in hits)
        {
            if (n >= opts.MaxMemories) break;
            if (IsExcludedHit(h)) continue;

            var content = (h.Content ?? string.Empty).Trim();
            if (content.Length == 0) continue;
            if (content.Length > opts.MaxMemoryChars) content = content[..opts.MaxMemoryChars];

            var label = string.IsNullOrEmpty(h.Key) ? h.Kind.ToString() : h.Key!;
            sb.Append("- ");
            if (h.Citation is { } citation)
                sb.Append('[').Append(citation.RenderForPrompt()).Append("] ");
            sb.Append(label).Append(": ").Append(content).Append('\n');
            n++;
        }
        return sb.ToString().TrimEnd('\n');
    }

    public static IReadOnlyDictionary<string, string>? BuildContextValues(
        IReadOnlyList<MemoryHit> hits, string userMessage, DreamingContextOptions? options = null)
    {
        var block = BuildSelectedMemoriesBlock(hits, options);
        if (string.IsNullOrWhiteSpace(block)) return null;
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["selected_memories"] = block,
            ["user_message"] = userMessage ?? string.Empty,
        };
    }


    public static IReadOnlyDictionary<string, string> BuildSummaryValues(
        IReadOnlyList<SemanticMemoryRecord> records,
        Func<SemanticMemoryRecord, FeedbackSummary?>? feedbackFor = null,
        DateTime? nowUtc = null,
        int maxItems = 200)
    {
        ArgumentNullException.ThrowIfNull(records);
        var now = nowUtc ?? DateTime.UtcNow;

        var active = new List<SummaryItem>();
        int excludedSensitive = 0, excludedExpired = 0, excludedHidden = 0, corrected = 0;

        foreach (var r in records)
        {
            var fb = feedbackFor?.Invoke(r);
            if (fb is { Corrected: true }) corrected++;

            if (r.IsExpired) { excludedExpired++; continue; }
            if (HasExcludedTag(r) || r.Visibility == MemoryVisibility.Internal) { excludedSensitive++; continue; }
            if (fb is { } f && (f.HiddenByDefault || f.Rejected || f.Wrong || f.Sensitive)) { excludedHidden++; continue; }

            if (active.Count >= maxItems) continue;
            active.Add(new SummaryItem
            {
                Key = string.IsNullOrEmpty(r.Key) ? null : r.Key,
                Content = (r.Content ?? string.Empty).Trim(),
                Layer = r.Layer.ToString(),
                Kind = r.Kind.ToString(),
                Confidence = Math.Round(r.Confidence, 3),
                Importance = Math.Round(r.Importance, 3),
                Trust = r.Trust.ToString(),
                ValidUntil = r.ExpiresUtc?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Tags = r.Tags is { Count: > 0 } ? r.Tags : null,
            });
        }

        var controls = new
        {
            excludedSensitiveOrDontMention = excludedSensitive,
            excludedExpired,
            excludedHiddenByFeedback = excludedHidden,
            correctedByUser = corrected,
            policy = new
            {
                excludeDeleted = true,
                excludeRejected = true,
                excludeDisabled = true,
                excludeExpired = true,
                excludeSensitive = true,
                excludeDontMention = true,
            },
        };

        var opts = new JsonSerializerOptions
        {
            WriteIndented = false,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        };
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["active_memories_json"] = JsonSerializer.Serialize(active, opts),
            ["user_controls_json"] = JsonSerializer.Serialize(controls, opts),
            ["current_date"] = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        };
    }

    private sealed record SummaryItem
    {
        public string? Key { get; init; }
        public string Content { get; init; } = "";
        public string Layer { get; init; } = "";
        public string Kind { get; init; } = "";
        public double Confidence { get; init; }
        public double Importance { get; init; }
        public string Trust { get; init; } = "";
        public string? ValidUntil { get; init; }
        public IReadOnlyList<string>? Tags { get; init; }
    }


    public static bool IsExcludedHit(MemoryHit hit)
    {
        ArgumentNullException.ThrowIfNull(hit);
        return hit.Feedback is { } f && (f.HiddenByDefault || f.Rejected || f.Wrong || f.Sensitive);
    }

    public static bool IsExcludedRecord(SemanticMemoryRecord record, FeedbackSummary? feedback = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Visibility == MemoryVisibility.Internal || record.IsExpired) return true;
        if (HasExcludedTag(record)) return true;
        return feedback is { } f && (f.HiddenByDefault || f.Rejected || f.Wrong || f.Sensitive);
    }

    private static bool HasExcludedTag(SemanticMemoryRecord r)
    {
        if (r.Tags is not { Count: > 0 }) return false;
        foreach (var t in r.Tags)
        {
            var s = t?.Trim().ToLowerInvariant();
            if (s is not null && Array.IndexOf(ExcludedTags, s) >= 0) return true;
        }
        return false;
    }
}
