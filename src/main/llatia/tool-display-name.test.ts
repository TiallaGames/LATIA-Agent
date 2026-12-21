import { describe, expect, it, vi } from "vitest";

vi.mock("../orchestrator/tools/registry/tool-registry", () => ({
  toolRegistry: {
    getById: (id: string) => id === "read_file" ? { name: "读取文件" } : undefined,
  },
}));

import { resolveLlatiaToolDisplayName } from "./tool-display-name";

describe("llatia tool display names", () => {
  it("prefers the desktop registry name and falls back to C# tool labels", () => {
    expect(resolveLlatiaToolDisplayName("read_file")).toBe("读取文件");
    expect(resolveLlatiaToolDisplayName("terminal")).toBe("运行命令");
    expect(resolveLlatiaToolDisplayName("unknown_tool")).toBeUndefined();
  });
});
