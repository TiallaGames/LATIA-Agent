import { it, vi, expect } from "vitest";
const state = vi.hoisted(() => ({
  a: {
    sessionId: "backend-a",
    namespace: "local:x",
    turns: [],
    effort: "low",
    permission: "manual",
  },
  b: {
    sessionId: "backend-b",
    namespace: "local:x",
    turns: [],
    effort: "high",
    permission: "full_access",
  },
  save: vi.fn(),
}));
vi.mock("../chats/chats-store.js", () => ({
  listSessions: async () => [{ id: "a", title: "a" }],
  getWorkspaceBinding: async () => ({ workspaceRoot: "test" }),
}));
vi.mock("./workspace-session.js", () => ({
  ensureLlatiaConversation: async () => state.a,
}));
vi.mock("./bindings", () => ({
  saveLlatiaBindings: state.save,
  loadLlatiaBindings: async () => ({ a: state.a, b: state.b }),
}));
import { sessionControls } from "./session-controls";
it("会话设置只修改所选绑定并校验模型支持档位", async () => {
  const invoke = vi.fn(async (method: string) =>
    method === "model.catalog"
      ? {
          currentProvider: "local",
          currentModel: "qwen4",
          reasoningEffort: "none",
          providers: [
            {
              id: "local",
              models: [
                {
                  model: "qwen4",
                  supportsReasoning: true,
                  supportedReasoningEfforts: ["none", "low", "high", "xhigh"],
                },
              ],
            },
          ],
        }
      : {},
  );
  const backend = { invoke } as unknown as Parameters<
    typeof sessionControls
  >[0];
  await expect(
    sessionControls(backend, "a", { permission: "read-only", effort: "xhigh" }),
  ).resolves.toMatchObject({
    controls: { permission: "read-only", effort: "xhigh" },
  });
  expect(state.b.permission).toBe("full_access");
  expect(state.b.effort).toBe("high");
  expect(invoke).toHaveBeenCalledWith("model.select", {
    sessionId: "backend-a",
    providerId: "local",
    model: "qwen4",
    effort: "xhigh",
  });
  await expect(
    sessionControls(backend, "a", { effort: "max" }),
  ).rejects.toThrow("不支持");
  await expect(
    sessionControls(backend, "a", { permission: "invalid" }),
  ).rejects.toThrow("无效");
  await expect(sessionControls(backend,"a",{},()=>false)).rejects.toThrow("访问已结束");
  await expect(sessionControls(backend, "missing")).rejects.toThrow("不存在");
});
