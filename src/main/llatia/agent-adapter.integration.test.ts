import fs from "node:fs/promises";
import path from "node:path";
import { createServer, type Server } from "node:http";
import { afterAll, beforeAll, describe, expect, it, vi } from "vitest";

const permission = vi.hoisted(() => ({ level: "full", requests: 0, approve: async () => true, cancel: vi.fn() }));
vi.mock("electron", () => ({ app: { getPath: () => process.env.LLATIA_TEST_DATA!, getAppPath: () => process.cwd(), isPackaged: false }, BrowserWindow: { getAllWindows: () => [] }, dialog: {} }));
vi.mock("../settings/model-settings", () => ({ loadModelSettings: () => ({}), saveModelProfile: vi.fn(), setDefaultModelProfile: vi.fn(), getPublicModelConfig: vi.fn() }));
vi.mock("../windows/window-state", () => ({ reactChatWindow: null }));
vi.mock("../permission", () => ({ getCurrentLevel: () => permission.level, requestApproval: () => { permission.requests++; return permission.approve(); }, cancelPendingApprovalsForRun: permission.cancel }));

import { getLlatiaBackend, initializeLlatia, onLlatiaEvent, stopLlatia } from "./runtime";
import { saveModelProfile } from "../settings/model-settings";
import { getLlatiaConversationSnapshot, runLlatiaAgent } from "./agent-adapter";
import type { LatiaRunOptions } from "../orchestrator/latia-agent";
import type { TranscriptSink } from "../orchestrator/transcript-sink";
import { assertValidTranscriptDraft } from "../orchestrator/conversation-transcript-types";

describe.skipIf(!process.env.LLATIA_TEST_BACKEND)("native Latia → real C# Agent", () => {
  let root: string;
  let workspace: string;
  let server: Server;
  let scenario = "files";
  let delayModel = false;
  let toolPlan: ((input: any, results: any[], userText: string) => any[]) | undefined;
  const requests: Record<string, any>[] = [];
  const backendEvents: unknown[] = [];
  let removeEventListener = () => {};
  const committed: Array<{ role: string; content?: unknown; toolCalls?: unknown; toolCallId?: string }> = [];
  const sink: TranscriptSink = {
    appendAssistant: async ({ message }) => { assertValidTranscriptDraft({ kind: "assistant", id: `entry-${committed.length}`, payload: message }); committed.push(message); return `entry-${committed.length}`; },
    appendToolResult: async ({ message, assistantEntryId, outcome }) => { assertValidTranscriptDraft({ kind: "tool_result", id: `tool-${committed.length}`, payload: { message, assistantEntryId, toolCallId: message.toolCallId!, outcome } }); committed.push(message); }, closeInterruption: async () => {},
  };
  const options = (turnId: string, text: string, conversationId = "native-files"): LatiaRunOptions => ({
    settings: { provider: "OpenAI", baseUrl: "http://127.0.0.1:1234/llatia/v1", model: "llatia", apiKey: "fixture", contextWindowTokens: 32768 },
    messages: [{ role: "user", content: text }], conversationId, runId: `run-${turnId}-${Date.now()}`, originalQuery: text,
    assistantTurnId: `assistant-${turnId}`, conversationMode: "code", executionMode: "work", timeoutMs: 60000,
    toolSystemContent: "", soulSystemBaseContent: "", resolvedWorkspaceRoot: workspace, transcriptSink: sink, llatia: { turnId },
  });

  beforeAll(async () => {
    await fs.mkdir(path.resolve(".artifacts"), { recursive: true });
    root = await fs.mkdtemp(path.resolve(".artifacts/native-agent-"));
    workspace = path.join(root, "workspace");
    await fs.mkdir(workspace);
    process.env.LLATIA_TEST_DATA = root;
    process.env.LLATIA_AGENT_HOME = path.join(root, "agent");
    process.env.LLATIA_DATA_ROOT = path.join(root, "storage");
    process.env.LLATIA_BACKEND_EXECUTABLE = process.env.LLATIA_TEST_BACKEND;
    removeEventListener = onLlatiaEvent(event => backendEvents.push(event));
    server = createServer(async (request, response) => {
      let raw = ""; for await (const chunk of request) raw += chunk;
      if (request.url?.endsWith("/models")) { response.setHeader("Content-Type", "application/json"); response.end(JSON.stringify({ data: [{ id: "native-fixture" }] })); return; }
      const input = JSON.parse(raw); requests.push(input);
      if (delayModel) { await new Promise(resolve => setTimeout(resolve, 2500)); if (response.destroyed) return; }
      const write = input.tools?.find((tool: any) => tool.function?.name === "write_file");
      const lastUser = input.messages?.map((message: any) => message.role).lastIndexOf("user") ?? -1;
      const hasResult = input.messages?.slice(lastUser + 1).some((message: any) => message.role === "tool");
      const userText = input.messages?.[lastUser]?.content ?? "";
      const results = input.messages?.slice(lastUser + 1).filter((message: any) => message.role === "tool") ?? [];
      const calls = toolPlan ? toolPlan(input, results, userText) : scenario === "files" && write && !hasResult ? [{ id: `write-${requests.length}`, type: "function", function: { name: "write_file", arguments: JSON.stringify({ path: "native-result.txt", content: "C# executed from native Latia" }) } }] : [];
      const message = calls.length ? { role: "assistant", content: null, tool_calls: calls } : { role: "assistant", content: "Native Agent completed." };
      if (input.stream) {
        response.setHeader("Content-Type", "text/event-stream");
        response.write(`data: ${JSON.stringify({ id: `fixture-${requests.length}`, object: "chat.completion.chunk", model: "native-fixture", choices: [{ index: 0, delta: calls.length ? { role: "assistant", tool_calls: calls.map((call, index) => ({ ...call, index })) } : message, finish_reason: null }] })}\n\n`);
        response.write(`data: ${JSON.stringify({ id: `fixture-${requests.length}`, object: "chat.completion.chunk", model: "native-fixture", choices: [{ index: 0, delta: {}, finish_reason: calls.length ? "tool_calls" : "stop" }], usage: { prompt_tokens: 50, completion_tokens: 10, total_tokens: 60 } })}\n\n`);
        response.end("data: [DONE]\n\n");
      } else {
        response.setHeader("Content-Type", "application/json");
        response.end(JSON.stringify({ id: `fixture-${requests.length}`, object: "chat.completion", model: "native-fixture", choices: [{ index: 0, message, finish_reason: calls.length ? "tool_calls" : "stop" }], usage: { prompt_tokens: 50, completion_tokens: 10, total_tokens: 60 } }));
      }
    });
    await new Promise<void>(resolve => server.listen(0, "127.0.0.1", resolve));
    const address = server.address() as { port: number };
    const endpoint = await getLlatiaBackend().invoke("endpoints.save", { id: "native-fixture", name: "Native fixture", baseUrl: `http://127.0.0.1:${address.port}/v1`, model: "native-fixture", apiKey: "fixture-only", makeDefault: true, discoverModels: false, secretAction: "replace" }) as { id: string };
    await getLlatiaBackend().invoke("endpoints.activate", { id: endpoint.id });
  }, 90000);

  afterAll(async () => {
    await stopLlatia();
    removeEventListener();
    await fs.writeFile(path.join(root, "events.json"), JSON.stringify(backendEvents, null, 2));
    await fs.writeFile(path.join(root, "requests.json"), JSON.stringify(requests, null, 2));
    server?.closeAllConnections();
    if (server) await new Promise<void>(resolve => server.close(() => resolve()));
  }, 30000);

  it("uses the configured backend for auxiliary model completion", async () => {
    const reply = await getLlatiaBackend().invoke("model.complete", { messages: [{ role: "user", content: "Auxiliary request" }], max_tokens: 128 }) as any;
    expect(reply.choices[0].message.content).toBe("Native Agent completed.");
    expect(reply.model).toBe("native-fixture");
  }, 30000);

  it("serves the native auxiliary model API with authentication and valid streaming", async () => {
    await initializeLlatia();
    const profile = vi.mocked(saveModelProfile).mock.calls.at(-1)![0];
    const url = `${profile.baseUrl}/chat/completions`;
    expect((await fetch(url, { method: "POST" })).status).toBe(401);
    const response = await fetch(url, { method: "POST", headers: { Authorization: `Bearer ${profile.apiKey}`, "Content-Type": "application/json" }, body: JSON.stringify({ model: "llatia", messages: [{ role: "user", content: "Auxiliary stream" }], stream: true, max_tokens: 128 }) });
    expect(response.status).toBe(200);
    expect(await response.text()).toContain("data: [DONE]");
  }, 30000);

  it("executes real tools under Full Access and commits their canonical transcript", async () => {
    const events: any[] = [];
    const result = await runLlatiaAgent(options("turn-1", "Write the requested file."), new AbortController().signal, event => events.push(event));
    expect(await fs.readFile(path.join(workspace, "native-result.txt"), "utf8")).toBe("C# executed from native Latia");
    expect(result.reply).toBe("Native Agent completed.");
    expect(permission.requests).toBe(0);
    expect(events.some(event => event.type === "TOOL_CALL_START")).toBe(true);
    expect(events.some(event => event.type === "CUSTOM" && event.name === "latia.round" && event.value?.action === "start")).toBe(true);
    expect(committed.some(message => message.role === "tool" && message.toolCallId)).toBe(true);
    expect(committed.at(-1)?.content).toBe(result.reply);
  }, 30000);

  it("edits and regenerates a turn without duplicating backend history", async () => {
    scenario = "text";
    const input = options("turn-1", "Edited request.");
    input.llatia!.rewindAnchor = "turn-1";
    await runLlatiaAgent(input, new AbortController().signal, () => {});
    const binding = JSON.parse(await fs.readFile(path.join(root, "llatia-conversations.json"), "utf8"))["native-files"];
    const history = await getLlatiaBackend().invoke("runtime.history", { sessionId: binding.sessionId }) as any[];
    expect(history.filter(message => message.role === "user")).toHaveLength(1);
    expect(history.find(message => message.role === "user").content).toBe("Edited request.");
    await getLlatiaBackend().stop();
    await getLlatiaBackend().start();
    await runLlatiaAgent(options("turn-2", "Continue after backend restart."), new AbortController().signal, () => {});
    const persisted = await getLlatiaBackend().invoke("runtime.history", { sessionId: binding.sessionId }) as any[];
    expect(persisted.filter(message => message.role === "user")).toHaveLength(2);
  }, 60000);

  it("waits for approval once and retains the grant for the session", async () => {
    scenario = "files"; permission.level = "per-action";
    await getLlatiaBackend().invoke("approval.set", { mode: "manual" });
    let release!: (value: boolean) => void;
    permission.approve = () => new Promise(resolve => { release = resolve; });
    const task = runLlatiaAgent(options("approval-1", "Write a file.", "native-approval"), new AbortController().signal, () => {});
    void task.catch(() => {});
    for (let i = 0; i < 300 && !release; i++) await new Promise(resolve => setTimeout(resolve, 50));
    expect(release).toBeTypeOf("function");
    await new Promise(resolve => setTimeout(resolve, 300));
    release(true);
    await task;
    const count = permission.requests;
    permission.approve = async () => true;
    await runLlatiaAgent(options("approval-2", "Continue.", "native-approval"), new AbortController().signal, () => {});
    expect(permission.requests).toBe(count);
  }, 30000);

  it("cancels an active backend request and settles before returning", async () => {
    scenario = "text"; delayModel = true; permission.level = "full";
    const controller = new AbortController();
    const promise = runLlatiaAgent(options("cancel-1", "Slow request", "native-cancel"), controller.signal, () => {});
    const outcome = promise.then(() => "success", () => "cancelled");
    await new Promise(resolve => setTimeout(resolve, 500));
    controller.abort(new Error("test cancel"));
    expect(await outcome).toBe("cancelled");
    const status = await getLlatiaBackend().invoke("gateway.status") as { active: string[] };
    expect(status.active).toHaveLength(0);
    delayModel = false;
  }, 30000);

  it("runs Auto without approval and enforces plan/read-only even under Full Access", async () => {
    scenario = "files"; permission.level = "per-action";
    await getLlatiaBackend().invoke("approval.set", { mode: "off" });
    const count = permission.requests;
    await runLlatiaAgent(options("auto-1", "Write automatically.", "native-auto"), new AbortController().signal, () => {});
    expect(permission.requests).toBe(count);
    await fs.rm(path.join(workspace, "native-result.txt"));
    permission.level = "full";
    const plan = options("plan-1", "Try writing in plan mode.", "native-plan");
    plan.planSkillContext = "plan";
    await runLlatiaAgent(plan, new AbortController().signal, () => {});
    expect(await fs.stat(path.join(workspace, "native-result.txt")).then(() => true, () => false)).toBe(false);
    expect(permission.requests).toBe(count);
  }, 30000);

  it("isolates concurrent Full Access from a waiting Manual run without changing saved policy", async () => {
    await getLlatiaBackend().invoke("approval.set", { mode: "manual" });
    permission.level = "per-action";
    let release!: (value: boolean) => void;
    let manualSettled = false;
    permission.approve = () => new Promise(resolve => { release = resolve; });
    toolPlan = (_input, results, text) => results.length ? [] : [{ id: `isolated-${requests.length}`, type: "function", function: { name: "write_file", arguments: JSON.stringify({ path: text.includes("Full") ? "full-isolated.txt" : "manual-isolated.txt", content: "isolated" }) } }];
    const manual = runLlatiaAgent(options("isolated-manual", "Manual run.", "isolated-manual"), new AbortController().signal, () => {});
    void manual.then(() => { manualSettled = true; }, () => { manualSettled = true; });
    try {
      for (let i = 0; i < 300 && !release; i++) await new Promise(resolve => setTimeout(resolve, 25));
      expect(release).toBeTypeOf("function");
      permission.level = "full";
      await runLlatiaAgent(options("isolated-full", "Full run.", "isolated-full"), new AbortController().signal, () => {});
      expect(await fs.readFile(path.join(workspace, "full-isolated.txt"), "utf8")).toBe("isolated");
      expect(manualSettled).toBe(false);
      expect(await fs.stat(path.join(workspace, "manual-isolated.txt")).then(() => true, () => false)).toBe(false);
      expect((await getLlatiaBackend().invoke("approval.get") as { mode: string }).mode).toBe("manual");
      release(true);
      await manual;
      expect(await fs.readFile(path.join(workspace, "manual-isolated.txt"), "utf8")).toBe("isolated");
    } finally {
      release?.(false); await manual.catch(() => {});
      toolPlan = undefined; permission.approve = async () => true;
    }
  }, 30000);

  it("discovers nested project instructions once through tool results while keeping the system prompt stable", async () => {
    permission.level = "full";
    const dir = path.join(workspace, "packages/app/src");
    await fs.mkdir(dir, { recursive: true });
    await fs.writeFile(path.join(workspace, "AGENTS.md"), "ROOT_PROJECT_RULE: use explicit types.");
    await fs.writeFile(path.join(workspace, "packages/AGENTS.md"), "PACKAGE_RULE: use shared imports.");
    await fs.writeFile(path.join(workspace, "packages/app/AGENTS.md"), "APP_RULE: run the focused checks.");
    await fs.writeFile(path.join(dir, "a.ts"), "export const a = 1;");
    await fs.writeFile(path.join(dir, "b.ts"), "export const b = 2;");
    const start = requests.length;
    toolPlan = (_input, results) => results.length >= 2 ? [] : [{ id: `read-${requests.length}`, type: "function", function: { name: "read_file", arguments: JSON.stringify({ path: `packages/app/src/${results.length ? "b" : "a"}.ts` }) } }];
    try {
      await runLlatiaAgent(options("instructions", "Inspect both source files.", "native-instructions"), new AbortController().signal, () => {});
      const request = requests.slice(start).at(-1)!;
      const results = request.messages.filter((message: any) => message.role === "tool").map((message: any) => JSON.parse(message.content));
      expect(results[0].directory_instructions.map((item: any) => item.content)).toEqual(["PACKAGE_RULE: use shared imports.", "APP_RULE: run the focused checks."]);
      expect(results[1].directory_instructions).toBeUndefined();
      const systems = requests.slice(start).map(request => JSON.stringify(request.messages.filter((message: any) => message.role === "system")));
      expect(new Set(systems).size).toBe(1);
      expect(systems[0]).toContain("ROOT_PROJECT_RULE");
      expect(systems[0]).not.toContain("APP_RULE");
    } finally { toolPlan = undefined; }
  }, 30000);

  it("does not discover instructions outside the workspace through a directory junction", async () => {
    permission.level = "full";
    const outside = path.join(root, "outside-instructions");
    const alias = path.join(workspace, "instruction-alias");
    await fs.mkdir(outside);
    await fs.writeFile(path.join(outside, "AGENTS.md"), "OUTSIDE_RULE_MUST_NOT_BE_INJECTED");
    await fs.writeFile(path.join(outside, "safe.txt"), "ordinary outside file");
    await fs.symlink(outside, alias, process.platform === "win32" ? "junction" : "dir");
    const start = requests.length;
    toolPlan = (_input, results) => results.length ? [] : [{ id: `outside-${requests.length}`, type: "function", function: { name: "read_file", arguments: JSON.stringify({ path: "instruction-alias/safe.txt" }) } }];
    try {
      await runLlatiaAgent(options("outside-instructions", "Read the explicitly requested safe file.", "native-outside-instructions"), new AbortController().signal, () => {});
      expect(JSON.stringify(requests.slice(start))).not.toContain("OUTSIDE_RULE_MUST_NOT_BE_INJECTED");
    } finally { toolPlan = undefined; await fs.unlink(alias); }
  }, 30000);

  it("exposes Full Access and indefinite approval defaults through the settings contract", async () => {
    const safety = await getLlatiaBackend().invoke("config.section", { sectionId: "safety" }) as { fields: Array<{ key: string; options: string[]; value: unknown }> };
    expect(safety.fields.find(field => field.key === "approvals.mode")?.options).toContain("full_access");
    expect(safety.fields.find(field => field.key === "approvals.timeout")?.value).toBe(0);
  });

  it("adds bounded Skill maintenance reminders to tool results and supports disabling them", async () => {
    permission.level = "full";
    toolPlan = (_input, results) => results.length >= 3 ? [] : [{ id: `learn-${requests.length}`, type: "function", function: { name: "read_file", arguments: JSON.stringify({ path: "packages/app/src/a.ts" }) } }];
    try {
      for (const interval of [2, 0]) {
        const saved = await getLlatiaBackend().invoke("config.save", { key: "skills.creation_nudge_interval", value: interval }) as { value: number };
        expect(saved.value).toBe(interval);
        const start = requests.length;
        await runLlatiaAgent(options(`learn-${interval}`, "Inspect the project workflow.", `native-learning-${interval}`), new AbortController().signal, () => {});
        const requestsInRun = requests.slice(start);
        const messages = requestsInRun.at(-1)!.messages;
        expect(requestsInRun[0].tools?.map((tool: any) => tool.function?.name)).toContain("skill_manage");
        const reminders = messages.filter((message: any) => message.role === "tool").map((message: any) => JSON.parse(message.content)).filter((result: any) => result.skill_creation_reminder);
        expect(reminders).toHaveLength(interval === 0 ? 0 : 1);
        if (interval) expect(reminders[0].skill_creation_reminder).toContain("skill_manage");
        expect(new Set(requestsInRun.map(request => JSON.stringify(request.messages.filter((message: any) => message.role === "system")))).size).toBe(1);
      }
    } finally { toolPlan = undefined; await getLlatiaBackend().invoke("config.save", { key: "skills.creation_nudge_interval", value: 10 }); }
  }, 30000);

  it("creates a reusable Skill through the Agent and reads the saved content back", async () => {
    permission.level = "full";
    const content = "---\nname: native-workflow\ndescription: Verify native Agent integration.\n---\n# Native workflow\nRead the source file, run focused checks, and report actual results.\n";
    const start = requests.length;
    toolPlan = (_input, results) => results.length >= 2 ? [] : [{ id: `skill-${requests.length}`, type: "function", function: {
      name: results.length ? "skill_view" : "skill_manage",
      arguments: JSON.stringify(results.length ? { name: "native-workflow" } : { action: "create", name: "native-workflow", content }),
    } }];
    try {
      const count = permission.requests;
      await runLlatiaAgent(options("skill-roundtrip", "Save the verified workflow as a Skill, then read it back.", "native-skill-roundtrip"), new AbortController().signal, () => {});
      expect(await fs.readFile(path.join(root, "agent/skills/native-workflow/SKILL.md"), "utf8")).toBe(content);
      const results = requests.slice(start).at(-1)!.messages.filter((message: any) => message.role === "tool");
      expect(JSON.parse(results[0].content).success).toBe(true);
      expect(results[1].content).toContain("Read the source file");
      expect(permission.requests).toBe(count);
    } finally { toolPlan = undefined; }
  }, 30000);

  it("dismisses a stale approval after an explicit change to Auto without failing the finished run", async () => {
    await getLlatiaBackend().invoke("approval.set", { mode: "manual" });
    permission.level = "per-action"; scenario = "files";
    let release!: (value: boolean) => void;
    permission.approve = () => new Promise(resolve => { release = resolve; });
    const input = options("switch-auto", "Write with the requested approval policy.", "native-switch-auto");
    permission.cancel.mockImplementation(runId => { if (runId === input.runId) release?.(false); });
    const task = runLlatiaAgent(input, new AbortController().signal, () => {});
    void task.catch(() => {});
    try {
      for (let i = 0; i < 300 && !release; i++) await new Promise(resolve => setTimeout(resolve, 25));
      expect(release).toBeTypeOf("function");
      await getLlatiaBackend().invoke("approval.set", { mode: "off" });
      expect((await task).reply).toBe("Native Agent completed.");
      expect(permission.cancel).toHaveBeenCalledWith(input.runId);
    } finally {
      release?.(false); await task.catch(() => {}); permission.cancel.mockReset(); permission.approve = async () => true;
      await getLlatiaBackend().invoke("approval.set", { mode: "manual" });
    }
  }, 30000);

  it("approves Skill writes once per session and rejects them in plan mode even under Full Access", async () => {
    await getLlatiaBackend().invoke("approval.set", { mode: "manual" });
    permission.level = "per-action"; permission.approve = async () => true;
    const content = "---\nname: native-approved-workflow\ndescription: A verified workflow.\n---\n# Workflow\nUse focused checks.\n";
    const count = permission.requests;
    toolPlan = (_input, results) => results.length >= 2 ? [] : [{ id: `approved-skill-${requests.length}`, type: "function", function: {
      name: "skill_manage", arguments: JSON.stringify(results.length
        ? { action: "patch", name: "native-approved-workflow", old_string: "Use focused checks.", new_string: "Use focused integration checks." }
        : { action: "create", name: "native-approved-workflow", content }),
    } }];
    try {
      await runLlatiaAgent(options("skill-approved", "Save and refine this verified Skill.", "native-approved-skill"), new AbortController().signal, () => {});
      expect(permission.requests - count).toBe(1);
      expect(await fs.readFile(path.join(root, "agent/skills/native-approved-workflow/SKILL.md"), "utf8")).toContain("Use focused integration checks.");
      permission.level = "full";
      toolPlan = (_input, results) => results.length ? [] : [{ id: `plan-skill-${requests.length}`, type: "function", function: { name: "skill_manage", arguments: JSON.stringify({ action: "create", name: "native-plan-workflow", content: content.replaceAll("native-approved-workflow", "native-plan-workflow") }) } }];
      const plan = options("skill-plan", "Do not mutate while planning.", "native-skill-plan"); plan.planSkillContext = "plan";
      await runLlatiaAgent(plan, new AbortController().signal, () => {});
      expect(await fs.stat(path.join(root, "agent/skills/native-plan-workflow/SKILL.md")).then(() => true, () => false)).toBe(false);
      expect(permission.requests - count).toBe(1);
    } finally { toolPlan = undefined; }
  }, 30000);
  it("keeps Chat greetings small and restores tools for the next real task", async () => {
    scenario = "text"; permission.level = "full";
    const start = requests.length;
    const greeting = options("small-chat", "你好", "native-small-chat");
    greeting.conversationMode = "chat";
    await runLlatiaAgent(greeting, new AbortController().signal, () => {});
    const request = requests.slice(start).find(input => input.messages?.some((message: any) => message.role === "user" && message.content === "你好"));
    expect(request).toBeDefined();
    expect(request.tools ?? []).toHaveLength(0);
    expect(request.max_tokens).toBeLessThanOrEqual(256);
    const prompt = request.messages.filter((message: any) => message.role === "system").map((message: any) => message.content).join("\n");
    expect(prompt.length).toBeLessThan(1000);
    expect(prompt).not.toContain("# Skills");
    expect(prompt).not.toContain("# Tool-use enforcement");
    toolPlan = (_input, results) => results.length ? [] : [{ id: "chat-task", type: "function", function: { name: "write_file", arguments: JSON.stringify({ path: "chat-task.txt", content: "Chat task still works" }) } }];
    try {
      const task = options("chat-real-task", "Create chat-task.txt with the requested text.", "native-small-chat"); task.conversationMode = "chat";
      const firstTaskRequest = requests.length;
      await runLlatiaAgent(task, new AbortController().signal, () => {});
      expect(await fs.readFile(path.join(workspace, "chat-task.txt"), "utf8")).toBe("Chat task still works");
      expect(requests.slice(firstTaskRequest).some(request => request.tools?.some((tool: { function?: { name?: string } }) => tool.function?.name === "write_file"))).toBe(true);
    } finally { toolPlan = undefined; }
  }, 30000);

  it("reports enriched local AI telemetry and discovers GGUF models with mmproj pairing", async () => {
    const status = await getLlatiaBackend().invoke("model.local.status") as Record<string, unknown>;
    expect(status.llamaServerReady).toBe(true);
    expect(typeof status.contextLength).toBe("number");
    expect(typeof status.flashAttention).toBe("boolean");

    const modelDir = path.join(root, "fake-gguf");
    await fs.mkdir(modelDir, { recursive: true });
    // Minimal GGUF v3 header (magic + version 3 + tensorCount 0 + kvCount 0)
    const ggufHeader = Buffer.alloc(24);
    ggufHeader.write("GGUF", 0, "ascii");
    ggufHeader.writeUInt32LE(3, 4);
    await fs.writeFile(path.join(modelDir, "tiny-demo-q4.gguf"), ggufHeader);
    await fs.writeFile(path.join(modelDir, "mmproj-tiny-demo.gguf"), ggufHeader);

    const discovered = await getLlatiaBackend().invoke("model.local.discover", { directories: [modelDir] }) as {
      models: Array<{ name: string; hasVision: boolean; shardCount: number; path: string }>;
      scannedDirs: string[];
    };
    const match = discovered.models.find(item => item.name === "tiny-demo-q4");
    expect(match).toBeDefined();
    expect(match?.hasVision).toBe(true);
    expect(match?.shardCount).toBe(1);
    expect(discovered.models.some(item => item.name.startsWith("mmproj"))).toBe(false);
  }, 30000);

  it("streams live todo updates and hydrates conversation snapshot from real C# Agent", async () => {
    permission.level = "full";
    const events: any[] = [];
    toolPlan = (_input, results) => results.length ? [] : [{
      id: `todo-${requests.length}`,
      type: "function",
      function: {
        name: "todo",
        arguments: JSON.stringify({
          todos: [
            { id: "step-1", content: "Merge LLATIA AgentWorkspace", status: "completed" },
            { id: "step-2", content: "Verify local GGUF discovery", status: "in_progress" },
          ],
        }),
      },
    }];
    try {
      const result = await runLlatiaAgent(
        options("todo-1", "Track these two integration steps.", "native-todo"),
        new AbortController().signal,
        event => events.push(event),
      );
      expect(result.reply).toBe("Native Agent completed.");
      const todoEvent = events.findLast(event => event.type === "CUSTOM" && event.name === "latia.todo");
      expect(todoEvent?.value?.items).toEqual([
        { id: "step-1", content: "Merge LLATIA AgentWorkspace", status: "completed" },
        { id: "step-2", content: "Verify local GGUF discovery", status: "in_progress" },
      ]);
      const snapshot = await getLlatiaConversationSnapshot("native-todo");
      expect(snapshot?.contextUsage?.totalTokens).toBeGreaterThan(0);
      expect(snapshot?.todos?.length).toBe(2);
    } finally {
      toolPlan = undefined;
    }
  }, 30000);
});
