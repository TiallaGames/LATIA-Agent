import { describe, expect, it } from "vitest";
import { ttsAudioMime, ttsAudioMimeFromBase64 } from "./tts-audio-mime";

describe("ttsAudioMime", () => {
  it("recognizes WAV payloads used by TIALLA cloud speech", () => {
    const wav = Uint8Array.from([0x52, 0x49, 0x46, 0x46, 0, 0, 0, 0, 0x57, 0x41, 0x56, 0x45]);
    expect(ttsAudioMime(wav, "mp3")).toBe("audio/wav");
  });

  it("recognizes MP3 payloads", () => {
    expect(ttsAudioMime(Uint8Array.from([0x49, 0x44, 0x33, 0x03]), "wav")).toBe("audio/mpeg");
    expect(ttsAudioMime(Uint8Array.from([0xff, 0xfb, 0x90, 0x00]), "wav")).toBe("audio/mpeg");
  });

  it("reads the same types from base64", () => {
    const wav = Buffer.from("RIFF\0\0\0\0WAVE", "binary").toString("base64");
    expect(ttsAudioMimeFromBase64(wav, "mp3")).toBe("audio/wav");
  });
});
