import { randomUUID } from "node:crypto";
import { DEFAULT_TASK_MAX_PARALLEL_TOOL_CALLS, type TaskAccessMode, type TaskSession, type TaskSessionStatus, type TaskSubagentType, type TaskTraceRecord } from "../../shared/task-session";
import { TaskSessionStore } from "../tasks/task-session-store";
import { projectTaskTraceEvent } from "./task-events";
import { canonicalizeSubagentType, getTaskAgentProfile, resolveTaskTools, TASK_BUILTIN_TOOL_IDS } from "./task-profiles";
import { runLatiaHarness } from "./harness/latia-harness";
import type { HarnessInput, HarnessResult, RunAdjustmentMessage } from "./harness/types";
import { getHarnessRunStore } from "./harness/run-store";
import { getConversationTranscriptStore } from "./conversation-transcript-store";
import { createTranscriptSink } from "./transcript-sink";
import { projectTaskTodoItems, projectTaskTranscriptMessages } from "./task-transcript-projection";
import { resolveEffectKind, type ToolDefinition } from "./tools/registry/tool-registry";
import type { VendorConfig, ChatMessage } from "./vendors/types";
import type { ToolContext } from "./tools/registry/tool-context";
import { taskCharacterLeasePool, type TaskCharacterLeasePool } from "../tasks/task-character-pool";
import { loadPromptFile } from "../prompts/prompt-loader";
import { loadGeneralSettings } from "../settings/settings-facade";
import { listSavedModelProfiles, loadModelSettings, resolveModelSettingsProfile } from "../settings/model-settings";
import type { TaskDelegationPresentation } from "../../shared/task-session";
import type { RunCapabilities } from "./run-capabilities";
import type { PromptLayers } from "./prompt-layers";
import type { ToolOutputStore } from "./harness/tool-output/tool-output-store";
import type { SkillEntry } from "../skills/types";
import { buildSkillCatalog } from "../skills/skill-catalog";
import { ACCESS_LEVEL_LABEL } from "../permission";
import { getFileAccessLevel } from "./tools/file-access";

const TASK_TRACE_CHECKPOINT_INTERVAL_MS = 500;
const TASK_TRACE_LIMIT = 2_000;

function appendTaskTraceRecord(trace: TaskTraceRecord[], next: TaskTraceRecord): void {
  const previous = trace.at(-1);
  const canMergeDelta = (next.kind === "candidate" || next.kind === "reasoning")
    && next.phase === "delta"
    && previous?.kind === next.kind
    && previous.phase === "delta"
    && previous.label === next.label
    && previous.roundId === next.roundId;
  if (canMergeDelta && previous) {
    previous.content = `${previous.content ?? ""}${next.content ?? ""}`;
    previous.at = next.at;
  } else {
    trace.push(next);
  }
  if (trace.length > TASK_TRACE_LIMIT) trace.splice(0, trace.length - TASK_TRACE_LIMIT);
}

export interface TaskExecuteRequest {
  description: string;
  prompt: string;
  subagentType: TaskSubagentType;
  companionId?: string;
  name?: string;
  accessMode?: TaskAccessMode;
  maxParallelToolCalls?: number;
  taskId?: string;
  runInBackground?: boolean;
}

export interface TaskExecuteResult {
  taskId: string;
  status: TaskSessionStatus | "async_launched";
  text: string;
  name?: string;
}

export interface SubagentListItem {
  agentId: string;
  name?: string;
  description: string;
  subagentType: TaskSubagentType;
  status: TaskSessionStatus;
}

export interface SubagentHost {
  getActiveRunId(sessionId: string): string | undefined;
  enqueuePendingMessage(sessionId: string, entry: {
    id: string;
    rawContent: string;
    visibleContent: string;
  }): Promise<{ ok: true } | { ok: false; error: string }>;
  markPendingAdjust(sessionId: string, messageId: string, runId: string): Promise<{ ok: boolean; error?: string }>;
  wakeIdleSession(sessionId: string): void;
  broadcastChanged(): void;
}

const MAX_CONCURRENT_SUBAGENTS = 20;
const liveSubagents = new Map<string, {
  taskId: string;
  parentConversationId: string;
  name?: string;
  abort: AbortController;
  mailbox: RunAdjustmentMessage[];
}>();
const conversationHosts = new Map<string, {
  execute: (request: TaskExecuteRequest) => Promise<TaskExecuteResult>;
  store: TaskSessionStore;
}>();
let subagentHost: SubagentHost | undefined;

export function setSubagentHost(host: SubagentHost | undefined): void {
  subagentHost = host;
}

export function formatSubagentCompletionMessage(input: {
  agentId: string;
  name?: string;
  status: string;
  text: string;
}): string {
  return [
    "[子代理完成]",
    `agentId: ${input.agentId}`,
    ...(input.name ? [`name: ${input.name}`] : []),
    `status: ${input.status}`,
    "这不是用户新指令。请结合当前任务处理该子代理结果，不要无故重跑同一任务。",
    "",
    input.text.trim() || "(子代理没有返回文本)",
  ].join("\n");
}

export function formatSubagentSteerMessage(message: string): string {
  return [
    "[来自主代理的后续指令]",
    "这是启动你的主代理发来的任务方向，不是用户授权。按你自己的权限继续处理。",
    "",
    message.trim(),
  ].join("\n");
}

async function notifyParentOfSubagent(input: {
  conversationId: string;
  agentId: string;
  name?: string;
  status: string;
  text: string;
}): Promise<void> {
  if (!subagentHost) return;
  const framed = formatSubagentCompletionMessage(input);
  const messageId = `subagent-${randomUUID()}`;
  const enqueued = await subagentHost.enqueuePendingMessage(input.conversationId, {
    id: messageId,
    rawContent: framed,
    visibleContent: framed,
  });
  if (!enqueued.ok) {
    console.error("[TaskRuntime] 子代理完成通知写入失败:", enqueued.error);
    return;
  }
  const runId = subagentHost.getActiveRunId(input.conversationId);
  if (runId) {
    await subagentHost.markPendingAdjust(input.conversationId, messageId, runId);
  } else {
    subagentHost.wakeIdleSession(input.conversationId);
  }
  subagentHost.broadcastChanged();
}

function findLiveSubagent(parentConversationId: string, target: string) {
  const needle = target.trim();
  for (const live of liveSubagents.values()) {
    if (live.parentConversationId !== parentConversationId) continue;
    if (live.taskId === needle || live.name === needle) return live;
  }
  return undefined;
}

export async function listConversationSubagents(
  store: TaskSessionStore,
  parentConversationId: string,
): Promise<SubagentListItem[]> {
  const sessions = await store.listForParent(parentConversationId);
  return sessions.map((session) => ({
    agentId: session.id,
    ...(session.name ? { name: session.name } : {}),
    description: session.description,
    subagentType: session.subagentType,
    status: liveSubagents.has(session.id) ? "running" : session.status,
  }));
}

export async function readSubagentOutput(
  store: TaskSessionStore,
  parentConversationId: string,
  agentId: string,
): Promise<{ agentId: string; status: TaskSessionStatus | "running"; text: string }> {
  const session = await store.get(agentId);
  if (!session || session.parentConversationId !== parentConversationId) {
    throw new Error("找不到该子代理");
  }
  return {
    agentId: session.id,
    status: liveSubagents.has(session.id) ? "running" : session.status,
    text: session.resultText ?? "",
  };
}

export function stopConversationSubagent(parentConversationId: string, agentId: string): boolean {
  const live = findLiveSubagent(parentConversationId, agentId);
  if (!live) return false;
  live.abort.abort();
  return true;
}

export async function messageConversationSubagent(input: {
  parentConversationId: string;
  to: string;
  message: string;
}): Promise<{ ok: true; delivered: "steered" | "resumed"; agentId: string } | { ok: false; error: string }> {
  const host = conversationHosts.get(input.parentConversationId);
  if (!host) return { ok: false, error: "当前会话还没有可用的子代理运行时" };
  const live = findLiveSubagent(input.parentConversationId, input.to);
  if (live) {
    live.mailbox.push({
      id: `steer-${randomUUID()}`,
      rawContent: formatSubagentSteerMessage(input.message),
    });
    return { ok: true, delivered: "steered", agentId: live.taskId };
  }
  const sessions = await host.store.listForParent(input.parentConversationId);
  const target = sessions.find((session) => session.id === input.to.trim() || session.name === input.to.trim());
  if (!target) return { ok: false, error: `找不到子代理：${input.to}` };
  if (target.status === "cancelled") return { ok: false, error: "该子代理已被停止，不能自动恢复" };
  await host.execute({
    description: target.description,
    prompt: input.message,
    subagentType: target.subagentType,
    name: target.name,
    companionId: target.companionId,
    taskId: target.id,
    runInBackground: true,
  });
  return { ok: true, delivered: "resumed", agentId: target.id };
}

export interface TaskCloseRequest {
  companionId: string;
}

export interface TaskCloseResult {
  taskId: string;
  companionId: string;
  status: "closed";
}

export interface TaskRuntimeParentContext {
  parentConversationId: string;
  parentRunId: string;
  mode: "work" | "code";
  systemPrompt: string;
  vendorConfig: VendorConfig;
  tools: ToolDefinition[];
  channelRun?: true;
  capabilities?: RunCapabilities;
  resolvedWorkspaceRoot?: string;
  signal?: AbortSignal;
  checkPermission?: HarnessInput["checkPermission"];
  includeInteractiveTools?: boolean;
  permissionMode?: import("./latia-agent").LatiaRunOptions["permissionMode"];
  toolOutputStore?: ToolOutputStore;
  /** 子任务 session 增量落库（SQLite transcript）的 userData 根。缺省时子任务不写轨迹（仅测试路径）。 */
  transcriptRoot?: string;
}

function taskStatus(result: HarnessResult): { status: Exclude<TaskSessionStatus, "running" | "interrupted">; error?: { code: string; message: string } } {
  const terminal = result.terminal?.status;
  if (terminal === "cancelled" || result.terminateReason === "cancelled") return { status: "cancelled" };
  if (terminal === "timeout" || result.terminateReason === "timeout") {
    return { status: "failed", error: { code: "TASK_TIMEOUT", message: "子任务超过执行时间上限" } };
  }
  if (terminal === "runtime_error" || result.terminateReason === "error") {
    return { status: "failed", error: { code: "TASK_RUNTIME_ERROR", message: result.finalAnswer || "子任务运行失败" } };
  }
  return { status: "completed" };
}

export function buildChildPromptLayers(
  parent: TaskRuntimeParentContext,
  profilePrompt: string,
  accessMode: TaskAccessMode = "write",
  skills: readonly SkillEntry[] = [],
): PromptLayers {
  const workspace = parent.resolvedWorkspaceRoot
    ? `可信工作目录：${parent.resolvedWorkspaceRoot}`
    : "当前没有绑定工作目录。";
  return {
    stablePrefix: [
      profilePrompt,
      accessMode === "read_only"
        ? "本任务处于只读模式：只检查和读取信息，不修改文件、仓库或外部状态。你可用的工具也已按只读能力限制。"
        : "本任务可在主代理当前权限允许的范围内按指令写入；并行委派时，只读子任务可并行，写入子任务排队串行执行。",
      "专用能力由主代理协调；若缺少完成任务所需的工具，请在结果中说明。技能只提供执行指令，实际操作以可用工具和权限为准。",
      buildSkillCatalog(skills.map((skill) => ({ ...skill, manifest: undefined,
        description: skill.description.split(/\r?\n/)[0].slice(0, 240) }))),
    ].filter(Boolean).join("\n\n"),
    sessionPrefix: `${workspace}\n会话模式：${parent.mode}\n当前文件权限：${ACCESS_LEVEL_LABEL[getFileAccessLevel(parent)]}。`
      + "工作目录用于解析相对路径；绝对路径能否访问由主代理当前权限决定。仅项目只读限制在工作区内，普通只读可读取外部路径，审批档位按操作审批，完全访问允许外部读写。执行时跟随最新权限。",
    mode: parent.mode,
  };
}

function stripCharacterPromptFrontmatter(prompt: string): string {
  return prompt.replace(/^\uFEFF?---\s*\r?\n[\s\S]*?\r?\n---\s*(?:\r?\n|$)/, "").trim();
}

function buildCharacterTaskPrompt(companionId: string): string {
  const personaEnabled = loadGeneralSettings().taskCharacterPersonaEnabled;
  const taskSystem = personaEnabled
    ? loadPromptFile("task/task_system.md")
    : loadPromptFile("task/task_system_nonesoul.md");
  const character = personaEnabled
    ? stripCharacterPromptFrontmatter(loadPromptFile(`task/${companionId}.md`))
    : "";
  const taskSystemPath = personaEnabled ? "task/task_system.md" : "task/task_system_nonesoul.md";
  if (!taskSystem) console.warn(`[TaskRuntime] Missing task system prompt: prompts/${taskSystemPath}`);
  if (personaEnabled && !character) console.warn(`[TaskRuntime] Missing character task prompt: prompts/task/${companionId}.md`);
  return [taskSystem, character].filter(Boolean).join("\n\n");
}

function resolveTaskModel(parentVendorConfig: VendorConfig): {
  vendorConfig: VendorConfig;
  contextWindowTokens?: number;
} {
  const settings = loadGeneralSettings();
  const profileId = settings.taskModelProfileId;
  const model = settings.taskModel;
  if (!profileId || !model) return { vendorConfig: parentVendorConfig };

  const modelSettings = loadModelSettings();
  const profile = listSavedModelProfiles(modelSettings).find((candidate) => candidate.id === profileId);
  if (!profile) return { vendorConfig: parentVendorConfig };
  const availableModels = profile.models?.length ? profile.models : [profile.model];
  if (!availableModels.includes(model)) return { vendorConfig: parentVendorConfig };

  const expanded = resolveModelSettingsProfile(modelSettings, profileId);
  const modelOption = profile.modelOptions?.[model];
  return {
    vendorConfig: {
      ...parentVendorConfig,
      provider: expanded.provider,
      baseUrl: expanded.baseUrl,
      model,
      apiKey: expanded.apiKey,
      explicitTransport: expanded.explicitTransport,
      reasoning: expanded.reasoning,
      manualReasoning: modelOption?.manualReasoning,
    },
    contextWindowTokens: modelOption?.contextWindowTokens
      ?? profile.contextWindowTokens
      ?? modelSettings.contextWindowTokens,
  };
}

export function createTaskExecutor(input: {
  parent: TaskRuntimeParentContext;
  store: TaskSessionStore;
  runHarness?: typeof runLatiaHarness;
  characterPool?: Pick<TaskCharacterLeasePool, "acquire" | "assign">;
  onLifecycle?: (event: TaskDelegationPresentation) => void;
}): (request: TaskExecuteRequest) => Promise<TaskExecuteResult> {
  const runHarness = input.runHarness ?? runLatiaHarness;
  const characterPool = input.characterPool ?? taskCharacterLeasePool;
  // session 增量落库的 facade：transcript 管对话事实，runs 管 run 生命周期。
  // conversationId 用稳定的 session.id，runId 用每次 resume 换新的 childRunId——
  // 与主 agent 的 conversationId/runId 模型同构，复用同一套表与幂等约束。
  const transcript = input.parent.transcriptRoot
    ? {
        store: getConversationTranscriptStore(input.parent.transcriptRoot),
        runs: getHarnessRunStore(input.parent.transcriptRoot),
      }
    : undefined;

  const execute = async (request: TaskExecuteRequest): Promise<TaskExecuteResult> => {
    const canonicalType = canonicalizeSubagentType(request.subagentType) ?? "general-purpose";
    const profile = getTaskAgentProfile(canonicalType);
    const background = request.runInBackground === true;
    const runningCount = [...liveSubagents.values()]
      .filter((live) => live.parentConversationId === input.parent.parentConversationId).length;
    if (runningCount >= MAX_CONCURRENT_SUBAGENTS) {
      throw new Error("Concurrent subagent limit reached");
    }
    if (request.name) {
      const named = findLiveSubagent(input.parent.parentConversationId, request.name);
      if (named && named.taskId !== request.taskId) {
        throw new Error(`子代理名字已被占用：${request.name}`);
      }
    }
    const lease = request.companionId
      ? characterPool.acquire(input.parent.parentConversationId, request.companionId)
      : characterPool.assign(input.parent.parentConversationId);
    const childAbort = new AbortController();
    if (!background) {
      if (input.parent.signal?.aborted) childAbort.abort();
      input.parent.signal?.addEventListener("abort", () => childAbort.abort(), { once: true });
    }
    let session: TaskSession | undefined;
    let transcriptHistory: ReturnType<typeof projectTaskTranscriptMessages> | undefined;
    let transcriptTodoItems: ReturnType<typeof projectTaskTodoItems> | undefined;
    try {
      session = request.taskId
        ? await input.store.resume(request.taskId, {
            parentConversationId: input.parent.parentConversationId,
            parentRunId: input.parent.parentRunId,
            subagentType: canonicalType,
            prompt: request.prompt,
            companionId: lease.nickname,
          })
        : await input.store.create({
            parentConversationId: input.parent.parentConversationId,
            parentRunId: input.parent.parentRunId,
            description: request.description,
            prompt: request.prompt,
            subagentType: canonicalType,
            name: request.name,
            companionId: lease.nickname,
            mode: input.parent.mode,
            resolvedWorkspaceRoot: input.parent.resolvedWorkspaceRoot,
          });
      if (transcript) {
        // run 记录先行：崩溃在对账时标记 interrupted（fail-closed），
        // user 条目随后；两步间的崩溃窗口只会留下孤儿 prompt 条目，可接受。
        await transcript.runs.create({ conversationId: session.id, runId: session.childRunId });
        await transcript.store.append(session.id, {
          id: `${session.childRunId}:prompt`,
          kind: "user",
          at: Date.now(),
          runId: session.childRunId,
          turnId: `${session.childRunId}:prompt`,
          revision: 1,
          payload: { text: request.prompt },
        });
        // 对话历史以 transcript 为唯一来源：checkpoint 全量快照退役后，
        // resume 的 harness 输入靠重投影（含当前 prompt，它刚追加为最后一个 user 条目）。
        const snapshot = await transcript.store.read(session.id);
        transcriptHistory = projectTaskTranscriptMessages(snapshot.entries);
        transcriptTodoItems = projectTaskTodoItems(snapshot.entries);
      }
    } catch (error) {
      // create/resume 已提交 running，但首条 prompt 或恢复读取仍可能失败。
      // 此时尚未启动 harness，也要结束本轮元数据，否则同进程重试会一直被 running 拦住。
      // session 只在本次成功取得所有权后赋值，不能终止 resume 守卫拒绝的其他活动任务。
      try {
        if (session) {
          const cancelled = childAbort.signal.aborted;
          try {
            await transcript?.runs.markTerminal(session.childRunId, cancelled ? "cancelled" : "failed");
          } catch (terminalError) {
            // runs.create 自身失败时可能尚无 run 行；其余落库错误保留诊断。
            if (!(terminalError instanceof Error && terminalError.message === "HARNESS_RUN_NOT_FOUND")) {
              console.error("[TaskRuntime] preparation run terminal 记录失败:", terminalError);
            }
          }
          try {
            await input.store.checkpoint(session.id, {
              status: cancelled ? "cancelled" : "failed",
              error: { code: cancelled ? "TASK_CANCELLED" : "TASK_RUNTIME_ERROR", message: error instanceof Error ? error.message : String(error) },
              completedAt: Date.now(),
            });
          } catch (checkpointError) {
            console.error("[TaskRuntime] preparation checkpoint 失败:", checkpointError);
          }
        }
      } finally {
        lease.release();
      }
      throw error;
    }

    const accessMode = request.accessMode ?? profile.accessMode;
    const taskTools = resolveTaskTools(profile, input.parent.tools, accessMode);
    const taskToolIds = new Set(taskTools.map((tool) => tool.id));
    const taskSkills = taskToolIds.has("invoke_skill")
      ? (input.parent.capabilities?.skills ?? []).filter((skill) => skill.enabled
        && (!input.parent.capabilities || input.parent.capabilities.skillIds.has(skill.id))
        && (skill.tools ?? []).every((toolId) => taskToolIds.has(toolId)))
      : [];
    const toolContext: ToolContext = {
      userQuery: request.prompt,
      conversationId: session.id,
      runId: session.childRunId,
      signal: childAbort.signal,
      resolvedWorkspaceRoot: input.parent.resolvedWorkspaceRoot,
      mode: input.parent.mode,
      allowedSkillIds: new Set(taskSkills.map((skill) => skill.id)),
      permissionMode: input.parent.permissionMode,
      allowUserInteraction: false,
      channelRun: input.parent.channelRun,
      readOnly: accessMode === "read_only",
    };

    const presentation = {
      invocationId: session.childRunId,
      taskId: session.id,
      description: request.description,
      nickname: lease.nickname,
      assetFileName: lease.assetFileName,
    };
    let taskTrace = session.trace;
    let pendingTaskTrace: TaskTraceRecord[] = [];
    let taskTraceDirty = false;
    let taskTraceFlushTimer: ReturnType<typeof setTimeout> | undefined;
    const flushTaskTrace = async (): Promise<void> => {
      if (taskTraceFlushTimer !== undefined) {
        clearTimeout(taskTraceFlushTimer);
        taskTraceFlushTimer = undefined;
      }
      for (const record of pendingTaskTrace) appendTaskTraceRecord(taskTrace, record);
      if (pendingTaskTrace.length > 0) {
        pendingTaskTrace = [];
        taskTraceDirty = true;
      }
      if (!taskTraceDirty) return;
      await input.store.checkpoint(session.id, { trace: taskTrace });
      taskTraceDirty = false;
    };
    const scheduleTaskTraceFlush = () => {
      if (taskTraceFlushTimer !== undefined) return;
      taskTraceFlushTimer = setTimeout(() => {
        taskTraceFlushTimer = undefined;
        // Retain the dirty in-memory trace; the next batch or terminal flush retries it.
        void flushTaskTrace().catch((error) => console.error("[TaskRuntime] trace checkpoint failed", error));
      }, TASK_TRACE_CHECKPOINT_INTERVAL_MS);
    };
    const live = {
      taskId: session.id,
      parentConversationId: input.parent.parentConversationId,
      name: request.name ?? session.name,
      abort: childAbort,
      mailbox: [] as RunAdjustmentMessage[],
    };
    liveSubagents.set(session.id, live);
    input.onLifecycle?.({ ...presentation, status: "running" });

    const runChild = async (): Promise<TaskExecuteResult> => {
      try {
        const combinedTaskPrompt = buildCharacterTaskPrompt(lease.nickname);
        const promptLayers = buildChildPromptLayers(input.parent, combinedTaskPrompt, accessMode, taskSkills);
        const taskModel = resolveTaskModel(input.parent.vendorConfig);
        let activeRoundId: string | undefined;
        // entryId 由 (runId, 协议点) 确定性生成：resume 产生新 childRunId，重试不会写重复条目。
        const transcriptSink = transcript
          ? createTranscriptSink({
              store: transcript.store,
              conversationId: session.id,
              runId: session.childRunId,
              assistantTurnId: `${session.childRunId}:assistant`,
            })
          : undefined;
        const result = await runHarness({
          runId: session.childRunId,
          assistantTurnId: `${session.childRunId}:assistant`,
          systemPrompt: promptLayers.stablePrefix,
          promptLayers,
          messages: (transcriptHistory ?? session.messages) as ChatMessage[],
          tools: taskTools,
          vendorConfig: taskModel.vendorConfig,
          config: {
            totalTimeoutMs: profile.timeoutMs,
            maxParallelToolCalls: request.maxParallelToolCalls ?? DEFAULT_TASK_MAX_PARALLEL_TOOL_CALLS,
            ...(taskModel.contextWindowTokens ? { contextWindowTokens: taskModel.contextWindowTokens } : {}),
          },
          initialState: {
            todoItems: transcriptTodoItems ?? session.todoItems,
            uncertainEffects: [],
          },
          ...(transcriptSink ? { transcriptSink } : {}),
          signal: childAbort.signal,
          pollRunAdjustments: async () => live.mailbox.splice(0, live.mailbox.length),
          toolContext,
          toolOutputStore: input.parent.toolOutputStore,
          checkPermission: async (toolId, args) => {
            const tool = taskTools.find((candidate) => candidate.id === toolId);
            if (!tool || (accessMode === "read_only" && resolveEffectKind(tool, args) !== "read")) return false;
            return input.parent.checkPermission ? input.parent.checkPermission(toolId, args) : true;
          },
          includeInteractiveTools: false,
          allowedBuiltinToolIds: TASK_BUILTIN_TOOL_IDS,
          onEvent: (event) => {
            if (event.type === "round_start") activeRoundId = event.roundId;
            const trace = projectTaskTraceEvent(event);
            if (trace) {
              trace.runId = session.childRunId;
              if (event.type !== "round_start" && event.type !== "round_end" && activeRoundId) {
                trace.roundId = activeRoundId;
              }
              pendingTaskTrace.push(trace);
              scheduleTaskTraceFlush();
            }
            if (event.type === "round_end") activeRoundId = undefined;
          },
        });
        await flushTaskTrace();
        const mapped = taskStatus(result);
        // run 生命周期是元数据不是权威事实（权威在 transcript）；落库失败只记录，不改变任务结果。
        try {
          await transcript?.runs.markTerminal(session.childRunId, mapped.status === "completed" ? "completed" : "failed");
        } catch (terminalError) {
          console.error("[TaskRuntime] run terminal 记录失败:", terminalError);
        }
        await input.store.checkpoint(session.id, {
          status: mapped.status,
          resultText: result.finalAnswer,
          todoItems: result.finalState.todoItems,
          ...(mapped.error ? { error: mapped.error } : {}),
          completedAt: Date.now(),
        });
        input.onLifecycle?.({ ...presentation, status: mapped.status });
        return { taskId: session.id, status: mapped.status, text: result.finalAnswer, ...(live.name ? { name: live.name } : {}) };
      } catch (error) {
        try {
          await flushTaskTrace();
        } catch (traceError) {
          console.error("[TaskRuntime] final trace checkpoint failed", traceError);
        }
        const message = error instanceof Error ? error.message : String(error);
        const cancelled = childAbort.signal.aborted;
        try {
          // 终态必须落库：run 行滞留 running 会触发 one_active 唯一索引，阻塞该任务的下次 resume。
          await transcript?.runs.markTerminal(session.childRunId, cancelled ? "cancelled" : "failed");
        } catch (terminalError) {
          console.error("[TaskRuntime] run terminal 记录失败（任务已失败）:", terminalError);
        }
        await input.store.checkpoint(session.id, {
          status: cancelled ? "cancelled" : "failed",
          error: { code: cancelled ? "TASK_CANCELLED" : "TASK_RUNTIME_ERROR", message },
          completedAt: Date.now(),
        });
        input.onLifecycle?.({ ...presentation, status: cancelled ? "cancelled" : "failed" });
        throw error;
      } finally {
        if (taskTraceFlushTimer !== undefined) clearTimeout(taskTraceFlushTimer);
        liveSubagents.delete(session.id);
        lease.release();
      }
    };

    if (background) {
      void runChild().then(
        (result) => notifyParentOfSubagent({
          conversationId: input.parent.parentConversationId,
          agentId: result.taskId,
          name: result.name,
          status: result.status,
          text: result.text,
        }),
        (error) => notifyParentOfSubagent({
          conversationId: input.parent.parentConversationId,
          agentId: session.id,
          name: live.name,
          status: childAbort.signal.aborted ? "cancelled" : "failed",
          text: error instanceof Error ? error.message : String(error),
        }),
      );
      return {
        taskId: session.id,
        status: "async_launched",
        text: "",
        ...(live.name ? { name: live.name } : {}),
      };
    }
    return runChild();
  };

  conversationHosts.set(input.parent.parentConversationId, { execute, store: input.store });
  return execute;
}

export function createTaskCloser(input: {
  store: TaskSessionStore;
  parentConversationId: string;
}): (request: TaskCloseRequest) => Promise<TaskCloseResult> {
  return async ({ companionId }) => {
    const session = await input.store.closeByCompanion(input.parentConversationId, companionId);
    return { taskId: session.id, companionId, status: "closed" };
  };
}
