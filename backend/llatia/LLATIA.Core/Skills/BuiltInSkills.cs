
using System.Collections.Generic;

namespace LLATIA.Core.Skills;

public sealed record BuiltInSkill(string Folder, string SkillMarkdown);

public static class BuiltInSkills
{
    public static IReadOnlyList<BuiltInSkill> All { get; } = new[]
    {
        new BuiltInSkill("memory-curator",
@"---
name: memory-curator
displayName: Memory Curator
description: Review and consolidate long-term memories — find duplicates, stale facts, and gaps.
version: 0.1.0
author: LLATIA
tags: [memory, rag, maintenance]
allowImplicitInvocation: true
appliesTo: [Memory, AgenticSearch]
requiredTools: [search_memory, recall_conversation]
requiredPermissions: [Memory]
---
# Memory Curator

A workflow for keeping long-term memory healthy.

1. Use `search_memory` to sample memories around the topic the user named (or recent topics).
2. Identify duplicates, contradictions, and stale facts (superseded by newer information).
3. Use `recall_conversation` to confirm context before proposing any change.
4. Summarize what you found as: keep / merge / update / drop — with a one-line reason each.
5. Do NOT delete anything automatically; present the plan and let the user confirm.
"),

        new BuiltInSkill("rag-diagnostics",
@"---
name: rag-diagnostics
displayName: RAG Diagnostics
description: Diagnose why retrieval is returning poor or empty results.
version: 0.1.0
author: LLATIA
tags: [rag, diagnostics, retrieval]
allowImplicitInvocation: false
appliesTo: [Memory, Diagnostics]
requiredTools: [search_memory]
requiredPermissions: [Memory]
---
# RAG Diagnostics

Use when retrieval feels wrong (empty, irrelevant, or stale results).

1. Restate the query the user actually asked.
2. Run `search_memory` with the literal query, then with 2–3 reworded variants.
3. Compare hit counts and relevance. Note whether the store seems empty vs. mis-ranked.
4. Check for obvious causes: no memories ingested yet, embedding model mismatch, over-narrow query.
5. Recommend a concrete next step (ingest more, re-embed, broaden the query) — do not change settings yourself.
"),

        new BuiltInSkill("web-research",
@"---
name: web-research
displayName: Web Research
description: Structured, multi-step web research with source tracking.
version: 0.1.0
author: LLATIA
tags: [web, research]
allowImplicitInvocation: true
appliesTo: [Web, AgenticSearch]
requiredTools: [web_search]
requiredPermissions: [Network]
---
# Web Research

A disciplined research loop for current, real-world questions.

1. Break the question into 2–4 concrete sub-questions.
2. For each, run a narrow `web_search`; prefer primary/official sources.
3. Capture Title + URL for every claim you intend to use.
4. Cross-check anything surprising against a second source.
5. Answer with a short synthesis, then list the sources you relied on.
6. If the network is unavailable, say so and fall back to local knowledge.
"),

        new BuiltInSkill("companion-agent-diagnostics",
@"---
name: companion-agent-diagnostics
displayName: Companion Agent Diagnostics
description: Diagnose the local paired Agent API used by TiaraMascot.
version: 1.0.0
author: LLATIA
tags: [agent, local-api, diagnostics]
allowImplicitInvocation: false
appliesTo: [Diagnostics]
requiredTools: []
requiredPermissions: []
---
# Companion Agent Diagnostics

1. Check Settings > Connectivity > TiaraMascot Agent for listener status and pairing scope.
2. Confirm the client has a valid locally stored pairing key; avoid copying credentials into chat.
3. Verify the local model is loaded, or the pairing permits its configured Workspace task model.
4. For a task failure, use its run status and approved project path to identify the blocked tool or action.
5. Restart the AI backend only when required; TiaraMascot owns its own desktop process.
"),

        new BuiltInSkill("model-load-troubleshooting",
@"---
name: model-load-troubleshooting
displayName: Model Load Troubleshooting
description: Diagnose GGUF model load failures, VRAM limits, and slow first tokens.
version: 0.1.0
author: LLATIA
tags: [model, gguf, vram, diagnostics]
allowImplicitInvocation: false
appliesTo: [Diagnostics, Code]
requiredTools: []
requiredPermissions: []
---
# Model Load Troubleshooting

Use when a model fails to load or generation is unexpectedly slow.

1. Confirm a GGUF is selected and the file exists in the model repository.
2. Check the VRAM safety shield: does the model fit the detected/overridden budget?
3. If it fails near load, suspect GPU layer count / context size too high for VRAM.
4. If the first token is very slow, suspect a cold load or mmap/mlock settings.
5. Suggest a smaller quant, fewer GPU layers, or a smaller context — explain the trade-off; don't change settings yourself.
"),
    };
}
