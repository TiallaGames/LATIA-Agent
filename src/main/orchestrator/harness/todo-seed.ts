import type { TodoItem } from "../../../shared/task-session";

export const CURRENT_TASK_TODO_ID = "current-task";

export function summarizeCurrentTask(query: string, max = 40): string {
  const text = query.replace(/\s+/g, " ").trim();
  if (!text) return "当前任务";
  return text.length > max ? `${text.slice(0, max)}…` : text;
}

export function seedCurrentTaskTodo(query: string): TodoItem[] {
  return [{
    id: CURRENT_TASK_TODO_ID,
    content: summarizeCurrentTask(query),
    status: "in_progress",
  }];
}

export function parsePlanTodos(planContent: string): TodoItem[] {
  const items: TodoItem[] = [];
  const pattern = /^\s*(?:[-*]|\d+[.)])\s+\[([ xX])\]\s+(.+?)\s*$/gm;
  let match: RegExpExecArray | null;
  while ((match = pattern.exec(planContent))) {
    const content = match[2].replace(/\s+/g, " ").trim();
    if (!content) continue;
    items.push({
      id: `plan-${items.length + 1}`,
      content,
      status: match[1].toLowerCase() === "x" ? "completed" : "pending",
    });
  }
  if (items.length > 0 && !items.some((item) => item.status === "in_progress")) {
    const firstPending = items.find((item) => item.status === "pending");
    if (firstPending) firstPending.status = "in_progress";
  }
  return items;
}

export function shouldReplaceTodosWithPlan(current: readonly TodoItem[]): boolean {
  return current.length === 0 || (current.length === 1 && current[0]?.id === CURRENT_TASK_TODO_ID);
}

export function shouldSeedCurrentTask(mode: string | undefined, todoCount: number): boolean {
  return todoCount === 0 && (mode === "work" || mode === "learn" || mode === "code");
}
