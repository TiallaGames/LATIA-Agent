import { describe, expect, it } from "vitest";
import { TaskCharacterLeasePool, buildHelperAgentsPrompt, getHelperNames } from "./task-character-pool";

describe("TaskCharacterLeasePool", () => {
  it("exports one canonical helper list for prompts and tool schemas", () => {
    expect(getHelperNames()).toEqual(expect.arrayContaining(["铃兰", "栗子"]));
    expect(buildHelperAgentsPrompt()).toContain("Agent");
    expect(buildHelperAgentsPrompt()).toContain("Explore");
  });
  it("leases the companion explicitly selected by the model", () => {
    const pool = new TaskCharacterLeasePool();
    const lease = pool.acquire("chat-a", "铃兰");

    expect(lease).toMatchObject({ nickname: "铃兰", assetFileName: "铃兰.png" });
  });

  it("rejects an unknown companion and can assign a free portrait automatically", () => {
    const pool = new TaskCharacterLeasePool();
    pool.acquire("chat-a", "铃兰");

    expect(pool.assign("chat-a").nickname).not.toBe("铃兰");
    expect(() => pool.acquire("chat-a", "未知角色")).toThrow("TASK_COMPANION_UNKNOWN");
  });

  it("releases an explicit lease idempotently", () => {
    const pool = new TaskCharacterLeasePool();
    const lease = pool.acquire("chat-a", "铃兰");
    lease.release();
    lease.release();

    expect(pool.acquire("chat-a", "铃兰").nickname).toBe("铃兰");
  });
});
