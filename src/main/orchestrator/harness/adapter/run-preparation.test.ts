import { beforeEach, describe, expect, it, vi } from "vitest";

const { trace, preparePlanRunContext, buildHarnessPromptLayers, materializeHarnessStartTranscript, runStore } = vi.hoisted(() => ({
  trace: [] as string[],
  preparePlanRunContext: vi.fn(),
  buildHarnessPromptLayers: vi.fn(),
  materializeHarnessStartTranscript: vi.fn(),
  runStore: { create: vi.fn(), get: vi.fn() },
}));

vi.mock("./plan-lifecycle", () => ({ preparePlanRunContext }));
vi.mock("./prompt-builder", () => ({ buildHarnessPromptLayers, materializeHarnessStartTranscript }));
vi.mock("../run-store", () => ({ getHarnessRunStore: vi.fn(() => runStore) }));
vi.mock("../../tools/registry/tool-registry", () => ({
  toolRegistry: { getEnabledTools: vi.fn(() => []) },
}));
vi.mock("electron", () => ({ app: { getPath: vi.fn(() => "C:\\latia-preparation") } }));
vi.mock("../../../storage/persistent-execution-ledger", () => ({ createPersistentExecutionLedger: vi.fn() }));

import { prepareHarnessRun } from "./run-preparation";

describe("harness run preparation", () => {
  beforeEach(() => {
    trace.length = 0;
    preparePlanRunContext.mockReset();
    preparePlanRunContext.mockResolvedValue({ planState: undefined });
    buildHarnessPromptLayers.mockReset();
    buildHarnessPromptLayers.mockReturnValue({
      stablePrefix: "stable",
      runtimeContext: "runtime",
      mode: "work",
    });
    materializeHarnessStartTranscript.mockReset();
    materializeHarnessStartTranscript.mockImplementation((input) => {
      trace.push("materialize");
      return [...input.messages, { role: "user", content: "materialized" }];
    });
    runStore.create.mockReset();
    runStore.create.mockImplementation(() => trace.push("create"));
    runStore.get.mockReset();
  });

  it("materializes the startup transcript while creating metadata-only run state", async () => {
    const prepared = await prepareHarnessRun({
      runId: "run-preparation",
      conversationId: "thread-1",
      conversationMode: "work",
      settings: { provider: "test", baseUrl: "", model: "model", apiKey: "" },
      messages: [{ role: "user", content: "开始" }],
      toolSystemContent: "",
      soulSystemBaseContent: "persona",
    } as never, new AbortController().signal);

    expect(trace).toEqual(["materialize", "create"]);
    expect(prepared.runId).toBe("run-preparation");
    expect(prepared.systemPrompt).toBe("stable");
    expect(prepared.runMessages).toContainEqual({ role: "user", content: "materialized" });
    expect(runStore.create).toHaveBeenCalledWith({
      conversationId: "thread-1",
      runId: "run-preparation",
    });
  });

  it("does not inspect interrupted runs for an ordinary new turn", async () => {
    await prepareHarnessRun({
      runId: "run-new",
      conversationId: "thread-1",
      conversationMode: "work",
      settings: { provider: "test", baseUrl: "", model: "model", apiKey: "" },
      messages: [{ role: "user", content: "new turn" }],
      toolSystemContent: "",
      soulSystemBaseContent: "persona",
    } as never, new AbortController().signal);

    expect(runStore.get).not.toHaveBeenCalled();
  });

  it.each([false, true, undefined])("filters interactive tools only for headless runs (interactive=%s)", async interactive => {
    const draftTools = ["learn_exam_create_plan", "learn_exam_add_single_choice", "learn_exam_add_multiple_choice",
      "learn_exam_add_true_false", "learn_exam_add_fill_blank", "learn_exam_add_written", "learn_exam_publish"];
    const availableTools = [{ id: "pop_quiz" }, ...draftTools.map(id => ({ id })),
      { id: "browser_control_start", browserControlPhase: "entry" }, { id: "browser_click", browserControlPhase: "active" },
      { id: "read_file" }, { id: "learn_exam_get_submission" }, { id: "learn_exam_save_grading" }];
    const prepared = await prepareHarnessRun({
      runId: "quiz-filter", conversationId: "thread-1", conversationMode: "learn",
      settings: { provider: "test", baseUrl: "", model: "model", apiKey: "" },
      messages: [], toolSystemContent: "", soulSystemBaseContent: "persona",
      harnessInteractiveTools: interactive,
      capabilities: { tools: availableTools },
    } as never, new AbortController().signal);
    expect(prepared.tools.map(tool => tool.id)).toEqual(interactive !== false
      ? availableTools.map(tool => tool.id) : ["read_file", "learn_exam_get_submission", "learn_exam_save_grading"]);
  });
});
