import * as fs from "fs";
import * as path from "path";

export const DEFAULT_GPTSOVITS_BASE_URL = "http://127.0.0.1:9887";
export const DEFAULT_GPTSOVITS_PROMPT_TEXT = "初めまして。会えてうれしいな。よかったら、少しお話ししよう。";
export const DEFAULT_GPTSOVITS_REF_AUDIO_NAME = "28_QuietClarity.wav";
export const LEGACY_GPTSOVITS_BASE_URL = "http://localhost:9880";

export function resolveDefaultGptsovitsRefAudioPath(
  appPath = process.cwd(),
  resourcesPath = (process as NodeJS.Process & { resourcesPath?: string }).resourcesPath,
): string {
  const candidates = [
    resourcesPath ? path.join(resourcesPath, "assets", "voice", DEFAULT_GPTSOVITS_REF_AUDIO_NAME) : "",
    path.join(appPath, "assets", "voice", DEFAULT_GPTSOVITS_REF_AUDIO_NAME),
    path.join(appPath, "resources", "assets", "voice", DEFAULT_GPTSOVITS_REF_AUDIO_NAME),
    "D:\\Projects\\CodeX\\voice-stack\\outputs\\qwen3-tts\\auditions\\OriginalGirls_20261101_215317\\Sources\\28_QuietClarity.wav",
  ].filter(Boolean);
  return candidates.find((candidate) => fs.existsSync(candidate)) ?? candidates[0] ?? DEFAULT_GPTSOVITS_REF_AUDIO_NAME;
}

export function isLegacyUnconfiguredGptsovits(input: {
  ttsGptsovitsBaseUrl?: string;
  ttsGptsovitsRefAudioPath?: string;
  ttsGptsovitsPromptText?: string;
}): boolean {
  const url = (input.ttsGptsovitsBaseUrl ?? "").trim();
  const ref = (input.ttsGptsovitsRefAudioPath ?? "").trim();
  const prompt = (input.ttsGptsovitsPromptText ?? "").trim();
  return (!url || url === LEGACY_GPTSOVITS_BASE_URL || url === "http://127.0.0.1:9880") && !ref && !prompt;
}
