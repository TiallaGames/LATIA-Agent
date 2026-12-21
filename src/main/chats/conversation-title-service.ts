import type { ChatSession } from "../../shared/chat-types";
import type { ModelSettings } from "../settings/model-settings";
import type { LlmClient } from "../services/llm/llm-client";

const TITLE_GENERATION_DELAY_MS = 3_000;
const TITLE_RETRY_DELAY_MS = 4_000;
const TITLE_PROMPT = "你是一个标题生成器，根据下面的文字生成一个简短会话标题。只输出标题，不要解释，不要添加引号。标题应概括用户要做的事，大约5到16个字。";

export function canonicalTitleMessageId(id: string): string {
  if (id.startsWith("user:v1:") && id.endsWith(":r1")) {
    return id.slice("user:v1:".length, -":r1".length);
  }
  return id;
}

export function normalizeGeneratedTitle(raw: string): string | null {
  const firstLine = raw.split(/\r?\n/).find((line) => line.trim())?.trim() ?? "";
  const title = firstLine
    .replace(/^#{1,6}\s*/, "")
    .replace(/^(?:会话)?标题\s*[:：]\s*/, "")
    .replace(/^(?:\*\*|__|`)+|(?:\*\*|__|`)+$/g, "")
    .replace(/^[“”"'「」『』《》【】（）()\[\]]+|[“”"'「」『』《》【】（）()\[\]]+$/g, "")
    .replace(/[。！？!?，,；;：:]+$/g, "")
    .replace(/\s+/g, "")
    .trim();
  const length = Array.from(title).length;
  if (length < 2) return null;
  return length <= 16 ? title : Array.from(title).slice(0, 16).join("");
}

export interface ConversationTitleService {
  schedule(input: { sessionId: string; userMessageId: string; text: string }): Promise<boolean>;
}

export interface ConversationTitleServiceDependencies {
  getSession(sessionId: string): (ChatSession | null) | Promise<ChatSession | null>;
  setGeneratedTitle(sessionId: string, userMessageId: string, title: string): (boolean) | Promise<boolean>;
  resolveSettings(session: ChatSession): ModelSettings;
  isPrimaryModelBusy?(): boolean;
  llmClient: Pick<LlmClient, "chatNonStream">;
  enqueueTask<T>(label: string, task: () => Promise<T>): Promise<T>;
  onTitleChanged(sessionId: string): void;
}

export function createConversationTitleService(
  deps: ConversationTitleServiceDependencies,
): ConversationTitleService {
  const attemptedSessions = new Set<string>();

  async function generateTitle(input: { sessionId: string; userMessageId: string; text: string }): Promise<boolean> {
    const latest = await deps.getSession(input.sessionId);
    if (!latest || latest.titleIsCustom) return false;
    const settings = deps.resolveSettings(latest);
    if (!settings.baseUrl || !settings.model) return false;
    const response = await deps.llmClient.chatNonStream(
      settings,
      [
        { role: "system", content: TITLE_PROMPT },
        { role: "user", content: input.text.trim() },
      ],
      undefined,
      20_000,
      "ConversationTitle",
      { mode: "off" },
      { maxTokens: 256 },
    );
    const title = normalizeGeneratedTitle(response.text || response.thinking || "");
    if (!title) return false;
    if (!(await deps.setGeneratedTitle(input.sessionId, input.userMessageId, title))) return false;
    deps.onTitleChanged(input.sessionId);
    return true;
  }

  async function enqueueWhenReady(input: { sessionId: string; userMessageId: string; text: string }, attempt = 1): Promise<void> {
    if (!(await deps.getSession(input.sessionId))) return;
    void deps.enqueueTask(`会话标题:${input.sessionId}`, async () => {
      try {
        const written = await generateTitle(input);
        if (!written && attempt < 2) {
          setTimeout(() => {
            void enqueueWhenReady(input, attempt + 1).catch(error => console.warn("[ConversationTitle] 读取会话失败:", error));
          }, TITLE_RETRY_DELAY_MS);
        }
      } catch (error) {
        console.warn("[ConversationTitle] 标题生成失败，保留临时标题:", error);
        if (attempt < 2) {
          setTimeout(() => {
            void enqueueWhenReady(input, attempt + 1).catch(retryError => console.warn("[ConversationTitle] 读取会话失败:", retryError));
          }, TITLE_RETRY_DELAY_MS);
        }
      }
    }).catch((error) => {
      console.warn("[ConversationTitle] 标题生成失败，保留临时标题:", error);
    });
  }

  return {
    async schedule(input): Promise<boolean> {
      if (attemptedSessions.has(input.sessionId)) return false;
      const current = await deps.getSession(input.sessionId);
      const firstUserMessage = current?.messages.find(
        (message) => message.role === "user" && message.content.trim(),
      );
      if (
        !current
        || current.titleIsCustom
        || canonicalTitleMessageId(firstUserMessage?.id ?? "") !== canonicalTitleMessageId(input.userMessageId)
        || !input.text.trim()
      ) {
        return false;
      }

      attemptedSessions.add(input.sessionId);
      setTimeout(() => {
        void enqueueWhenReady(input).catch(error => console.warn("[ConversationTitle] 读取会话失败:", error));
      }, TITLE_GENERATION_DELAY_MS);
      return true;
    },
  };
}
