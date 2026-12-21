import { beforeEach, describe, expect, it, vi } from "vitest";

const settings = vi.hoisted(() => ({
  baseUrl: "https://api.moonshot.cn/v1",
  model: "kimi",
  apiKey: "sk-test",
  defaultModelProfileId: "kimi",
}));
const backend = vi.hoisted(() => ({
  connection: { state: "connected" as "offline" | "connecting" | "connected", message: "ok" },
  start: vi.fn(async () => undefined),
  invoke: vi.fn(),
}));

vi.mock("./model-settings", () => ({ loadModelSettings: () => settings }));
vi.mock("../llatia/runtime", () => ({
  initializeLlatia: vi.fn(async () => undefined),
  getLlatiaBackend: () => backend,
  syncLlatiaContextWindows: vi.fn(async () => undefined),
}));

import { resolveAiRuntimeStatus } from "./ai-runtime-status";

describe("ai runtime status", () => {
  beforeEach(() => {
    settings.baseUrl = "https://api.moonshot.cn/v1";
    settings.model = "kimi";
    settings.apiKey = "sk-test";
    backend.connection = { state: "connected", message: "ok" };
    backend.invoke.mockReset();
  });

  it("marks a configured cloud model as ready", async () => {
    await expect(resolveAiRuntimeStatus()).resolves.toEqual({ kind: "cloud", state: "ready" });
  });

  it("marks a cloud model without credentials as unconfigured", async () => {
    settings.apiKey = "";
    await expect(resolveAiRuntimeStatus()).resolves.toEqual({ kind: "cloud", state: "unconfigured" });
  });

  it("reports local load failure from the C# runtime", async () => {
    settings.baseUrl = "http://127.0.0.1:9/llatia/v1";
    settings.defaultModelProfileId = "llatia-runtime";
    backend.invoke.mockImplementation(async (method: string) => {
      if (method === "gateway.profile") return { mode: "local" };
      if (method === "model.catalog") return { currentProvider: "local_llama", providers: [] };
      if (method === "model.local.status") return { state: "Unloaded", error: "GGUF 加载失败" };
      throw new Error(method);
    });
    await expect(resolveAiRuntimeStatus()).resolves.toEqual({
      kind: "local",
      state: "failed",
      detail: "GGUF 加载失败",
    });
  });

  it("reports an unloaded local model", async () => {
    settings.baseUrl = "http://127.0.0.1:9/llatia/v1";
    settings.defaultModelProfileId = "llatia-runtime";
    backend.invoke.mockImplementation(async (method: string) => {
      if (method === "gateway.profile") return { mode: "local" };
      if (method === "model.catalog") return { currentProvider: "local_llama", providers: [] };
      if (method === "model.local.status") return { state: 0 };
      throw new Error(method);
    });
    await expect(resolveAiRuntimeStatus()).resolves.toEqual({ kind: "local", state: "unloaded" });
  });
});
