import { describe, expect, it } from "vitest";
import { isPanelBackendMethod } from "./panel-methods";

describe("renderer RPC boundary", () => {
  it("keeps account state accessible while withholding one-time device tickets", () => {
    expect(isPanelBackendMethod("account.state")).toBe(true);
    expect(isPanelBackendMethod("account.deviceTicket")).toBe(false);
  });
  it.each(["runtime.run", "voice.cloud", "voice.lastReply", "unknown.method", null])("rejects internal or unknown method %s", method => {
    expect(isPanelBackendMethod(method)).toBe(false);
  });
});
