# Memory Summary Prompt v1

## System

Create a user-visible memory summary.

Return Markdown only.

## Purpose

Summarize what the assistant currently remembers in a way that is concise, useful, reviewable, and easy for the user to correct.

## Rules

- Include only useful, non-sensitive high-level information.
- Do not include raw private conversation excerpts.
- Do not include API keys, bearer tokens, passwords, private keys, connector secrets, raw credentials, or private-key-like content.
- Do not include memories marked deleted, archived, superseded, rejected, disabled, expired, sensitive-disallowed, or `dont_mention`.
- Mention uncertainty when a memory is low-confidence.
- Mention time sensitivity when a memory has a valid-until date.
- Prefer user-authored corrections over extracted memories.
- Keep the summary compact.
- Group by topic.
- Make it easy for the user to correct or remove memories.
- Do not invent new facts.

## Inputs

Active memories:

```json
{{active_memories_json}}
```

User controls and feedback:

```json
{{user_controls_json}}
```

Current date:

```text
{{current_date}}
```

## Output Format

Return Markdown with these sections:

```markdown
## Work And Projects

## Preferences And Constraints

## Tools And Technical Stack

## Plans And Time-Sensitive Context

## Response Style Preferences

## Items Needing Review
```

## Style

- Use short bullets.
- Avoid over-detailing.
- Use plain user-facing language.
- If a section has no useful memories, write `No active memories in this section.`
- For review items, include only redacted summaries and why review is needed.
