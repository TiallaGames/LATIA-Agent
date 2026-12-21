import { describe, expect, it } from "vitest";
import type { ToolDefinition } from "./tools/registry/tool-registry";
import { getTaskAgentProfile, resolveTaskTools } from "./task-profiles";

function tool(id: string): ToolDefinition {
  return {
    id,
    name: id,
    description: id,
    enabled: true,
    inputSchema: { type: "object", properties: {} },
    execute: async () => "ok",
  };
}

const parentTools = [
  "Read",
  "Write",
  "write_excel",
  "write_pdf",
  "write_file",
  "list_dir",
  "web_search",
  "fetch_url",
  "Agent",
  "task",
  "ask_user",
  "confirm_uncertain_effect",
].map((id) => ({
  ...tool(id),
  effectKind: id === "Read" || id === "web_search" || id === "fetch_url" || id === "list_dir" ? "read" as const : "mutation" as const,
}));

describe("Task agent profiles", () => {
  it("defines Claude Code general-purpose, Explore, and Plan profiles", () => {
    expect(getTaskAgentProfile("general")).toMatchObject({
      id: "general-purpose",
      accessMode: "write",
    });
    expect(getTaskAgentProfile("Explore").allowedToolIds).toEqual(expect.arrayContaining(["Read", "web_search", "fetch_url"]));
    expect(getTaskAgentProfile("Plan").accessMode).toBe("read_only");
  });

  it("never gives a child a blocked delegate or interactive tool", () => {
    const resolved = resolveTaskTools(getTaskAgentProfile("general-purpose"), parentTools);

    expect(resolved.map((entry) => entry.id)).toEqual(["Read", "Write", "write_excel", "write_pdf", "write_file", "list_dir", "web_search", "fetch_url"]);
  });

  it("intersects a specialized profile with the parent's enabled tools", () => {
    const resolved = resolveTaskTools(getTaskAgentProfile("Explore"), parentTools);

    expect(resolved.map((entry) => entry.id)).toEqual(["Read", "web_search", "fetch_url"]);
    expect(resolveTaskTools(getTaskAgentProfile("Explore"), [{ ...tool("web_search"), effectKind: "read" }]).map((entry) => entry.id)).toEqual(["web_search"]);
  });

  it("does not expose disabled, deprecated, or legacy tools to a child", () => {
    const tools = [
      { ...tool("Read"), enabled: false },
      { ...tool("Write"), deprecated: true },
      tool("read_file"),
      tool("write_word"),
      tool("Edit"),
    ];

    expect(resolveTaskTools(getTaskAgentProfile("general-purpose"), tools).map((entry) => entry.id)).toEqual(["read_file", "write_word", "Edit"]);
  });
});
