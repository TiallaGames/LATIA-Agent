import type { ChatSession } from "../../shared/chat-types";
import { isLlatiaRuntime } from "../../shared/llatia";
import { loadModelSettings, resolveSessionModelSettings } from "../settings/model-settings";
import { getLlatiaBackend } from "./runtime";
import { loadLlatiaBindings, saveLlatiaBindings, type LlatiaConversationBinding } from "./bindings";
import { uiText } from "../ui-text";

async function currentNamespace(): Promise<string> {
  const status = await getLlatiaBackend().invoke("gateway.status") as { sessionNamespace?: string };
  return status.sessionNamespace ?? "local";
}

/** 为桌面对话创建或复用 C# Agent 会话，使工作区目录成为执行上下文。 */
export async function ensureLlatiaConversation(
  conversationId: string,
  options: { title?: string; workspace?: string } = {},
): Promise<LlatiaConversationBinding | undefined> {
  const backend = getLlatiaBackend();
  await backend.start();
  const data = await loadLlatiaBindings();
  const namespace = await currentNamespace();
  const existing = data[conversationId];
  if (existing && existing.namespace !== namespace) {
    throw new Error("此会话属于另一 Agent Gateway。请切回原 Gateway 或新建会话。");
  }
  if (existing && (options.workspace === undefined || existing.workspace === options.workspace)) return existing;
  const session = await backend.invoke("session.create", {
    title: options.title?.slice(0, 60) || uiText("session.untitled"),
    cwd: options.workspace,
  }) as { id: string };
  const binding: LlatiaConversationBinding = {
    sessionId: session.id,
    namespace,
    permission:existing?.permission,
    effort:existing?.effort,
    turns: existing && existing.workspace === options.workspace ? existing.turns : [],
    workspace: options.workspace,
  };
  data[conversationId] = binding;
  await saveLlatiaBindings();
  return binding;
}

export async function prepareLlatiaConversation(session: ChatSession): Promise<void> {
  const settings = resolveSessionModelSettings(loadModelSettings(), session);
  if (!isLlatiaRuntime(settings)) return;
  try {
    await ensureLlatiaConversation(session.id, {
      title: session.title,
      workspace: session.workspaceBinding?.workspaceRoot,
    });
  } catch (error) {
    console.warn("[llatia] 无法预先绑定 Agent 会话", error);
  }
}

export async function rebindLlatiaWorkspace(
  conversationId: string,
  workspace?: string,
  title?: string,
  session?: Pick<ChatSession, "id" | "modelProfileId" | "model">,
): Promise<void> {
  const settings = loadModelSettings();
  const resolved = session ? resolveSessionModelSettings(settings, session) : settings;
  if (!isLlatiaRuntime(resolved) && !isLlatiaRuntime(settings)) return;
  try {
    await ensureLlatiaConversation(conversationId, { title, workspace });
  } catch (error) {
    console.warn("[llatia] 无法同步 Agent 工作目录", error);
  }
}
