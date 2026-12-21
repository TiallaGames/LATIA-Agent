import { describe, expect, it, vi, beforeEach } from "vitest";
import type { BaseEvent } from "@ag-ui/core";
import type { WorkspaceEvent } from "./backend-protocol";

const mocks = vi.hoisted(() => {
  const listeners = new Set<(event: WorkspaceEvent) => void>();
  const invoke = vi.fn();
  const start = vi.fn(async () => {});
  const waitForSequence = vi.fn(async () => {});
  const backend = {
    connection: { state: "connected", message: "ready" },
    start,
    invoke,
    waitForSequence,
  };
  const bindings: Record<string, { sessionId: string; namespace: string; turns: string[]; workspace?: string;permission?:string }> = {};
  return { listeners, invoke, start, waitForSequence, backend, bindings, speech: vi.fn(), voiceSettings: { ttsVoiceMode: "off", ttsEngine: "off", ttsAutoRead: false } };
});

vi.mock("./runtime", () => ({
  getLlatiaBackend: () => mocks.backend,
  onLlatiaEvent: (cb: (event: WorkspaceEvent) => void) => {
    mocks.listeners.add(cb);
    return () => mocks.listeners.delete(cb);
  },
  applyLlatiaProfileSelection: vi.fn(async () => {}),
}));

vi.mock("../settings/settings-facade", () => ({ loadGeneralSettings: () => mocks.voiceSettings }));
vi.mock("../tts/gptsovits-engine", () => ({ synthesize: mocks.speech }));
vi.mock("../tts/tialla-engine", () => ({ synthesize: mocks.speech }));

vi.mock("./bindings", () => ({
  loadLlatiaBindings: vi.fn(async () => mocks.bindings),
  saveLlatiaBindings: vi.fn(async () => {}),
}));

vi.mock("./workspace-session", () => ({
  ensureLlatiaConversation: vi.fn(async (conversationId: string) => {
    mocks.bindings[conversationId] ??= { sessionId: "sess-1", namespace: "local:main", turns: [] };
    return mocks.bindings[conversationId];
  }),
}));

vi.mock("../permission", () => ({
  getCurrentLevel: () => "full",
  requestApproval: vi.fn(async () => true),
  cancelPendingApprovalsForRun: vi.fn(),
}));

import {
  getLlatiaConversationSnapshot,
  normalizeLlatiaTodos,
  parseLlatiaToolArgs,
  parseStoredLlatiaToolCalls,
  runLlatiaAgent,
} from "./agent-adapter";
import type { LatiaRunOptions } from "../orchestrator/latia-agent";

function emitBackend(type: string, payload: Record<string, unknown>, sessionId = "sess-1") {
  const event: WorkspaceEvent = { sequence: 1, type, sessionId, payload };
  for (const listener of mocks.listeners) listener(event);
}

describe("LLATIA AgentWorkspace adapter helpers", () => {
  it("parses both JSON string and object tool arguments without double-escaping", () => {
    expect(parseLlatiaToolArgs({ path: "a.ts" })).toEqual({ path: "a.ts" });
    expect(parseLlatiaToolArgs('{"path":"b.ts","line":10}')).toEqual({ path: "b.ts", line: 10 });
    expect(parseLlatiaToolArgs("not-json")).toEqual({ raw: "not-json" });
    expect(parseLlatiaToolArgs(null)).toEqual({});
  });

  it("safely parses stored toolCalls including malformed JSON", () => {
    expect(parseStoredLlatiaToolCalls("not valid json")).toEqual([]);
    expect(parseStoredLlatiaToolCalls("[]")).toEqual([]);
    const parsed = parseStoredLlatiaToolCalls(
      JSON.stringify([{ id: "c1", function: { name: "read_file", arguments: '{"path":"README.md"}' } }]),
    );
    expect(parsed).toEqual([
      {
        id: "c1",
        name: "read_file",
        arguments: '{"path":"README.md"}',
        parsedArgs: { path: "README.md" },
      },
    ]);
  });

  it("normalizes todo items and filters cancelled entries", () => {
    expect(normalizeLlatiaTodos([
      { id: "1", content: "Inspect backend", status: "completed", priority: "high" },
      { id: "2", description: "Upgrade UI", status: "in-progress" },
      { id: "3", text: "Skipped item", status: "cancelled" },
      { id: "4", title: "Run tests", status: "pending" },
    ])).toEqual([
      { id: "1", content: "Inspect backend", status: "completed", priority: "high" },
      { id: "2", content: "Upgrade UI", status: "in_progress" },
      { id: "4", content: "Run tests", status: "pending" },
    ]);
  });
});

describe("runLlatiaAgent AgentWorkspace event streaming", () => {
  beforeEach(() => {
    mocks.listeners.clear();
    Object.assign(mocks.voiceSettings, { ttsVoiceMode: "off", ttsEngine: "off", ttsAutoRead: false });
    mocks.speech.mockReset();
    mocks.invoke.mockReset();
    mocks.waitForSequence.mockReset();
    for (const key of Object.keys(mocks.bindings)) delete mocks.bindings[key];
  });

  it("streams commentary, clean JSON tool args, live terminal output, todos, and mid-run context usage", async () => {
    const usageSnapshot = {
      phase: "terminal",
      contextWindowTokens: 32768,
      totalTokens: 1200,
      messageCount: 4,
      updatedAt: 1700000000000,
      categories: [{ key: "conversation", tokens: 1200 }],
    };
    let historyCalls = 0;
    mocks.invoke.mockImplementation(async (method: string) => {
      if (method === "gateway.status") return { sessionNamespace: "local:main" };
      if (method === "runtime.history") {
        historyCalls += 1;
        if (historyCalls === 1) return [];
        return [
          {
            id: 1,
            role: "assistant",
            content: "Checking workspace...",
            toolCalls: JSON.stringify([{ id: "tc-1", function: { name: "terminal", arguments: '{"command":"dir"}' } }]),
          },
          { id: 2, role: "tool", toolCallId: "tc-1", toolName: "terminal", content: "file1.ts\n" },
          { id: 3, role: "assistant", content: "All done!", toolCalls: "[]" },
        ];
      }
      if (method === "session.workflow.set") return {};
      if (method === "session.usage") return usageSnapshot;
      if (method === "runtime.run") {
        emitBackend("message.start", { message_id: "r1" });
        emitBackend("message.commentary.delta", { message_id: "r1", delta: "Checking workspace..." });
        emitBackend("message.commentary.complete", { message_id: "r1" });
        emitBackend("tool.generating", { message_id: "r1", tool_call_id: "tc-1", name: "terminal" });
        emitBackend("tool.start", { message_id: "r1", tool_call_id: "tc-1", name: "terminal", arguments: '{"command":"dir"}' });
        emitBackend("agent.terminal.output", { tool_call_id: "tc-1", delta: "file1.ts\n" });
        emitBackend("todo.updated", {
          todos: [
            { id: "t1", content: "Inspect directory", status: "in_progress" },
            { id: "t2", content: "Obsolete", status: "cancelled" },
          ],
        });
        emitBackend("tool.complete", { tool_call_id: "tc-1", result: "file1.ts\n" });
        emitBackend("status.update", { status: "compacted" });
        emitBackend("message.complete", { message_id: "r1", completed: true, usage: { input_tokens: 100, output_tokens: 20 } });
        return { sequence: 10 };
      }
      return null;
    });

    mocks.bindings["conv-1"]={sessionId:"sess-1",namespace:"local:main",turns:[],permission:"read-only"};
    const events: BaseEvent[] = [];
    const options: LatiaRunOptions = {
      settings: { provider: "OpenAI", baseUrl: "http://127.0.0.1:9999/llatia/v1", model: "local", apiKey: "k", contextWindowTokens: 32768 },
      messages: [{ role: "user", content: "Inspect files" }],
      conversationId: "conv-1",
      runId: "run-1",
      originalQuery: "Inspect files",
      assistantTurnId: "asst-1",
      conversationMode: "work",
      executionMode: "work",
      timeoutMs: 30000,
      toolSystemContent: "",
      soulSystemBaseContent: "",
    };

    const result = await runLlatiaAgent(options, new AbortController().signal, (e) => events.push(e));
    expect(mocks.invoke).toHaveBeenCalledWith("session.workflow.set",expect.objectContaining({readOnly:true}));
    expect(mocks.invoke).toHaveBeenCalledWith("runtime.run",expect.objectContaining({approvalMode:"manual"}));
    expect(result.reply).toBe("All done!");
    expect(result.toolResults).toEqual([
      { toolId: "terminal", args: { command: "dir" }, output: "file1.ts\n", status: "succeeded" },
    ]);

    const processEvent = events.find((e: any) => e.type === "CUSTOM" && e.name === "latia.process_text") as any;
    expect(processEvent?.value?.content).toBe("Checking workspace...");

    const argEvents = events.filter((e: any) => e.type === "TOOL_CALL_ARGS") as any[];
    expect(argEvents).toHaveLength(1);
    expect(JSON.parse(argEvents[0].delta)).toEqual({ command: "dir" });

    const outputEvent = events.find((e: any) => e.type === "CUSTOM" && e.name === "latia.tool_output") as any;
    expect(outputEvent?.value).toMatchObject({ toolCallId: "tc-1", action: "append", text: "file1.ts\n" });

    const todoEvent = events.find((e: any) => e.type === "CUSTOM" && e.name === "latia.todo") as any;
    expect(todoEvent?.value?.items).toEqual([{ id: "t1", content: "Inspect directory", status: "in_progress" }]);
    expect(mocks.invoke).toHaveBeenCalledWith("session.todo", { sessionId: "sess-1" });
    const { applyLlatiaProfileSelection } = await import("./runtime.js");
    expect(applyLlatiaProfileSelection).toHaveBeenCalledWith("llatia-runtime", "local", "conv-1");

    const usageEvents = events.filter((e: any) => e.type === "CUSTOM" && e.name === "latia.context.usage");
    expect(usageEvents.length).toBeGreaterThanOrEqual(1);
  });

  it("hydrates live context usage and todos via getLlatiaConversationSnapshot", async () => {
    mocks.bindings["conv-live"] = { sessionId: "sess-live", namespace: "local:main", turns: ["t1"] };
    mocks.invoke.mockImplementation(async (method: string) => {
      if (method === "gateway.status") return { sessionNamespace: "local:main" };
      if (method === "session.usage") {
        return {
          phase: "terminal",
          contextWindowTokens: 32768,
          totalTokens: 2048,
          messageCount: 6,
          updatedAt: 1700000001000,
          categories: [{ key: "conversation", tokens: 2048 }],
        };
      }
      if (method === "session.todo") {
        return { todos: [{ id: "1", content: "Verify local GGUF", status: "in_progress" }] };
      }
      return null;
    });

    const snap = await getLlatiaConversationSnapshot("conv-live");
    expect(snap?.contextUsage?.totalTokens).toBe(2048);
    expect(snap?.todos).toEqual([{ id: "1", content: "Verify local GGUF", status: "in_progress" }]);
  });
  it("将本地模型首句接入真实主进程语音适配链路，并等待最后音频再结束", async () => {
    Object.assign(mocks.voiceSettings, {ttsVoiceMode:"realtime",ttsEngine:"gptsovits",ttsAutoRead:true});
    const wav=Buffer.alloc(48);wav.write("RIFF");wav.writeUInt32LE(40,4);wav.write("WAVEfmt ",8);
    wav.writeUInt32LE(16,16);wav.writeUInt16LE(1,20);wav.writeUInt16LE(1,22);wav.writeUInt32LE(16000,24);
    wav.writeUInt32LE(32000,28);wav.writeUInt16LE(2,32);wav.writeUInt16LE(16,34);wav.write("data",36);wav.writeUInt32LE(4,40);
    mocks.speech.mockResolvedValue({audio:wav,format:"wav"});
    let endModel!:()=>void;
    const modelFinished=new Promise<void>(resolve=>{endModel=resolve;});
    let histories=0;
    mocks.invoke.mockImplementation(async (method:string)=>{
      if(method==="gateway.status")return {sessionNamespace:"local:main"};
      if(method==="runtime.history")return histories++ ? [{id:1,role:"assistant",content:"第一句。第二句。",toolCalls:"[]"}] : [];
      if(method==="runtime.run"){
        emitBackend("message.start",{message_id:"local-1"});
        emitBackend("thinking.delta",{delta:"不朗读这个思考。"});
        emitBackend("message.delta",{message_id:"local-1",delta:"第一句。"});
        await modelFinished;
        emitBackend("message.delta",{message_id:"local-1",delta:"第二句。"});
        emitBackend("message.complete",{});
        return {sequence:1};
      }
      return null;
    });
    const events:any[]=[];
    const pending=runLlatiaAgent({
      settings:{provider:"OpenAI",baseUrl:"http://127.0.0.1:9999/llatia/v1",model:"local",apiKey:"fixture",contextWindowTokens:32768},
      messages:[],conversationId:"local-voice",runId:"run-voice",originalQuery:"说两句",assistantTurnId:"assistant-voice",
      conversationMode:"chat",executionMode:"work",timeoutMs:30000,toolSystemContent:"",soulSystemBaseContent:"",
    },new AbortController().signal,event=>events.push(event));
    await new Promise(resolve=>setImmediate(resolve));
    expect(events.filter(e=>e.name==="llatia.reply_audio_segment")).toHaveLength(1);
    expect(mocks.speech.mock.calls[0][0].text).toBe("第一句。");
    endModel();
    expect((await pending).reply).toBe("第一句。第二句。");
    expect(events.filter(e=>e.name==="llatia.reply_audio_segment")).toHaveLength(2);
    expect(events.find(e=>e.name==="llatia.reply_audio")?.value.streamed).toBe(true);
    expect(mocks.speech.mock.calls.map(c=>c[0].text)).toEqual(["第一句。","第二句。"]);
  });

});
