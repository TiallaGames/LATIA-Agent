import { getLlatiaBackend, initializeLlatia } from "../llatia/runtime";

export interface TiallaSynthesizeOptions {
  text: string;
  signal?: AbortSignal;
  speed?: number;
  refAudioPath?: string;
}

export interface TiallaSynthesizeResult {
  audio: Buffer;
  format: "wav" | "mp3";
}

function detectFormat(audio: Buffer, hinted?: string): "wav" | "mp3" {
  if (audio.length >= 12 && audio.subarray(0, 4).toString("ascii") === "RIFF" && audio.subarray(8, 12).toString("ascii") === "WAVE") {
    return "wav";
  }
  if (audio.length >= 3 && audio.subarray(0, 3).toString("ascii") === "ID3") return "mp3";
  if (audio.length >= 2 && audio[0] === 0xff && (audio[1] & 0xe0) === 0xe0) return "mp3";
  return hinted === "mp3" ? "mp3" : "wav";
}

export async function synthesize(opts: TiallaSynthesizeOptions): Promise<TiallaSynthesizeResult> {
  if (!opts.text?.trim()) throw new Error("缺少合成文本");
  await initializeLlatia();
  const backend = getLlatiaBackend();
  await backend.start();
  const result = await backend.invoke("voice.cloud", {
    text: opts.text,
    speed: opts.speed ?? 1,
    ...(opts.refAudioPath ? { refAudioPath: opts.refAudioPath } : {}),
  }, opts.signal) as { audioBase64?: string; format?: string };
  if (!result?.audioBase64) throw new Error("TIALLA 云端语音没有返回音频。");
  const audio = Buffer.from(result.audioBase64, "base64");
  if (audio.length < 12) throw new Error("TIALLA 云端语音没有返回音频。");
  return { audio, format: detectFormat(audio, result.format) };
}
