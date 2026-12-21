import type { TaskDelegationDisplayRecord } from "../../../../../shared/chat-types";
import type { TaskDelegationPresentation } from "../../../../../shared/task-session";

const TASK_CHARACTER_ASSETS: Readonly<Record<string, string>> = {
  铃兰: "铃兰.png", 月桂: "月桂.png", 星砂: "星砂.png", 纸鸢: "纸鸢.png", 纽扣: "纽扣.png",
  琥珀: "琥珀.png", 青柠: "青柠.png", 墨墨: "墨墨.png", 贝壳: "贝壳.png",
  薄荷: "薄荷.png", 可可: "可可.png", 栗子: "栗子.png",
};

export function normalizeTaskDelegationEvent(value: unknown): TaskDelegationPresentation | undefined {
  if (!value || typeof value !== "object" || Array.isArray(value)) return undefined;
  const event = value as Partial<TaskDelegationPresentation>;
  if (typeof event.invocationId !== "string" || !event.invocationId
    || typeof event.taskId !== "string" || !event.taskId
    || typeof event.description !== "string" || !event.description.trim()
    || typeof event.nickname !== "string"
    || TASK_CHARACTER_ASSETS[event.nickname] !== event.assetFileName
    || (event.status !== "running" && event.status !== "completed" && event.status !== "failed" && event.status !== "cancelled")) return undefined;
  return {
    invocationId: event.invocationId,
    taskId: event.taskId,
    description: event.description.trim(),
    nickname: event.nickname,
    assetFileName: event.assetFileName,
    status: event.status,
  };
}

export function applyTaskDelegationEvent(
  records: readonly TaskDelegationDisplayRecord[],
  event: TaskDelegationPresentation,
  roundId?: string,
): TaskDelegationDisplayRecord[] {
  const index = records.findIndex((record) => record.invocationId === event.invocationId);
  if (index < 0) return [...records, { ...event, ...(roundId !== undefined ? { roundId } : {}) }];
  return records.map((record, recordIndex) => {
    if (recordIndex !== index) return record;
    const { roundId: existingRoundId, ...recordWithoutRound } = record;
    const nextRoundId = existingRoundId ?? roundId;
    return {
      ...recordWithoutRound,
      ...event,
      ...(nextRoundId !== undefined ? { roundId: nextRoundId } : {}),
    };
  });
}
