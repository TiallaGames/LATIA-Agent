
namespace LLATIA.Agent.Skills;

public static class LearnPromptBuilder
{
    private const string AuthoringStandards = """
Create a reusable LLATIA skill that a future Agent can use to perform the requested workflow.

The SKILL.md frontmatter must contain a lowercase hyphenated name of at most 64 characters,
a single capability-focused description of at most 60 characters, version 0.1.0, and author: LLATIA.
Never infer an author from the operating system, account, Git configuration, or remembered personal data.
Add platform constraints when commands depend on a particular operating system. For routing metadata,
use metadata.llatia.tags and select a small set of relevant tags.

Write the body around the actual task. Explain when the skill applies, required tools and credentials,
the reproducible procedure with precise arguments, common failure conditions, and a verification step.
Keep the skill self-contained. Store reusable scripts in scripts/, supporting material in references/,
and templates in templates/. Link to those files by relative path. Keep secrets in environment variables.

Use LLATIA's available tool names, such as `terminal`, `read_file`, `write_file`, `search_files`, `patch`,
`web_extract`, `web_search`, `vision_analyze`, `browser_navigate`, `delegate_task`, `image_generate`,
`text_to_speech`, `cronjob`, `memory`, `skill_view`, and `execute_code`. Prefer the relevant tool over
reimplementing it with shell commands. Specify external CLI and MCP requirements only when needed.

Validate command flags, paths and API details against the source material. Preserve the user's workflow,
remove account-specific values, and make each step actionable. Save the skill only after reviewing its
frontmatter and verifying that the instructions address the user's request.
""";

    private static readonly string NormalizedAuthoringStandards = AuthoringStandards
        .Replace("\r\n", "\n", StringComparison.Ordinal)
        .Replace('\r', '\n');

    public static string Build(string? userRequest)
    {
        var request = (userRequest ?? string.Empty).Trim();
        if (request.Length == 0)
        {
            request =
                "the workflow we just went through in this conversation — review "
                + "the steps taken and distill them into a reusable skill";
        }

        return
            "[/learn] The user wants you to learn a reusable skill from the "
            + "request below, and save it.\n\n"
            + $"THE REQUEST:\n{request}\n\n"
            + "The request is open-ended and may mix two kinds of content, in any "
            + "order: SOURCES to gather (directories, file paths, URLs, \"what we "
            + "just did\", pasted notes) AND REQUIREMENTS that shape the skill "
            + "(what to focus on, what to leave out, scope, naming, the angle to "
            + "take). Treat EVERY part of the request as load-bearing. In "
            + "particular, prose that comes after a path or link is NOT incidental "
            + "— it is the user telling you what they want from that source. A "
            + "request like `<url> focus on the auth flow, skip the deprecated "
            + "endpoints` means: gather the URL AND honor \"focus on auth, skip "
            + "deprecated\" as authoring requirements. Never fetch the first source "
            + "and ignore the rest.\n\n"
            + "Do this:\n"
            + "1. Gather every source the user named, using the tools you already "
            + "have — `read_file`/`search_files` for local files or directories, "
            + "`web_extract` for URLs, the current conversation history if they "
            + "referred to something you just did, and the text they pasted as-is. "
            + "If the request is ambiguous about scope, make a reasonable choice "
            + "and note it; do not stall.\n"
            + "1b. Apply every requirement, focus, and constraint in the request to "
            + "the skill you author — these govern what the SKILL.md covers and "
            + "emphasizes, not just which sources you read.\n"
            + "2. Author ONE SKILL.md and save it with the `skill_manage` tool "
            + "(action=\"create\"). Pick a sensible category. If the procedure needs "
            + "a non-trivial script, add it under the skill's `scripts/` with "
            + "`skill_manage` write_file and reference it by relative path.\n\n"
            + NormalizedAuthoringStandards
            + "\n\nWhen done, tell the user the skill name, its category, and a "
            + "one-line summary of what it captured.";
    }
}
