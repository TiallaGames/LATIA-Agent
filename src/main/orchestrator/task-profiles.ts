import type { TaskAccessMode, TaskSubagentType } from "../../shared/task-session";
import type { ToolDefinition } from "./tools/registry/tool-registry";
import { MINIMAX_SEARCH_TOOL_PREFIX } from "./search-backend-filter";
import { READ_TOOL_RESULT_TOOL_ID } from "./harness/tool-output/read-tool-result";

const EXPLORE_TOOL_IDS = [
  "run_shell", "Glob", "Grep", "Read", "invoke_skill", "read_skill_reference", "web_search", "fetch_url",
] as const;

/** 子任务只保留读取完整工具结果这一项运行层辅助能力。 */
export const TASK_BUILTIN_TOOL_IDS: ReadonlySet<string> = new Set([READ_TOOL_RESULT_TOOL_ID]);

/** 子任务永远不能再委托、直接等待用户或替父任务确认危险副作用。 */
const CHILD_BLOCKED_TOOL_IDS = new Set([
  "Agent",
  "task",
  "close_task",
  "TaskStop",
  "TaskOutput",
  "ListAgents",
  "SendMessage",
  "list_sessions",
  "send_session_message",
  "ask_user",
  "ask_user_choice",
  "confirm_uncertain_effect",
]);

export type CanonicalSubagentType = "general-purpose" | "Explore" | "Plan";

export interface TaskAgentProfile {
  id: CanonicalSubagentType;
  name: string;
  description: string;
  allowedToolIds: readonly string[] | "inherit";
  accessMode: TaskAccessMode;
  timeoutMs: number;
}

const profiles: Record<CanonicalSubagentType, TaskAgentProfile> = {
  "general-purpose": {
    id: "general-purpose",
    name: "general-purpose",
    description: "独立完成需要调查和改动的多步任务。",
    allowedToolIds: "inherit",
    accessMode: "write",
    timeoutMs: 0,
  },
  Explore: {
    id: "Explore",
    name: "Explore",
    description: "只读搜索和分析代码库或资料，不修改文件。",
    allowedToolIds: EXPLORE_TOOL_IDS,
    accessMode: "read_only",
    timeoutMs: 0,
  },
  Plan: {
    id: "Plan",
    name: "Plan",
    description: "只读调研并给出实现计划，不修改文件。",
    allowedToolIds: EXPLORE_TOOL_IDS,
    accessMode: "read_only",
    timeoutMs: 0,
  },
};

export function canonicalizeSubagentType(type: string | undefined): CanonicalSubagentType | undefined {
  if (!type || type === "general-purpose" || type === "general" || type === "document") return "general-purpose";
  if (type === "Explore" || type === "search") return "Explore";
  if (type === "Plan") return "Plan";
  return undefined;
}

export function getTaskAgentProfile(type: TaskSubagentType | string): TaskAgentProfile {
  const canonical = canonicalizeSubagentType(type) ?? "general-purpose";
  return profiles[canonical];
}

export function listBuiltinSubagentTypes(): TaskAgentProfile[] {
  return [profiles["general-purpose"], profiles.Explore, profiles.Plan];
}

/** 子任务不管理常驻进程；避免 shell 宣传未开放的 shell_job 工具。 */
function taskShellTool(tool: ToolDefinition): ToolDefinition {
  return {
    ...tool,
    description: "执行前台命令，返回退出码、标准输出和错误输出。默认在当前工作区执行；可指定权限允许的 cwd。"
      + "shell 支持 cmd（默认）或 bash（需要已安装 Git Bash）。文件读取、搜索和修改优先使用 Read、Glob、Grep、Write、Edit。"
      + "默认两分钟无输出终止，最长三十分钟；长时间无输出时指定 timeout_ms。常驻进程交给主代理处理。",
    inputSchema: {
      ...tool.inputSchema,
      properties: Object.fromEntries(Object.entries(tool.inputSchema.properties)
        .filter(([name]) => name !== "run_in_background")
        .map(([name, schema]) => [name, name === "timeout_ms"
          ? { ...schema, description: "执行上限毫秒数（1000–1800000）；指定后关闭两分钟无输出检测。" } : schema])),
    },
    execute: async (args, context) => {
      if (args.run_in_background === true || args.run_in_background === "true") {
        return JSON.stringify({ success: false, errorCode: "TASK_BACKGROUND_UNAVAILABLE",
          category: "invalid_arguments", error: "子任务只支持前台命令；后台常驻进程交给主代理处理。" });
      }
      return tool.execute(args, context);
    },
  };
}

/** 只能缩小父工具集，绝不通过 profile 给子任务凭空增加工具。 */
export function resolveTaskTools(
  profile: TaskAgentProfile,
  parentTools: ToolDefinition[],
  accessMode: TaskAccessMode = profile.accessMode,
): ToolDefinition[] {
  const allowed = profile.allowedToolIds === "inherit" ? undefined : new Set(profile.allowedToolIds);
  return parentTools.flatMap((tool): ToolDefinition[] => {
    const searchBackend = (profile.id === "Explore" || profile.id === "Plan") && tool.id.startsWith(MINIMAX_SEARCH_TOOL_PREFIX);
    if (!tool.enabled || tool.deprecated || tool.browserControlPhase || CHILD_BLOCKED_TOOL_IDS.has(tool.id)
      || (allowed && !allowed.has(tool.id) && !searchBackend)) return [];
    if (accessMode !== "read_only") return [tool.id === "run_shell" ? taskShellTool(tool) : tool];
    // 动态副作用分类在模型提供真实参数前无法证明只读，保守地不暴露给只读子任务。
    return tool.effectKind === "read" && tool.effectResolver === undefined ? [tool] : [];
  });
}
