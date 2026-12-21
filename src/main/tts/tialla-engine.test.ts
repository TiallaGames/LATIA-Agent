import { describe, expect, it, vi } from "vitest";

const invoke = vi.fn(async () => ({ audioBase64: Buffer.from("RIFF\0\0\0\0WAVE").toString("base64"), format: "wav" }));

vi.mock("../llatia/runtime", () => ({
  initializeLlatia: vi.fn(async () => {}),
  getLlatiaBackend: () => ({ start: vi.fn(async () => {}), invoke }),
}));

import { synthesize } from "./tialla-engine";

describe("tialla-engine", () => {
  it("asks the TIALLA backend to synthesize cloud speech", async () => {
    const result = await synthesize({ text: "你好", speed: 1.1, refAudioPath: "28_QuietClarity.wav" });
    expect(result.format).toBe("wav");
    expect(result.audio.subarray(0, 4).toString()).toBe("RIFF");
    expect(invoke).toHaveBeenCalledWith("voice.cloud", {
      text: "你好",
      speed: 1.1,
      refAudioPath: "28_QuietClarity.wav",
    }, undefined);
  });
});
