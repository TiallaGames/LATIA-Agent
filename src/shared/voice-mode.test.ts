import { describe, expect, it } from "vitest";
import { resolveVoiceMode } from "./voice-mode";
describe("reply voice migration", () => {
  it("preserves legacy synchronized playback and disabled auto-read", () => {
    expect(resolveVoiceMode({ ttsAutoRead: true, ttsEngine: "tialla" })).toBe("realtime");
    expect(resolveVoiceMode({ ttsAutoRead: false, ttsVoiceMode: "realtime" })).toBe("off");
    expect(resolveVoiceMode({ ttsVoiceMode: "delayed", ttsEngine: "tialla" })).toBe("delayed");
    expect(resolveVoiceMode({ ttsVoiceMode: "off", ttsEngine: "tialla" })).toBe("off");
  });
});
