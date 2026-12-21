import { describe, expect, it } from "vitest";
import {
  CURRENT_TASK_TODO_ID,
  parsePlanTodos,
  seedCurrentTaskTodo,
  shouldReplaceTodosWithPlan,
  shouldSeedCurrentTask,
  summarizeCurrentTask,
} from "./todo-seed";

describe("todo seed", () => {
  it("summarizes the current user task for the floating panel", () => {
    expect(summarizeCurrentTask("  为 Loading 界面做好日语和英语的本地化  ")).toBe("为 Loading 界面做好日语和英语的本地化");
    expect(seedCurrentTaskTodo("定位 Loading 页面并补齐本地化")).toEqual([{
      id: CURRENT_TASK_TODO_ID,
      content: "定位 Loading 页面并补齐本地化",
      status: "in_progress",
    }]);
  });

  it("turns plan checkboxes into the current task list", () => {
    expect(parsePlanTodos([
      "# 实施计划",
      "- [ ] 第一步：写测试",
      "- [x] 第二步：跑通",
      "1. [ ] 第三步：核对界面",
    ].join("\n"))).toEqual([
      { id: "plan-1", content: "第一步：写测试", status: "in_progress" },
      { id: "plan-2", content: "第二步：跑通", status: "completed" },
      { id: "plan-3", content: "第三步：核对界面", status: "pending" },
    ]);
  });

  it("only seeds work-mode runs and replaces placeholder todos with plan steps", () => {
    expect(shouldSeedCurrentTask("code", 0)).toBe(true);
    expect(shouldSeedCurrentTask("chat", 0)).toBe(false);
    expect(shouldSeedCurrentTask("code", 2)).toBe(false);
    expect(shouldReplaceTodosWithPlan([])).toBe(true);
    expect(shouldReplaceTodosWithPlan(seedCurrentTaskTodo("当前任务"))).toBe(true);
    expect(shouldReplaceTodosWithPlan([{ id: "model-1", content: "模型清单", status: "pending" }])).toBe(false);
  });
});
