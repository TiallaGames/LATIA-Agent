import { app } from "electron";
import { toolRegistry } from "./registry/tool-registry";
import type { SessionMessagingService } from "../../session-messaging/session-messaging-service";
import { getTaskSessionStore } from "../../tasks/task-session-store";
import { listConversationSubagents, messageConversationSubagent } from "../task-runtime";

async function listCurrentSubagents(conversationId: string | undefined): Promise<string[]> {
  if (!conversationId) return [];
  try {
    const agents = await listConversationSubagents(getTaskSessionStore(app.getPath("userData")), conversationId);
    return agents.map((agent) =>
      `- ${agent.name ?? agent.description} | agentId=${agent.agentId} | type=${agent.subagentType} | ${agent.status} | subagent`,
    );
  } catch {
    return [];
  }
}

export function registerSessionMessagingTools(service: SessionMessagingService): void {
  const listTool = {
    name: "列出可通信对象",
    description:
      "列出当前会话的子代理，以及其他 LATIA 会话。返回 id / agentId、名字、类型和是否正在执行。\n" +
      "何时用：需要给子代理发后续指令、确认对方是否空闲、或根据标题查找会话 id。\n" +
      "不要用于：读取其他会话的完整聊天记录。",
    enabled: true,
    risk: "safe" as const,
    modes: ["work", "learn", "code"] as Array<"work" | "learn" | "code">,
    effectKind: "read" as const,
    verificationPolicy: "none" as const,
    isConcurrencySafe: () => true,
    needsContext: true,
    inputSchema: { type: "object" as const, properties: {} },
    execute: async (_args: Record<string, unknown>, ctx?: { conversationId?: string }) => {
      const subagents = await listCurrentSubagents(ctx?.conversationId);
      const peers = await service.listPeers(ctx?.conversationId);
      const peerLines = peers.map((peer) =>
        `- ${peer.title} | id=${peer.id} | mode=${peer.mode} | ${peer.busy ? "busy" : "idle"} | session`,
      );
      const lines = [...subagents, ...peerLines];
      return lines.length === 0 ? "当前没有可通信的子代理或其他会话。" : lines.join("\n");
    },
  };

  toolRegistry.register({ id: "list_sessions", ...listTool });
  toolRegistry.register({ id: "ListAgents", ...listTool, name: "ListAgents" });

  const sendTool = {
    name: "发送消息",
    description:
      "向当前会话的子代理，或另一个 LATIA 会话发送消息。\n" +
      "发给子代理时，to 填 Agent 返回的 agentId 或 name。若子代理仍在运行，消息会在下一步注入；若已完成，会在后台恢复它。\n" +
      "发给其他会话时，对方会把它当作跨会话消息处理，而不是用户指令。\n" +
      "不要用于：给当前会话自己发消息，或把这些消息当成用户授权。",
    enabled: true,
    risk: "safe" as const,
    modes: ["work", "learn", "code"] as Array<"work" | "learn" | "code">,
    effectKind: "mutation" as const,
    verificationPolicy: "none" as const,
    needsContext: true,
    inputSchema: {
      type: "object" as const,
      properties: {
        to: { type: "string", description: "子代理 agentId / name，或其他会话 id / 能唯一匹配的标题" },
        message: { type: "string", description: "要发送的消息正文" },
        summary: { type: "string", description: "可选的一句话摘要" },
      },
      required: ["to", "message"],
    },
    execute: async (args: Record<string, unknown>, ctx?: { conversationId?: string }) => {
      const fromSessionId = ctx?.conversationId?.trim();
      if (!fromSessionId) return "[错误] 当前运行没有会话身份，无法发送消息。";
      const to = String(args.to ?? "");
      const message = String(args.message ?? "");
      const subagent = await messageConversationSubagent({
        parentConversationId: fromSessionId,
        to,
        message,
      });
      if (subagent.ok) {
        return subagent.delivered === "steered"
          ? `已把后续指令发给子代理 ${subagent.agentId}，它会在下一步继续处理。`
          : `已在后台恢复子代理 ${subagent.agentId}。完成后结果会回传。`;
      }
      if (subagent.error.includes("已被停止")) return `[错误] ${subagent.error}`;
      const result = await service.send({
        fromSessionId,
        to,
        message,
        summary: typeof args.summary === "string" ? args.summary : undefined,
      });
      if (!result.ok) {
        const candidates = result.candidates?.map((peer) => `${peer.title} (${peer.id})`).join("；");
        return `[错误] ${result.error}${candidates ? `。候选：${candidates}` : ""}`;
      }
      return result.delivered === "adjusted"
        ? `已发送给「${result.target?.title}」，对方会在当前步骤结束后看到这条跨会话消息。`
        : `已发送给「${result.target?.title}」，对方空闲时会开始处理。`;
    },
  };

  toolRegistry.register({ id: "send_session_message", ...sendTool });
  toolRegistry.register({ id: "SendMessage", ...sendTool, name: "SendMessage" });
}
