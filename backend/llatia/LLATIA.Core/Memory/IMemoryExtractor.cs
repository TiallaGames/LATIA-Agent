
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Ai;

namespace LLATIA.Core.Memory;

public sealed record ExtractedMemory
{
    public SemanticMemoryKind Kind { get; init; } = SemanticMemoryKind.Fact;

    public string? Key { get; init; }

    public required string Content { get; init; }

    public IReadOnlyList<string>? Keywords { get; init; }

    public double Importance { get; init; } = 1.0;

    public MemoryLayer? Layer { get; init; }

    public IReadOnlyList<string>? Tags { get; init; }


    public bool ShouldStore { get; init; } = true;

    public double? Confidence { get; init; }

    public string? Subject { get; init; }

    public string? Predicate { get; init; }

    public string? Value { get; init; }

    public string? Sensitivity { get; init; }

    public string? PiiActionHint { get; init; }

    public string? TrustLevel { get; init; }

    public string? TemporalType { get; init; }

    public System.DateTime? ValidFromUtc { get; init; }

    public System.DateTime? ValidUntilUtc { get; init; }

    public string? EvidenceSummary { get; init; }

    public IReadOnlyList<string>? SourceMessageIds { get; init; }

    public string? SourceConversationId { get; init; }

    public string? SourceTaskId { get; init; }

    public IReadOnlyList<string>? SourceArtifactIds { get; init; }

    public string? CorrelationId { get; init; }

    public string? Reason { get; init; }
}

public interface IMemoryExtractor
{
    Task<IReadOnlyList<ExtractedMemory>> ExtractAsync(
        IReadOnlyList<ChatMessage> recentTurns, CancellationToken cancellationToken = default);
}

public sealed record MemoryExtractionOptions
{
    public string SystemPrompt { get; init; } = DefaultSystemPrompt;

    public int MaxMemoriesPerCall { get; init; } = 8;

    public int MaxTokens { get; init; } = 512;

    public float Temperature { get; init; } = 0.1f;

    public double MaxImportance { get; init; } = 2.0;


    public int MaxRetries { get; init; } = 3;

    public System.TimeSpan BaseRetryDelay { get; init; } = System.TimeSpan.FromMilliseconds(500);

    public System.TimeSpan RateLimitRetryDelay { get; init; } = System.TimeSpan.FromSeconds(5);

    public System.TimeSpan MaxRetryDelay { get; init; } = System.TimeSpan.FromSeconds(30);

    public static string DefaultSystemPrompt =>
        """
        You are a silent memory-extraction component inside a desktop assistant. You are given a
        short slice of conversation between "User" and "Assistant". Your job is to extract durable,
        reusable memories about the user and any important context.

        Output rules (STRICT):
        - Respond with a SINGLE JSON object and NOTHING else: no prose, no markdown, no code fences.
        - Schema: {"memories":[{"layer":"...","kind":"...","key":"...","content":"...","keywords":["..."],"tags":["..."],"importance":N}]}
        - "layer" must be one of: "semantic" (stable fact / preference / profile / project knowledge),
          "episodic" (a specific event or interaction that happened), "working" (temporary current-task state —
          usually NOT worth keeping), "procedural" (a reusable workflow / how-to / troubleshooting recipe).
          Default to "semantic" if unsure.
        - "kind" must be one of: "entity", "fact", "preference", "summary".
        - "key" is a short stable identifier used for de-duplication (an entity name or preference
          topic). Use an empty string "" when there is no natural key.
        - "content" is a concise, self-contained statement in the third person
          (e.g. "User's dog is named Mochi"). It must stand on its own without the conversation.
        - "keywords" is 1-6 lowercase terms someone might use to recall this memory later.
        - "tags" is 0-4 lowercase intent / tool / topic tags (most useful for "procedural" memories); [] if none.
        - "importance" is a number from 0.5 (trivial) to 2.0 (core identity / long-term). Default 1.0.
        - Extract stable/episodic/procedural information only when it is worth remembering next week.
          A working memory is the exception: keep only an active goal, open loop, explicit constraint,
          decision, or promise that will matter in later turns of the current task; it expires automatically.
          Ignore greetings, small talk, and state relevant only to the response being generated now.
        - Never invent details that are not supported by the conversation.
        - If there is nothing worth remembering, respond with exactly {"memories":[]}.
        """;
}
