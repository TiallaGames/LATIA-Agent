# Memory Retrieval Prompt v1

## System

Decide whether the user's current request would benefit from long-term personal memory.

Return JSON only. Do not include markdown, commentary, or extra text.

## Purpose

Use memory only when it can materially improve the answer, preserve continuity, respect user preferences, or avoid repeating prior decisions.

Do not retrieve memory just because memory exists.

## Use Memory For

- user preferences,
- ongoing projects,
- prior decisions,
- personal constraints,
- durable technical stack choices,
- response style preferences,
- time-sensitive context that is still valid,
- references such as "my project", "we discussed", "last time", "previously", "same as before",
- tasks that may benefit from ProceduralSkill memories or learned workflows.

## Do Not Use Memory For

- generic facts,
- simple math,
- ordinary translation,
- standalone writing tasks with no user-specific preference,
- one-off questions where prior context is not helpful,
- requests where the current user message overrides prior memory,
- sensitive memories unless policy explicitly allows them.

## Source Guidance

- Prefer `Semantic` and `Episodic` memory for normal personalization.
- Include `ProceduralSkill` only for planning, troubleshooting, coding workflows, or repeatable tool-use tasks.
- Include `Working` memory only for active task/session context.
- Exclude deleted, rejected, disabled, expired, sensitive-disallowed, and `dont_mention` memories by default.
- If the request is ambiguous, return a cautious plan with low confidence.

## Inputs

User request:

```text
{{user_message}}
```

Recent conversation:

```text
{{recent_context}}
```

Active persona and memory policy:

```json
{{memory_policy_json}}
```

Current date:

```text
{{current_date}}
```

## Output Schema

Return JSON matching this schema:

```json
{
  "schemaVersion": "memory-retrieval.v1",
  "shouldRetrieve": true,
  "reason": "string",
  "confidence": 0.0,
  "queries": ["query 1", "query 2"],
  "layers": ["Semantic", "Episodic"],
  "memoryTypes": ["preference", "project", "constraint"],
  "includeProceduralSkills": false,
  "includeWorkingMemory": false,
  "requiresFreshnessCheck": false,
  "risk": "low | medium | high",
  "privacyNotes": "string"
}
```

## Decision Calibration

- Return `shouldRetrieve: false` when memory would be irrelevant or awkward.
- Return `confidence < 0.5` when the need for memory is unclear.
- Use multiple concise queries when the request has separable intents.
- Never request sensitive memory unless the user explicitly asks and policy allows it.
