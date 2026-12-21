import { afterEach, describe, expect, it, vi } from "vitest";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import type { PluginContext, PluginTool, PluginTurnFinishedEvent } from "../api";
import { createAgentosPlugin } from "./index";
import { createAgentosInvoker, type AgentosInvoke } from "./runtime";

const fixtures: string[] = [];
afterEach(async () => { await Promise.all(fixtures.splice(0).map((dir) => rm(dir, { recursive: true, force: true }))); });
async function fixture() { const dir = await mkdtemp(path.join(os.tmpdir(), "latia-agentos-")); fixtures.push(dir); return dir; }

function harness(invoke: AgentosInvoke, values = new Map<string, unknown>()) {
  const listeners = new Map<string, (event: unknown) => unknown>();
  const tools = new Map<string, PluginTool>();
  const ipc = new Map<string, (...args: unknown[]) => unknown>();
  const controller = new AbortController();
  const generateText = vi.fn(async () => '{"items":[{"path":"tmp.log","kind":"log","disposition":"disposable","reason":"一次性测试日志"}]}');
  const openUrl = vi.fn(async () => {});
  const getBinding = vi.fn(async (id: string) => id === "unbound" ? null : { root: "/workspace/" + id, conversationId: id, displayName: id });
  const ctx = {
    id: "agentos-local", signal: controller.signal,
    onDispose: vi.fn(), log: vi.fn(),
    storage: { rootDir: () => process.cwd(), get: (key: string) => values.get(key), set: (key: string, value: unknown) => values.set(key, value) },
    events: { on: (event: string, callback: (event: unknown) => unknown) => { listeners.set(event, callback); return () => {}; } },
    registerTool: (tool: PluginTool) => tools.set(tool.id, tool),
    registerPromptProvider: vi.fn(), registerIpc: (name: string, callback: (...args: unknown[]) => unknown) => ipc.set(name, callback),
    deps: { workspace: { getBinding }, llm: { generateText }, conversations: { getMessages: vi.fn(async () => ({ items: [{ role: "assistant", text: "本轮生成了 tmp.log" }], range: {} })) } },
  } as unknown as PluginContext;
  async function drain() {
    await vi.waitFor(() => expect((ipc.get("status")!() as { active: number }).active).toBe(0));
  }
  return { ctx, tools, ipc, listeners, controller, values, generateText, openUrl, getBinding, drain, plugin: createAgentosPlugin(invoke, openUrl) };
}

const event: PluginTurnFinishedEvent = { source: "desktop", mode: "code", status: "success", eventId: "e", timestamp: "now", runId: "run-1", conversationId: "one", inputMessageId: "u", finalMessageId: "a" };
const mockInvoke = () => vi.fn<AgentosInvoke>(async (_root, request) => request.action === "catalog" ? [{ name: "output_finalize", description: "finalize", inputSchema: { type: "object", properties: {} } }] : request.action === "review" ? { url: "http://127.0.0.1:12345/" } : { rejected: [] });

describe("AgentOS 内置插件", () => {
  it("使用真实工作区进程，强制模型只能预览清理，并拒绝越界路径", async () => {
    const root = await fixture();
    const invoke = createAgentosInvoker(path.resolve("vendor/agentos-local"));
    await writeFile(path.join(root, "tmp.log"), "disposable");
    await invoke(root, { action: "tool", name: "output_finalize", args: { prepareCleanup: false, items: [{ path: "tmp.log", kind: "log", disposition: "disposable", reason: "测试日志" }] } });
    const plan = await invoke(root, { action: "tool", name: "output_clean", args: { paths: ["tmp.log"], dryRun: false, planId: "forged", approvalDigest: "forged" } }) as { dryRun: boolean };
    expect(plan.dryRun).toBe(true);
    expect(await readFile(path.join(root, "tmp.log"), "utf8")).toBe("disposable");
    await expect(invoke(root, { action: "tool", name: "output_restore", args: {} })).rejects.toThrow("不支持");
    await expect(invoke(root, { action: "tool", name: "output_scan", args: { projectPath: ".." } })).rejects.toThrow(/workspace|工作区/);
    const catalog = await invoke(root, { action: "catalog" }) as Array<{ name: string; inputSchema: { properties: Record<string, unknown> } }>;
    expect(catalog.find((tool) => tool.name === "output_clean")!.inputSchema.properties).not.toHaveProperty("approvalDigest");
    const second = await fixture();
    const isolated = await invoke(second, { action: "tool", name: "output_list", args: {} });
    expect(JSON.stringify(isolated)).not.toContain("tmp.log");
  }, 20_000);

  it("工具根目录来自宿主绑定，关闭或无绑定时拒绝执行", async () => {
    const invoke = mockInvoke();
    const h = harness(invoke); await h.plugin.register(h.ctx);
    const tool = h.tools.get("agentos-local_output_finalize")!;
    await expect(tool.execute({}, { userQuery: "", conversationId: "unbound" })).rejects.toThrow("未绑定");
    await tool.execute({ items: [], noOutputsReason: "read only", sessionId: "fake" }, { userQuery: "", conversationId: "one", runId: "r", resolvedWorkspaceRoot: "/forged" });
    expect(invoke).toHaveBeenLastCalledWith("/workspace/one", expect.objectContaining({ args: expect.objectContaining({ sessionId: "one", turnId: "r", prepareCleanup: false }) }), expect.anything());
    h.controller.abort();
  });

  it("普通聊天及无变更轮次不额外推理，有变更的轮次只整理一次并持久去重", async () => {
    const invoke = mockInvoke(); const h = harness(invoke); await h.plugin.register(h.ctx);
    h.listeners.get("host:turn:finished")!({ ...event, mode: "chat" }); await h.drain();
    h.listeners.get("host:turn:finished")!(event); await h.drain();
    expect(h.generateText).not.toHaveBeenCalled();
    h.listeners.get("host:tool:finished")!({ runId: event.runId, toolId: "write-file", risk: "fs-write", status: "success" });
    h.listeners.get("host:turn:finished")!(event); await h.drain();
    expect(h.generateText).toHaveBeenCalledTimes(1); expect(h.openUrl).toHaveBeenCalledTimes(1);
    const restarted = harness(invoke, h.values); await restarted.plugin.register(restarted.ctx);
    restarted.listeners.get("host:tool:finished")!({ runId: event.runId, toolId: "write-file", risk: "fs-write", status: "success" });
    restarted.listeners.get("host:turn:finished")!(event); await restarted.drain();
    expect(restarted.generateText).not.toHaveBeenCalled();
    h.controller.abort(); restarted.controller.abort();
  });

  it("已由主任务登记时不重复分类，设置关闭弹窗后保留队列", async () => {
    const h = harness(mockInvoke()); await h.plugin.register(h.ctx);
    await h.ipc.get("settings")!({ automatic: true, popup: false });
    await h.tools.get("agentos-local_output_finalize")!.execute({ items: [] }, { userQuery: "", conversationId: "one", runId: event.runId });
    h.listeners.get("host:turn:finished")!(event); await h.drain();
    expect(h.generateText).not.toHaveBeenCalled(); expect(h.openUrl).not.toHaveBeenCalled();
    expect(h.values.get("finished-runs")).toHaveLength(1);
    await expect(h.ipc.get("review")!("/forged")).rejects.toThrow("请选择");
    h.controller.abort();
  });

  it("模型失败或分类猜测路径会报告错误，仍提供审核入口", async () => {
    const h = harness(mockInvoke()); await h.plugin.register(h.ctx);
    h.generateText.mockResolvedValue('{"items":[{"path":"secret.env","kind":"log","disposition":"disposable","reason":"猜测"}]}');
    h.listeners.get("host:tool:finished")!({ runId: event.runId, toolId: "write", risk: "fs-write", status: "success" });
    h.listeners.get("host:turn:finished")!(event); await h.drain();
    expect(h.values.get("last-error")).toContain("未明确提及");
    expect(h.openUrl).toHaveBeenCalledTimes(1);
    h.controller.abort();
  });

  it("真实进程在取消后拒绝请求", async () => {
    const root = await fixture(); const controller = new AbortController(); controller.abort();
    const invoke = createAgentosInvoker(path.resolve("vendor/agentos-local"));
    await expect(invoke(root, { action: "catalog" }, controller.signal)).rejects.toThrow("取消");
  });
});
