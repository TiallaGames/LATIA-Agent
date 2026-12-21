interface TaskCharacterDefinition {
  nickname: string;
  assetFileName: string;
}

export const TASK_CHARACTERS: readonly TaskCharacterDefinition[] = [
  { nickname: "铃兰", assetFileName: "铃兰.png" },
  { nickname: "月桂", assetFileName: "月桂.png" },
  { nickname: "星砂", assetFileName: "星砂.png" },
  { nickname: "纸鸢", assetFileName: "纸鸢.png" },
  { nickname: "纽扣", assetFileName: "纽扣.png" },
  ...["琥珀", "青柠", "墨墨", "贝壳", "薄荷", "可可", "栗子"].map((nickname) => ({
    nickname,
    assetFileName: `${nickname}.png`,
  })),
];

export function getHelperNames(): readonly string[] {
  return TASK_CHARACTERS.map((character) => character.nickname);
}

export function buildHelperAgentsPrompt(): string {
  return [
    "复杂、可并行或会淹没主上下文的工作，使用 Agent 工具拉起子代理。",
    "内置类型：general-purpose 可读写并完成多步任务；Explore 只读搜索代码和资料；Plan 只读调研并给出实现计划。省略 subagent_type 时使用 general-purpose。",
    "主代理默认让子代理在后台运行，不必等待它结束；需要立刻拿到结果时再传 run_in_background=false。",
    "子代理完成后会把 agentId 和结果回传。继续同一子代理时，用 SendMessage 发给该 agentId 或 name，不要重新开一个无关实例。",
    "用 ListAgents 查看当前子代理状态，用 TaskOutput 读取结果，用 TaskStop 停止仍在运行的子代理。",
    "子代理看不到主对话历史，prompt 必须自包含。子代理不能再拉起子代理，也不能直接询问用户。",
  ].join("\n");
}

export interface TaskCharacterLease {
  nickname: string;
  assetFileName: string;
  release(): void;
}

/** Main-owned, per-conversation active character leases. */
export class TaskCharacterLeasePool {
  private readonly activeByConversation = new Map<string, Set<string>>();

  acquire(conversationId: string, nickname: string): TaskCharacterLease {
    const active = this.activeByConversation.get(conversationId) ?? new Set<string>();
    const selected = TASK_CHARACTERS.find((character) => character.nickname === nickname);
    if (!selected) throw new Error("TASK_COMPANION_UNKNOWN");
    active.add(selected.nickname);
    this.activeByConversation.set(conversationId, active);
    let released = false;
    return {
      nickname: selected.nickname,
      assetFileName: selected.assetFileName,
      release: () => {
        if (released) return;
        released = true;
        active.delete(selected.nickname);
        if (active.size === 0) this.activeByConversation.delete(conversationId);
      },
    };
  }

  /** 为界面展示分配一位助手；优先空闲角色，全部占用时仍允许继续启动。 */
  assign(conversationId: string, preferred?: string): TaskCharacterLease {
    const active = this.activeByConversation.get(conversationId) ?? new Set<string>();
    const preferredCharacter = preferred
      ? TASK_CHARACTERS.find((character) => character.nickname === preferred)
      : undefined;
    const selected = preferredCharacter
      ?? TASK_CHARACTERS.find((character) => !active.has(character.nickname))
      ?? TASK_CHARACTERS[0];
    if (!selected) throw new Error("TASK_COMPANION_UNKNOWN");
    return this.acquire(conversationId, selected.nickname);
  }
}

export const taskCharacterLeasePool = new TaskCharacterLeasePool();
