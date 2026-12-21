import { normalizeReplyWave, joinReplyWaves } from "./reply-wave";
import type { VoiceMode } from "../../shared/voice-mode";

export interface LocalVoiceClip {
  audio: Buffer;
  format: "wav" | "mp3";
}
export interface LocalVoiceSegment {
  segment: number;
  text: string;
  audioBase64: string;
  format: "wav" | "mp3";
}

/** A single turn: inference feeds a bounded serial synthesizer, independently of playback. */
export class LocalReplyVoice {
  private buffer = "";
  private tag = "";
  private thinking = false;
  private fenced = false;
  private line = "";
  private lead = true;
  private textBudget = 2000;
  private audioBytes = 0;
  private index = 0;
  private clips: Buffer[] = [];
  private cacheable = true;
  private generation = 0;
  private tail: Promise<void> = Promise.resolve();
  private readonly lifetime: AbortController;
  private revision = new AbortController();
  private readonly abort = () => this.lifetime.abort();

  constructor(
    private readonly mode: VoiceMode,
    private readonly synthesize: (
      text: string,
      signal: AbortSignal,
    ) => Promise<LocalVoiceClip>,
    private readonly text: (delta: string) => void,
    private readonly audio: (segment: LocalVoiceSegment) => void,
    private readonly signal: AbortSignal,
  ) {
    this.lifetime = new AbortController();
    if (signal.aborted) this.abort();
    else signal.addEventListener("abort", this.abort, { once: true });
  }

  append(delta: string): void {
    if (this.lifetime.signal.aborted) return;
    if (this.mode !== "realtime") this.text(delta);
    if (this.mode === "off") return;
    // Keep markup split across tokens out of speech. Reasoning events never enter this class.
    for (const char of delta) {
      if (char === "<" && !this.tag) {
        this.tag = char;
        continue;
      }
      if (this.tag) {
        this.tag += char;
        if (char === ">") {
          const tag = this.tag.toLowerCase();
          if (/^<(think|analysis|reasoning)>$/.test(tag)) this.thinking = true;
          else if (/^<\/(think|analysis|reasoning)>$/.test(tag))
            this.thinking = false;
          this.tag = "";
        } else if (this.tag.length > 128) this.tag = "";
        continue;
      }
      if (this.thinking) continue;
      this.buffer += char;
      this.line += char;
      if (char === "\n") {
        if (/^\s*(`{3,}|~{3,})/.test(this.line)) this.fenced = !this.fenced;
        this.line = "";
      }
      // Do not split a code block; it will be omitted from the speech payload.
      if (
        !this.fenced &&
        !/^\s*(`{1,3}|~{1,3})/.test(this.line) &&
        ((/[。！？!?；;，,、：:\n]/.test(char) && !/\d[,:，：]$/.test(this.buffer)) ||
          (char === "." && !/\d\.$/.test(this.buffer)) ||
          (this.lead && /[，,]/.test(char) && Array.from(this.buffer.trim()).length >= 14 && !/\d,$/.test(this.buffer)) ||
          Array.from(this.buffer).length >= 160)
      )
        this.flush();
    }
  }

  /** Tool/commentary promotion invalidates speech which has not been delivered yet. */
  discard(): void {
    this.generation++;
    this.revision.abort();
    this.revision = new AbortController();
    this.clips = [];
    this.cacheable = true;
    this.buffer = "";
    this.tag = "";
    this.line = "";
    this.thinking = false;
    this.fenced = false;
    this.lead = true;
  }

  private flush(): void {
    const raw = this.buffer;
    this.buffer = "";
    if (!raw) return;
    const clean = raw
      .replace(/```[\s\S]*?(?:```|$)|~~~[\s\S]*?(?:~~~|$)/g, "")
      .replace(/!?\[([^\]]+)\]\([^)]*\)/g, "$1")
      .replace(/[*#`_~>]/g, "")
      .trim();
    const spoken = /[\p{L}\p{N}]/u.test(clean) ? clean : "";
    if (spoken) this.lead = false;
    const generation = this.generation;
    const revision = this.revision.signal;
    this.tail = this.tail.then(async () => {
      if (generation !== this.generation || this.lifetime.signal.aborted)
        return;
      const words = Array.from(spoken).slice(0, this.textBudget).join("");
      this.textBudget -= Array.from(words).length;
      let delivered = false;
      try {
        if (!words || this.audioBytes >= 16 * 1024 * 1024) {
          if (spoken) this.cacheable = false;
          return;
        }
        const clip = await this.synthesize(
          words,
          AbortSignal.any([this.lifetime.signal, revision]),
        );
        if (generation !== this.generation || this.lifetime.signal.aborted)
          return;
        if (
          !clip.audio.length ||
          this.audioBytes + clip.audio.length > 16 * 1024 * 1024
        ) {
          this.cacheable = false;
          return;
        }
        if (clip.format === "wav") clip.audio = normalizeReplyWave(clip.audio, true);
        else this.cacheable = false;
        this.audioBytes += clip.audio.length;
        this.clips.push(clip.audio);
        // Realtime text and audio share one ordered delivery point.
        if (this.mode === "realtime") this.text(raw);
        delivered = true;
        this.audio({
          segment: this.index++,
          text: words,
          audioBase64: clip.audio.toString("base64"),
          format: clip.format,
        });
        return;
      } catch {
        if (generation === this.generation) this.cacheable = false;
        // A failed speech service must not lose or fail the model's text reply.
      } finally {
        if (
          !delivered &&
          this.mode === "realtime" &&
          generation === this.generation &&
          !this.lifetime.signal.aborted
        )
          this.text(raw);
      }
    });
  }

  async finish(): Promise<void> {
    this.flush();
    await this.tail;
  }
  take(): { audioBase64: string; format: "wav"; streamed: true } | null {
    if (!this.cacheable || !this.clips.length) return null;
    return {
      audioBase64: joinReplyWaves(this.clips).toString("base64"),
      format: "wav",
      streamed: true,
    };
  }
  dispose(): void {
    this.signal.removeEventListener("abort", this.abort);
    this.lifetime.abort();
    this.clips = [];
  }
}
