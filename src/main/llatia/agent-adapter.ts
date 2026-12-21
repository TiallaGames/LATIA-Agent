import { LocalReplyVoice } from "./local-reply-voice";
import { synthesize as synthesizeLocalSpeech } from "../tts/gptsovits-engine";
import { synthesize as synthesizeTiallaSpeech } from "../tts/tialla-engine";
import { resolveVoiceMode } from "../../shared/voice-mode";
import { loadGeneralSettings } from "../settings/settings-facade";
import type { BaseEvent } from "@ag-ui/core";
import { EventType } from "@ag-ui/core";
import type { AgentLoopResult, LatiaRunOptions } from "../orchestrator/latia-agent";
import type { ChatMessage } from "../orchestrator/vendors/types";
import { sendHarnessEventAsAgui } from "../orchestrator/harness/adapter/event-mapper";
import { cancelPendingApprovalsForRun, getCurrentLevel, requestApproval } from "../permission";
import { getLlatiaBackend, onLlatiaEvent } from "./runtime";
import type { WorkspaceEvent } from "./backend-protocol";
import { isContextUsageSnapshot, type ContextUsageSnapshot } from "../../shared/context-usage";
import type { AskOption } from "../../shared/ask-clarification";
import type { LlatiaConversationSnapshot } from "../../shared/llatia";
import type { TodoItem } from "../../shared/todo-types";
import { loadLlatiaBindings, saveLlatiaBindings } from "./bindings";
import { ensureLlatiaConversation } from "./workspace-session";
import { resolveLlatiaToolDisplayName } from "./tool-display-name";
import { uiText } from "../ui-text";
import { workspaceTerminalService } from "../terminal/workspace-terminal-service";

interface HistoryEntry {
  id: number;
  role: string;
  content?: string | null;
  reasoning?: string | null;
  toolCallId?: string | null;
  toolName?: string | null;
  toolCalls?: string | null;
  isCompressedSummary?: boolean;
}

export interface ParsedStoredToolCall {
  id: string;
  name: string;
  arguments: string;
  parsedArgs: Record<string, unknown>;
}

const CONTEXT_REFRESH_MIN_INTERVAL_MS = 2000;

export function parseLlatiaToolArgs(raw: unknown): Record<string, unknown> {
  if (!raw) return {};
  if (typeof raw === "object" && !Array.isArray(raw)) {
    return raw as Record<string, unknown>;
  }
  if (typeof raw === "string") {
    const trimmed = raw.trim();
    if (!trimmed) return {};
    try {
      const parsed = JSON.parse(trimmed);
      if (parsed && typeof parsed === "object" && !Array.isArray(parsed)) {
        return parsed as Record<string, unknown>;
      }
      return { raw: trimmed };
    } catch {
      return { raw: trimmed };
    }
  }
  return {};
}

export function parseStoredLlatiaToolCalls(raw: string | null | undefined): ParsedStoredToolCall[] {
  if (!raw || typeof raw !== "string") return [];
  const trimmed = raw.trim();
  if (!trimmed) return [];
  let parsed: unknown;
  try {
    parsed = JSON.parse(trimmed);
  } catch {
    return [];
  }
  if (!Array.isArray(parsed)) return [];
  const calls: ParsedStoredToolCall[] = [];
  for (let index = 0; index < parsed.length; index++) {
    const entry = parsed[index];
    if (!entry || typeof entry !== "object") continue;
    const item = entry as Record<string, unknown>;
    const fn = item.function && typeof item.function === "object" ? item.function as Record<string, unknown> : undefined;
    const name = String(fn?.name ?? item.name ?? "").trim();
    if (!name) continue;
    const id = String(item.id ?? `call-${index}`);
    const rawArgs = fn?.arguments ?? item.arguments;
    const parsedArgs = parseLlatiaToolArgs(rawArgs);
    const serializedArgs = typeof rawArgs === "string"
      ? rawArgs
      : JSON.stringify(parsedArgs);
    calls.push({ id, name, arguments: serializedArgs, parsedArgs });
  }
  return calls;
}

export function normalizeLlatiaTodos(raw: unknown): TodoItem[] {
  if (!Array.isArray(raw)) return [];
  const items: TodoItem[] = [];
  for (let index = 0; index < raw.length; index++) {
    const entry = raw[index];
    if (!entry || typeof entry !== "object") continue;
    const item = entry as Record<string, unknown>;
    const rawStatus = String(item.status ?? "pending").trim().toLowerCase();
    if (rawStatus === "cancelled" || rawStatus === "canceled") continue;
    const content = String(item.content ?? item.description ?? item.text ?? item.title ?? "").trim();
    if (!content) continue;
    const status: TodoItem["status"] =
      rawStatus === "completed" || rawStatus === "done"
        ? "completed"
        : rawStatus === "in_progress" || rawStatus === "in-progress" || rawStatus === "active"
          ? "in_progress"
          : "pending";
    const rawPriority = typeof item.priority === "string" ? item.priority.trim().toLowerCase() : undefined;
    const priority = rawPriority === "high" || rawPriority === "medium" || rawPriority === "low" ? rawPriority : undefined;
    items.push({
      id: String(item.id ?? `todo-${index + 1}`),
      content,
      status,
      ...(priority ? { priority } : {}),
    });
  }
  return items;
}

function normalizeClarifyOptions(raw: unknown): AskOption[] {
  if (!Array.isArray(raw)) return [];
  const options: AskOption[] = [];
  for (const item of raw) {
    if (typeof item === "string" && item.trim()) {
      const value = item.trim();
      options.push({ value, label: value });
    } else if (item && typeof item === "object") {
      const entry = item as Record<string, unknown>;
      const value = String(entry.value ?? entry.id ?? entry.label ?? "").trim();
      const label = String(entry.label ?? entry.value ?? entry.id ?? "").trim();
      if (!value || !label) continue;
      const description = typeof entry.description === "string" && entry.description.trim()
        ? entry.description.trim()
        : undefined;
      options.push({ value, label, ...(description ? { description } : {}) });
    }
  }
  return options;
}

export async function getLlatiaConversationSnapshot(conversationId: string): Promise<LlatiaConversationSnapshot | null> {
  const binding = (await loadLlatiaBindings())[conversationId];
  if (!binding) return null;
  const backend = getLlatiaBackend();
  if (backend.connection.state !== "connected") return null;
  try {
    const status = await backend.invoke("gateway.status") as { sessionNamespace?: string };
    if (binding.namespace !== (status.sessionNamespace ?? "local")) return null;
    const [rawUsage, rawTodo] = await Promise.all([
      backend.invoke("session.usage", { sessionId: binding.sessionId }).catch(() => null),
      backend.invoke("session.todo", { sessionId: binding.sessionId }).catch(() => null),
    ]);
    const contextUsage = isContextUsageSnapshot(rawUsage) ? rawUsage : null;
    const todoPayload = rawTodo && typeof rawTodo === "object" ? rawTodo as { todos?: unknown } : null;
    const todos = todoPayload ? normalizeLlatiaTodos(todoPayload.todos) : [];
    if (!contextUsage && !todoPayload) return null;
    return {
      ...(contextUsage ? { contextUsage } : {}),
      ...(todoPayload ? { todos } : {}),
    };
  } catch {
    return null;
  }
}

export async function compactLlatiaConversation(conversationId: string): Promise<ContextUsageSnapshot> {
  const binding = (await loadLlatiaBindings())[conversationId];
  if (!binding) throw new Error("请先在此会话发送消息，再压缩 Agent 上下文。");
  const backend = getLlatiaBackend();
  const status = await backend.invoke("gateway.status") as { sessionNamespace: string };
  if (binding.namespace !== status.sessionNamespace) throw new Error("请切回此会话所属的 Gateway。");
  const result = await backend.invoke("session.compact", { sessionId: binding.sessionId }) as { ok: boolean; sessionId?: string; busy: boolean; timedOut: boolean };
  if (!result.ok) throw new Error(result.busy ? "任务仍在执行，请结束后再压缩。" : result.timedOut ? "上下文压缩超时。" : "当前上下文无需压缩。");
  if (result.sessionId && result.sessionId !== binding.sessionId) {
    binding.sessionId = result.sessionId;
    await saveLlatiaBindings();
  }
  const snapshot = await backend.invoke("session.usage", { sessionId: binding.sessionId }) as ContextUsageSnapshot | null;
  if (!snapshot) throw new Error("当前 Gateway 不支持上下文占用查询。");
  return snapshot;
}

export async function runLlatiaAgent(options: LatiaRunOptions, signal: AbortSignal, send: (event: BaseEvent) => void): Promise<AgentLoopResult> {
  const backend = getLlatiaBackend();
  await backend.start();
  signal.throwIfAborted();
  const { applyLlatiaProfileSelection } = await import("./runtime.js");
  const { LLATIA_CLOUD_PROFILE_ID, LLATIA_LOCAL_PROFILE_ID } = await import("../../shared/llatia.js");
  const conversationId = options.conversationId ?? "default";
  const threadId = options.llatia?.threadId ?? conversationId;
  const runId = options.runId!;
  const messageId = options.assistantTurnId ?? runId;
  let localVoice: LocalReplyVoice | undefined;
  let voiceRound = "";
  const settings = loadGeneralSettings();
  const voiceMode = options.conversationMode === "chat" ? resolveVoiceMode(settings) : "off";
  const rawEmit = (event: Parameters<typeof sendHarnessEventAsAgui>[0]) => sendHarnessEventAsAgui(event, messageId, threadId, runId, send);
  const emit = (event: Parameters<typeof sendHarnessEventAsAgui>[0]) => {
    if (localVoice && event.type === "candidate_text_delta") {
      if (voiceRound !== event.roundId) { localVoice.discard(); voiceRound = event.roundId; }
      localVoice.append(event.delta);
    } else rawEmit(event);
  };
  const status = await backend.invoke("gateway.status") as { sessionNamespace?: string };
  const namespace = status.sessionNamespace ?? "local";
  const binding = await ensureLlatiaConversation(conversationId, {
    title: options.originalQuery?.slice(0, 60) ?? uiText("session.untitled"),
    workspace: options.resolvedWorkspaceRoot,
  });
  if (!binding) throw new Error("无法创建 Agent 会话。");
  if (binding.namespace !== namespace) throw new Error("此会话属于另一 Agent Gateway。请切回原 Gateway 或新建会话。");
  if (options.settings.model === "local") {
    await applyLlatiaProfileSelection(LLATIA_LOCAL_PROFILE_ID, "local", conversationId);
  } else if (options.settings.model && options.settings.model !== "llatia") {
    await applyLlatiaProfileSelection(LLATIA_CLOUD_PROFILE_ID, options.settings.model, conversationId);
  }
  const sessionId = (await (await import("./bindings.js")).loadLlatiaBindings())[conversationId]?.sessionId ?? binding.sessionId;
  const history = () => backend.invoke("runtime.history", { sessionId }) as Promise<HistoryEntry[]>;
  const before = await history();
  const turnId = options.llatia?.turnId ?? runId;
  const anchor = options.llatia?.rewindAnchor;
  const ordinal = anchor ? binding.turns.indexOf(anchor) : binding.turns.indexOf(turnId);
  if (anchor && ordinal < 0) throw new Error("找不到此消息对应的 Agent 历史，请新建会话后重试。");
  const rewinding = ordinal >= 0;
  const beforeId = rewinding
    ? (before.filter(entry => entry.role === "user" && !entry.isCompressedSummary)[ordinal]?.id ?? Infinity)
    : Math.max(0, ...before.map(entry => entry.id)) + 1;
  const permission = binding.permission ?? "inherit";
  const inheritedLevel = getCurrentLevel();
  const level = permission === "inherit" ? inheritedLevel : permission === "read-only" ? "read-only" : permission === "full_access" ? "full" : "per-action";
  const readOnly = level === "read-only" || level === "project-read-only";
  if (namespace.startsWith("local:")) await backend.invoke("session.workflow.set", { sessionId, mode: options.conversationMode ?? "work", style: options.llatia?.style ?? "default", plan: Boolean(options.planSkillContext), readOnly });
  else if (readOnly || options.planSkillContext) throw new Error("当前远程 Gateway 无法保证只读或计划模式；请使用本地 Agent，或为新会话选择允许执行的权限模式。");
  let approvalMode = permission !== "inherit"
    ? permission === "auto" ? "smart" : permission === "full_access" ? "full_access" : "manual"
    : level === "full" || options.permissionMode === "allow_all" ? "full_access" : level === "scoped" ? "manual" : undefined;
  if (!namespace.startsWith("local:") && approvalMode) {
    const remote = await backend.invoke("approval.get") as { mode: string };
    const compatible = remote.mode === approvalMode || (approvalMode === "full_access" && ["off", "auto", "full-access", "fullaccess"].includes(remote.mode));
    if (!compatible) throw new Error(`远程 Gateway 的审批模式为 ${remote.mode}。请先在 Agent 设置中显式调整远端策略，再运行此权限模式。`);
    approvalMode = undefined;
  }
  const attachmentRefs: string[] = [];
  for (const attachment of options.llatia?.attachments ?? []) {
    if (attachment.kind === "image") await backend.invoke("prompt.attachImage", { sessionId, path: attachment.filePath });
    else if (attachment.filePath) {
      const attached = await backend.invoke("prompt.attach", { sessionId, path: attachment.filePath }) as { refText: string };
      attachmentRefs.push(attached.refText);
    }
  }
  const requests = new Set<string>();
  const outcomes = new Map<string, boolean>();
  let settled = false;
  let interactionError: unknown;
  let reasonId: string | undefined;
  let candidateRound = "";
  let candidateText = "";
  let commentaryText = "";
  let activeRound = "";
  const startedTools = new Map<string, { emittedArgs: boolean }>();
  let usage: AgentLoopResult["totalUsage"];
  let lastUsageRefreshAt = 0;
  let usageRefreshInFlight = false;

  const ensureRound = (roundId: string) => {
    if (!roundId || activeRound === roundId) return;
    if (activeRound) emit({ type: "round_end", roundId: activeRound });
    activeRound = roundId;
    emit({ type: "round_start", roundId });
  };
  const closeRound = () => {
    if (!activeRound) return;
    emit({ type: "round_end", roundId: activeRound });
    activeRound = "";
  };
  const promoteCandidateToProgress = () => {
    localVoice?.discard();
    const promoted = (commentaryText || candidateText).trim();
    if (promoted) {
      emit({ type: "progress_text", content: promoted });
    } else if (candidateRound) {
      emit({ type: "candidate_text_discard", roundId: candidateRound });
    }
    candidateRound = "";
    candidateText = "";
    commentaryText = "";
  };
  const refreshLiveTodos = () => {
    if (settled || signal.aborted) return;
    void backend.invoke("session.todo", { sessionId })
      .then((raw) => {
        if (settled || signal.aborted) return;
        const payload = raw && typeof raw === "object" ? raw as { todos?: unknown } : null;
        const items = normalizeLlatiaTodos(payload?.todos);
        if (items.length === 0 && !payload) return;
        emit({ type: "todo_update", items });
      })
      .catch(() => {});
  };
  const refreshLiveContextUsage = (force = false) => {
    if (settled || signal.aborted || usageRefreshInFlight || !namespace.startsWith("local:")) return;
    const now = Date.now();
    if (!force && now - lastUsageRefreshAt < CONTEXT_REFRESH_MIN_INTERVAL_MS) return;
    lastUsageRefreshAt = now;
    usageRefreshInFlight = true;
    void backend.invoke("session.usage", { sessionId })
      .then((raw) => {
        if (!settled && !signal.aborted && isContextUsageSnapshot(raw)) {
          emit({ type: "context_usage", snapshot: { ...raw, runId } });
        }
      })
      .catch(() => {})
      .finally(() => {
        usageRefreshInFlight = false;
      });
  };

  const handleInteraction = async (event: WorkspaceEvent) => {
    const payload = event.payload ?? {};
    const requestId = String(payload.request_id ?? payload.requestId ?? "");
    if (!requestId || requests.has(requestId)) return;
    requests.add(requestId);
    let value = "deny";
    let kind = "approval";
    if (event.type === "approval.request") {
      if (options.allowPermissionPrompt === false) value = "deny";
      else {
        const approvalArgs = parseLlatiaToolArgs(payload.arguments);
        const args = Object.keys(approvalArgs).length > 0
          ? approvalArgs
          : payload.command !== undefined ? { command: payload.command } : {};
        value = await requestApproval({
          runId,
          toolId: String(payload.tool_name ?? payload.tool ?? "llatia"),
          toolName: String(payload.tool_name ?? payload.tool ?? "Agent 操作"),
          toolDescription: String(payload.description ?? payload.reason ?? "允许本次 Agent 操作"),
          args,
          risk: "fs-write",
        })
          ? (Array.isArray(payload.choices) && payload.choices.includes("sessionall")
            ? "sessionall"
            : Array.isArray(payload.choices) && payload.choices.includes("session")
              ? "session"
              : "once")
          : "deny";
      }
    } else if (event.type === "clarify.request" && options.requestUserClarification) {
      const questions = Array.isArray(payload.questions)
        ? payload.questions as Array<Record<string, unknown>>
        : [{ qid: "answer", question: payload.question ?? "请补充任务信息", options: payload.options }];
      const answer = await options.requestUserClarification({
        intro: String(payload.question ?? "Agent 需要你补充信息"),
        deferredFields: [],
        questions: questions.map((question, index) => {
          const parsedOptions = normalizeClarifyOptions(question.options ?? question.choices);
          return {
            field: String(question.qid ?? `q-${index + 1}`),
            question: String(question.question ?? question.text ?? "请补充信息"),
            type: parsedOptions.length > 0 ? "single_select" : "text",
            options: parsedOptions,
            allowCustom: true,
            freeTextPlaceholder: "输入回复",
          };
        }),
      }, signal);
      const answers = Object.fromEntries(answer.answers.map(item => [item.field, item.customText ?? item.selectedValues?.join(", ") ?? ""]));
      if (settled || signal.aborted) return;
      await backend.invoke("interaction.respond", { sessionId, requestId, kind: "clarify", answers });
      return;
    } else if (["sudo.request", "secret.request", "terminal.read.request"].includes(event.type) && options.requestUserClarification) {
      kind = event.type === "sudo.request" ? "sudo" : event.type === "secret.request" ? "secret" : "terminalRead";
      const prompt = String(payload.prompt ?? payload.question ?? payload.description ?? (kind === "sudo" ? "请输入管理员密码" : kind === "secret" ? "请输入凭据" : "请输入终端内容"));
      const answer = await options.requestUserClarification({
        intro: prompt,
        deferredFields: [],
        questions: [{ field: "value", question: prompt, type: "text", options: [], allowCustom: true, freeTextPlaceholder: "输入回复" }],
      }, signal);
      value = answer.answers[0]?.customText ?? answer.answers[0]?.selectedValues?.join(", ") ?? "";
    } else {
      kind = event.type === "sudo.request" ? "sudo" : event.type === "secret.request" ? "secret" : "terminalRead";
      throw new Error("此操作需要专用凭据输入；请先在 LATIA 设置中配置凭据后重试。");
    }
    if (!settled && !signal.aborted) await backend.invoke("interaction.respond", { sessionId, requestId, kind, response: value });
  };

  if (options.settings.model === "local" && voiceMode !== "off"
    && (settings.ttsEngine === "gptsovits" || settings.ttsEngine === "tialla")) {
    localVoice = new LocalReplyVoice(voiceMode, async (text, voiceSignal) => {
      if (settings.ttsEngine === "tialla") return synthesizeTiallaSpeech({ text, speed: settings.ttsSpeed, signal: voiceSignal });
      return synthesizeLocalSpeech({
        text, baseUrl: settings.ttsGptsovitsBaseUrl,
        refAudioPath: settings.ttsGptsovitsRefAudioPath || "28_QuietClarity.wav",
        promptText: settings.ttsGptsovitsPromptText, speed: settings.ttsSpeed,
        format: "wav", timeoutMs: settings.ttsGptsovitsTimeoutMs, signal: voiceSignal,
      });
    }, delta => rawEmit({ type: "candidate_text_delta", roundId: voiceRound, delta }),
    value => send({ type: EventType.CUSTOM, name: "llatia.reply_audio_segment", value, threadId, runId } as BaseEvent), signal);
  }

  if (localVoice) send({ type: EventType.CUSTOM, name: "llatia.reply_audio_stream", value: {}, threadId, runId } as BaseEvent);
  const unsubscribe = onLlatiaEvent(event => {
    if (event.sessionId !== sessionId || signal.aborted) return;
    const payload = event.payload ?? {};
    if (["approval.request", "clarify.request", "secret.request", "sudo.request", "terminal.read.request"].includes(event.type)) {
      void handleInteraction(event).catch(error => {
        if (!settled) {
          interactionError = error;
          void backend.invoke("prompt.interrupt", { sessionId }).catch(() => {});
        }
      });
    } else if (event.type === "voice.segment") {
      send({ type: EventType.CUSTOM, name: "llatia.reply_audio_segment", value: payload, threadId, runId } as BaseEvent);
    } else if (event.type === "message.start") {
      ensureRound(String(payload.message_id ?? runId));
    } else if (event.type === "message.delta" || event.type === "message.commentary.delta") {
      const round = String(payload.message_id ?? runId);
      ensureRound(round);
      if (candidateRound && candidateRound !== round) {
        emit({ type: "candidate_text_discard", roundId: candidateRound });
      }
      if (candidateRound !== round) {
        candidateText = "";
        commentaryText = "";
      }
      candidateRound = round;
      const isCommentary = event.type === "message.commentary.delta";
      if (payload.replace) {
        localVoice?.discard();
        const nextText = String(payload.text ?? payload.content ?? "");
        candidateText = nextText;
        if (isCommentary) commentaryText = nextText;
        emit({ type: "candidate_text_discard", roundId: round });
        if (candidateText) emit({ type: "candidate_text_delta", roundId: round, delta: candidateText });
      } else {
        const delta = String(payload.delta ?? payload.text ?? "");
        candidateText += delta;
        if (isCommentary) commentaryText += delta;
        if (delta) emit({ type: "candidate_text_delta", roundId: round, delta });
      }
    } else if (event.type === "message.commentary.complete") {
      promoteCandidateToProgress();
    } else if (event.type === "thinking.delta" || event.type === "reasoning.delta") {
      const id = String(payload.segment_id ?? `${messageId}-thinking`);
      if (reasonId !== id) {
        if (reasonId) emit({ type: "reasoning_end", messageId: reasonId });
        reasonId = id;
        emit({ type: "reasoning_start", messageId: id });
      }
      const delta = String(payload.delta ?? payload.text ?? "");
      if (payload.replace) {
        emit({ type: "reasoning_end", messageId: id });
        emit({ type: "reasoning_start", messageId: id });
        const full = String(payload.text ?? delta);
        if (full) emit({ type: "reasoning_delta", messageId: id, delta: full });
      } else if (delta) {
        emit({ type: "reasoning_delta", messageId: id, delta });
      }
    } else if (event.type === "tool.generating" || event.type === "tool.start") {
      const toolCallId = String(payload.tool_call_id ?? payload.id ?? "");
      if (!toolCallId) return;
      ensureRound(String(payload.message_id ?? activeRound ?? runId));
      if (candidateRound || commentaryText) {
        promoteCandidateToProgress();
      }
      const parsedArgs = parseLlatiaToolArgs(payload.arguments);
      const hasArgs = Object.keys(parsedArgs).length > 0;
      const existing = startedTools.get(toolCallId);
      const toolName = String(payload.name ?? payload.tool_name ?? "tool");
      if (event.type === "tool.start" && ["terminal", "process", "code_execution", "execute_code", "search_files"].includes(toolName)) {
        const commandText = typeof parsedArgs.command === "string"
          ? parsedArgs.command
          : typeof parsedArgs.pattern === "string"
            ? `${toolName} ${parsedArgs.pattern}`
            : toolName;
        workspaceTerminalService.recordAgentCommandStart({
          id: `llatia-${toolCallId}`,
          source: toolName === "search_files" ? "grep" : "llatia_terminal",
          command: commandText,
          cwd: typeof parsedArgs.workdir === "string" ? parsedArgs.workdir : options.resolvedWorkspaceRoot,
        });
      }
      if (!existing) {
        const displayName = resolveLlatiaToolDisplayName(toolName);
        if (event.type === "tool.start" || hasArgs) {
          startedTools.set(toolCallId, { emittedArgs: true });
          emit({ type: "tool_start", toolCallId, toolName, displayName, args: parsedArgs });
        } else {
          startedTools.set(toolCallId, { emittedArgs: false });
          send({
            type: EventType.TOOL_CALL_START,
            toolCallId,
            toolCallName: toolName,
            toolCallDisplayName: displayName,
            threadId,
            runId,
          } as BaseEvent);
        }
      } else if (!existing.emittedArgs && (event.type === "tool.start" || hasArgs)) {
        existing.emittedArgs = true;
        send({
          type: EventType.TOOL_CALL_ARGS,
          toolCallId,
          delta: JSON.stringify(parsedArgs),
          threadId,
          runId,
        } as BaseEvent);
      }
    } else if (event.type === "tool.progress" || event.type === "agent.terminal.output") {
      const toolCallId = String(payload.tool_call_id ?? payload.toolCallId ?? payload.id ?? "");
      const text = String(payload.delta ?? payload.chunk ?? payload.output ?? payload.result ?? payload.summary ?? payload.content ?? "");
      if (toolCallId && text) {
        emit({ type: "tool_output", toolCallId, action: "append", text });
        workspaceTerminalService.recordAgentCommandOutput(`llatia-${toolCallId}`, text);
      }
    } else if (event.type === "tool.complete") {
      const toolCallId = String(payload.tool_call_id ?? payload.id ?? "");
      const failed = Boolean(payload.is_error || payload.error);
      const preview = String(payload.result ?? payload.output ?? "");
      outcomes.set(toolCallId, !failed);
      emit({
        type: "tool_end",
        toolCallId,
        preview,
        outcome: failed ? "failure" : "success",
      });
      workspaceTerminalService.recordAgentCommandFinish(`llatia-${toolCallId}`, {
        status: failed ? "error" : "success",
        exitCode: failed ? 1 : 0,
        summary: preview,
      });
      refreshLiveContextUsage(false);
      if (String(payload.name ?? "") === "todo") refreshLiveTodos();
    } else if (event.type === "todo.updated") {
      const items = normalizeLlatiaTodos(payload.todos ?? payload.items);
      emit({ type: "todo_update", items });
      refreshLiveTodos();
    } else if (event.type === "status.update") {
      const stateText = String(payload.status ?? payload.phase ?? payload.kind ?? "").toLowerCase();
      if (stateText.includes("compact")) {
        refreshLiveContextUsage(true);
      }
    } else if (event.type === "message.complete") {
      closeRound();
      const tokens = payload.usage as Record<string, number> | undefined;
      if (tokens) usage = { input: tokens.input_tokens ?? 0, output: tokens.output_tokens ?? 0 };
      if (payload.completed === false && !payload.interrupted && !interactionError) {
        interactionError = new Error(String(payload.error || payload.message || payload.content || payload.finish_reason || "Agent 未完成任务。"));
      }
    } else if (event.type === "error") {
      interactionError = new Error(String(payload.message ?? payload.error ?? "Agent 执行失败。"));
    }
  });

  const interrupt = () => {
    cancelPendingApprovalsForRun(runId);
    void backend.invoke("prompt.interrupt", { sessionId }).catch(() => {});
  };
  signal.addEventListener("abort", interrupt, { once: true });
  let error: unknown;
  let after: HistoryEntry[] = [];
  let replyAudio: { audioBase64?: string; format?: string; streamed?: boolean } | null = null;
  try {
    signal.throwIfAborted();
    binding.turns = rewinding ? [...binding.turns.slice(0, ordinal), turnId] : [...binding.turns, turnId];
    await saveLlatiaBindings();
    refreshLiveTodos();
    const result = await backend.invoke("runtime.run", {
      sessionId,
      text: [options.originalQuery ?? "请查看附件。", ...attachmentRefs].join("\n\n"),
      rewind: rewinding,
      userOrdinal: ordinal,
      approvalMode,
      voiceMode,
    }) as { sequence: number; audio?: { audioBase64?: string; format?: string; streamed?: boolean } | null };
    replyAudio = result.audio ?? null;
    await backend.waitForSequence(result.sequence, signal);
    if (interactionError) throw interactionError;
    await localVoice?.finish();
    replyAudio = localVoice?.take() ?? replyAudio;
  } catch (caught) {
    error = interactionError ?? caught;
  } finally {
    localVoice?.dispose();
    settled = true;
    cancelPendingApprovalsForRun(runId);
    signal.removeEventListener("abort", interrupt);
    unsubscribe();
    if (reasonId) emit({ type: "reasoning_end", messageId: reasonId });
    if (candidateRound) emit({ type: "candidate_text_discard", roundId: candidateRound });
    closeRound();
    after = await history();
  }

  let assistantEntryId: string | undefined;
  const toolResults: AgentLoopResult["toolResults"] = [];
  const toolArgsByCallId = new Map<string, Record<string, unknown>>();
  const turnEntries = after.filter(entry => entry.id >= beforeId && !entry.isCompressedSummary);
  for (const entry of turnEntries) {
    if (entry.role === "assistant") {
      const parsedCalls = parseStoredLlatiaToolCalls(entry.toolCalls);
      for (const call of parsedCalls) {
        toolArgsByCallId.set(call.id, call.parsedArgs);
      }
      const message: ChatMessage = {
        role: "assistant",
        content: entry.content ?? "",
        ...(entry.reasoning ? { thinking: entry.reasoning } : {}),
        ...(parsedCalls.length
          ? { toolCalls: parsedCalls.map(call => ({ id: call.id, name: call.name, arguments: call.arguments })) }
          : {}),
      };
      assistantEntryId = await options.transcriptSink?.appendAssistant({ message, roundId: `llatia-${entry.id}` });
    } else if (entry.role === "tool") {
      const callId = entry.toolCallId ?? "";
      const succeeded = outcomes.get(callId);
      if (assistantEntryId) {
        await options.transcriptSink?.appendToolResult({
          assistantEntryId,
          message: {
            role: "tool",
            content: entry.content ?? "",
            ...(entry.toolCallId ? { toolCallId: entry.toolCallId } : {}),
            ...(entry.toolName ? { name: entry.toolName } : {}),
          },
          outcome: succeeded === undefined ? "unknown" : succeeded ? "success" : "failure",
          roundId: `llatia-${entry.id}`,
        });
      }
      if (succeeded !== undefined) {
        toolResults.push({
          toolId: entry.toolName ?? "tool",
          args: toolArgsByCallId.get(callId) ?? {},
          output: entry.content ?? "",
          status: succeeded ? "succeeded" : "failed",
        });
      }
    }
  }
  if (error || signal.aborted) {
    await options.transcriptSink?.closeInterruption({ reason: signal.aborted ? "user_cancel" : "runtime_error", runSession: null });
    throw error ?? signal.reason ?? new Error("已取消任务");
  }
  const assistantEntries = turnEntries.filter(entry => entry.role === "assistant");
  const reply =
    assistantEntries.filter(entry => parseStoredLlatiaToolCalls(entry.toolCalls).length === 0 && Boolean(entry.content?.trim())).at(-1)?.content
    ?? assistantEntries.filter(entry => Boolean(entry.content?.trim())).at(-1)?.content
    ?? "";
  if (reply) {
    try {
      const audio = replyAudio;
      if (audio?.audioBase64) {
        send({
          type: EventType.CUSTOM,
          name: "llatia.reply_audio",
          value: { audioBase64: audio.audioBase64, format: audio.format === "mp3" ? "mp3" : "wav", streamed: audio.streamed === true },
          threadId,
          runId,
        } as BaseEvent);
      }
    } catch {
      // The reply is still shown when the attached clip is missing.
    }
    emit({ type: "final_answer", content: reply });
  }
  const snapshot = await backend.invoke("session.usage", { sessionId }) as ContextUsageSnapshot | null;
  if (snapshot && isContextUsageSnapshot(snapshot)) emit({ type: "context_usage", snapshot: { ...snapshot, runId } });
  send({ type: EventType.CUSTOM, name: "llatia.session", value: { sessionId, namespace }, threadId, runId } as BaseEvent);
  return { reply, toolResults, completionReason: "no_tool", totalUsage: usage };
}
