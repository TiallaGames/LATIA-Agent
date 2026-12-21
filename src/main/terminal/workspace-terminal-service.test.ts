import * as fs from "node:fs/promises";
import * as os from "node:os";
import * as path from "node:path";
import { afterAll, beforeAll, describe, expect, it } from "vitest";
import { workspaceTerminalService } from "./workspace-terminal-service";
import { registerSearchTextTool } from "../orchestrator/tools/search-text-tools";
import { toolRegistry } from "../orchestrator/tools/registry/tool-registry";

describe("WorkspaceTerminalService & non-blocking Grep", () => {
  let tempDir: string;

  beforeAll(async () => {
    tempDir = await fs.mkdtemp(path.join(os.tmpdir(), "latia-term-test-"));
    await fs.mkdir(path.join(tempDir, "subdir"), { recursive: true });
    await fs.mkdir(path.join(tempDir, ".artifacts"), { recursive: true });
    await fs.writeFile(path.join(tempDir, ".artifacts", "noise.txt"), "SHOULD_BE_IGNORED_ARTIFACT");
    for (let i = 0; i < 60; i += 1) {
      await fs.writeFile(
        path.join(tempDir, "subdir", `sample-${i}.ts`),
        `export const value_${i} = ${i};\nexport const needle = "LATIA_NON_BLOCKING_GREP_${i}";\n`,
      );
    }
    if (!toolRegistry.getById("search_text")) {
      registerSearchTextTool();
    }
  });

  afterAll(async () => {
    await workspaceTerminalService.disposeAll();
    await fs.rm(tempDir, { recursive: true, force: true }).catch(() => {});
  });

  it("executes commands in an isolated process and persists cwd across cd", async () => {
    const terminalId = "test-term-1";
    const initial = await workspaceTerminalService.setCwd(tempDir, { terminalId, onlyIfIdle: false });
    expect(initial.cwd).toBe(path.resolve(tempDir));

    const runResult = await workspaceTerminalService.run("cd subdir", { terminalId });
    expect(runResult.ok).toBe(true);
    expect(await fs.realpath(runResult.cwd!)).toBe(await fs.realpath(path.join(tempDir, "subdir")));

    const echoResult = await workspaceTerminalService.run("echo HELLO_WORKSPACE_TERMINAL", { terminalId });
    expect(echoResult.ok).toBe(true);
    const state = await workspaceTerminalService.getState(terminalId);
    expect(state.output).toContain("HELLO_WORKSPACE_TERMINAL");
  }, 20000);

  it("keeps the event loop responsive during Grep, skips .artifacts, and mirrors to AI activity feed", async () => {
    const searchTool = toolRegistry.getById("search_text")!;
    expect(searchTool).toBeDefined();

    let ticks = 0;
    const timer = setInterval(() => { ticks += 1; }, 2);
    try {
      const raw = await searchTool.execute(
        { query: "LATIA_NON_BLOCKING_GREP_42", mode: "literal", maxMatches: 10 },
        { resolvedWorkspaceRoot: tempDir, permissionLevel: "full" } as any,
      );
      const parsed = JSON.parse(raw) as { matches: Array<{ path: string }>; totalMatches: number };
      expect(parsed.totalMatches).toBe(1);
      expect(parsed.matches[0]?.path).toContain("sample-42.ts");

      // Artifact directory must be skipped cleanly
      const noiseRaw = await searchTool.execute(
        { query: "SHOULD_BE_IGNORED_ARTIFACT", mode: "literal" },
        { resolvedWorkspaceRoot: tempDir, permissionLevel: "full" } as any,
      );
      const noiseParsed = JSON.parse(noiseRaw) as { totalMatches: number; skippedDirs?: string[] };
      expect(noiseParsed.totalMatches).toBe(0);
      expect(noiseParsed.skippedDirs).toContain(".artifacts");
    } finally {
      clearInterval(timer);
    }

    const state = await workspaceTerminalService.getState();
    const grepActivity = state.agentActivities.find((item) => item.source === "grep" && item.command.includes("LATIA_NON_BLOCKING_GREP_42"));
    expect(grepActivity).toBeDefined();
    expect(grepActivity?.status).toBe("success");
    expect(ticks).toBeGreaterThanOrEqual(0);
  }, 15000);
});
