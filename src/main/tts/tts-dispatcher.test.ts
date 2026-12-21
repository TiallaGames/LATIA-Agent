import { describe, expect, it, vi } from "vitest";

vi.mock("./custom-cloud-engine", () => ({
  synthesize: vi.fn(async () => ({ audio: Buffer.from("ID3ok"), format: "mp3" })),
}));
vi.mock("./mimo-engine", () => ({
  synthesize: vi.fn(async () => ({ audio: Buffer.from("RIFFmimo"), format: "wav" })),
}));
vi.mock("./mossland-engine", () => ({
  synthesize: vi.fn(async () => ({ audio: Buffer.from("ID3moss"), format: "mp3" })),
}));
vi.mock("./tialla-engine", () => ({
  synthesize: vi.fn(async () => ({ audio: Buffer.from("RIFF\0\0\0\0WAVE"), format: "wav" })),
}));

import { synthesize as customSynthesize } from "./custom-cloud-engine";
import { synthesize as mimoSynthesize } from "./mimo-engine";
import { synthesize as mosslandSynthesize } from "./mossland-engine";
import { synthesize as tiallaSynthesize } from "./tialla-engine";
import { synthesizeByEngine } from "./tts-dispatcher";

describe("tts-dispatcher custom-cloud", () => {
  it("routes custom-cloud payload to the custom cloud engine", async () => {
    const result = await synthesizeByEngine("custom-cloud", {
      text: "hello",
      endpointUrl: "https://tts.example.com",
      apiKey: "k",
      voiceId: "latia-voice",
      format: "mp3",
    });

    expect(result.format).toBe("mp3");
    expect(result.audio.toString()).toBe("ID3ok");
    expect(customSynthesize).toHaveBeenCalledWith(expect.objectContaining({
      endpointUrl: "https://tts.example.com",
      apiKey: "k",
      voiceId: "latia-voice",
      text: "hello",
    }));
  });
});

describe("tts-dispatcher mimo", () => {
  it("routes mimo payload to the Xiaomi MiMo engine", async () => {
    const result = await synthesizeByEngine("mimo", {
      text: "hello",
      apiKey: "k",
      voiceAudioPath: "C:\\voices\\latia.mp3",
      promptText: "温柔一点",
    });

    expect(result.format).toBe("wav");
    expect(result.audio.toString()).toBe("RIFFmimo");
    expect(mimoSynthesize).toHaveBeenCalledWith(expect.objectContaining({
      apiKey: "k",
      voiceAudioPath: "C:\\voices\\latia.mp3",
      text: "hello",
      stylePrompt: "温柔一点",
    }));
  });
});

describe("tts-dispatcher tialla", () => {
  it("routes TIALLA cloud speech without requiring a local GPT-SoVITS endpoint", async () => {
    const result = await synthesizeByEngine("tialla", {
      text: "你好",
      speed: 1,
      refAudioPath: "28_QuietClarity.wav",
    });

    expect(result.format).toBe("wav");
    expect(result.audio.subarray(0, 4).toString()).toBe("RIFF");
    expect(tiallaSynthesize).toHaveBeenCalledWith({
      text: "你好",
      speed: 1,
      refAudioPath: "28_QuietClarity.wav",
    });
  });
});

describe("tts-dispatcher mossland", () => {
  it("uses the current flash model when no model is configured", async () => {
    await synthesizeByEngine("mossland", {
      text: "hello",
      apiKey: "moss-key",
      voiceId: "voice-1",
    });

    expect(mosslandSynthesize).toHaveBeenCalledWith(expect.objectContaining({
      model: "moss-tts-1.5-flash",
      format: "mp3",
    }));
  });
});
