import { describe, expect, it } from "vitest";
import { chatReplySupportsVoice } from "./tts-policy";

describe("chat reply voice policy", () => {
  it("allows Chat replies within the speech budget", () => {
    expect(chatReplySupportsVoice("chat", "おかえり。")).toBe(true);
    expect(chatReplySupportsVoice("work", "おかえり。")).toBe(false);
    expect(chatReplySupportsVoice("code", "おかえり。")).toBe(false);
    expect(chatReplySupportsVoice("chat", "あ".repeat(281))).toBe(true);
    expect(chatReplySupportsVoice("chat", "あ".repeat(2000))).toBe(true);
    expect(chatReplySupportsVoice("chat", "あ".repeat(2001))).toBe(false);
  });
});
